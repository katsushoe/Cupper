using System;
using System.Globalization;
using Microsoft.Data.Sqlite;
using Cupper.Core;

namespace Cupper.Data
{
	/// <summary>
	/// <c>mails.pop3_uid</c> に残る旧形式の IMAP UID（<c>uidvalidity:uid</c>）を、
	/// 複数フォルダ対応後の形式（<c>INBOX:uidvalidity:uid</c>）へ変換するマイグレーション。
	/// </summary>
	/// <remarks>
	/// 受信済み判定は <c>pop3_uid</c> の完全一致のため、旧形式のまま受信すると INBOX の全メールが
	/// 新着として二重に保存される（2026-12-20 に実データで発生）。変換に加えて、既に二重保存された組も
	/// 1 行へ統合する。旧形式は INBOX 専用だったため、変換先は常に INBOX でよい。
	/// </remarks>
	internal static class ImapUidMigration
	{
		// 数字と ':' だけで構成され、':' がちょうど 1 個のもの。"INBOX:..." 等の新形式は英字を含むため一致しない。
		private const string CollectSql = @"
DROP TABLE IF EXISTS temp.""imap_uid_map"";
CREATE TEMP TABLE ""imap_uid_map"" (""old_id"" INTEGER PRIMARY KEY, ""account_id"" INTEGER NOT NULL, ""uid"" TEXT NOT NULL, ""new_id"" INTEGER);
INSERT INTO temp.""imap_uid_map"" (""old_id"", ""account_id"", ""uid"")
SELECT c.""ID"", c.""account_id"", 'INBOX:' || c.""pop3_uid""
FROM (SELECT ""ID"", ""account_id"", ""pop3_uid"" FROM ""mails""
      WHERE ""pop3_uid"" GLOB '[0-9]*:[0-9]*'
        AND ""pop3_uid"" NOT GLOB '*[^0-9:]*'
        AND ""pop3_uid"" NOT GLOB '*:*:*') c
JOIN ""mails"" m ON m.""ID"" = c.""ID""
WHERE m.""account_type"" = 'IMAP';
UPDATE temp.""imap_uid_map"" SET ""new_id"" =
    (SELECT MIN(n.""ID"") FROM ""mails"" n
     WHERE n.""account_id"" = ""imap_uid_map"".""account_id"" AND n.""pop3_uid"" = ""imap_uid_map"".""uid"");";

		// 二重保存された行のうち、本文が新しい行にしか無い組。
		private const string BodyPairs = @"
SELECT p.""old_id"" FROM temp.""imap_uid_map"" p
JOIN ""mails"" o ON o.""ID"" = p.""old_id""
JOIN ""mails"" n ON n.""ID"" = p.""new_id""
WHERE o.""body_fetched"" = 0 AND n.""body_fetched"" = 1";

