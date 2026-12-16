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
			// CupperHome = CupperService.exe（$ROOT\bin\service）の 2 つ上 = $ROOT
			CupperHome.SetRootFromExecutable(2);

			CpLog.Init();
			CpLog.Buffered = false;

			// 多重起動防止（DB 単一所有・単一ライタの前提を守る）。
			// パイプ名単位で排他し、EXE 直接起動・`cupper service start` の TOCTOU いずれの経路でも二重化させない。
			using var singleInstance = new Mutex(initiallyOwned: true, CupperSingleInstance.ForPipe(CupperPipe.ReceiveServicePipeName), out bool createdNew);
			if (!createdNew)
			{
				CpLog.Err("CupperService: 既に起動しています（多重起動は DB を破壊するため中止します）。");
				Console.Error.WriteLine("CupperService は既に起動しています。");
				return 1;
			}

			// メールDB ファイル単位でも排他する。パイプ名は CUPPER_PIPE_SUFFIX、DB パスは CUPPER_MAILDB で
			// 独立に決まるため、パイプ名だけの排他ではサフィックスを変えるだけで同一 DB に二重ライタを作れてしまう
			// （隔離スモークで DB を分け忘れた場合が該当）。多重ライタは DB をサイレントに破壊し復旧手段がない。
			var mailDbFilePath = Cupper.Data.MailDbConnection.MailDbFilePath;
			using var dbSingleInstance = new Mutex(initiallyOwned: true, CupperSingleInstance.ForMailDb(mailDbFilePath), out bool dbCreatedNew);
			if (!dbCreatedNew)
			{
				CpLog.Err($"CupperService: 同じメールDB を使うプロセスが既に起動しています（多重起動は DB を破壊するため中止します）: {mailDbFilePath}");
				Console.Error.WriteLine($"同じメールDB を使う CupperService が既に起動しています: {mailDbFilePath}");
				Console.Error.WriteLine("隔離環境で起動する場合は CUPPER_PIPE_SUFFIX だけでなく CUPPER_MAILDB も分けてください。");
				return 1;
			}

			// アカウントパスワード等の復号に使う暗号化キーを初期化する。
			// key.dat は CupperStorm/CupperAgent と共有（$ROOT\Storm\dat\key.dat）。
			// 未初期化だと CryptoUtil.Decrypt が失敗を握りつぶして暗号文をそのまま返し、認証が全て失敗する。
			CryptoUtil.Init(Path.Combine(CupperHome.For(CupperHome.Storm), "dat", "key.dat"));

			// メールDB（$ROOT\DB\cupper_mail.db）のスキーマを初期化する。
			// 無ければ新規作成・既存 DB には不足カラムを追加する（OSS 単体で DB を完結させる）。
			try { Cupper.Data.MailDbSchema.Initialize(); }
			catch (Exception ex) { CpLog.Err($"CupperService: DB スキーマ初期化に失敗しました: {ex.Message}", ex); }

			var facade = Composition.Create();
			CliData.App = facade; // データコマンドはこの単一ファサードで実行（DB 単一所有・単一ライタ）
			try { await facade.StartBackgroundReceiveAsync(); }
			catch (Exception ex) { CpLog.Err($"CupperService: 受信開始に失敗しました: {ex.Message}", ex); }

			var stop = new TaskCompletionSource();
			var server = new ServicePipeServer(facade, () => stop.TrySetResult());
			server.Start();
			CpLog.Info("CupperService: バックグラウンド受信を開始し、コマンド待受を開始しました。");

			await stop.Task;

			server.Stop();
			try { await facade.StopBackgroundReceiveAsync(); } catch { /* 終了時のため無視 */ }
			CpLog.Info("CupperService: 停止しました。");
			return 0;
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
			_loop = Task.Run(() => AcceptLoopAsync(_cts.Token));
		}

		public void Stop()
		{
			try { _cts?.Cancel(); }
			catch (Exception ex) { CpLog.Err($"ServicePipeServer: 停止時エラー: {ex.Message}", ex); }
		}

		private async Task AcceptLoopAsync(CancellationToken ct)
		{
			while (!ct.IsCancellationRequested)
			{
				try
				{
					// 接続処理は直列（1接続ずつ）なのでインスタンスは 1 本で足りる。
					// maxNumberOfServerInstances=1 で他プロセスによる同名パイプの割り込み作成（スクワッティング）を防ぎ、
					// CurrentUserOnly で別ユーザーからの接続を拒否する。
					using var server = new NamedPipeServerStream(
						CupperPipe.ReceiveServicePipeName, PipeDirection.InOut,
						maxNumberOfServerInstances: 1,
						PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

					await server.WaitForConnectionAsync(ct);
					await HandleAsync(server, ct);
				}
				catch (OperationCanceledException) { break; }
				catch (Exception ex) { CpLog.Err($"ServicePipeServer: 接続処理でエラー: {ex.Message}", ex); }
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
