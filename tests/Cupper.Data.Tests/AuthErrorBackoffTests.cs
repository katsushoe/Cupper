using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Cupper.App;
using Cupper.Core;
using Cupper.Core.Tasks;
using Cupper.Mail.Constants;
using Cupper.Mail.Events;
using Cupper.Mail.Models;
using Cupper.Mail.Services;
using FluentAssertions;
using MailKit.Security;
using Microsoft.Data.Sqlite;
using NSubstitute;
using Xunit;

namespace Cupper.Data.Tests
{
	/// <summary>
	/// 認証エラーのバックオフの検証（CupperPro `CR-2026-08-10-auth-error-backoff.md`）。
	/// 受け入れ条件：
	/// ・認証エラーのアカウントを毎回サーバーへ接続し続けない（1→5→15→60分で頭打ち）
	/// ・パスワード修正後（設定の更新・手動受信）は待たずに受信が再開する
	/// ・一時的なネットワークエラーの復帰は遅くならない（バックオフしない）
	///
	/// 方式は <see cref="MailReceiveOutcomeTests"/> と同じ（一時DB上の実プロセッサ＋外部通信だけ代役）。
	/// 時刻は <see cref="MailReader.Clock"/> を手動時計へ差し替えて進める。
	/// </summary>
	public sealed class AuthErrorBackoffTests : IAsyncLifetime
	{
		private const string AccountName = "認証テスト";
		private const string AuthMessage = "Application-specific password required";

		private string _root = string.Empty;
		private DbWriterProcessor _writer = null!;
		private DbReaderProcessor _reader = null!;
		private IPop3Service _pop3 = null!;
		private IImapService _imap = null!;
		private IDbAccountOptionsService _dbOptions = null!;
		private IDbSyncLogService _dbSyncLog = null!;
		private IDbMailService _dbMail = null!;
		private IDbAttachmentService _dbAttachment = null!;
		private IDbMailFieldService _dbField = null!;

		// POP3 受信の振る舞い（呼ばれるたびに評価する）と、サーバーへ接続した回数・渡された資格情報
		private Func<BaseAccountDTO, Task<int>> _behavior = _ => Task.FromResult(0);
		private int _serverCalls;
		private readonly List<string> _passwords = new();

		public Task InitializeAsync()
		{
			_root = Path.Combine(Path.GetTempPath(), "cupper-tests", Guid.NewGuid().ToString("N"));
			CupperHome.SetRoot(_root);
			MailDbSchema.Initialize();
			// アカウントのパスワードは保存時に暗号化されるため、一時ディレクトリの鍵で初期化する（DbAccountServiceTests と同じ）
			CryptoUtil.Init(Path.Combine(_root, "key.dat"));

			var provider = new ConnectionProvider(MailDbConnection.ConnectionString);
			_writer = new DbWriterProcessor("TestWriter", provider);
			_reader = new DbReaderProcessor("TestReader", provider);

			_dbMail = new DbMailService(provider);
			_dbAttachment = new DbAttachmentService(provider);
			_dbField = new DbMailFieldService(provider);
			_dbOptions = new DbAccountOptionsService(provider);
			_dbSyncLog = new DbSyncLogService(provider);

			_pop3 = Substitute.For<IPop3Service>();
			_imap = Substitute.For<IImapService>();
			_pop3.ReceiveMailListAsync(
					Arg.Any<long>(), Arg.Any<BaseAccountDTO>(), Arg.Any<Pop3AccountDTO>(),
					Arg.Any<ISet<string>>(), Arg.Any<ISet<string>>(), Arg.Any<Func<EmailDTO, Task>>())
				.Returns(call =>
				{
					var baseacc = call.ArgAt<BaseAccountDTO>(1);
					lock (_passwords)
					{
						_serverCalls++;
						_passwords.Add(baseacc.Password);
					}
					return _behavior(baseacc);
				});
			return Task.CompletedTask;
		}

