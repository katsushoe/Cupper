using System;
using System.IO;
using System.Threading.Tasks;
using Cupper.Core;
using Cupper.Mail.Services;
using Cupper.Mail.Services.Commands.Db;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Cupper.Data.Tests
{
	/// <summary>
	/// 完全削除したメールの識別番号を残す処理（<c>purged_mails</c>）の検証。一時 DB を使う。
	/// サーバーからの受信を通した確認は <see cref="CliReceiveTests"/> で行う。
	/// </summary>
	public sealed class PurgedMailTests : IDisposable
	{
		private readonly string _root = Path.Combine(Path.GetTempPath(), "cupper-tests", Guid.NewGuid().ToString("N"));
		private readonly DbMailService _mails;
		private readonly DbAttachmentService _attachments;

		public PurgedMailTests()
		{
			CupperHome.SetRoot(_root);
			MailDbSchema.Initialize();
			var provider = new ConnectionProvider(MailDbConnection.ConnectionString);
			_mails = new DbMailService(provider);
			_attachments = new DbAttachmentService(provider);
		}

		public void Dispose()
		{
			try { Directory.Delete(_root, recursive: true); }
			catch (IOException) { /* 一時領域のため無視 */ }
		}

		private static OpenedConnection Open() => new OpenedConnection(new SqliteConnection(MailDbConnection.ConnectionString));

		private static long Scalar(OpenedConnection conn, string sql)
		{
			using var cmd = conn.CreateCommand();
			cmd.CommandText = sql;
			return Convert.ToInt64(cmd.ExecuteScalar());
		}

		private static int Insert(OpenedConnection conn, string type, long account, string uid, string messageId, string extra = "is_sent", int value = 0)
			=> (int)Scalar(conn, $@"INSERT INTO mails (account_type, account_id, pop3_uid, message_id, subject, sent_date_tick, {extra})
VALUES ('{type}', {account}, '{uid}', '{messageId}', '件名', 5, {value}); SELECT last_insert_rowid();");

		private async Task<bool> PurgeAsync(OpenedConnection conn, int id)
		{
			var cmd = new PurgeMailUnitCommand(id, _mails, _attachments);
			await cmd.ExecuteAsync(conn, default);
			return await cmd.Completion;
		}

		[Fact]
		public async Task Purge_KeepsUid_OnlyForItsAccount()
		{
			using var conn = Open();
			var id = Insert(conn, "IMAP", 1, "INBOX:7:1", "<a@x>");

			(await PurgeAsync(conn, id)).Should().BeTrue();

			(await _mails.GetExistingUidsAsync(conn, 1)).Should().Equal("INBOX:7:1");
			(await _mails.GetExistingUidsAsync(conn, 2)).Should().BeEmpty();
			(await _mails.GetExistingMessageIdsAsync(conn, 1)).Should().BeEmpty("UID があるメールの Message-ID は残さない");
		}

		[Fact]
		public async Task Purge_Pop3WithoutUid_KeepsMessageId()
		{
			using var conn = Open();

			await PurgeAsync(conn, Insert(conn, "POP3", 1, "", "<a@x>"));

			(await _mails.GetExistingMessageIdsAsync(conn, 1)).Should().Equal("<a@x>");
			(await _mails.GetExistingUidsAsync(conn, 1)).Should().BeEmpty();
		}

		[Theory]
		[InlineData("is_sent")]
		[InlineData("is_draft")]
		public async Task Purge_LocalOnlyMail_LeavesNothing(string flag)
		{
			using var conn = Open();

			await PurgeAsync(conn, Insert(conn, "POP3", 1, "", "<a@x>", flag, 1));

			Scalar(conn, "SELECT COUNT(*) FROM purged_mails").Should().Be(0);
		}

		[Fact]
		public async Task Purge_SameUidTwice_AndMissingMail_DoNotFail()
		{
			using var conn = Open();

			(await PurgeAsync(conn, Insert(conn, "POP3", 1, "U1", ""))).Should().BeTrue();
			(await PurgeAsync(conn, Insert(conn, "POP3", 1, "U1", ""))).Should().BeTrue();
			(await PurgeAsync(conn, 999)).Should().BeFalse();

			Scalar(conn, "SELECT COUNT(*) FROM purged_mails").Should().Be(1);
		}

		[Fact]
		public async Task PurgeJunkMails_KeepsUid_OnlyOfDeletedMails()
		{
			using var conn = Open();
			Insert(conn, "IMAP", 1, "Junk:1:1", "", "spam_status", 2);
			Insert(conn, "IMAP", 1, "INBOX:1:2", "", "spam_status", 1);

			var cmd = new PurgeJunkMailsCommand("IMAP", 1, 10);
			await cmd.ExecuteAsync(conn, default);

			(await cmd.Completion).Should().Be(1);
			Scalar(conn, "SELECT COUNT(*) FROM purged_mails WHERE pop3_uid = 'Junk:1:1'").Should().Be(1);
			Scalar(conn, "SELECT COUNT(*) FROM purged_mails").Should().Be(1);
			(await _mails.GetExistingUidsAsync(conn, 1)).Should().BeEquivalentTo("Junk:1:1", "INBOX:1:2");
		}

		[Fact]
		public async Task RetentionInfo_IncludesPurgedMail_ButPrefersExistingRow()
		{
			using var conn = Open();
			await PurgeAsync(conn, Insert(conn, "POP3", 1, "U1", ""));
			await PurgeAsync(conn, Insert(conn, "POP3", 1, "U2", ""));
			var restored = Insert(conn, "POP3", 1, "U2", "", "is_starred", 1); // バックアップから戻した場合など

			(await _mails.GetRetentionInfoAsync(conn, 1)).Should().BeEquivalentTo(new[]
			{
				(Id: 0L, Uid: "U1", SentTick: 5L, IsStarred: false),
				(Id: (long)restored, Uid: "U2", SentTick: 5L, IsStarred: true),
			});
		}
	}
}
