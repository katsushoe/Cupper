using System;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Cupper.App;
using Cupper.Core;
using Cupper.Core.Ipc;
using Cupper.Core.Tasks;
using Cupper.Data;
using Cupper.Mail.Services;
using Cupper.Mail.Services.Smtp;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using NSubstitute;
using Xunit;

namespace Cupper.Data.Tests
{
	/// <summary>
	/// <see cref="Cupper.App.ServicePipeServer"/>（名前付きパイプの要求受付）の検証（Phase 3 テスト拡充・最終弾）。
	///
	/// 方式②（本番コードは変えず、テスト側で実物を組み立てる。<c>MailReceiveOutcomeTests</c> と同じ方式）。
	/// <see cref="ServicePipeServer"/> と <c>CliData</c> を直接扱う。実運用と衝突しないよう
	/// <see cref="CupperPipe.PipeSuffixEnvVar"/> でテスト専用のパイプ名に隔離する（本番の CupperStorm が
	/// 稼働中でも影響しない・与えない）。POP3/IMAP/SMTP は実通信をしないため NSubstitute の代役、
	/// DB 層は一時 SQLite 上の実サービスで組み立てる。ネットワークには一切出ない。
	/// </summary>
	public sealed class ServicePipeProtocolTests : IAsyncLifetime
	{
		private string _root = string.Empty;
		private HeldMailDb _heldDb = null!;
		private string? _originalSuffix;
		private string? _originalHome;
		private DbWriterProcessor _dbWriter = null!;
		private PooledProcessorMap<string, DbReaderProcessor> _dbReaderPool = null!;
		private ServicePipeServer _server = null!;
		private Cupper.App.AccountManager _accounts = null!;
		private TaskCompletionSource _stopped = null!;

		public Task InitializeAsync()
		{
			_root = Path.Combine(Path.GetTempPath(), "cupper-tests", Guid.NewGuid().ToString("N"));
			CupperHome.SetRoot(_root);
			_heldDb = new HeldMailDb();
			MailDbSchema.Initialize();
			CryptoUtil.Init(Path.Combine(_root, "key.dat"));

			// 実運用の CupperStorm（既定パイプ名）と衝突させない。テストごとに一意なサフィックス。
			_originalSuffix = Environment.GetEnvironmentVariable(CupperPipe.PipeSuffixEnvVar);
			Environment.SetEnvironmentVariable(CupperPipe.PipeSuffixEnvVar, "test-" + Guid.NewGuid().ToString("N").Substring(0, 8));

			// 判定を誤っても、この PC に導入済みの Storm を起動しない（空の CUPPER_HOME では見つからない）。
			_originalHome = Environment.GetEnvironmentVariable(CupperHome.RootEnvVar);
			Environment.SetEnvironmentVariable(CupperHome.RootEnvVar, _root);

			var provider = new ConnectionProvider(MailDbConnection.ConnectionString);
			_dbWriter = new DbWriterProcessor("TestWriter", provider);
			_dbReaderPool = new PooledProcessorMap<string, DbReaderProcessor>(
				max: 1, factory: (key, index) => new DbReaderProcessor($"TestReader[{key}:{index}]", provider));

			var dbAccount = new DbAccountService(provider);
			var dbMail = new DbMailService(provider);
			var dbAttachment = new DbAttachmentService(provider);
			var dbAccountOptions = new DbAccountOptionsService(provider);
			var dbMailField = new DbMailFieldService(provider);
			var dbAllowedDomain = new DbAllowedDomainService(provider);
			var dbSyncLog = new DbSyncLogService(provider);
			var dbFolder = new DbFolderService(provider);
			var dbFolderRule = new DbFolderRuleService(provider);
			var dbMailAttribute = new DbMailAttributeService(provider);

			// 外部通信は代役。CupperFacade.SnapshotTasks() が GetProcessors() を無条件で列挙するため、
			// 未設定のままだと NSubstitute の既定値（null）で NullReferenceException になる。
			var pop3 = Substitute.For<IPop3Service>();
			var imap = Substitute.For<IImapService>();
			pop3.GetProcessors().Returns(Array.Empty<CupperTask>());
			imap.GetProcessors().Returns(Array.Empty<CupperTask>());
			var smtp = Substitute.For<ISmtpService>();
			var domainReputation = new NullDomainReputationService();
			var smtpSender = new SmtpSendProcessor(smtp); // Start() は呼ばない（送信コマンドは本検証の対象外）

			var accountManager = new AccountManager(
				dbAccount, dbAccountOptions, dbFolder, _dbWriter, pop3, imap,
				dbMail, dbAttachment, dbMailField, dbSyncLog, _dbReaderPool);

			var facade = new CupperFacade(
				accountManager, dbMail, dbAttachment, dbMailField, dbAccountOptions, dbAllowedDomain,
				domainReputation, pop3, imap, dbFolder, dbFolderRule, dbMailAttribute, _dbWriter,
				dbSyncLog, smtp, smtpSender);

			CliData.App = facade;
			_accounts = accountManager;

			_stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
			_server = new ServicePipeServer(facade, () => _stopped.TrySetResult());
			_server.Start();

			return Task.CompletedTask;
		}

