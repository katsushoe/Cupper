using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Cupper.Core;
using Cupper.Mail.Constants;
using Cupper.Mail.Models;
using Cupper.Mail.Services;
using Cupper.Mail.Services.Commands.Db;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Cupper.Data.Tests
{
	/// <summary>
	/// 迷惑メールフォルダ基盤（CR-2026-07-11-junk-mail-folder）の検証。
	/// FolderWhere・集計・spam_status 読み書き・期限切れ一括削除・junk_retention_days の保存を、
	/// 完全オフラインで確認する。
	/// </summary>
	public sealed class JunkMailFolderTests : IDisposable
	{
		private readonly string _root;

		public JunkMailFolderTests()
		{
			_root = Path.Combine(Path.GetTempPath(), "cupper-tests", Guid.NewGuid().ToString("N"));
			CupperHome.SetRoot(_root);
			MailDbSchema.Initialize();
		}

		public void Dispose()
		{
			try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
			catch (IOException) { /* 一時領域のため無視 */ }
		}

		private static OpenedConnection Open() =>
			new OpenedConnection(new SqliteConnection(MailDbConnection.ConnectionString));

		private static long InsertMail(OpenedConnection conn, string mid, int spamStatus,
			long receivedTick = 0, long sentTick = 0, bool withAttachment = false, bool bodyFetched = false)
		{
			using var cmd = conn.CreateCommand();
			cmd.CommandText = @"INSERT INTO ""mails"" (""account_type"",""account_id"",""headers"",""mail_from"",""mail_to"",""mail_cc"",""subject"",""text_body"",""html_body"",""sent_date_tick"",""received_date_tick"",""message_id"",""search_text"",""spam_status"",""body_fetched"")
VALUES ('IMAP',1,'','a@example.com','b@example.com','','s','t','h',@sent,@recv,@mid,'',@spam,@fetched);
SELECT last_insert_rowid();";
			void P(string n, object v) { var p = cmd.CreateParameter(); p.ParameterName = n; p.Value = v; cmd.Parameters.Add(p); }
			P("@sent", sentTick); P("@recv", receivedTick); P("@mid", mid); P("@spam", spamStatus);
			P("@fetched", bodyFetched ? 1 : 0);
			var id = Convert.ToInt64(cmd.ExecuteScalar());

			if (withAttachment)
			{
				using var att = conn.CreateCommand();
				att.CommandText = @"INSERT INTO ""attachments"" (""mail_id"",""base64_content"",""content_type"",""file_name"",""file_size"",""created_date_text"",""created_date_tick"")
VALUES (@mail_id,'YQ==','text/plain','a.txt',1,'',0);";
				var pa = att.CreateParameter(); pa.ParameterName = "@mail_id"; pa.Value = id; att.Parameters.Add(pa);
				att.ExecuteNonQuery();
			}
			return id;
		}

		private static long Scalar(OpenedConnection conn, string sql)
		{
			using var cmd = conn.CreateCommand();
			cmd.CommandText = sql;
			return Convert.ToInt64(cmd.ExecuteScalar());
		}

		// ───────── FolderWhere ─────────

		[Fact]
		public void FolderWhere_Junk_FiltersSpam_And_Inbox_ExcludesSpam()
		{
			DbMailService.FolderWhere(FolderTypeNames.Junk).Should().Contain(@"""spam_status"" = 2");
			DbMailService.FolderWhere(FolderTypeNames.Inbox).Should().Contain(@"""spam_status"" <> 2");
			// 既存種別は不変（ごみ箱にはスパム条件を足さない＝手動削除した迷惑メールはごみ箱に見える）
			DbMailService.FolderWhere(FolderTypeNames.Trash).Should().NotContain("spam_status");
			DbMailService.FolderWhere(FolderTypeNames.Sent).Should().NotContain("spam_status");
		}

		// ───────── システムフォルダテンプレート ─────────

		[Fact]
		public void FolderTemplate_ContainsJunk_WithSortOrder3()
		{
			FolderTemplate.SystemFolders.Should().ContainSingle(e => e.FolderType == FolderTypeNames.Junk)
				.Which.SortOrder.Should().Be(3);
		}

		// ───────── 集計 ─────────

		[Fact]
		public async Task GetCountsAsync_SeparatesInboxAndJunk()
		{
			var svc = new DbMailService(new ConnectionProvider(MailDbConnection.ConnectionString));
			using var conn = Open();
			InsertMail(conn, "normal", spamStatus: 1);
			InsertMail(conn, "spam", spamStatus: 2);

			var counts = await svc.GetCountsAsync(conn, EnumAccountType.IMAP, 1);

			counts.Total.Should().Be(1, "受信トレイ集計からスパムを除外");
			counts.Junk.Should().Be(1);
			counts.Unread.Should().Be(1, "未読集計もスパム除外（正常1件のみ）");
		}

		// ───────── spam_status 読み書き ─────────

		[Fact]
		public async Task SetSpamStatus_And_GetSpamCheckPending_Work()
		{
			var svc = new DbMailService(new ConnectionProvider(MailDbConnection.ConnectionString));
			using var conn = Open();
			var pendingId = InsertMail(conn, "pending", spamStatus: 0);
			InsertMail(conn, "checked", spamStatus: 1);

			// 未判定（spam_status=0）だけが判定バッチの対象になる
			var pending = await svc.GetSpamCheckPendingAsync(conn, 10);
			pending.Should().ContainSingle().Which.ID.Should().Be(pendingId);

			// スパム認定 → junk 側にカウントされ、未判定一覧から消える
			(await svc.SetSpamStatusAsync(conn, pendingId, 2)).Should().BeTrue();
			(await svc.GetSpamCheckPendingAsync(conn, 10)).Should().BeEmpty();
			Scalar(conn, @"SELECT ""spam_status"" FROM ""mails"" WHERE ""ID""=" + pendingId).Should().Be(2);
		}

		[Fact]
		public async Task GetSpamCheckPending_BodyFetchedOnly_FiltersBeforeLimit()
		{
			var svc = new DbMailService(new ConnectionProvider(MailDbConnection.ConnectionString));
			using var conn = Open();
			// 本文のない古いメールが、上限（2件）を超えてたまっている状態
			var oldIds = new List<long>();
			for (int i = 0; i < 3; i++) oldIds.Add(InsertMail(conn, $"header-only-{i}", spamStatus: 0));
			var fetchedId = InsertMail(conn, "fetched", spamStatus: 0, bodyFetched: true);
			InsertMail(conn, "fetched-checked", spamStatus: 1, bodyFetched: true);

			var pending = await svc.GetSpamCheckPendingAsync(conn, 2, bodyFetchedOnly: true);
			pending.Should().ContainSingle("本文のないメールは上限の件数に数えない").Which.ID.Should().Be(fetchedId);

			// 指定しない場合は従来どおり、本文の有無に関係なく ID 順で上限まで返す
			(await svc.GetSpamCheckPendingAsync(conn, 2)).Select(m => m.ID).Should().Equal(oldIds.Take(2));
			(await svc.GetSpamCheckPendingAsync(conn, 10)).Select(m => m.ID).Should().Equal(oldIds.Append(fetchedId));
		}

		// ───────── 期限切れ一括削除 ─────────

		[Fact]
		public async Task PurgeJunkMails_DeletesOnlyExpiredSpam_WithAttachments_AndSentTickFallback()
		{
			var cutoff = new DateTime(2026, 7, 1).Ticks;
			long old = cutoff - 1, fresh = cutoff + 1;

			using var conn = Open();
			var expiredSpam    = InsertMail(conn, "m1", 2, receivedTick: old, withAttachment: true);   // 削除対象
			var freshSpam      = InsertMail(conn, "m2", 2, receivedTick: fresh);                        // 期限内 → 残る
			var fallbackSpam   = InsertMail(conn, "m3", 2, receivedTick: 0, sentTick: old);             // received=0 → sent で判定 → 削除
			var expiredNormal  = InsertMail(conn, "m4", 1, receivedTick: old, withAttachment: true);    // スパムでない → 残る

			var cmd = new PurgeJunkMailsCommand("IMAP", 1, cutoff);
			await cmd.ExecuteAsync(conn, default);
			var deleted = await cmd.Completion;

			deleted.Should().Be(2, "期限切れスパム（received 基準1件＋sent フォールバック1件）のみ");
			Scalar(conn, @"SELECT COUNT(*) FROM ""mails"" WHERE ""ID""=" + expiredSpam).Should().Be(0);
			Scalar(conn, @"SELECT COUNT(*) FROM ""mails"" WHERE ""ID""=" + fallbackSpam).Should().Be(0);
			Scalar(conn, @"SELECT COUNT(*) FROM ""mails"" WHERE ""ID""=" + freshSpam).Should().Be(1);
			Scalar(conn, @"SELECT COUNT(*) FROM ""mails"" WHERE ""ID""=" + expiredNormal).Should().Be(1);
			// 添付も連動削除（削除対象のみ）
			Scalar(conn, @"SELECT COUNT(*) FROM ""attachments"" WHERE ""mail_id""=" + expiredSpam).Should().Be(0);
			Scalar(conn, @"SELECT COUNT(*) FROM ""attachments"" WHERE ""mail_id""=" + expiredNormal).Should().Be(1);
		}

		// ───────── account_options.junk_retention_days ─────────

		[Fact]
		public async Task AccountOptions_JunkRetentionDays_RoundTrips()
		{
			var svc = new DbAccountOptionsService(new ConnectionProvider(MailDbConnection.ConnectionString));
			using var conn = Open();

			var id = await svc.InsertAsync(conn, new AccountOptionsDTO { AccountId = 1, JunkRetentionDays = 14 });
			(await svc.GetByIdAsync(conn, id))!.JunkRetentionDays.Should().Be(14);

			var dto = await svc.GetByAccountIdAsync(conn, 1);
			dto!.JunkRetentionDays = 30;
			(await svc.UpdateAsync(conn, dto)).Should().BeTrue();
			(await svc.GetByAccountIdAsync(conn, 1))!.JunkRetentionDays.Should().Be(30);
		}

		// ───────── マイグレーション冪等 ─────────

		[Fact]
		public void Initialize_Twice_IsIdempotent_AndAddsNewColumns()
		{
			Action second = () => MailDbSchema.Initialize();
			second.Should().NotThrow();

			using var conn = new SqliteConnection(MailDbConnection.ConnectionString);
			conn.Open();
			using var cmd = conn.CreateCommand();
			cmd.CommandText = @"SELECT
				(SELECT COUNT(*) FROM pragma_table_info('mails') WHERE name='spam_status') +
				(SELECT COUNT(*) FROM pragma_table_info('account_options') WHERE name='junk_retention_days');";
			Convert.ToInt64(cmd.ExecuteScalar()).Should().Be(2);
		}
	}
}
