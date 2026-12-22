using System;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Cupper.App;
using Cupper.Core;
using Cupper.Core.Ipc;

namespace CupperService
{
	/// <summary>
	/// バックグラウンド受信を常駐ホストする OSS サービス。
	/// 起動で全アカウントの定期受信を開始し、名前付きパイプ（<c>cupper.service.cmd</c>）で
	/// ping / stop / status / tasks を受け付ける（cupper receive start/stop/status・tasks list の実体）。
	/// </summary>
	internal static class Program
	{
		private static async Task<int> Main(string[] args)
		{
			AppDomain.CurrentDomain.UnhandledException += (_, e) => Report((Exception)e.ExceptionObject);
			TaskScheduler.UnobservedTaskException += (_, e) => { Report(e.Exception); e.SetObserved(); };
			try
			{
				CupperHome.SetUserRoot(2);
				if (args.Length != 0) return 2;
				var stop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
				await using var runtime = new ServiceRuntime();
				await runtime.StartAsync(() => stop.TrySetResult());
				await stop.Task;
				return 0;
			}
			catch (Exception ex) { Report(ex); return 1; }
		}

		internal static void Report(Exception ex)
		{
			CpLog.Err("CupperService: 実行エラー", ex);
			Console.Error.WriteLine(JsonSerializer.Serialize(new { error = ex.GetType().Name, message = ex.Message }));
		}
	}

	/// <summary>ユーザー権限での受信処理と排他ハンドル。</summary>
	internal sealed class ServiceRuntime : IAsyncDisposable
	{
		private Mutex? _pipeLock, _dbLock;
		private ServicePipeServer? _server;
		private CupperFacade? _facade;

		private static Mutex Reserve(string name)
		{
			// ハンドルの生存期間で排他し、非同期処理のスレッド移動に依存しない。
			var handle = new Mutex(false, name, out bool created);
			if (created) return handle;
			handle.Dispose();
			throw new InvalidOperationException("同じパイプまたはメールDBを使用中です。");
		}

		internal async Task StartAsync(Action stop)
		{
			CpLog.Init();
			ServiceLog.Register();
			CpLog.Buffered = false;
			_pipeLock = Reserve(CupperSingleInstance.ForPipe(CupperPipe.ReceiveServicePipeName));
			_dbLock = Reserve(CupperSingleInstance.ForMailDb(Cupper.Data.MailDbConnection.MailDbFilePath));
			CryptoUtil.Init(Path.Combine(CupperHome.For(CupperHome.Storm), "dat", "key.dat"));
			Cupper.Data.MailDbSchema.Initialize();
			_facade = Composition.Create();
			CliData.App = _facade;
			await ResumeAsync();
			_server = new ServicePipeServer(_facade, stop);
			_server.Start();
			CpLog.Info("CupperService: 受信と待受を開始しました。");
		}

		internal Task PauseAsync() => _facade!.StopBackgroundReceiveAsync();
		internal Task ResumeAsync() => _facade!.StartBackgroundReceiveAsync();

		public async ValueTask DisposeAsync()
		{
			try
			{
				if (_server != null) await _server.ShutdownAsync();
				if (_facade != null) await PauseAsync();
			}
			finally
			{
				_dbLock?.Dispose();
				_pipeLock?.Dispose();
			}
		}
	}

	/// <summary>
	/// 受信サーバーのログファイル（<c>$ROOT\Storm\Logs\service.log</c>）。画面を持たないため、
	/// 登録しないと警告・エラーがどこにも残らない。
	/// </summary>
	internal static class ServiceLog
	{
		internal const string FileName = "service.log";
		private const long MaxBytes = 5L * 1024 * 1024;

		internal static string Folder => Path.Combine(CupperHome.For(CupperHome.Storm), "Logs");

		/// <summary>警告とエラーをファイルへ残す。起動時に上限を超えていれば1世代だけ退避する。</summary>
		internal static void Register(long maxBytes = MaxBytes)
		{
			var file = new FileInfo(Path.Combine(Folder, FileName));
			try
			{
				if (file.Exists && file.Length > maxBytes)
					file.MoveTo(file.FullName + ".1", overwrite: true);
			}
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
			{
				// 退避できなくても受信は始める。ログは既存ファイルへ追記される。
				CpLog.Warn($"CupperService: ログの退避に失敗しました: {ex.Message}");
			}
			CpLog.AddLogger(new FileLogger(Folder, FileName), "WE");
		}
	}

	/// <summary>名前付きパイプでサービス制御コマンド（ping/stop/status/tasks）を受け付ける。</summary>
	internal sealed class ServicePipeServer
	{
		private readonly CupperFacade _facade;
		private readonly Action _onStop;
		private CancellationTokenSource? _cts;
		private Task? _loop;

		public ServicePipeServer(CupperFacade facade, Action onStop)
		{
			_facade = facade;
			_onStop = onStop;
		}

		public void Start()
		{
			if (_loop != null) return;
			_cts = new CancellationTokenSource();
			_loop = AcceptLoopAsync(CreatePipe(), _cts.Token);
		}

		public void Stop()
		{
			try { _cts?.Cancel(); }
			catch (Exception ex) { CpLog.Err($"ServicePipeServer: 停止時エラー: {ex.Message}", ex); }
		}

