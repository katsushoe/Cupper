using System;
using System.Collections.Generic;
using System.IO;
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
	/// 下書きフォルダ基盤（CR-2026-07-13-cupper-draft-folder）の検証。
	/// FolderWhere・集計・下書き upsert（新規/更新/添付入れ替え）・物理削除・
	/// Bcc/スレッドヘッダのラウンドトリップ・マイグレーション冪等を、完全オフラインで確認する。
	/// </summary>
	public sealed class DraftFolderTests : IDisposable
	{
		private readonly string _root;
		private readonly ConnectionProvider _provider;

		public DraftFolderTests()
		{
			_root = Path.Combine(Path.GetTempPath(), "cupper-tests", Guid.NewGuid().ToString("N"));
			CupperHome.SetRoot(_root);
			MailDbSchema.Initialize();
			_provider = new ConnectionProvider(MailDbConnection.ConnectionString);
		}

		public void Dispose()
		{
			try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
			catch (IOException) { /* 一時領域のため無視 */ }
		}

		private static OpenedConnection Open() =>
			new OpenedConnection(new SqliteConnection(MailDbConnection.ConnectionString));

		private static long Scalar(OpenedConnection conn, string sql)
		{
			using var cmd = conn.CreateCommand();
			cmd.CommandText = sql;
			return Convert.ToInt64(cmd.ExecuteScalar());
		}

		/// <summary>通常受信メール1件を挿入する（is_draft=0）。</summary>
		private static long InsertInboxMail(OpenedConnection conn, string mid)
		{
			using var cmd = conn.CreateCommand();
			cmd.CommandText = @"INSERT INTO ""mails"" (""account_type"",""account_id"",""headers"",""mail_from"",""mail_to"",""mail_cc"",""subject"",""text_body"",""html_body"",""sent_date_tick"",""received_date_tick"",""message_id"",""search_text"")
VALUES ('IMAP',1,'','a@example.com','b@example.com','','s','t','h',0,0,@mid,'');
SELECT last_insert_rowid();";
			var p = cmd.CreateParameter(); p.ParameterName = "@mid"; p.Value = mid; cmd.Parameters.Add(p);
			return Convert.ToInt64(cmd.ExecuteScalar());
		}

		private static SendMessageDTO Compose(string subject, string body,
			List<string>? to = null, List<string>? cc = null, List<string>? bcc = null,
			string inReplyTo = "", string references = "", List<SendAttachmentDTO>? attachments = null)
			=> new SendMessageDTO
			{
				To = to ?? new List<string> { "to@example.com" },
				Cc = cc ?? new List<string>(),
				Bcc = bcc ?? new List<string>(),
				Subject = subject,
				Body = body,
				IsHtml = false,
				InReplyTo = inReplyTo,
				References = references,
				Attachments = attachments ?? new List<SendAttachmentDTO>(),
			};

		/// <summary>UpsertDraftCommand を writer 無しで直接実行し、下書き ID を返す。</summary>
		private async Task<long> UpsertDraftAsync(OpenedConnection conn, EmailDTO draft)
		{
			var cmd = new UpsertDraftCommand(draft,
				new DbMailService(_provider), new DbMailFieldService(_provider), new DbAttachmentService(_provider));
			await cmd.ExecuteAsync(conn, default);
			return await cmd.Completion;
		}

		private EmailDTO BuildDraft(long id, string subject, string body,
			IReadOnlyList<string>? to = null, IReadOnlyDictionary<string, string>? fields = null,
			List<AttachmentDto>? attachments = null)
			=> new EmailDTO
			{
				ID = id,
				AccountType = EnumAccountType.IMAP,
				AccountID = 1,
				Headers = new List<string>(),
				MessageId = string.Empty,
				Pop3Uid = string.Empty,
				BodyFetched = true,
				IsRead = true,
				IsSent = false,
				IsDraft = true,
				Fields = fields ?? new Dictionary<string, string>(),
				From = new List<string> { "me@example.com" },
				To = to ?? new List<string> { "to@example.com" },
				Cc = new List<string>(),
				Subject = subject,
				TextBody = body,
				HtmlBody = string.Empty,
				SentDate = DateTime.Now,
				ReceivedDate = DateTime.Now,
				Attachments = attachments ?? new List<AttachmentDto>(),
			};

		private static AttachmentDto Att(string name) => new AttachmentDto
		{
			Base64Content = "YQ==",
			ContentType = "text/plain",
			FileName = name,
			FileSize = 1,
			CreatedDateText = string.Empty,
			CreatedDateTick = 0,
		};

		// ───────── FolderWhere ─────────

		[Fact]
		public void FolderWhere_Draft_FiltersDraft_And_Inbox_ExcludesDraft()
		{
			DbMailService.FolderWhere(FolderTypeNames.Draft).Should().Contain(@"""is_draft"" = 1");
			DbMailService.FolderWhere(FolderTypeNames.Inbox).Should().Contain(@"""is_draft"" = 0");
			// 既存種別に is_draft 条件は足さない（下書きは物理削除のためごみ箱に混ざらない）。
			DbMailService.FolderWhere(FolderTypeNames.Trash).Should().NotContain("is_draft");
			DbMailService.FolderWhere(FolderTypeNames.Sent).Should().NotContain("is_draft");
			DbMailService.FolderWhere(FolderTypeNames.Junk).Should().NotContain("is_draft");
		}

		// ───────── システムフォルダテンプレート ─────────

		[Fact]
		public void FolderTemplate_ContainsDraft_WithSortOrder4()
		{
			FolderTemplate.SystemFolders.Should().ContainSingle(e => e.FolderType == FolderTypeNames.Draft)
				.Which.SortOrder.Should().Be(4);
		}

		// ───────── 集計 ─────────

		[Fact]
		public async Task GetCountsAsync_SeparatesInboxAndDraft()
		{
			var svc = new DbMailService(_provider);
			using var conn = Open();
			InsertInboxMail(conn, "normal");
			await UpsertDraftAsync(conn, BuildDraft(0, "draft", "body"));

			var counts = await svc.GetCountsAsync(conn, EnumAccountType.IMAP, 1);

			counts.Total.Should().Be(1, "受信トレイ集計から下書きを除外");
			counts.Draft.Should().Be(1);
			counts.Unread.Should().Be(1, "下書きは is_read=1 かつ受信トレイ集計対象外");
		}

		// ───────── upsert（新規 INSERT） ─────────

		[Fact]
		public async Task UpsertDraft_WithZeroId_Inserts_AndReturnsId()
		{
			using var conn = Open();
			var id = await UpsertDraftAsync(conn, BuildDraft(0, "s", "b"));

			id.Should().BeGreaterThan(0);
			Scalar(conn, @"SELECT ""is_draft"" FROM ""mails"" WHERE ""ID""=" + id).Should().Be(1);
			Scalar(conn, @"SELECT COUNT(*) FROM ""mails"" WHERE ""is_draft""=1").Should().Be(1);
		}

		// ───────── upsert（更新・行が増えない） ─────────

		[Fact]
		public async Task UpsertDraft_WithExistingId_Updates_DoesNotInsertNewRow()
		{
			using var conn = Open();
			var id = await UpsertDraftAsync(conn, BuildDraft(0, "first", "b1"));

			var again = await UpsertDraftAsync(conn, BuildDraft(id, "second", "b2", to: new List<string> { "x@example.com" }));

			again.Should().Be(id, "同一下書きの再保存は同じ ID を返す");
			Scalar(conn, @"SELECT COUNT(*) FROM ""mails"" WHERE ""is_draft""=1").Should().Be(1, "行は増えない");

			var svc = new DbMailService(_provider);
			var loaded = await svc.GetByIdAsync(conn, (int)id);
			loaded!.Subject.Should().Be("second");
			loaded.To.Should().ContainSingle().Which.Should().Be("x@example.com");
			loaded.IsDraft.Should().BeTrue();
		}

		// ───────── 添付の入れ替え ─────────

		[Fact]
		public async Task UpsertDraft_ReplacesAttachments()
		{
			using var conn = Open();
			var id = await UpsertDraftAsync(conn, BuildDraft(0, "s", "b",
				attachments: new List<AttachmentDto> { Att("a.txt"), Att("b.txt") }));
			Scalar(conn, @"SELECT COUNT(*) FROM ""attachments"" WHERE ""mail_id""=" + id).Should().Be(2);

			// 添付1件へ減らして再保存 → 全入れ替えで1件になる
			await UpsertDraftAsync(conn, BuildDraft(id, "s", "b",
				attachments: new List<AttachmentDto> { Att("c.txt") }));
			Scalar(conn, @"SELECT COUNT(*) FROM ""attachments"" WHERE ""mail_id""=" + id).Should().Be(1);
			Scalar(conn, @"SELECT COUNT(*) FROM ""attachments"" WHERE ""mail_id""=" + id + @" AND ""file_name""='c.txt'").Should().Be(1);
		}

		// ───────── Bcc・スレッドヘッダのラウンドトリップ ─────────

		[Fact]
		public async Task UpsertDraft_PersistsBccAndThreadHeaders_InMailFields()
		{
			using var conn = Open();
			var fields = new Dictionary<string, string>
			{
				["bcc"] = "hidden@example.com,secret@example.com",
				["in_reply_to"] = "<parent@example.com>",
				["references"] = "<root@example.com> <parent@example.com>",
			};
			var id = await UpsertDraftAsync(conn, BuildDraft(0, "s", "b", fields: fields));

			var fieldSvc = new DbMailFieldService(_provider);
			var restored = await fieldSvc.GetFieldsAsync(conn, id);
			restored["bcc"].Should().Be("hidden@example.com,secret@example.com");
			restored["in_reply_to"].Should().Be("<parent@example.com>");
			restored["references"].Should().Be("<root@example.com> <parent@example.com>");

			// 再保存で bcc を外すと mail_fields からも消える（全入れ替え）
			await UpsertDraftAsync(conn, BuildDraft(id, "s", "b", fields: new Dictionary<string, string>()));
			(await fieldSvc.GetFieldsAsync(conn, id)).Should().NotContainKey("bcc");
		}

		// ───────── 物理削除 ─────────

		[Fact]
		public async Task DeleteDraft_RemovesMailAttachmentsAndFields_ButKeepsNonDraft()
		{
			using var conn = Open();
			var normalId = InsertInboxMail(conn, "keep");
			var draftId = await UpsertDraftAsync(conn, BuildDraft(0, "s", "b",
				fields: new Dictionary<string, string> { ["bcc"] = "x@example.com" },
				attachments: new List<AttachmentDto> { Att("a.txt") }));

			var cmd = new DeleteDraftCommand(draftId,
				new DbMailService(_provider), new DbMailFieldService(_provider), new DbAttachmentService(_provider));
			await cmd.ExecuteAsync(conn, default);
			(await cmd.Completion).Should().BeTrue();

			Scalar(conn, @"SELECT COUNT(*) FROM ""mails"" WHERE ""ID""=" + draftId).Should().Be(0);
			Scalar(conn, @"SELECT COUNT(*) FROM ""attachments"" WHERE ""mail_id""=" + draftId).Should().Be(0);
			Scalar(conn, @"SELECT COUNT(*) FROM ""mail_fields"" WHERE ""mail_id""=" + draftId).Should().Be(0);
			// 非下書き（通常メール）は残る
			Scalar(conn, @"SELECT COUNT(*) FROM ""mails"" WHERE ""ID""=" + normalId).Should().Be(1);
		}

		// ───────── マイグレーション冪等 ─────────

		[Fact]
		public void Initialize_Twice_IsIdempotent_AndAddsIsDraftColumn()
		{
			Action second = () => MailDbSchema.Initialize();
			second.Should().NotThrow();

			using var conn = new SqliteConnection(MailDbConnection.ConnectionString);
			conn.Open();
			using var cmd = conn.CreateCommand();
			cmd.CommandText = @"SELECT COUNT(*) FROM pragma_table_info('mails') WHERE name='is_draft';";
			Convert.ToInt64(cmd.ExecuteScalar()).Should().Be(1);
		}
	}
}
