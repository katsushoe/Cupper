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
using Xunit;

namespace Cupper.Data.Tests
{
	/// <summary>
	/// IMAP 複数フォルダ（システムフォルダ限定：Sent/Trash/Junk）の検証。
	///
	/// 対象は <see cref="MailReader.ReceiveOnceAsync"/>。方式②（<see cref="ImapFlagSyncTests"/>と同じ。
	/// 本番コードは変えず、実 DB・実 DbWriterProcessor/DbReaderProcessor をテスト側で組み立て、
	/// <see cref="IImapService"/> だけ NSubstitute の代役にする）。<see cref="Cupper.Mail.Services.Imap.ImapProcessor"/>/
	/// MailKit 内部（実 IMAP 接続）はこのテストの対象外（実サーバが要るため自動テスト対象外）。
	/// </summary>
	public sealed class ImapMultiFolderTests : IAsyncLifetime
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
			_dbSyncLog = new DbSyncLogService(provider);

			_pop3 = Substitute.For<IPop3Service>();
			_imap = Substitute.For<IImapService>();
			_pop3.GetProcessors().Returns(Array.Empty<CupperTask>());
			_imap.GetProcessors().Returns(Array.Empty<CupperTask>());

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

		/// <summary>
		/// 指定フォルダの ReceiveSystemFolderMailListAsync 呼び出しで、渡された onReceived を
		/// 指定の EmailDTO で1回呼び出すように代役を設定する（戻り値は新規受信件数=1）。
		/// </summary>
		private void StubSystemFolderReceive(EnumImapSystemFolder folder, EmailDTO email)
		{
			_imap.ReceiveSystemFolderMailListAsync(
					_imapAccountId, Arg.Any<BaseAccountDTO>(), Arg.Any<ImapAccountDTO>(), folder,
					Arg.Any<ISet<string>>(), Arg.Any<Func<EmailDTO, Task>>())
				.Returns(async callInfo =>
				{
					var onReceived = callInfo.ArgAt<Func<EmailDTO, Task>>(5);
					await onReceived(email);
					return 1;
				});
		}

		private async Task<(bool IsSent, bool IsDeleted, int SpamStatus)?> ReadFlagsByUidAsync(int accountId, string uid)
		{
			using var conn = Open();
			using var cmd = conn.CreateCommand();
			cmd.CommandText = @"SELECT ""is_sent"", ""is_deleted"", ""spam_status"" FROM ""mails"" WHERE ""account_id"" = @account_id AND ""pop3_uid"" = @uid;";
			var p1 = cmd.CreateParameter(); p1.ParameterName = "@account_id"; p1.Value = accountId; cmd.Parameters.Add(p1);
			var p2 = cmd.CreateParameter(); p2.ParameterName = "@uid"; p2.Value = uid; cmd.Parameters.Add(p2);
			using var r = await cmd.ExecuteReaderAsync();
			if (!await r.ReadAsync()) return null;
			return (r.GetInt64(0) != 0, r.GetInt64(1) != 0, r.GetInt32(2));
		}

		[Fact]
		public async Task ReceiveOnce_ForImapAccount_CallsReceiveSystemFolderForSentTrashJunk()
		{
			RequireOnline();
			await using var reader = NewMailReader(_imapAccountId, EnumAccountType.IMAP);

			await reader.ReceiveOnceAsync();

			await _imap.Received(1).ReceiveSystemFolderMailListAsync(
				_imapAccountId, Arg.Any<BaseAccountDTO>(), Arg.Any<ImapAccountDTO>(), EnumImapSystemFolder.Sent,
				Arg.Any<ISet<string>>(), Arg.Any<Func<EmailDTO, Task>>());
			await _imap.Received(1).ReceiveSystemFolderMailListAsync(
				_imapAccountId, Arg.Any<BaseAccountDTO>(), Arg.Any<ImapAccountDTO>(), EnumImapSystemFolder.Trash,
				Arg.Any<ISet<string>>(), Arg.Any<Func<EmailDTO, Task>>());
			await _imap.Received(1).ReceiveSystemFolderMailListAsync(
				_imapAccountId, Arg.Any<BaseAccountDTO>(), Arg.Any<ImapAccountDTO>(), EnumImapSystemFolder.Junk,
				Arg.Any<ISet<string>>(), Arg.Any<Func<EmailDTO, Task>>());
		}

