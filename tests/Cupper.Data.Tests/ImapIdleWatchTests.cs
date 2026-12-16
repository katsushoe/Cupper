using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Cupper.App;
using Cupper.Core;
using Cupper.Core.Tasks;
using Cupper.Data;
using Cupper.Mail.Constants;
using Cupper.Mail.Events;
using Cupper.Mail.Models;
using Cupper.Mail.Services;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using NSubstitute;
using Xunit;

namespace Cupper.Data.Tests
{
	/// <summary>
	/// IMAP IDLE 監視の配線（<see cref="AccountManager.StartReceiving"/>/<see cref="AccountManager.StopReceiving"/>）の検証。
	///
	/// 方式②（<see cref="MailReceiveOutcomeTests"/> と同じ）。<see cref="ImapIdleWatcher"/> 内部の
	/// MailKit 呼び出し（実 IMAP IDLE）はこのリポジトリの既存方針どおり自動テスト対象外
	/// （実サーバが要るため。<see cref="ImapProcessor"/> 等の他プロトコル層コードと同じ扱い）。
	/// ここで検証するのは <see cref="IImapService"/> 境界まで：
	/// ・IMAP アカウントだけ IDLE 監視を開始し、POP3 アカウントには影響しないこと
	/// ・停止時に IDLE 監視も止めること
	/// ・IDLE の変化通知（onChanged コールバック）が実際に受信サイクルの即時実行につながること
	///   （<see cref="MailReader.TriggerNow"/> の効果）
	/// </summary>
	public sealed class ImapIdleWatchTests : IAsyncLifetime
	{
		private const string ImapAccountName = "IMAPアカウント";
		private const string Pop3AccountName = "POP3アカウント";

		private string _root = string.Empty;
		private DbWriterProcessor _writer = null!;
		private PooledProcessorMap<string, DbReaderProcessor> _readerPool = null!;
		private IPop3Service _pop3 = null!;
		private IImapService _imap = null!;
		private IDbAccountService _dbAccount = null!;
		private IDbFolderService _dbFolder = null!;
		private IDbAccountOptionsService _dbOptions = null!;
		private IDbSyncLogService _dbSyncLog = null!;
		private IDbMailService _dbMail = null!;
		private IDbAttachmentService _dbAttachment = null!;
		private IDbMailFieldService _dbField = null!;

		public Task InitializeAsync()
		{
			_root = Path.Combine(Path.GetTempPath(), "cupper-tests", Guid.NewGuid().ToString("N"));
			CupperHome.SetRoot(_root);
			MailDbSchema.Initialize();

			var provider = new ConnectionProvider(MailDbConnection.ConnectionString);
			_writer = new DbWriterProcessor("TestWriter", provider);
			_readerPool = new PooledProcessorMap<string, DbReaderProcessor>(
				max: 1, factory: (key, index) => new DbReaderProcessor($"TestReader[{key}:{index}]", provider));

			_dbAccount = new DbAccountService(provider);
			_dbFolder = new DbFolderService(provider);
			_dbMail = new DbMailService(provider);
			_dbAttachment = new DbAttachmentService(provider);
			_dbField = new DbMailFieldService(provider);
			_dbOptions = new DbAccountOptionsService(provider);
			_dbSyncLog = new DbSyncLogService(provider);

			_pop3 = Substitute.For<IPop3Service>();
			_imap = Substitute.For<IImapService>();
			return Task.CompletedTask;
		}

		public async Task DisposeAsync()
		{
			await _writer.DisposeAsync();
			await _readerPool.DisposeAsync();
			SqliteConnection.ClearAllPools();
			try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
			catch (IOException) { /* 一時領域のため無視 */ }
		}

		// ───────── ヘルパ ─────────

		private static void RequireOnline()
			=> NetworkUtil.IsAvailable().Should().BeTrue("この検証はオンライン環境を前提とする（オフラインでは受信がスキップされる）");

		private static AccountDTO NewImapAccount() => new AccountDTO
		{
			BaseAccount = new BaseAccountDTO { AccountType = EnumAccountType.IMAP, AccountName = ImapAccountName, MailAddress = "imap@example.com" },
			ImapAccount = new ImapAccountDTO { ImapHost = "imap.example.com", ImapPort = 993, ImapSsl = EnumSslOption.Auto },
		};

		private static AccountDTO NewPop3Account() => new AccountDTO
		{
			BaseAccount = new BaseAccountDTO { AccountType = EnumAccountType.POP3, AccountName = Pop3AccountName, MailAddress = "pop3@example.com" },
			Pop3Account = new Pop3AccountDTO { Pop3Host = "pop.example.com", Pop3Port = 995, Pop3Ssl = EnumSslOption.SslOnConnect },
		};

		/// <summary>
		/// 挿入した順に DB 側で採番された実 ID を返す（<c>accounts.ID</c> は AUTOINCREMENT のため、
		/// 引数の <see cref="AccountDTO.ID"/> は無視される。テストは必ずこの戻り値の ID を使うこと）。
		/// </summary>
		private async Task<(AccountManager Manager, long[] Ids)> NewStartedManagerAsync(params AccountDTO[] accounts)
		{
			var provider = new ConnectionProvider(MailDbConnection.ConnectionString);
			using var conn = new OpenedConnection(provider.GetConnection());
			var ids = new long[accounts.Length];
			for (int i = 0; i < accounts.Length; i++)
				ids[i] = await _dbAccount.InsertAsync(conn, accounts[i]);

			var manager = new AccountManager(
				_dbAccount, _dbOptions, _dbFolder, _writer, _pop3, _imap,
				_dbMail, _dbAttachment, _dbField, _dbSyncLog, _readerPool);
			await manager.ReloadAsync(conn);
			return (manager, ids);
		}