		public async Task DisposeAsync()
		{
			_server.Stop();
			await _dbWriter.DisposeAsync();
			await _dbReaderPool.DisposeAsync();
			Environment.SetEnvironmentVariable(CupperPipe.PipeSuffixEnvVar, _originalSuffix);
			Environment.SetEnvironmentVariable(CupperHome.RootEnvVar, _originalHome);

			_heldDb.Dispose();
			try
			{
				// 鍵ファイルには ReadOnly|Hidden が付くため、属性を外してから削除する
				foreach (var f in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
					File.SetAttributes(f, FileAttributes.Normal);
				Directory.Delete(_root, recursive: true);
			}
			catch
			{
				// 一時領域のため無視
			}
		}

		// ───────── 組み込みコマンド（ping/status/tasks） ─────────

		[Fact]
		public void RemoteOutcome_RefreshesAgentWithoutStartingReaders()
		{
			var saved = 0;
			var outcomes = 0;
			_accounts.MailLoadingFinised += (_, e) => saved += e.Total;
			_accounts.ReceiveOutcome += (_, _) => outcomes++;
			var item = new Cupper.Mail.Events.MailReceiveOutcomeEventArg(
				"sample", Cupper.Mail.Constants.EnumReceiveResult.Success, null, 3) { TaskId = "abc" };
			var json = System.Text.Json.JsonSerializer.Serialize(item);
			_accounts.ApplyRemoteOutcome(System.Text.Json.JsonSerializer.Deserialize<Cupper.Mail.Events.MailReceiveOutcomeEventArg>(json)!);
			_accounts.ApplyRemoteOutcome(new Cupper.Mail.Events.MailReceiveOutcomeEventArg(
				"sample", Cupper.Mail.Constants.EnumReceiveResult.Failed, "failure", 0));
			saved.Should().Be(3);
			outcomes.Should().Be(2);
			_accounts.IsReceiving.Should().BeFalse();
		}

		[Fact]
		public async Task StormControl_RunningHost_ReusesPipeAndLeavesItRunning()
		{
			// 高負荷では一時的に Unresponsive になり得る。稼働中を Stopped と判定しないことが契約。
			(await StormControl.StateAsync()).Should().NotBe(StormState.Stopped);
			await StormControl.StartAsync();
			_stopped.Task.IsCompleted.Should().BeFalse();
			(await StormControl.StateAsync()).Should().NotBe(StormState.Stopped);
		}

		[Fact]
		public async Task StormControl_BusyHost_IsUnresponsiveNotStopped()
		{
			// 唯一の待ち受けを別の接続が占有し、次の接続が時間切れになる状況。
			using var busy = new NamedPipeClientStream(
				".", CupperPipe.StormCommandPipeName, PipeDirection.InOut,
				PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
			await busy.ConnectAsync(10000);

			(await StormControl.StateAsync()).Should().Be(StormState.Unresponsive);
		}

		[Fact]
		public async Task StormControl_StartWithLimit_TimesOutWhileHostIsBusy()
		{
			using var busy = await OccupyPipeAsync();

			var start = () => StormControl.StartAsync(TimeSpan.FromSeconds(1));
			await start.Should().ThrowAsync<TimeoutException>();
		}

		[Fact]
		public async Task StormControl_StartWithoutLimit_WaitsUntilHostResponds()
		{
			var busy = await OccupyPipeAsync();
			try
			{
				var start = StormControl.StartAsync(Timeout.InfiniteTimeSpan);
				// 上限付きなら時間切れになる長さを過ぎても、失敗にせず待ち続ける。
				await Task.Delay(TimeSpan.FromSeconds(4));
				start.IsCompleted.Should().BeFalse();

				busy.Dispose();
				await start.WaitAsync(TimeSpan.FromSeconds(60));
			}
			finally { busy.Dispose(); }
		}

		[Fact]
		public async Task StormControl_StartWithoutLimit_FailsWhenHostExits()
		{
			var busy = await OccupyPipeAsync();
			try
			{
				var start = StormControl.StartAsync(Timeout.InfiniteTimeSpan);
				await Task.Delay(TimeSpan.FromSeconds(2));
				start.IsCompleted.Should().BeFalse();

				_server.Stop();
				busy.Dispose();
				var wait = () => start.WaitAsync(TimeSpan.FromSeconds(60));
				await wait.Should().ThrowAsync<IOException>();
			}
			finally { busy.Dispose(); }
		}

		[Fact]
		public async Task StormControl_StartWithoutLimit_FailsWhenLaunchedProcessExits()
		{
			if (!OperatingSystem.IsWindows()) return;
			// すぐに終了する実行ファイルを Storm の代わりに置く。
			var storm = Path.Combine(_root, "bin", "storm");
			Directory.CreateDirectory(storm);
			File.Copy(Path.Combine(Environment.SystemDirectory, "where.exe"), Path.Combine(storm, "CupperStorm.exe"), true);
			var suffix = Environment.GetEnvironmentVariable(CupperPipe.PipeSuffixEnvVar);
			Environment.SetEnvironmentVariable(CupperPipe.PipeSuffixEnvVar, "none-" + Guid.NewGuid().ToString("N"));
			try
			{
				var start = () => StormControl.StartAsync(Timeout.InfiniteTimeSpan).WaitAsync(TimeSpan.FromSeconds(60));
				(await start.Should().ThrowAsync<IOException>()).Which.Message.Should().Contain("終了コード");
			}
			finally
			{
				Environment.SetEnvironmentVariable(CupperPipe.PipeSuffixEnvVar, suffix);
			}
		}

		[Fact]
		public async Task StormControl_NoHost_ReportsStoppedAndStopIsNoOp()
		{
			var suffix = Environment.GetEnvironmentVariable(CupperPipe.PipeSuffixEnvVar);
			Environment.SetEnvironmentVariable(CupperPipe.PipeSuffixEnvVar, "none-" + Guid.NewGuid().ToString("N"));
			try
			{
				(await StormControl.StateAsync()).Should().Be(StormState.Stopped);
				await StormControl.StopAsync();
				_stopped.Task.IsCompleted.Should().BeFalse();
			}
			finally { Environment.SetEnvironmentVariable(CupperPipe.PipeSuffixEnvVar, suffix); }
		}

		[Fact]
		public async Task Ping_ReturnsPongVersionAndPid()
		{
			var res = await SendAsync(new PipeRequest { Cmd = "ping" });

			res.Ok.Should().BeTrue();
			var node = JsonSerializer.SerializeToNode(res.Data)!.AsObject();
			node["pong"]!.GetValue<bool>().Should().BeTrue();
			node["pid"]!.GetValue<int>().Should().Be(Environment.ProcessId);
			node["version"]!.GetValue<string>().Should().NotBeNullOrEmpty();
		}

		[Fact]
		public async Task Status_WithNoAccountsLoaded_ReturnsReceivingFalseAndEmptyAccountsAndErrors()
		{
			var res = await SendAsync(new PipeRequest { Cmd = "status" });

			res.Ok.Should().BeTrue();
			var node = JsonSerializer.SerializeToNode(res.Data)!.AsObject();
			node["receiving"]!.GetValue<bool>().Should().BeFalse();
			node["accounts"]!.AsArray().Should().BeEmpty();
			node["errors"]!.AsArray().Should().BeEmpty();
		}

		[Fact]
		public async Task Tasks_IncludesWriterAndSmtpSenderEvenWithNoAccounts()
		{
			// アカウント無しでも DbWriter/SmtpSender は無条件で含まれる（SnapshotTasks の契約）。
			var res = await SendAsync(new PipeRequest { Cmd = "tasks" });

			res.Ok.Should().BeTrue();
			var names = JsonSerializer.SerializeToNode(res.Data)!.AsArray()
				.Select(n => n!["name"]!.GetValue<string>()).ToList();
			names.Should().Contain(new[] { "TestWriter", "SmtpSend" });
		}

		[Fact]
		public async Task TasksAlias_TasksList_ReturnsSameShapeAsTasks()
		{
			// "tasks" と "tasks.list" は同じディスパッチ先（cupper tasks list との後方互換）。
			var res = await SendAsync(new PipeRequest { Cmd = "tasks.list" });

			res.Ok.Should().BeTrue();
			JsonSerializer.SerializeToNode(res.Data)!.AsArray().Should().NotBeEmpty();
		}

		// ───────── データコマンドへの委譲（CliData） ─────────

		[Fact]
		public async Task UnknownCommand_FallsThroughToCliData_ReturnsNamedFailure()
		{
			// ping/stop/status/tasks 以外は CliData.HandleAsync へ渡る。CliData 側の default 分岐で
			// 名前入りの失敗応答が返ることを確認し、パイプ経由でデータコマンド群へ到達することを固定する。
			var res = await SendAsync(new PipeRequest { Cmd = "bogus.command" });

			res.Ok.Should().BeFalse();
			res.Error.Should().Be("未知のコマンド: 'bogus.command'");
		}

		[Fact]
		public async Task AccountListCommand_DelegatesToCliData_ReturnsEmptyArrayForEmptyDb()
		{
			var res = await SendAsync(new PipeRequest { Cmd = "account.list" });

			res.Ok.Should().BeTrue();
			JsonSerializer.SerializeToNode(res.Data)!.AsArray().Should().BeEmpty();
		}

		// ───────── 異常系（1接続の異常で待受ループが壊れないこと） ─────────

		[Fact]
		public async Task MalformedJson_ReturnsParseFailure_AndServerStaysUpForNextConnection()
		{
			var line = await SendRawLineAsync("{ これは JSON ではない");
			line.Should().NotBeNull();
			var res = JsonSerializer.Deserialize<PipeResponse>(line!)!;
			res.Ok.Should().BeFalse();
			res.Error.Should().StartWith("要求の解釈に失敗しました:");

			// 直後の接続は影響を受けない（1接続の解釈失敗で AcceptLoop が落ちない回帰ガード）。
			var ping = await SendAsync(new PipeRequest { Cmd = "ping" });
			ping.Ok.Should().BeTrue();
		}

		[Fact]
		public async Task EmptyLine_ClosesConnectionWithoutResponse()
		{
			// 空行（≒接続だけして何も送らないクライアント）は要求として扱わず、応答を書かずに閉じる。
			var line = await SendRawLineAsync(string.Empty);

			line.Should().BeNull("空行は無応答で接続を閉じる契約のため");
		}

		[Theory]
		[InlineData(null)]                    // 接続だけして切る（ping の待ち切れなど）
		[InlineData("{\"Cmd\":\"ping\"}")]      // 要求を送り、応答を読まずに切る
		public async Task ClientDisconnectsFirst_ServerStaysUpForNextConnection(string? request)
		{
			// 相手が先に切るとパイプは破損状態（IsConnected=false）になる。切断処理を省くと、
			// 以後の接続待ちが即座に失敗し続け、CPU を使い切ったまま誰も接続できなくなる。
			for (int i = 0; i < 5; i++)
			{
				using (var client = new NamedPipeClientStream(
					".", CupperPipe.StormCommandPipeName, PipeDirection.InOut,
					PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly))
				{
					await client.ConnectAsync(5000);
					if (request != null)
						await client.WriteAsync(System.Text.Encoding.UTF8.GetBytes(request + "\n"));
				}

				var ping = await SendAsync(new PipeRequest { Cmd = "ping" });
				ping.Ok.Should().BeTrue();
			}
		}

		// ───────── stop（応答してからグレースフルに止める） ─────────

		[Fact]
		public async Task StopCommand_RespondsOk_ThenInvokesStopCallbackAfterResponding()
		{
			var res = await SendAsync(new PipeRequest { Cmd = "stop" });
			res.Ok.Should().BeTrue();

			var completed = await Task.WhenAny(_stopped.Task, Task.Delay(TimeSpan.FromSeconds(2)));
			completed.Should().BeSameAs(_stopped.Task, "stop は応答を返してから ~150ms 後に onStop コールバックを呼ぶ契約のため");
		}

		// ───────── 受信サーバーのログファイル ─────────

		// ───────── ヘルパ ─────────

		/// <summary>唯一の待ち受けを占有し、起動中で応答できない Storm と同じ状態を作る。</summary>
		private static async Task<NamedPipeClientStream> OccupyPipeAsync()
		{
			var client = new NamedPipeClientStream(
				".", CupperPipe.StormCommandPipeName, PipeDirection.InOut,
				PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
			await client.ConnectAsync(10000);
			return client;
		}

		private static async Task<PipeResponse> SendAsync(PipeRequest request, int connectTimeoutMs = 5000)
		{
			var line = await SendRawLineAsync(JsonSerializer.Serialize(request), connectTimeoutMs);
			line.Should().NotBeNull("サーバから応答が返らなかった");
			return JsonSerializer.Deserialize<PipeResponse>(line!)
				?? throw new InvalidOperationException("応答の解釈に失敗しました。");
		}

		/// <summary>生の1行を送り、返ってきた生の1行（接続が応答なしで閉じられた場合は null）を返す。</summary>
		private static async Task<string?> SendRawLineAsync(string rawLine, int connectTimeoutMs = 5000)
		{
			using var client = new NamedPipeClientStream(
				".", CupperPipe.StormCommandPipeName, PipeDirection.InOut,
				PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
			await client.ConnectAsync(connectTimeoutMs);

			using var reader = new StreamReader(client, leaveOpen: true);
			var writer = new StreamWriter(client, leaveOpen: true) { AutoFlush = true };
			await writer.WriteLineAsync(rawLine);

			using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
			var line = await reader.ReadLineAsync(cts.Token);

			// 空行検証など、サーバが応答を書かずに即座に接続を閉じるケースでは、書き込み側の
			// Dispose が既に壊れたパイプへ再 Flush して IOException になり得る（読み取りは完了済みのため無視してよい）。
			try { writer.Dispose(); } catch (IOException) { }

			return line;
		}
	}
}