		public async Task DisposeAsync()
		{
			await _writer.DisposeAsync();
			await _reader.DisposeAsync();
			SqliteConnection.ClearAllPools();
			try
			{
				// 鍵ファイルには ReadOnly|Hidden が付くため、属性を外してから削除する（DbAccountServiceTests と同じ）
				foreach (var f in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
					File.SetAttributes(f, FileAttributes.Normal);
				Directory.Delete(_root, recursive: true);
			}
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
			{
				// 一時領域のため無視
			}
		}

		// ───────── 失敗種別の判定 ─────────

		[Fact]
		public void IsAuthenticationFailure_WhenAuthenticationException_ReturnsTrue()
			=> MailReader.IsAuthenticationFailure(new AuthenticationException(AuthMessage)).Should().BeTrue();

		[Fact]
		public void IsAuthenticationFailure_WhenWrappedAsInnerException_ReturnsTrue()
			=> MailReader.IsAuthenticationFailure(
				new InvalidOperationException("受信に失敗", new AuthenticationException(AuthMessage))).Should().BeTrue();

		[Fact]
		public void IsAuthenticationFailure_WhenInsideAggregateException_ReturnsTrue()
			=> MailReader.IsAuthenticationFailure(
				new AggregateException(new IOException("x"), new AuthenticationException(AuthMessage))).Should().BeTrue();

		[Fact]
		public void IsAuthenticationFailure_WhenNetworkError_ReturnsFalse()
			=> MailReader.IsAuthenticationFailure(
				new IOException("接続がリセットされました", new TimeoutException())).Should().BeFalse();

		// ───────── MailReader: バックオフ ─────────

		[Fact]
		public async Task ReceiveOnce_WhenAuthFails_ReportsFirstFailureWithOneMinuteBackoff()
		{
			RequireOnline();
			AuthFails();
			var clock = new ManualClock();
			await using var reader = NewMailReader(clock);
			var outcomes = Subscribe(reader);

			await reader.ReceiveOnceAsync();

			outcomes.Should().ContainSingle();
			outcomes[0].Result.Should().Be(EnumReceiveResult.Failed);
			outcomes[0].Error.Should().Contain(AuthMessage);
			outcomes[0].ConsecutiveAuthFailures.Should().Be(1);
			outcomes[0].NextAttemptAt.Should().Be(clock.Now + TimeSpan.FromMinutes(1));
			outcomes[0].Deferred.Should().BeFalse();
		}

		[Fact]
		public async Task RunCycle_DuringAuthBackoff_DefersWithoutContactingServer()
		{
			RequireOnline();
			AuthFails();
			var clock = new ManualClock();
			await using var reader = NewMailReader(clock);
			var outcomes = Subscribe(reader);
			await reader.RunCycleAsync(ignoreBackoff: false, CancellationToken.None);

			clock.Advance(TimeSpan.FromSeconds(59));
			await reader.RunCycleAsync(ignoreBackoff: false, CancellationToken.None);

			_serverCalls.Should().Be(1, "バックオフ中はサーバーへ認証を投げない");
			outcomes.Should().HaveCount(2, "見送ったサイクルも結末通知は1回出す（1サイクル1回の契約）");
			outcomes[1].Result.Should().Be(EnumReceiveResult.Failed);
			outcomes[1].Deferred.Should().BeTrue();
			outcomes[1].Error.Should().Contain(AuthMessage, "利用者には直前の認証エラーの理由を出し続ける");
			outcomes[1].ConsecutiveAuthFailures.Should().Be(1);
			outcomes[1].NextAttemptAt.Should().Be(outcomes[0].NextAttemptAt);
		}

		[Fact]
		public async Task RunCycle_DuringAuthBackoff_DoesNotRecordSyncLog()
		{
			RequireOnline();
			AuthFails();
			await using var reader = NewMailReader(new ManualClock());
			await reader.RunCycleAsync(ignoreBackoff: false, CancellationToken.None);
			await reader.RunCycleAsync(ignoreBackoff: false, CancellationToken.None);
			await FlushWriterAsync();

			(await ReadSyncLogStatusesAsync()).Should().Equal(new[] { "error" },
				"見送ったサイクルは受信を試みていないため sync_logs に記録しない");
		}

		[Fact]
		public async Task RunCycle_AfterBackoffElapses_ContactsServerAgain()
		{
			RequireOnline();
			AuthFails();
			var clock = new ManualClock();
			await using var reader = NewMailReader(clock);
			var outcomes = Subscribe(reader);
			await reader.RunCycleAsync(ignoreBackoff: false, CancellationToken.None);

			clock.Advance(TimeSpan.FromMinutes(1));
			await reader.RunCycleAsync(ignoreBackoff: false, CancellationToken.None);

			_serverCalls.Should().Be(2);
			outcomes[1].Deferred.Should().BeFalse();
			outcomes[1].ConsecutiveAuthFailures.Should().Be(2);
		}

		[Fact]
		public async Task RunCycle_WhenAuthKeepsFailing_EscalatesBackoffAndCapsAtSixtyMinutes()
		{
			RequireOnline();
			AuthFails();
			var clock = new ManualClock();
			await using var reader = NewMailReader(clock);
			var outcomes = Subscribe(reader);

			var steps = new List<TimeSpan>();
			for (int i = 0; i < 6; i++)
			{
				await reader.RunCycleAsync(ignoreBackoff: false, CancellationToken.None);
				var last = outcomes[^1];
				last.Deferred.Should().BeFalse();
				steps.Add(last.NextAttemptAt!.Value - clock.Now);
				clock.Set(last.NextAttemptAt.Value);
			}

			steps.Select(s => s.TotalMinutes).Should().Equal(1, 5, 15, 60, 60, 60);
			_serverCalls.Should().Be(6);
		}

		[Fact]
		public async Task RunCycle_WithIgnoreBackoff_ContactsServerDuringBackoff()
		{
			// 手動受信（利用者が明示的に操作）はバックオフを待たない。
			RequireOnline();
			AuthFails();
			await using var reader = NewMailReader(new ManualClock());
			var outcomes = Subscribe(reader);
			await reader.RunCycleAsync(ignoreBackoff: false, CancellationToken.None);

			await reader.RunCycleAsync(ignoreBackoff: true, CancellationToken.None);

			_serverCalls.Should().Be(2);
			outcomes[1].Deferred.Should().BeFalse();
		}

		[Fact]
		public async Task ReceiveOnce_AfterSuccess_ResetsBackoff()
		{
			RequireOnline();
			AuthFails();
			var clock = new ManualClock();
			await using var reader = NewMailReader(clock);
			var outcomes = Subscribe(reader);
			await reader.RunCycleAsync(ignoreBackoff: false, CancellationToken.None);
			clock.Advance(TimeSpan.FromMinutes(1));
			await reader.RunCycleAsync(ignoreBackoff: false, CancellationToken.None); // 2回連続

			Succeeds();
			await reader.RunCycleAsync(ignoreBackoff: true, CancellationToken.None);
			outcomes[^1].Result.Should().Be(EnumReceiveResult.Success);
			outcomes[^1].ConsecutiveAuthFailures.Should().Be(0);
			outcomes[^1].NextAttemptAt.Should().BeNull();

			// 成功後は次の受信を見送らず、再び失敗しても連続回数は 1 から数え直す
			AuthFails();
			await reader.RunCycleAsync(ignoreBackoff: false, CancellationToken.None);
			outcomes[^1].Deferred.Should().BeFalse();
			outcomes[^1].ConsecutiveAuthFailures.Should().Be(1);
			outcomes[^1].NextAttemptAt.Should().Be(clock.Now + TimeSpan.FromMinutes(1));
		}

		[Fact]
		public async Task RunCycle_WhenNetworkErrorRepeats_DoesNotBackoff()
		{
			// 一時的な失敗の復帰を遅らせない（受け入れ条件）。
			RequireOnline();
			_behavior = _ => Task.FromException<int>(new IOException("接続がリセットされました"));
			await using var reader = NewMailReader(new ManualClock());
			var outcomes = Subscribe(reader);

			await reader.RunCycleAsync(ignoreBackoff: false, CancellationToken.None);
			await reader.RunCycleAsync(ignoreBackoff: false, CancellationToken.None);

			_serverCalls.Should().Be(2);
			outcomes.Should().OnlyContain(o => o.Result == EnumReceiveResult.Failed
				&& !o.Deferred && o.ConsecutiveAuthFailures == 0 && o.NextAttemptAt == null);
		}

		// ───────── AccountManager: 手動受信と設定更新 ─────────

		[Fact]
		public async Task ReceiveNow_DuringAuthBackoff_DefersUnlessIgnoreBackoff()
		{
			RequireOnline();
			AuthFails();
			await using var started = await NewStartedManagerAsync();
			var outcomes = new OutcomeQueue();
			started.Manager.ReceiveOutcome += (s, e) => outcomes.Add(e);

			started.Manager.StartReceiving();
			(await outcomes.NextAsync()).Deferred.Should().BeFalse("起動直後の1サイクル目は接続する");

			started.Manager.ReceiveNow();
			(await outcomes.NextAsync()).Deferred.Should().BeTrue("定期的な起動契機はバックオフに従う");

			started.Manager.ReceiveNow(ignoreBackoff: true);
			(await outcomes.NextAsync()).Deferred.Should().BeFalse("手動受信はバックオフを待たない");

			_serverCalls.Should().Be(2);
		}

		[Fact]
		public async Task SaveAccountWithOptions_WhileReceiving_RestartsReceiverWithNewPasswordImmediately()
		{
			// 利用者がパスワードを直したら、バックオフを待たず新しいパスワードで受信が再開する（必須）。
			RequireOnline();
			_behavior = b => b.Password == "correct"
				? Task.FromResult(0)
				: Task.FromException<int>(new AuthenticationException(AuthMessage));
			await using var started = await NewStartedManagerAsync(password: "wrong");
			var outcomes = new OutcomeQueue();
			started.Manager.ReceiveOutcome += (s, e) => outcomes.Add(e);

			started.Manager.StartReceiving();
			(await outcomes.NextAsync()).Result.Should().Be(EnumReceiveResult.Failed);

			var edited = started.Manager.Accounts.Single();
			edited.BaseAccount.Password = "correct";
			await started.Manager.SaveAccountWithOptionsAsync(edited, null);

			var resumed = await outcomes.NextAsync();
			resumed.Result.Should().Be(EnumReceiveResult.Success);
			resumed.Deferred.Should().BeFalse();
			_passwords.Should().Equal("wrong", "correct");
			started.Manager.ErrorsSnapshot().Should().BeEmpty();
		}

		[Fact]
		public async Task SaveAccountWithOptions_WhenNotReceiving_DoesNotStartReceiver()
		{
			await using var started = await NewStartedManagerAsync();

			var edited = started.Manager.Accounts.Single();
			await started.Manager.SaveAccountWithOptionsAsync(edited, null);
			await started.Manager.RestartReceiverAsync(edited);

			started.Manager.IsReceiving.Should().BeFalse("受信していないアカウントの保存で受信を始めない");
			_serverCalls.Should().Be(0);
		}

		[Fact]
		public async Task SaveAccountWithOptions_ThenStopReceiving_DoesNotRestartAfterStop()
		{
			// 保存（受信タスクの作り直し）の完了を待つ間に受信を止めたら、止めた結果を上書きしない（レビュー指摘 Must）。
			// 旧タスクが受信中（キャンセルが効かない）のため、作り直しは旧タスクの終了を待たされる。
			RequireOnline();
			var gate = BlockFirstReceive(out var entered);
			await using var started = await NewStartedManagerAsync();
			started.Manager.StartReceiving();
			await WaitAsync(entered);

			await started.Manager.SaveAccountWithOptionsAsync(started.Manager.Accounts.Single(), null);
			var stop = started.Manager.StopReceiving();
			gate.SetResult(0);
			await stop;
			await Task.Delay(TimeSpan.FromSeconds(1)); // 作り直し側の後続処理が走り終わるのを待つ

			started.Manager.IsReceiving.Should().BeFalse("停止後に受信タスクを起動し直してはならない");
			_serverCalls.Should().Be(1);
		}

		[Fact]
		public async Task SaveAccountWithOptions_WhileOldReceiverBusy_DoesNotRunTwoReceiversConcurrently()
		{
			// 作り直しの完了待ちの間に定期受信（ReceiveNow）が来ても、同じアカウントの受信タスクを2本にしない（レビュー指摘 Must）。
			RequireOnline();
			var gate = BlockFirstReceive(out var entered);
			await using var started = await NewStartedManagerAsync();
			var outcomes = new OutcomeQueue();
			started.Manager.ReceiveOutcome += (s, e) => outcomes.Add(e);
			started.Manager.StartReceiving();
			await WaitAsync(entered);

			await started.Manager.SaveAccountWithOptionsAsync(started.Manager.Accounts.Single(), null);
			started.Manager.ReceiveNow();
			await Task.Delay(TimeSpan.FromMilliseconds(500)); // 2本目が作られるならこの間に受信を始める
			gate.SetResult(0);

			await outcomes.NextAsync(); // 旧タスクのサイクル
			await outcomes.NextAsync(); // 作り直した受信タスクの初回サイクル

			_maxInFlight.Should().Be(1, "同じアカウントの受信が同時に走ってはならない");
		}

		[Fact]
		public async Task SaveAccountWithOptions_ForImapAccount_RestartsIdleWatchWithNewPassword()
		{
			// IMAP は IDLE 監視も独自に接続するため、新しいパスワードで監視を開始し直す。
			RequireOnline();
			await using var started = await NewStartedManagerAsync(imap: true, password: "wrong");
			var outcomes = new OutcomeQueue();
			started.Manager.ReceiveOutcome += (s, e) => outcomes.Add(e);
			started.Manager.StartReceiving();
			await outcomes.NextAsync();

			var edited = started.Manager.Accounts.Single();
			edited.BaseAccount.Password = "correct";
			await started.Manager.SaveAccountWithOptionsAsync(edited, null);
			await outcomes.NextAsync(); // 作り直した受信タスクの初回サイクル

			var deadline = DateTime.UtcNow.AddSeconds(10);
			while (DateTime.UtcNow < deadline && !IdleStartedWith("correct"))
				await Task.Delay(50);

			await _imap.Received(1).StopIdleWatchAsync(edited.ID);
			IdleStartedWith("correct").Should().BeTrue("新しいパスワードで IDLE 監視を開始し直す");
		}

		// ───────── ヘルパ ─────────

		private int _inFlight;
		private int _maxInFlight;

		/// <summary>
		/// 1回目の受信だけを gate が完了するまで止める（受信本体はキャンセルが効かないため、受信タスクの停止も待たされる）。
		/// 同時に走った受信の最大数を <see cref="_maxInFlight"/> に記録する。
		/// </summary>
		private TaskCompletionSource<int> BlockFirstReceive(out Task entered)
		{
			var gate = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
			var enteredTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
			entered = enteredTcs.Task;
			var first = 1;
			_behavior = async _ =>
			{
				var n = Interlocked.Increment(ref _inFlight);
				InterlockedMax(ref _maxInFlight, n);
				try
				{
					if (Interlocked.Exchange(ref first, 0) == 1)
					{
						enteredTcs.TrySetResult();
						return await gate.Task;
					}
					return 0;
				}
				finally
				{
					Interlocked.Decrement(ref _inFlight);
				}
			};
			return gate;
		}

		private static void InterlockedMax(ref int target, int value)
		{
			int cur;
			while ((cur = Volatile.Read(ref target)) < value
				&& Interlocked.CompareExchange(ref target, value, cur) != cur) { }
		}

		private static async Task WaitAsync(Task task)
		{
			var done = await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(30)));
			done.Should().BeSameAs(task, "受信が始まらなかった");
		}

