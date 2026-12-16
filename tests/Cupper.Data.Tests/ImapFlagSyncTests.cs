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
using Cupper.Mail.Models;
using Cupper.Mail.Services;
using Cupper.Mail.Services.Smtp;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Xunit;

namespace Cupper.Data.Tests
{
	/// <summary>
	/// IMAP フラグ双方向同期（is_read/is_starred のみ。is_deleted は対象外）の検証。
	///
	/// push（ローカル→サーバ）は <see cref="CupperFacade.SetMailReadAsync"/>/<see cref="CupperFacade.SetMailStarredAsync"/>
	/// を、pull（サーバ→ローカル）は <see cref="MailReader.ReceiveOnceAsync"/> を対象にする。方式②
	/// （<see cref="MailReceiveOutcomeTests"/>/<see cref="CliComposeTests"/> と同じ。本番コードは変えず、
	/// 実 DB・実 DbWriterProcessor/DbReaderProcessor をテスト側で組み立て、<see cref="IImapService"/> だけ
	/// NSubstitute の代役にする）。<see cref="ImapProcessor"/>/MailKit 内部（実 IMAP 接続）はこのテストの
	/// 対象外（既存の POP3/IMAP プロトコル層と同じく、実サーバが要るため自動テスト対象外）。
	/// </summary>
	public sealed class ImapFlagSyncTests : IAsyncLifetime
	{
		private string _root = string.Empty;
		private DbWriterProcessor _dbWriter = null!;
		private DbReaderProcessor _dbReaderSingle = null!;
		private PooledProcessorMap<string, DbReaderProcessor> _dbReaderPool = null!;
		private IImapService _imap = null!;
		private IPop3Service _pop3 = null!;
		private IDbMailService _dbMail = null!;
		private IDbAttachmentService _dbAttachment = null!;
		private IDbAccountOptionsService _dbAccountOptions = null!;
		private IDbMailFieldService _dbField = null!;
		private IDbSyncLogService _dbSyncLog = null!;
		private CupperFacade _facade = null!;
		private int _imapAccountId;
		private int _pop3AccountId;

		public async Task InitializeAsync()
		{
			_root = Path.Combine(Path.GetTempPath(), "cupper-tests", Guid.NewGuid().ToString("N"));
			CupperHome.SetRoot(_root);
			MailDbSchema.Initialize();
			CryptoUtil.Init(Path.Combine(_root, "key.dat"));

			var provider = new ConnectionProvider(MailDbConnection.ConnectionString);
			_dbWriter = new DbWriterProcessor("TestWriter", provider);
			_dbReaderSingle = new DbReaderProcessor("TestReaderSingle", provider);
			_dbReaderPool = new PooledProcessorMap<string, DbReaderProcessor>(
				max: 1, factory: (key, index) => new DbReaderProcessor($"TestReaderPool[{key}:{index}]", provider));

			var dbAccount = new DbAccountService(provider);
			_dbMail = new DbMailService(provider);
			_dbAttachment = new DbAttachmentService(provider);
			_dbAccountOptions = new DbAccountOptionsService(provider);
			_dbField = new DbMailFieldService(provider);
			var dbAllowedDomain = new DbAllowedDomainService(provider);
			_dbSyncLog = new DbSyncLogService(provider);
			var dbFolder = new DbFolderService(provider);
			var dbFolderRule = new DbFolderRuleService(provider);
			var dbMailAttribute = new DbMailAttributeService(provider);

			_pop3 = Substitute.For<IPop3Service>();
			_imap = Substitute.For<IImapService>();
			_pop3.GetProcessors().Returns(Array.Empty<CupperTask>());
			_imap.GetProcessors().Returns(Array.Empty<CupperTask>());
			var smtp = Substitute.For<ISmtpService>();
			var domainReputation = new NullDomainReputationService();
			var smtpSender = new SmtpSendProcessor(smtp); // Start() は呼ばない（本検証の対象外）

			var accountManager = new AccountManager(
				dbAccount, _dbAccountOptions, dbFolder, _dbWriter, _pop3, _imap,
				_dbMail, _dbAttachment, _dbField, _dbSyncLog, _dbReaderPool);

			_facade = new CupperFacade(
				accountManager, _dbMail, _dbAttachment, _dbField, _dbAccountOptions, dbAllowedDomain,
				domainReputation, _pop3, _imap, dbFolder, dbFolderRule, dbMailAttribute, _dbWriter,
				_dbSyncLog, smtp, smtpSender);

			using (var conn = Open())
			{
				_imapAccountId = (int)await dbAccount.InsertAsync(conn, new AccountDTO
				{
					BaseAccount = new BaseAccountDTO
					{
						AccountType = EnumAccountType.IMAP,
						AccountName = "IMAPアカウント",
						MailAddress = "imap@example.com",
						Password = "p@ssw0rd",
					},
					ImapAccount = new ImapAccountDTO { ImapHost = "imap.example.com", ImapPort = 993, ImapSsl = EnumSslOption.Auto },
				});
				_pop3AccountId = (int)await dbAccount.InsertAsync(conn, new AccountDTO
				{
					BaseAccount = new BaseAccountDTO
					{
						AccountType = EnumAccountType.POP3,
						AccountName = "POP3アカウント",
						MailAddress = "pop3@example.com",
						Password = "p@ssw0rd",
					},
					Pop3Account = new Pop3AccountDTO { Pop3Host = "pop.example.com", Pop3Port = 995, Pop3Ssl = EnumSslOption.SslOnConnect },
				});
			}
			using (var conn = Open())
				await accountManager.ReloadAsync(conn);
		}

