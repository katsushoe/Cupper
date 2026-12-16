using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Cupper.Core;
using Cupper.Mail.Constants;
using Cupper.Mail.Models;
using Cupper.Mail.Services;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Cupper.Data.Tests
{
	/// <summary>
	/// <see cref="DbMailService"/> の読み書き経路の検証（Phase 3「テスト拡充」）。
	///
	/// 対象は、これまで自動テストが1件も無かった経路：
	/// フォルダ別一覧（<c>FindByPage</c>）／未削除件数（<c>CountAsync</c>）／
	/// フラグ書き込み（<c>SetRead</c>・<c>SetStarred</c>・<c>SetDeleted</c>）／
	/// 本文先読み対象の抽出（<c>GetUnfetchedTargetsAsync</c>）／保存期限の判定材料（<c>GetRetentionInfoAsync</c>）／
	/// <c>GetByMessageIdAsync</c>。
	///
	/// 書き込みは実サービス経由で行い、読み取り側の結果が期待どおり変わることまで確認する
	/// （行が入っただけ・列が存在するだけでは仕様充足とみなさない）。一時DB上で完結し、ネットワークには出ない。
	/// </summary>
	public sealed class DbMailServiceReadWriteTests : IDisposable
	{
		private const long AccountId = 1;
		private const EnumAccountType AccountType = EnumAccountType.POP3;

		private readonly string _root;
		private readonly DbMailService _svc;

		public DbMailServiceReadWriteTests()
		{
			_root = Path.Combine(Path.GetTempPath(), "cupper-tests", Guid.NewGuid().ToString("N"));
			CupperHome.SetRoot(_root);
			MailDbSchema.Initialize();
			_svc = new DbMailService(new ConnectionProvider(MailDbConnection.ConnectionString));
		}

		public void Dispose()
		{
			SqliteConnection.ClearAllPools();
			try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
			catch (IOException) { /* 一時領域のため無視 */ }
		}

		private static OpenedConnection Open() =>
			new OpenedConnection(new SqliteConnection(MailDbConnection.ConnectionString));

		/// <summary>保存用の最小 DTO。日付は並び順の検証に使うため呼び出し側で決める。</summary>
		private static EmailDTO Mail(string subject, int sentDay, string uid = "", string messageId = "",
			bool isSent = false, bool isDraft = false, bool bodyFetched = true, bool isStarred = false,
			long accountId = AccountId, EnumAccountType accountType = AccountType) => new EmailDTO
		{
			AccountType  = accountType,
			AccountID    = accountId,
			Headers      = Array.Empty<string>(),
			From         = new[] { "alice@example.com" },
			To           = new[] { "bob@example.com" },
			Cc           = Array.Empty<string>(),
			Subject      = subject,
			TextBody     = "body",
			HtmlBody     = string.Empty,
			MessageId    = messageId,
			Pop3Uid      = uid,
			BodyFetched  = bodyFetched,
			IsSent       = isSent,
			IsDraft      = isDraft,
			IsStarred    = isStarred,
			SentDate     = new DateTime(2026, 1, sentDay, 0, 0, 0, DateTimeKind.Local),
			ReceivedDate = new DateTime(2026, 1, sentDay, 0, 0, 0, DateTimeKind.Local),
		};

		private Task<List<EmailDTO>> PageAsync(OpenedConnection conn, string folderType, long offset = 0, long length = 100)
			=> _svc.FindByPage(conn, AccountType, AccountId, offset, length, folderType);

		private static void InsertAttachment(OpenedConnection conn, long mailId)
		{
			using var cmd = conn.CreateCommand();
			cmd.CommandText = @"INSERT INTO ""attachments"" (""mail_id"",""base64_content"",""content_type"",""file_name"",""file_size"",""created_date_text"",""created_date_tick"")
VALUES (@id,'YQ==','text/plain','a.txt',1,'',0);";
			var p = cmd.CreateParameter(); p.ParameterName = "@id"; p.Value = mailId; cmd.Parameters.Add(p);
			cmd.ExecuteNonQuery();
		}

		// ───────── FindByPage: フォルダの振り分け ─────────

		[Fact]
		public async Task FindByPage_Inbox_ExcludesSentSpamDraftAndDeleted()
		{
			using var conn = Open();
			await _svc.InsertAsync(conn, Mail("受信", 1));
			await _svc.InsertAsync(conn, Mail("送信", 2, isSent: true));
			await _svc.InsertAsync(conn, Mail("下書き", 3, isDraft: true));
			var spamId = await _svc.InsertAsync(conn, Mail("迷惑", 4));
			var trashId = await _svc.InsertAsync(conn, Mail("削除", 5));
			await _svc.SetSpamStatusAsync(conn, spamId, 2);
			await _svc.SetDeletedAsync(conn, trashId, true);

			var inbox = await PageAsync(conn, FolderTypeNames.Inbox);

			inbox.Select(m => m.Subject).Should().Equal(new[] { "受信" },
				"受信トレイは送信済み・スパム・下書き・削除済みをすべて除く");
		}

		[Fact]
		public async Task FindByPage_Sent_ReturnsOnlyUndeletedSentMail()
		{
			using var conn = Open();
			await _svc.InsertAsync(conn, Mail("受信", 1));
			await _svc.InsertAsync(conn, Mail("送信", 2, isSent: true));
			var deletedSentId = await _svc.InsertAsync(conn, Mail("削除した送信", 3, isSent: true));
			await _svc.SetDeletedAsync(conn, deletedSentId, true);

			var sent = await PageAsync(conn, FolderTypeNames.Sent);

			sent.Select(m => m.Subject).Should().Equal(new[] { "送信" });
		}

		[Fact]
		public async Task FindByPage_Trash_ReturnsEveryDeletedMailRegardlessOfKind()
		{
			using var conn = Open();
			var inboxId = await _svc.InsertAsync(conn, Mail("受信", 1));
			var sentId = await _svc.InsertAsync(conn, Mail("送信", 2, isSent: true));
			var spamId = await _svc.InsertAsync(conn, Mail("迷惑", 3));
			await _svc.SetSpamStatusAsync(conn, spamId, 2);
			foreach (var id in new[] { inboxId, sentId, spamId })
				await _svc.SetDeletedAsync(conn, id, true);

			var trash = await PageAsync(conn, FolderTypeNames.Trash);

			trash.Select(m => m.Subject).Should().BeEquivalentTo(new[] { "受信", "送信", "迷惑" },
				"ごみ箱は種別で絞らない（手動削除した迷惑メール・送信済みもごみ箱に見える）");
		}

		[Fact]
		public async Task FindByPage_Draft_ReturnsOnlyUndeletedDrafts()
		{
			using var conn = Open();
			await _svc.InsertAsync(conn, Mail("下書き", 1, isDraft: true));
			var deletedDraftId = await _svc.InsertAsync(conn, Mail("捨てた下書き", 2, isDraft: true));
			await _svc.SetDeletedAsync(conn, deletedDraftId, true);

			(await PageAsync(conn, FolderTypeNames.Draft)).Select(m => m.Subject)
				.Should().Equal(new[] { "下書き" });
		}

		// ───────── FindByPage: 並び・ページング・付随情報 ─────────

		[Fact]
		public async Task FindByPage_OrdersBySentDateDescending()
		{
			using var conn = Open();
			await _svc.InsertAsync(conn, Mail("古い", 1));
			await _svc.InsertAsync(conn, Mail("新しい", 3));
			await _svc.InsertAsync(conn, Mail("中間", 2));

			(await PageAsync(conn, FolderTypeNames.Inbox)).Select(m => m.Subject)
				.Should().Equal(new[] { "新しい", "中間", "古い" }, "一覧は送信日時の新しい順");
		}

		[Fact]
		public async Task FindByPage_AppliesOffsetAndLength()
		{
			using var conn = Open();
			for (int day = 1; day <= 5; day++)
				await _svc.InsertAsync(conn, Mail($"m{day}", day));

			var page = await PageAsync(conn, FolderTypeNames.Inbox, offset: 1, length: 2);

			page.Select(m => m.Subject).Should().Equal(new[] { "m4", "m3" },
				"新しい順に並べた 2 番目から 2 件");
		}

		[Fact]
		public async Task FindByPage_ReportsAttachmentCount()
		{
			using var conn = Open();
			var withId = await _svc.InsertAsync(conn, Mail("添付あり", 2));
			await _svc.InsertAsync(conn, Mail("添付なし", 1));
			InsertAttachment(conn, withId);
			InsertAttachment(conn, withId);

			var page = await PageAsync(conn, FolderTypeNames.Inbox);

			page.Single(m => m.Subject == "添付あり").AttachmentCount.Should().Be(2);
			page.Single(m => m.Subject == "添付なし").AttachmentCount.Should().Be(0);
		}

		[Fact]
		public async Task FindByPage_IsScopedToAccountTypeAndId()
		{
			using var conn = Open();
			await _svc.InsertAsync(conn, Mail("自分", 1));
			await _svc.InsertAsync(conn, Mail("別アカウント", 2, accountId: 2));
			await _svc.InsertAsync(conn, Mail("別プロトコル", 3, accountType: EnumAccountType.IMAP));

			(await PageAsync(conn, FolderTypeNames.Inbox)).Select(m => m.Subject)
				.Should().Equal(new[] { "自分" }, "account_type と account_id の両方で絞る");
		}

		// ───────── CountAsync ─────────

		[Fact]
		public async Task CountAsync_CountsEveryKindButExcludesDeleted()
		{
			using var conn = Open();
			await _svc.InsertAsync(conn, Mail("受信", 1));
			await _svc.InsertAsync(conn, Mail("送信", 2, isSent: true));
			await _svc.InsertAsync(conn, Mail("下書き", 3, isDraft: true));
			var spamId = await _svc.InsertAsync(conn, Mail("迷惑", 4));
			var trashId = await _svc.InsertAsync(conn, Mail("削除", 5));
			await _svc.SetSpamStatusAsync(conn, spamId, 2);
			await _svc.SetDeletedAsync(conn, trashId, true);
			await _svc.InsertAsync(conn, Mail("別アカウント", 6, accountId: 2));

			(await _svc.CountAsync(conn, AccountType, AccountId)).Should().Be(4,
				"CountAsync は受信トレイ件数ではなく「そのアカウントの未削除メール総数」（送信済み・スパム・下書きを含む）");
		}

		// ───────── フラグ書き込み → 読み取りへの反映 ─────────

		[Fact]
		public async Task SetReadAndStarred_AreVisibleThroughGetById()
		{
			using var conn = Open();
			var id = await _svc.InsertAsync(conn, Mail("対象", 1));

			(await _svc.SetReadAsync(conn, id, true)).Should().BeTrue();
			(await _svc.SetStarredAsync(conn, id, true)).Should().BeTrue();

			var afterSet = await _svc.GetByIdAsync(conn, (int)id);
			afterSet!.IsRead.Should().BeTrue();
			afterSet.IsStarred.Should().BeTrue();

			(await _svc.SetReadAsync(conn, id, false)).Should().BeTrue();
			(await _svc.SetStarredAsync(conn, id, false)).Should().BeTrue();

			var afterClear = await _svc.GetByIdAsync(conn, (int)id);
			afterClear!.IsRead.Should().BeFalse("フラグは戻せる（トグル操作のため）");
			afterClear.IsStarred.Should().BeFalse();
		}

		[Fact]
		public async Task SetDeleted_MovesMailFromInboxToTrashAndBack()
		{
			using var conn = Open();
			var id = await _svc.InsertAsync(conn, Mail("対象", 1));

			await _svc.SetDeletedAsync(conn, id, true);
			(await PageAsync(conn, FolderTypeNames.Inbox)).Should().BeEmpty();
			(await PageAsync(conn, FolderTypeNames.Trash)).Should().ContainSingle();

			await _svc.SetDeletedAsync(conn, id, false);
			(await PageAsync(conn, FolderTypeNames.Inbox)).Should().ContainSingle("復元でごみ箱から戻る");
			(await PageAsync(conn, FolderTypeNames.Trash)).Should().BeEmpty();
		}

		[Fact]
		public async Task SetFlags_ForUnknownId_ReturnFalse()
		{
			using var conn = Open();

			(await _svc.SetReadAsync(conn, 9999, true)).Should().BeFalse();
			(await _svc.SetStarredAsync(conn, 9999, true)).Should().BeFalse();
			(await _svc.SetDeletedAsync(conn, 9999, true)).Should().BeFalse();
			(await _svc.SetSpamStatusAsync(conn, 9999, 2)).Should().BeFalse();
		}

		// ───────── GetByMessageIdAsync ─────────

		[Fact]
		public async Task GetByMessageId_ReturnsTheSavedMail()
		{
			using var conn = Open();
			await _svc.InsertAsync(conn, Mail("対象", 1, messageId: "<a@example.com>"));
			await _svc.InsertAsync(conn, Mail("別", 2, messageId: "<b@example.com>"));

			(await _svc.GetByMessageIdAsync(conn, "<a@example.com>"))!.Subject.Should().Be("対象");
		}

		[Fact]
		public async Task GetByMessageId_ForUnknownMessageId_ReturnsNull()
		{
			using var conn = Open();
			await _svc.InsertAsync(conn, Mail("対象", 1, messageId: "<a@example.com>"));

			(await _svc.GetByMessageIdAsync(conn, "<none@example.com>")).Should().BeNull();
		}

		[Fact]
		public async Task GetByMessageId_IsNotScopedToAccount()
		{
			using var conn = Open();
			await _svc.InsertAsync(conn, Mail("別アカウントの控え", 1, messageId: "<shared@example.com>", accountId: 2));

			// 現行仕様の記録：この API は account_id で絞らない（SQL に条件が無い）。
			// SaveEmailAsync の重複判定はアカウント単位の別メソッドを使っており、こちらの呼び出し元は現状ゼロ。
			// アカウントを跨いで最初の一致を返すため、将来使う場合は絞り込みの追加要否を判断すること。
			(await _svc.GetByMessageIdAsync(conn, "<shared@example.com>"))!.AccountID.Should().Be(2);
		}

		// ───────── GetUnfetchedTargetsAsync（本文の先読み対象） ─────────

		[Fact]
		public async Task GetUnfetchedTargets_ReturnsOnlyUnfetchedMailWithUid()
		{
			using var conn = Open();
			await _svc.InsertAsync(conn, Mail("取得済み", 1, uid: "U1", bodyFetched: true));
			await _svc.InsertAsync(conn, Mail("UID なし", 2, uid: "", bodyFetched: false));
			await _svc.InsertAsync(conn, Mail("対象", 3, uid: "U3", bodyFetched: false));
			var deletedId = await _svc.InsertAsync(conn, Mail("削除済み", 4, uid: "U4", bodyFetched: false));
			await _svc.SetDeletedAsync(conn, deletedId, true);

			var targets = await _svc.GetUnfetchedTargetsAsync(conn, AccountType, AccountId, 10);

			targets.Select(t => t.Uid).Should().Equal(new[] { "U3" },
				"本文未取得・UID あり・未削除の3条件をすべて満たすものだけが先読み対象");
		}

		[Fact]
		public async Task GetUnfetchedTargets_OrdersBySentDateDescAndRespectsLimit()
		{
			using var conn = Open();
			for (int day = 1; day <= 4; day++)
				await _svc.InsertAsync(conn, Mail($"m{day}", day, uid: $"U{day}", bodyFetched: false));

			var targets = await _svc.GetUnfetchedTargetsAsync(conn, AccountType, AccountId, 2);

			targets.Select(t => t.Uid).Should().Equal(new[] { "U4", "U3" },
				"一覧の表示順（新しい順）で先頭から先読みする");
		}

		[Fact]
		public async Task UpdateBody_MarksBodyFetchedSoTheMailLeavesTheTargetList()
		{
			using var conn = Open();
			var id = await _svc.InsertAsync(conn, Mail("対象", 1, uid: "U1", bodyFetched: false));

			(await _svc.UpdateBodyAsync(conn, id, "本文テキスト", "<p>本文</p>")).Should().BeTrue();

			(await _svc.GetUnfetchedTargetsAsync(conn, AccountType, AccountId, 10))
				.Should().BeEmpty("本文を書き込むと body_fetched=1 になり先読み対象から外れる");

			var saved = await _svc.GetByIdAsync(conn, (int)id);
			saved!.TextBody.Should().Be("本文テキスト");
			saved.HtmlBody.Should().Be("<p>本文</p>");
			saved.BodyFetched.Should().BeTrue();
		}

		// ───────── GetRetentionInfoAsync（保存期限の判定材料） ─────────

		[Fact]
		public async Task GetRetentionInfo_ReturnsOnlyMailsWithUid_IncludingDeletedOnes()
		{
			using var conn = Open();
			await _svc.InsertAsync(conn, Mail("UID あり", 1, uid: "U1"));
			await _svc.InsertAsync(conn, Mail("UID なし", 2, uid: ""));
			var deletedId = await _svc.InsertAsync(conn, Mail("削除済み", 3, uid: "U3"));
			await _svc.SetDeletedAsync(conn, deletedId, true);

			var info = await _svc.GetRetentionInfoAsync(conn, AccountId);

			info.Select(i => i.Uid).Should().BeEquivalentTo(new[] { "U1", "U3" },
				"サーバ側の削除可否を決める材料なので、ローカルで削除済みの行も対象に含める");
		}

		[Fact]
		public async Task GetRetentionInfo_CarriesStarredFlagAndSentTick()
		{
			using var conn = Open();
			await _svc.InsertAsync(conn, Mail("スター", 5, uid: "U1", isStarred: true));
			await _svc.InsertAsync(conn, Mail("通常", 5, uid: "U2"));

			var info = await _svc.GetRetentionInfoAsync(conn, AccountId);

			info.Single(i => i.Uid == "U1").IsStarred.Should().BeTrue("スター付きは期限削除から守る判断に使う");
			info.Single(i => i.Uid == "U2").IsStarred.Should().BeFalse();
			info.Select(i => i.SentTick).Should().OnlyContain(t => t > 0, "期限判定に送信日時の tick を使う");
		}

		[Fact]
		public async Task GetRetentionInfo_IsScopedToAccount()
		{
			using var conn = Open();
			await _svc.InsertAsync(conn, Mail("自分", 1, uid: "U1"));
			await _svc.InsertAsync(conn, Mail("別アカウント", 2, uid: "U2", accountId: 2));

			(await _svc.GetRetentionInfoAsync(conn, AccountId)).Select(i => i.Uid)
				.Should().Equal(new[] { "U1" });
		}
	}
}