		private NamedPipeServerStream CreatePipe()
		{
			return new NamedPipeServerStream(CupperPipe.ReceiveServicePipeName, PipeDirection.InOut,
				1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
		}

		internal async Task ShutdownAsync()
		{
			Stop();
			if (_loop != null) await _loop;
			_cts?.Dispose();
		}

		private async Task AcceptLoopAsync(NamedPipeServerStream first, CancellationToken ct)
		{
			NamedPipeServerStream? server = first;
			try
			{
				while (!ct.IsCancellationRequested)
				{
					bool connected = false;
					try
					{
						server ??= CreatePipe();
						await server.WaitForConnectionAsync(ct);
						connected = true;
						await HandleAsync(server, ct);
					}
					catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
					catch (IOException ex) when (connected)
					{
						// 応答を読まずに切る相手は珍しくない（待ち切れなど）。待受の異常ではない。
						CpLog.Warn($"ServicePipeServer: 相手が先に切断しました: {ex.Message}");
					}
					catch (Exception ex) { CpLog.Err("ServicePipeServer: 接続処理エラー", ex); }

					if (connected && TryDisconnect(server!)) continue;

					// 再利用できないパイプで待つと即座に失敗し続けるため、作り直す。
					server?.Dispose();
					server = null;
					if (!connected && !ct.IsCancellationRequested)
						await Task.Delay(AcceptRetryDelay, ct).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
				}
			}
			finally { server?.Dispose(); }
		}

		/// <summary>接続待ちに失敗したとき、次に待ち受けるまでの間隔。失敗が続いても CPU とログを使い切らないための歯止め。</summary>
		private static readonly TimeSpan AcceptRetryDelay = TimeSpan.FromSeconds(1);

		/// <summary>
		/// 接続を切り、次の接続を待てる状態へ戻す。相手が先に切った場合（<c>IsConnected</c> は false）も
		/// <c>Disconnect</c> は必要で、省くと以後の接続待ちがすべて失敗する。
		/// </summary>
		private static bool TryDisconnect(NamedPipeServerStream server)
		{
			try
			{
				// 切断は未読の応答を破棄するため、クライアントが読み切るまで待ってから切る。
				if (server.IsConnected && OperatingSystem.IsWindows())
				{
					try { server.WaitForPipeDrain(); } catch (Exception) { /* 相手が先に切断済み */ }
				}
				server.Disconnect();
				return true;
			}
			catch (Exception ex)
			{
				CpLog.Warn($"ServicePipeServer: 切断に失敗したため待受を作り直します: {ex.Message}");
				return false;
			}
		}

		/// <summary>1接続あたりの要求読み取りの上限時間。接続だけして黙るクライアントで待受が止まるのを防ぐ。</summary>
		private static readonly TimeSpan RequestReadTimeout = TimeSpan.FromSeconds(15);

		private async Task HandleAsync(NamedPipeServerStream server, CancellationToken ct)
		{
			using var reader = new StreamReader(server, leaveOpen: true);
			using var writer = new StreamWriter(server, leaveOpen: true) { AutoFlush = true };

			// 受付は直列のため、読み取りが止まると stop 含む全コマンドが詰まる。タイムアウトで切断する。
			string? line;
			using (var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
			{
				readCts.CancelAfter(RequestReadTimeout);
				try
				{
					line = await reader.ReadLineAsync(readCts.Token);
				}
				catch (OperationCanceledException) when (!ct.IsCancellationRequested)
				{
					CpLog.Err("ServicePipeServer: 要求の読み取りがタイムアウトしました（接続を切断します）。");
					return;
				}
			}
			if (string.IsNullOrWhiteSpace(line)) return;

			PipeResponse res;
			string cmd = string.Empty;
			try
			{
				var req = JsonSerializer.Deserialize<PipeRequest>(line) ?? new PipeRequest();
				cmd = (req.Cmd ?? string.Empty).Trim().ToLowerInvariant();
				res = await DispatchAsync(cmd, req.Args);
			}
			catch (Exception ex) { res = PipeResponse.Failure($"要求の解釈に失敗しました: {ex.Message}"); }

			await writer.WriteLineAsync(JsonSerializer.Serialize(res));

			// stop は応答を返してからグレースフルに止める
			if (res.Ok && cmd == "stop")
				_ = Task.Run(async () => { await Task.Delay(150); _onStop(); });
		}

		private async Task<PipeResponse> DispatchAsync(string cmd, Dictionary<string, object>? args)
		{
			switch (cmd)
			{
				case "ping":
					return PipeResponse.Success(new { pong = true, version = Version, pid = Environment.ProcessId });

				case "stop":
					return PipeResponse.Success(new { status = "Stopping", pid = Environment.ProcessId });

				case "status":
				{
					var (statuses, errors) = _facade.GetReceiveStatus();
					return PipeResponse.Success(new
					{
						app = "CupperService",
						receiving = _facade.IsReceiving,
						pid = Environment.ProcessId,
						version = Version,
						accounts = statuses.Select(s => new { account = s.Account, current = s.Current, total = s.Total, done = s.Done, failed = s.Failed }).ToList(),
						errors = errors.Select(e => new { account = e.Account, error = e.Error }).ToList(),
					});
				}

				case "tasks":
				case "tasks.list":
					return PipeResponse.Success(
						_facade.SnapshotTasks().Select(t => new { name = t.Name, state = t.State, pending = t.Pending }).ToList());
			}

			// データコマンド（account/mail/folder/view/attr/search/sync-log/receive/newmail/send 等）
			return await CliData.HandleAsync(cmd, args);
		}

		private static string Version => Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "0.0.0";
	}
}