		public async Task DisposeAsync()
		{
			await _dbWriter.DisposeAsync();
			await _dbReaderSingle.DisposeAsync();
			await _dbReaderPool.DisposeAsync();
			SqliteConnection.ClearAllPools();
			try
			{
				foreach (var f in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
					File.SetAttributes(f, FileAttributes.Normal);
				if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
			}
			catch
			{
				// 一時領域のため無視
			}
		}

		private static OpenedConnection Open() => new OpenedConnection(new SqliteConnection(MailDbConnection.ConnectionString));

		/// <summary>メール1件を直接 INSERT する（受信を経由せず、フラグ同期の前提状態だけを作る）。</summary>
		private async Task<long> InsertMailAsync(int accountId, string uid, bool isRead, bool isStarred)
		{
			using var conn = Open();
			using var cmd = conn.CreateCommand();
			cmd.CommandText = @"
INSERT INTO ""mails""(""account_id"", ""account_type"", ""pop3_uid"", ""subject"", ""is_read"", ""is_starred"")
VALUES (@account_id, 'IMAP', @uid, @subject, @is_read, @is_starred);
SELECT last_insert_rowid();";
			void P(string name, object value)
			{
				var p = cmd.CreateParameter();
				p.ParameterName = name;
				p.Value = value;
				cmd.Parameters.Add(p);
			}
			P("@account_id", accountId);
			P("@uid", uid);
			P("@subject", "テスト");
			P("@is_read", isRead ? 1 : 0);
			P("@is_starred", isStarred ? 1 : 0);
			return Convert.ToInt64(await cmd.ExecuteScalarAsync());
		}

		private async Task<(bool IsRead, bool IsStarred)> ReadFlagsAsync(long mailId)
		{
			using var conn = Open();
			using var cmd = conn.CreateCommand();
			cmd.CommandText = @"SELECT ""is_read"", ""is_starred"" FROM ""mails"" WHERE ""ID"" = @id;";
			var p = cmd.CreateParameter(); p.ParameterName = "@id"; p.Value = mailId; cmd.Parameters.Add(p);
			using var r = await cmd.ExecuteReaderAsync();
			await r.ReadAsync();
			return (r.GetInt64(0) != 0, r.GetInt64(1) != 0);
		}

		private Task<bool> FlushWriterAsync()
			=> _dbWriter.Enqueue("TestFlushBarrier", (res, ct) => Task.FromResult(true));

		// ───────── push（ローカル→サーバ） ─────────
		//
		// push は CupperFacade.SetMailReadAsync/SetMailStarredAsync が DB writer の単一コンシューマ FIFO へ
		// 投げっぱなしで積む（PushImapFlagCommand。実装は Cupper.App.CupperFacade.cs 末尾）。
		// DB 書き込みコマンドと同じキューに乗るため、既存の FlushWriterAsync（バリア Enqueue）で
		// 完了を確定的に待てる。投げっぱなしのタスクを素の Task として発火する設計だと、
		// テスト側に完了を観測する手段がなく、次のテストの初期化（CupperHome.SetRoot 等の
		// プロセス全体で共有される静的状態の書き換え）と競合し得る（実測で確認済み）。

		[Fact]
		public async Task SetMailRead_ForImapAccount_PushesSeenFlag()
		{
			var mailId = await InsertMailAsync(_imapAccountId, "1:5", isRead: false, isStarred: false);

			var ok = await _facade.SetMailReadAsync((int)mailId, true);
			await FlushWriterAsync();

			ok.Should().BeTrue();
			await _imap.Received(1).PushFlagsAsync(
				_imapAccountId, Arg.Any<BaseAccountDTO>(), Arg.Any<ImapAccountDTO>(), "1:5",
				seen: true, starred: null, Arg.Any<CancellationToken>());
		}

		[Fact]
		public async Task SetMailStarred_ForImapAccount_PushesFlaggedFlag()
		{
			var mailId = await InsertMailAsync(_imapAccountId, "1:6", isRead: false, isStarred: false);

			var ok = await _facade.SetMailStarredAsync((int)mailId, true);
			await FlushWriterAsync();

			ok.Should().BeTrue();
			await _imap.Received(1).PushFlagsAsync(
				_imapAccountId, Arg.Any<BaseAccountDTO>(), Arg.Any<ImapAccountDTO>(), "1:6",
				seen: null, starred: true, Arg.Any<CancellationToken>());
		}

		[Fact]
		public async Task SetMailRead_ForPop3Account_NeverCallsImap()
		{
			var mailId = await InsertMailAsync(_pop3AccountId, "pop-uid-1", isRead: false, isStarred: false);

			var ok = await _facade.SetMailReadAsync((int)mailId, true);
			await FlushWriterAsync();

			ok.Should().BeTrue();
			await _imap.DidNotReceive().PushFlagsAsync(
				Arg.Any<long>(), Arg.Any<BaseAccountDTO>(), Arg.Any<ImapAccountDTO>(), Arg.Any<string>(),
				Arg.Any<bool?>(), Arg.Any<bool?>(), Arg.Any<CancellationToken>());
		}

		[Fact]
		public async Task SetMailRead_WhenImapPushThrows_StillReturnsSuccess()
		{
			var mailId = await InsertMailAsync(_imapAccountId, "1:7", isRead: false, isStarred: false);
			_imap.PushFlagsAsync(Arg.Any<long>(), Arg.Any<BaseAccountDTO>(), Arg.Any<ImapAccountDTO>(), Arg.Any<string>(),
					Arg.Any<bool?>(), Arg.Any<bool?>(), Arg.Any<CancellationToken>())
				.ThrowsAsync(new InvalidOperationException("接続できません"));

			var ok = await _facade.SetMailReadAsync((int)mailId, true);
			await FlushWriterAsync();

			ok.Should().BeTrue("IMAP への反映が失敗しても DB 書き込み自体は成功しているため");
			var flags = await ReadFlagsAsync(mailId);
			flags.IsRead.Should().BeTrue("push の失敗が DB のロールバックを起こしてはならない");
		}

		// ───────── pull（サーバ→ローカル） ─────────

		private MailReader NewMailReader(int accountId, EnumAccountType type) => new MailReader(
			new AccountDTO
			{
				ID = accountId,
				BaseAccount = new BaseAccountDTO
				{
					AccountType = type,
					AccountName = type == EnumAccountType.IMAP ? "IMAPアカウント" : "POP3アカウント",
					MailAddress = type == EnumAccountType.IMAP ? "imap@example.com" : "pop3@example.com",
				},
				ImapAccount = new ImapAccountDTO { ImapHost = "imap.example.com", ImapPort = 993, ImapSsl = EnumSslOption.Auto },
				Pop3Account = new Pop3AccountDTO { Pop3Host = "pop.example.com", Pop3Port = 995, Pop3Ssl = EnumSslOption.SslOnConnect },
			},
			_pop3, _imap, _dbMail, _dbAttachment, _dbAccountOptions, _dbField, _dbSyncLog, _dbWriter, _dbReaderSingle);

		private static void RequireOnline()
			=> NetworkUtil.IsAvailable().Should().BeTrue("この検証はオンライン環境を前提とする（オフラインでは受信自体がスキップされる）");

		[Fact]
		public async Task ReceiveOnce_ForImapAccount_PullsMismatchedServerFlags()
		{
			RequireOnline();
			var mailId = await InsertMailAsync(_imapAccountId, "1:10", isRead: false, isStarred: false);
			_imap.FetchFlagsAsync(_imapAccountId, Arg.Any<BaseAccountDTO>(), Arg.Any<ImapAccountDTO>(), Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>())
				.Returns(new Dictionary<string, (bool IsRead, bool IsStarred)> { ["1:10"] = (true, true) });
			await using var reader = NewMailReader(_imapAccountId, EnumAccountType.IMAP);

			await reader.ReceiveOnceAsync();
			await FlushWriterAsync();

			var flags = await ReadFlagsAsync(mailId);
			flags.IsRead.Should().BeTrue();
			flags.IsStarred.Should().BeTrue();
		}

		[Fact]
		public async Task ReceiveOnce_ForImapAccount_WhenServerFlagsMatchLocal_LeavesRowUnchanged()
		{
			RequireOnline();
			var mailId = await InsertMailAsync(_imapAccountId, "1:11", isRead: true, isStarred: false);
			_imap.FetchFlagsAsync(_imapAccountId, Arg.Any<BaseAccountDTO>(), Arg.Any<ImapAccountDTO>(), Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>())
				.Returns(new Dictionary<string, (bool IsRead, bool IsStarred)> { ["1:11"] = (true, false) });
			await using var reader = NewMailReader(_imapAccountId, EnumAccountType.IMAP);

			await reader.ReceiveOnceAsync();
			await FlushWriterAsync();

			var flags = await ReadFlagsAsync(mailId);
			flags.IsRead.Should().BeTrue();
			flags.IsStarred.Should().BeFalse();
		}

		[Fact]
		public async Task ReceiveOnce_ForImapAccount_WhenServerOmitsUid_LeavesLocalUnchanged()
		{
			RequireOnline();
			// サーバ応答に UID が含まれない（UIDVALIDITY 変更・メール削除等）場合は素通しする。
			var mailId = await InsertMailAsync(_imapAccountId, "1:12", isRead: false, isStarred: false);
			_imap.FetchFlagsAsync(_imapAccountId, Arg.Any<BaseAccountDTO>(), Arg.Any<ImapAccountDTO>(), Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>())
				.Returns(new Dictionary<string, (bool IsRead, bool IsStarred)>());
			await using var reader = NewMailReader(_imapAccountId, EnumAccountType.IMAP);

			await reader.ReceiveOnceAsync();
			await FlushWriterAsync();

			var flags = await ReadFlagsAsync(mailId);
			flags.IsRead.Should().BeFalse();
			flags.IsStarred.Should().BeFalse();
		}

		[Fact]
		public async Task ReceiveOnce_ForPop3Account_NeverCallsImapFetchFlags()
		{
			RequireOnline();
			await InsertMailAsync(_pop3AccountId, "pop-uid-2", isRead: false, isStarred: false);
			await using var reader = NewMailReader(_pop3AccountId, EnumAccountType.POP3);

			await reader.ReceiveOnceAsync();

			await _imap.DidNotReceive().FetchFlagsAsync(
				Arg.Any<long>(), Arg.Any<BaseAccountDTO>(), Arg.Any<ImapAccountDTO>(), Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>());
		}
	}
}