		private bool IdleStartedWith(string password)
			=> _imap.ReceivedCalls().Any(c => c.GetMethodInfo().Name == nameof(IImapService.StartIdleWatch)
				&& c.GetArguments()[1] is BaseAccountDTO b && b.Password == password);

		private static void RequireOnline()
			=> NetworkUtil.IsAvailable().Should().BeTrue("この検証はオンライン環境を前提とする（オフラインでは受信がスキップされる）");

		private void AuthFails()
			=> _behavior = _ => Task.FromException<int>(new AuthenticationException(AuthMessage));

		private void Succeeds()
			=> _behavior = _ => Task.FromResult(0);

		private static AccountDTO NewAccount(string password = "pw") => new AccountDTO
		{
			ID = 1,
			BaseAccount = new BaseAccountDTO
			{
				AccountType = EnumAccountType.POP3,
				AccountName = AccountName,
				MailAddress = "auth@example.com",
				Password = password,
			},
			Pop3Account = new Pop3AccountDTO { Pop3Host = "pop.example.com", Pop3Port = 995, Pop3Ssl = EnumSslOption.SslOnConnect },
		};

		private MailReader NewMailReader(ManualClock clock) => new MailReader(
			NewAccount(), _pop3, _imap, _dbMail, _dbAttachment, _dbOptions, _dbField, _dbSyncLog, _writer, _reader)
		{
			Clock = clock,
		};