		private static async Task<T> WithTimeoutAsync<T>(Task<T> task)
		{
			var completed = await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(30)));
			completed.Should().BeSameAs(task, "期待していたイベントが規定時間内に発生しなかった");
			return await task;
		}

		// ───────── StartReceiving ─────────

		[Fact]
		public async Task StartReceiving_ForImapAccount_StartsIdleWatch()
		{
			var (manager, ids) = await NewStartedManagerAsync(NewImapAccount());

			try
			{
				manager.StartReceiving();

				_imap.Received(1).StartIdleWatch(ids[0],
					Arg.Is<BaseAccountDTO>(b => b.AccountName == ImapAccountName),
					Arg.Any<ImapAccountDTO>(), Arg.Any<Action>());
			}
			finally
			{
				await manager.StopReceiving();
			}
		}

		[Fact]
		public async Task StartReceiving_ForPop3Account_DoesNotStartIdleWatch()
		{
			var (manager, _) = await NewStartedManagerAsync(NewPop3Account());

			try
			{
				manager.StartReceiving();

				_imap.DidNotReceive().StartIdleWatch(
					Arg.Any<long>(), Arg.Any<BaseAccountDTO>(), Arg.Any<ImapAccountDTO>(), Arg.Any<Action>());
			}
			finally
			{
				await manager.StopReceiving();
			}
		}

		[Fact]
		public async Task StartReceiving_WithBothAccountTypes_StartsIdleWatchOnlyForImap()
		{
			var (manager, ids) = await NewStartedManagerAsync(NewImapAccount(), NewPop3Account());

			try
			{
				manager.StartReceiving();

				_imap.Received(1).StartIdleWatch(ids[0], Arg.Any<BaseAccountDTO>(), Arg.Any<ImapAccountDTO>(), Arg.Any<Action>());
				_imap.DidNotReceive().StartIdleWatch(ids[1], Arg.Any<BaseAccountDTO>(), Arg.Any<ImapAccountDTO>(), Arg.Any<Action>());
			}
			finally
			{
				await manager.StopReceiving();
			}
		}

		// ───────── StopReceiving / DeleteAccountAsync ─────────

		[Fact]
		public async Task StopReceiving_StopsIdleWatchForImapAccount()
		{
			var (manager, ids) = await NewStartedManagerAsync(NewImapAccount());
			manager.StartReceiving();

			await manager.StopReceiving();

			await _imap.Received(1).StopIdleWatchAsync(ids[0]);
		}

		[Fact]
		public async Task StopReceiving_ForPop3OnlyAccount_StillCallsStopIdleWatch_AsHarmlessNoOp()
		{
			// StopIdleWatchAsync は「未開始なら no-op」の契約なので、IMAP かどうかを問わず
			// 呼んでよい（AccountManager 側で account type を判定していない設計を裏付ける）。
			var (manager, ids) = await NewStartedManagerAsync(NewPop3Account());
			manager.StartReceiving();

			await manager.StopReceiving();

			await _imap.Received(1).StopIdleWatchAsync(ids[0]);
		}

		[Fact]
		public async Task DeleteAccountAsync_StopsIdleWatch()
		{
			var (manager, ids) = await NewStartedManagerAsync(NewImapAccount());
			manager.StartReceiving();

			await manager.DeleteAccountAsync(ids[0]);

			await _imap.Received(1).StopIdleWatchAsync(ids[0]);
		}

		// ───────── onChanged コールバック → TriggerNow() の効果 ─────────

		[Fact]
		public async Task OnChangedCallback_TriggersAnImmediateExtraReceiveCycle()
		{
			RequireOnline();
			Action? onChanged = null;
			_imap.When(x => x.StartIdleWatch(Arg.Any<long>(), Arg.Any<BaseAccountDTO>(), Arg.Any<ImapAccountDTO>(), Arg.Any<Action>()))
				.Do(ci => onChanged = ci.ArgAt<Action>(3));

			var (manager, _) = await NewStartedManagerAsync(NewImapAccount());
			try
			{
				var first = new TaskCompletionSource<MailReceiveOutcomeEventArg>(TaskCreationOptions.RunContinuationsAsynchronously);
				var second = new TaskCompletionSource<MailReceiveOutcomeEventArg>(TaskCreationOptions.RunContinuationsAsynchronously);
				int count = 0;
				manager.ReceiveOutcome += (s, e) =>
				{
					var n = Interlocked.Increment(ref count);
					if (n == 1) first.TrySetResult(e);
					else if (n == 2) second.TrySetResult(e);
				};

				manager.StartReceiving();
				onChanged.Should().NotBeNull("StartReceiving は IMAP アカウントに対して StartIdleWatch を呼び、onChanged を渡しているはず");

				// 起動直後の1サイクル目（ポーリング待機に入るまで待つ）。
				await WithTimeoutAsync(first.Task);

				// onChanged は「次のポーリング待機」を割り込んで即座に2サイクル目を起こす（TriggerNow の契約）。
				onChanged!.Invoke();
				await WithTimeoutAsync(second.Task);
			}
			finally
			{
				await manager.StopReceiving();
			}
		}
	}
}