		[Fact]
		public async Task ReceiveOnce_ForPop3Account_NeverCallsReceiveSystemFolder()
		{
			RequireOnline();
			await using var reader = NewMailReader(_pop3AccountId, EnumAccountType.POP3);

			await reader.ReceiveOnceAsync();

			await _imap.DidNotReceive().ReceiveSystemFolderMailListAsync(
				Arg.Any<long>(), Arg.Any<BaseAccountDTO>(), Arg.Any<ImapAccountDTO>(), Arg.Any<EnumImapSystemFolder>(),
				Arg.Any<ISet<string>>(), Arg.Any<Func<EmailDTO, Task>>());
		}

		[Fact]
		public async Task ReceiveOnce_ForSentFolderMail_SavesWithIsSentTrue()
		{
			RequireOnline();
			const string uid = "Sent:100:1";
			StubSystemFolderReceive(EnumImapSystemFolder.Sent, new EmailDTO
			{
				AccountID = _imapAccountId,
				Pop3Uid = uid,
				MessageId = "sent-1@example.com",
				Subject = "送信済みテスト",
			});
			await using var reader = NewMailReader(_imapAccountId, EnumAccountType.IMAP);

			var saved = await reader.ReceiveOnceAsync();

			saved.Should().Be(1);
			var flags = await ReadFlagsByUidAsync(_imapAccountId, uid);
			flags.Should().NotBeNull();
			flags!.Value.IsSent.Should().BeTrue();
			flags.Value.IsDeleted.Should().BeFalse();
			flags.Value.SpamStatus.Should().Be(0);
		}

		[Fact]
		public async Task ReceiveOnce_ForTrashFolderMail_SavesWithIsDeletedTrue()
		{
			RequireOnline();
			const string uid = "Trash:100:2";
			StubSystemFolderReceive(EnumImapSystemFolder.Trash, new EmailDTO
			{
				AccountID = _imapAccountId,
				Pop3Uid = uid,
				MessageId = "trash-1@example.com",
				Subject = "ゴミ箱テスト",
			});
			await using var reader = NewMailReader(_imapAccountId, EnumAccountType.IMAP);

			var saved = await reader.ReceiveOnceAsync();

			saved.Should().Be(1);
			var flags = await ReadFlagsByUidAsync(_imapAccountId, uid);
			flags.Should().NotBeNull();
			flags!.Value.IsDeleted.Should().BeTrue();
			flags.Value.IsSent.Should().BeFalse();
			flags.Value.SpamStatus.Should().Be(0);
		}

		[Fact]
		public async Task ReceiveOnce_ForJunkFolderMail_SavesWithSpamStatus2()
		{
			RequireOnline();
			const string uid = "Junk:100:3";
			StubSystemFolderReceive(EnumImapSystemFolder.Junk, new EmailDTO
			{
				AccountID = _imapAccountId,
				Pop3Uid = uid,
				MessageId = "junk-1@example.com",
				Subject = "迷惑メールテスト",
			});
			await using var reader = NewMailReader(_imapAccountId, EnumAccountType.IMAP);

			var saved = await reader.ReceiveOnceAsync();

			saved.Should().Be(1);
			var flags = await ReadFlagsByUidAsync(_imapAccountId, uid);
			flags.Should().NotBeNull();
			flags!.Value.SpamStatus.Should().Be(2);
			flags.Value.IsSent.Should().BeFalse();
			flags.Value.IsDeleted.Should().BeFalse();
		}
	}
}