		/// <summary>旧形式の UID を変換し、二重保存された行を統合する（冪等・単一トランザクション）。</summary>
		/// <remarks>
		/// 失敗時は例外を伝播させる。変換しないまま受信を始めると全メールが再び二重保存されるため、
		/// 警告だけで続行してはならない。
		/// </remarks>
		internal static void Run(SqliteConnection conn)
		{
			using var tx = conn.BeginTransaction();

			int Exec(string sql)
			{
				using var cmd = conn.CreateCommand();
				cmd.Transaction = tx;
				cmd.CommandText = sql;
				return cmd.ExecuteNonQuery();
			}
			long Scalar(string sql)
			{
				using var cmd = conn.CreateCommand();
				cmd.Transaction = tx;
				cmd.CommandText = sql;
				return Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
			}

			Exec(CollectSql);
			long total = Scalar(@"SELECT COUNT(*) FROM temp.""imap_uid_map"";");
			long merged = Scalar(@"SELECT COUNT(*) FROM temp.""imap_uid_map"" WHERE ""new_id"" IS NOT NULL;");

			if (total > 0)
			{
				// 形式変換だけで全メールの updated_at（同期用の最終更新時刻）が「今」に化けるのを防ぐ。
				var restoreTouch = DropTrigger(conn, tx, "mails_touch");
				if (merged > 0) MoveBodies(Exec);

				// ここから先の更新は search_text を変えない。全文検索の索引を全行ぶん作り直すと
				// 1 万件規模で数分かかるため、更新トリガも止める。
				var restoreFts = DropTrigger(conn, tx, "mails_fts_au");
				if (merged > 0) MergeFlags(Exec);
				Exec(@"
UPDATE ""mails"" SET ""pop3_uid"" = p.""uid""
FROM temp.""imap_uid_map"" p WHERE ""mails"".""ID"" = p.""old_id"";");
				if (restoreFts != null) Exec(restoreFts);

				if (merged > 0) DeleteDuplicates(Exec);
				if (restoreTouch != null) Exec(restoreTouch);
			}

			Exec(@"DROP TABLE temp.""imap_uid_map"";");
			tx.Commit();

			if (total > 0)
				CpLog.Info($"MailDbSchema: IMAP UID を新形式へ変換しました（対象 {total} 件 / うち二重保存の統合 {merged} 件）。");
		}

		/// <summary>トリガを落とし、作り直すための SQL を返す（存在しなければ null）。</summary>
		private static string? DropTrigger(SqliteConnection conn, SqliteTransaction tx, string name)
		{
			using var sel = conn.CreateCommand();
			sel.Transaction = tx;
			sel.CommandText = @"SELECT ""sql"" FROM main.sqlite_master WHERE ""type"" = 'trigger' AND ""name"" = @name;";
			sel.Parameters.AddWithValue("@name", name);
			var sql = sel.ExecuteScalar() as string;

			using var drop = conn.CreateCommand();
			drop.Transaction = tx;
			drop.CommandText = $@"DROP TRIGGER IF EXISTS ""{name}"";";
			drop.ExecuteNonQuery();
			return sql;
		}

		/// <summary>本文・添付が新しい行にしか無い組について、元の行へ移す。</summary>
		private static void MoveBodies(Func<string, int> exec)
		{
			// 添付の移動は body_fetched を参照するため、本体の更新より先に行う。
			exec($@"
DELETE FROM ""attachments"" WHERE ""mail_id"" IN ({BodyPairs});
UPDATE ""attachments"" SET ""mail_id"" = p.""old_id""
FROM temp.""imap_uid_map"" p
WHERE ""attachments"".""mail_id"" = p.""new_id"" AND p.""old_id"" IN ({BodyPairs});

UPDATE ""mails"" SET ""text_body"" = n.""text_body"", ""html_body"" = n.""html_body"",
    ""search_text"" = n.""search_text"", ""origin_hash"" = n.""origin_hash"", ""body_fetched"" = 1
FROM temp.""imap_uid_map"" p JOIN ""mails"" n ON n.""ID"" = p.""new_id""
WHERE ""mails"".""ID"" = p.""old_id"" AND p.""old_id"" IN ({BodyPairs});");
		}

		/// <summary>
		/// 既読・スターはどちらかが立っていれば立てる。ごみ箱は両方が削除済みのときだけ維持する
		/// （重複の片方だけをユーザーが消した場合に、残すべきメールまで隠さないため）。
		/// </summary>
		private static void MergeFlags(Func<string, int> exec)
		{
			exec(@"
UPDATE ""mails"" SET
    ""is_read""    = MAX(""mails"".""is_read"", n.""is_read""),
    ""is_starred"" = MAX(""mails"".""is_starred"", n.""is_starred""),
    ""is_deleted"" = MIN(""mails"".""is_deleted"", n.""is_deleted""),
    ""spam_status"" = MAX(""mails"".""spam_status"", n.""spam_status"")
FROM temp.""imap_uid_map"" p JOIN ""mails"" n ON n.""ID"" = p.""new_id""
WHERE ""mails"".""ID"" = p.""old_id"";");
		}

		/// <summary>元の行に無い付随項目だけを引き継ぎ、新しい行を削除する。</summary>
		private static void DeleteDuplicates(Func<string, int> exec)
		{
			exec(@"
INSERT OR IGNORE INTO ""mail_fields"" (""mail_id"", ""name"", ""value"")
SELECT p.""old_id"", f.""name"", f.""value"" FROM temp.""imap_uid_map"" p JOIN ""mail_fields"" f ON f.""mail_id"" = p.""new_id"";
INSERT OR IGNORE INTO ""mail_attribute_values"" (""mail_id"", ""attribute_id"", ""value"")
SELECT p.""old_id"", v.""attribute_id"", v.""value"" FROM temp.""imap_uid_map"" p JOIN ""mail_attribute_values"" v ON v.""mail_id"" = p.""new_id"";");

			foreach (var (table, column) in new[]
			{
				("attachments", "mail_id"), ("mail_fields", "mail_id"), ("mail_attribute_values", "mail_id"), ("mails", "ID"),
			})
			{
				exec($@"DELETE FROM ""{table}"" WHERE ""{column}"" IN (SELECT ""new_id"" FROM temp.""imap_uid_map"" WHERE ""new_id"" IS NOT NULL);");
			}
		}
	}
}
