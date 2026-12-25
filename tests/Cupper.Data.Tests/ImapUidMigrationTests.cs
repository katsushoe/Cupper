using System;
using System.IO;
using Cupper.Core;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Cupper.Data.Tests
{
	/// <summary>旧形式の IMAP UID の変換と、二重保存された行の統合（<see cref="MailDbSchema"/> 経由）の検証。</summary>
	public sealed class ImapUidMigrationTests : IDisposable
	{
		private readonly string _root;

		public ImapUidMigrationTests()
		{
			_root = Path.Combine(Path.GetTempPath(), "cupper-tests", Guid.NewGuid().ToString("N"));
			CupperHome.SetRoot(_root);
			MailDbSchema.Initialize();
		}

		public void Dispose()
		{
			try
			{
				if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
			}
			catch (IOException)
			{
				// 後始末の失敗はテスト結果に影響させない（一時領域のため）。
			}
		}

		[Fact]
		public void Initialize_WhenLegacyImapUid_ConvertsWithoutTouchingUpdatedAt()
		{
			Insert(1, "IMAP", "100:7");

			MailDbSchema.Initialize();

			Text("SELECT pop3_uid FROM mails WHERE ID = 1").Should().Be("INBOX:100:7");
			Text("SELECT updated_at FROM mails WHERE ID = 1").Should().Be("5");
			Text("SELECT COUNT(*) FROM sqlite_master WHERE name IN ('mails_touch', 'mails_fts_au')").Should().Be("2");
		}

		[Theory]
		[InlineData("POP3", "100:7")]
		[InlineData("IMAP", "INBOX:100:7")]
		[InlineData("IMAP", "Sent:100:7")]
		[InlineData("IMAP", "")]
		[InlineData("IMAP", "7")]
		[InlineData("IMAP", "1:2:3")]
		public void Initialize_WhenNotLegacyImapUid_LeavesUnchanged(string type, string uid)
		{
			Insert(1, type, uid);

			MailDbSchema.Initialize();

			Text("SELECT pop3_uid FROM mails WHERE ID = 1").Should().Be(uid);
		}

		[Fact]
		public void Initialize_WhenOnlyDuplicateHasBody_MovesBodyAndAttachmentsToOriginal()
		{
			Insert(1, "IMAP", "100:7", starred: 1);
			Insert(2, "IMAP", "INBOX:100:7", body: "newbody", fetched: 1, read: 1, deleted: 1);
			Exec("INSERT INTO attachments (mail_id, file_name) VALUES (2, 'a.pdf')");
			Exec("INSERT INTO mail_fields (mail_id, name, value) VALUES (1, 'x', 'old'), (2, 'x', 'new'), (2, 'y', 'new')");
			Exec("INSERT INTO mail_attribute_values (mail_id, attribute_id, value) VALUES (2, 9, 'v')");

			MailDbSchema.Initialize();
			MailDbSchema.Initialize(); // 冪等

			Text("SELECT group_concat(ID) FROM mails").Should().Be("1");
			Text("SELECT pop3_uid || '|' || body_fetched || '|' || is_read || '|' || is_starred || '|' || is_deleted FROM mails")
				.Should().Be("INBOX:100:7|1|1|1|0");
			Text("SELECT search_text FROM mails").Should().Be("newbody");
			Text("SELECT mail_id || file_name FROM attachments").Should().Be("1a.pdf");
			Text("SELECT group_concat(mail_id || name || value) FROM (SELECT * FROM mail_fields ORDER BY name)").Should().Be("1xold,1ynew");
			Text("SELECT mail_id || value FROM mail_attribute_values").Should().Be("1v");
			Text("SELECT COUNT(*) FROM message_fts WHERE message_fts MATCH 'newbody'").Should().Be("1");
		}

		[Theory]
		[InlineData(1)]
		[InlineData(0)]
		public void Initialize_WhenOriginalHasBody_KeepsOriginalBodyAndAttachments(int duplicateFetched)
		{
			Insert(1, "IMAP", "100:7", body: "oldbody", fetched: 1);
			Insert(2, "IMAP", "INBOX:100:7", body: "newbody", fetched: duplicateFetched);
			Exec("INSERT INTO attachments (mail_id, file_name) VALUES (1, 'old.pdf'), (2, 'new.pdf')");

			MailDbSchema.Initialize();

			Text("SELECT ID || search_text || body_fetched FROM mails").Should().Be("1oldbody1");
			Text("SELECT group_concat(mail_id || file_name) FROM attachments").Should().Be("1old.pdf");
		}

		[Fact]
		public void Initialize_WhenSameUidInAnotherAccount_DoesNotMerge()
		{
			Insert(1, "IMAP", "100:7", account: 3);
			Insert(2, "IMAP", "INBOX:100:7", account: 4);

			MailDbSchema.Initialize();

			Text("SELECT COUNT(*) FROM mails WHERE pop3_uid = 'INBOX:100:7'").Should().Be("2");
		}

		private static void Insert(int id, string type, string uid, int account = 4, string body = "text", int fetched = 0, int read = 0, int starred = 0, int deleted = 0)
			=> Exec($"INSERT INTO mails (ID, account_type, account_id, pop3_uid, text_body, search_text, body_fetched, is_read, is_starred, is_deleted, updated_at) " +
				$"VALUES ({id}, '{type}', {account}, '{uid}', '{body}', '{body}', {fetched}, {read}, {starred}, {deleted}, 5)");

		private static void Exec(string sql)
		{
			using var conn = new SqliteConnection(MailDbConnection.ConnectionString);
			conn.Open();
			using var cmd = conn.CreateCommand();
			cmd.CommandText = sql;
			cmd.ExecuteNonQuery();
		}

		private static string? Text(string sql)
		{
			using var conn = new SqliteConnection(MailDbConnection.ConnectionString);
			conn.Open();
			using var cmd = conn.CreateCommand();
			cmd.CommandText = sql;
			return Convert.ToString(cmd.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
		}
	}
}