		private static List<MailReceiveOutcomeEventArg> Subscribe(MailReader reader)
		{
			var outcomes = new List<MailReceiveOutcomeEventArg>();
			reader.ReceiveOutcome += (s, e) => outcomes.Add(e);
			return outcomes;
		}

		private Task<bool> FlushWriterAsync()
			=> _writer.Enqueue("TestFlushBarrier", (res, ct) => Task.FromResult(true));

		private async Task<List<string>> ReadSyncLogStatusesAsync()
		{
			using var conn = new OpenedConnection(new SqliteConnection(MailDbConnection.ConnectionString));
			using var cmd = conn.CreateCommand();
			cmd.CommandText = @"SELECT ""status"" FROM ""sync_logs"" ORDER BY ""ID"" ASC;";
			var list = new List<string>();
			await using var r = await cmd.ExecuteReaderAsync();
			while (await r.ReadAsync())
				list.Add(r.IsDBNull(0) ? string.Empty : r.GetString(0));
			return list;
		}

		private async Task<StartedManager> NewStartedManagerAsync(string password = "pw", bool imap = false)
		{
			var account = NewAccount(password);
			if (imap)
			{
				account.BaseAccount.AccountType = EnumAccountType.IMAP;
				account.ImapAccount = new ImapAccountDTO { ImapHost = "imap.example.com", ImapPort = 993, ImapSsl = EnumSslOption.Auto };
			}

			var provider = new ConnectionProvider(MailDbConnection.ConnectionString);
			var dbAccount = new DbAccountService(provider);
			var dbFolder = new DbFolderService(provider);
			var readerPool = new PooledProcessorMap<string, DbReaderProcessor>(
				max: 1, factory: (key, index) => new DbReaderProcessor($"TestReader[{key}:{index}]", provider));

			using var conn = new OpenedConnection(provider.GetConnection());
			await dbAccount.InsertAsync(conn, account);
			var manager = new AccountManager(
				dbAccount, _dbOptions, dbFolder, _writer, _pop3, _imap,
				_dbMail, _dbAttachment, _dbField, _dbSyncLog, readerPool);
			await manager.ReloadAsync(conn);
			return new StartedManager(manager, readerPool);
		}

		/// <summary>受信タスク（別スレッド）からの結末通知を順に受け取る。待ちは 30 秒で打ち切る。</summary>
		private sealed class OutcomeQueue
		{
			private readonly SemaphoreSlim _count = new(0);
			private readonly Queue<MailReceiveOutcomeEventArg> _items = new();

			public void Add(MailReceiveOutcomeEventArg e)
			{
				lock (_items) _items.Enqueue(e);
				_count.Release();
			}

			public async Task<MailReceiveOutcomeEventArg> NextAsync()
			{
				(await _count.WaitAsync(TimeSpan.FromSeconds(30))).Should().BeTrue("受信サイクルの結末通知が届かなかった");
				lock (_items) return _items.Dequeue();
			}
		}

		/// <summary>手動で進める時計。</summary>
		private sealed class ManualClock : TimeProvider
		{
			public DateTimeOffset Now { get; private set; } = new(2026, 12, 15, 0, 0, 0, TimeSpan.Zero);
			public void Advance(TimeSpan delta) => Now += delta;
			public void Set(DateTimeOffset now) => Now = now;
			public override DateTimeOffset GetUtcNow() => Now;
		}

		private sealed class StartedManager : IAsyncDisposable
		{
			public AccountManager Manager { get; }
			private readonly PooledProcessorMap<string, DbReaderProcessor> _pool;

			public StartedManager(AccountManager manager, PooledProcessorMap<string, DbReaderProcessor> pool)
			{
				Manager = manager;
				_pool = pool;
			}

			public async ValueTask DisposeAsync()
			{
				await Manager.StopReceiving();
				await _pool.DisposeAsync();
			}
		}
	}
}
