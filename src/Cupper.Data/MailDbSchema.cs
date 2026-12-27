using System;
using System.IO;
using Microsoft.Data.Sqlite;
using Cupper.Core;

namespace Cupper.Data
{
	/// <summary>
	/// メールDB（cupper_mail.db）のスキーマ初期化・マイグレーション。
	/// 配置先は <see cref="MailDbConnection.MailDbFilePath"/>（<c>$ROOT\DB</c>）。
	/// CupperStorm 起動時に一度だけ <see cref="Initialize"/> を呼び、DB ファイル/テーブルが
	/// 無ければ作成・既存 DB には不足カラムを追加する（OSS 単体で新規 DB を作成可能にする）。
	/// </summary>
	public static class MailDbSchema
	{
		/// <summary>
		/// DB ファイルが存在しない、またはテーブルが未作成の場合にスキーマを初期化する。
		/// 配置ディレクトリ（$ROOT\DB）が無ければ作成する。アプリ起動時に一度だけ呼ぶ。
		/// 接続は <see cref="OpenedConnection"/> 経由で開き、標準 PRAGMA（WAL / synchronous /
		/// busy_timeout / journal_size_limit）を適用する。
		/// </summary>
		public static void Initialize()
		{
			var dbPath = MailDbConnection.MailDbFilePath;
			var dir = Path.GetDirectoryName(dbPath);
			if (!string.IsNullOrEmpty(dir))
				Directory.CreateDirectory(dir);

			// この接続にも標準 PRAGMA を張る（OpenedConnection が Open＋適用を行う）。
			// 生接続のままにすると journal_size_limit が未設定（既定 -1＝無制限）になる。同 PRAGMA は
			// 接続ごとの設定で DB ファイルへ永続化されないため、この接続の自動チェックポイントでは
			// WAL が縮まない。ここは MigrateBodyColumnCompression / MigrateAttachmentCompression が
			// 全行を UPDATE する経路であり、WAL を最も大きく伸ばす（実測 157MB・2026-07-29）。
			// SqliteConnection 自体も using で持ち、OpenedConnection の生成が失敗した場合に取り残さない
			// （Dispose は宣言の逆順＝opened が先。DbConnection.Dispose は冪等）。
			using var conn = new SqliteConnection(MailDbConnection.ConnectionString);
			using var opened = new OpenedConnection(conn);

			CreateSharedTables(conn);

			// 既存DBへの追加カラムのマイグレーション
			MigrateSchema(conn);

			CpLog.Info($"MailDbSchema: スキーマ初期化完了 ({dbPath})");
		}

		/// <summary>
		/// 共有スキーマ（OSS・Pro 双方が使うテーブル）の CREATE TABLE 一式を実行する（冪等・<c>IF NOT EXISTS</c>）。
		/// OSS 自身は <see cref="Initialize"/> から呼ぶ。他プロダクト（CupperPro 等）が自前のスキーマ初期化に
		/// 共有スキーマを取り込む場合はこれを直接呼び、続けて自プロダクト固有のテーブルを作成したうえで
		/// <see cref="MigrateSchema"/> を呼ぶこと（手動での二重管理を避けるための公開エントリポイント）。
		/// </summary>
		/// <param name="conn">開いた接続。PRAGMA の適用は呼び出し側の責務（<see cref="OpenedConnection.ApplyPragmas"/>）。</param>
		public static void CreateSharedTables(SqliteConnection conn)
		{
			using var cmd = conn.CreateCommand();
			cmd.CommandText = SchemaSQL;
			cmd.ExecuteNonQuery();
		}

		/// <summary>
		/// 共有テーブル（<see cref="CreateSharedTables"/> が作るテーブル）に不足しているカラム等を追加する
		/// 後方互換マイグレーション一式（冪等）。<see cref="CreateSharedTables"/> の後に呼ぶこと。
		/// 他プロダクトから呼ぶ場合の位置づけは <see cref="CreateSharedTables"/> の説明を参照。
		/// </summary>
		public static void MigrateSchema(SqliteConnection conn)
		{
			// mails.pop3_uid（UIDL による重複受信判定用）
			if (!ColumnExists(conn, "mails", "pop3_uid"))
			{
				using var cmd = conn.CreateCommand();
				cmd.CommandText = @"ALTER TABLE ""mails"" ADD COLUMN ""pop3_uid"" TEXT NOT NULL DEFAULT '';";
				cmd.ExecuteNonQuery();
				CpLog.Info("MailDbSchema: mails.pop3_uid カラムを追加しました。");
			}

			// mails.body_fetched（本文・添付の取得済みフラグ。ヘッダー先行同期用）
			if (!ColumnExists(conn, "mails", "body_fetched"))
			{
				using var cmd = conn.CreateCommand();
				cmd.CommandText = @"ALTER TABLE ""mails"" ADD COLUMN ""body_fetched"" INTEGER NOT NULL DEFAULT 0;";
				cmd.ExecuteNonQuery();
				CpLog.Info("MailDbSchema: mails.body_fetched カラムを追加しました。");
			}

			// mails.is_read / is_starred（ユーザー状態。一覧表示・分類用）
			if (!ColumnExists(conn, "mails", "is_read"))
			{
				using var cmd = conn.CreateCommand();
				cmd.CommandText = @"ALTER TABLE ""mails"" ADD COLUMN ""is_read"" INTEGER NOT NULL DEFAULT 0;";
				cmd.ExecuteNonQuery();
				CpLog.Info("MailDbSchema: mails.is_read カラムを追加しました。");
			}
			if (!ColumnExists(conn, "mails", "is_starred"))
			{
				using var cmd = conn.CreateCommand();
				cmd.CommandText = @"ALTER TABLE ""mails"" ADD COLUMN ""is_starred"" INTEGER NOT NULL DEFAULT 0;";
				cmd.ExecuteNonQuery();
				CpLog.Info("MailDbSchema: mails.is_starred カラムを追加しました。");
			}

			// mails.is_deleted（ソフト削除フラグ。1=ゴミ箱相当で一覧非表示）
			if (!ColumnExists(conn, "mails", "is_deleted"))
			{
				using var cmd = conn.CreateCommand();
				cmd.CommandText = @"ALTER TABLE ""mails"" ADD COLUMN ""is_deleted"" INTEGER NOT NULL DEFAULT 0;";
				cmd.ExecuteNonQuery();
				CpLog.Info("MailDbSchema: mails.is_deleted カラムを追加しました。");
			}

			// mails.is_sent（送信済みフラグ。1=送信済みフォルダに表示。SMTP送信コピー用）
			if (!ColumnExists(conn, "mails", "is_sent"))
			{
				using var cmd = conn.CreateCommand();
				cmd.CommandText = @"ALTER TABLE ""mails"" ADD COLUMN ""is_sent"" INTEGER NOT NULL DEFAULT 0;";
				cmd.ExecuteNonQuery();
				CpLog.Info("MailDbSchema: mails.is_sent カラムを追加しました。");
			}

			// account_options.view_format（メール表示フォーマット: text / html）
			if (!ColumnExists(conn, "account_options", "view_format"))
			{
				using var cmd = conn.CreateCommand();
				cmd.CommandText = @"ALTER TABLE ""account_options"" ADD COLUMN ""view_format"" TEXT NOT NULL DEFAULT 'text';";
				cmd.ExecuteNonQuery();
				CpLog.Info("MailDbSchema: account_options.view_format カラムを追加しました。");
			}

			// account_options.detail_header_fields（詳細ヘッダーの表示項目: subject,from,to,date）
			if (!ColumnExists(conn, "account_options", "detail_header_fields"))
			{
				using var cmd = conn.CreateCommand();
				cmd.CommandText = @"ALTER TABLE ""account_options"" ADD COLUMN ""detail_header_fields"" TEXT NOT NULL DEFAULT 'subject,from,to,date';";
				cmd.ExecuteNonQuery();
				CpLog.Info("MailDbSchema: account_options.detail_header_fields カラムを追加しました。");
			}

			// account_options.list_columns（メール一覧の表示カラム: starred,subject,from,to,date）
			// 既定に ID 列は含めない。DbAccountOptionsService が空文字のときに返す既定値・
			// AccountOptionsDTO の初期値と同じにしてある（揃っていないと、列追加より前から
			// あった行だけ ID 列が出る）。この列を追加済みの DB の値は書き換えない。
			// Pro CupperMailDB ミラー要。
			if (!ColumnExists(conn, "account_options", "list_columns"))
			{
				using var cmd = conn.CreateCommand();
				cmd.CommandText = @"ALTER TABLE ""account_options"" ADD COLUMN ""list_columns"" TEXT NOT NULL DEFAULT 'starred,subject,from,to,date';";
				cmd.ExecuteNonQuery();
				CpLog.Info("MailDbSchema: account_options.list_columns カラムを追加しました。");
			}

			// accounts.sort_order（アカウントの表示順。昇順・同値は ID 昇順）
			// 既存行は全行 DEFAULT 0 で追加される＝マイグレーション直後は従来の表示順（ID 順）のまま。
			// 並び順を明示的に振るのは、利用者が並べ替えを確定したとき（ReorderAccountsAsync）だけ。
			// 共有スキーマの正本は本 OSS（Pro は MailDbSchema.MigrateSchema を呼ぶ）のため、Pro 側のミラーは不要。
			if (!ColumnExists(conn, "accounts", "sort_order"))
			{
				using var cmd = conn.CreateCommand();
				cmd.CommandText = @"ALTER TABLE ""accounts"" ADD COLUMN ""sort_order"" INTEGER NOT NULL DEFAULT 0;";
				cmd.ExecuteNonQuery();
				CpLog.Info("MailDbSchema: accounts.sort_order カラムを追加しました。");
			}

			// mails.search_text（全文検索インデックス用の正規化済みテキスト）
			if (!ColumnExists(conn, "mails", "search_text"))
			{
				using (var cmd = conn.CreateCommand())
				{
					cmd.CommandText = @"ALTER TABLE ""mails"" ADD COLUMN ""search_text"" TEXT NOT NULL DEFAULT '';";
					cmd.ExecuteNonQuery();
				}
				CpLog.Info("MailDbSchema: mails.search_text カラムを追加しました。");
				BackfillSearchText(conn);
			}
			else
			{
				// 列はあるが未投入の行（旧バージョンで挿入された行）を補完する
				BackfillSearchText(conn);
			}

			// attachments.scan_status（ウイルススキャン結果: 0=未スキャン,1=クリーン,2=検出）
			if (!ColumnExists(conn, "attachments", "scan_status"))
			{
				using var cmd = conn.CreateCommand();
				cmd.CommandText = @"ALTER TABLE ""attachments"" ADD COLUMN ""scan_status"" INTEGER NOT NULL DEFAULT 0;";
				cmd.ExecuteNonQuery();
				CpLog.Info("MailDbSchema: attachments.scan_status カラムを追加しました。");
			}

			// mails.spam_status（迷惑メール判定結果: 0=未判定,1=正常（判定済み）,2=スパム。
			// 判定は Pro 側の受信後バッチ。誤検知解除は 1 にして再判定させない）
			// ※Pro CupperMailDB は依頼元セッションで同時追加済み（ミラー不要・定義一致を確認済み）。
			if (!ColumnExists(conn, "mails", "spam_status"))
			{
				using var cmd = conn.CreateCommand();
				cmd.CommandText = @"ALTER TABLE ""mails"" ADD COLUMN ""spam_status"" INTEGER NOT NULL DEFAULT 0;";
				cmd.ExecuteNonQuery();
				CpLog.Info("MailDbSchema: mails.spam_status カラムを追加しました。");
			}

			// mails.is_draft（下書きフラグ。1=作成途中の下書き。is_sent/is_deleted と同じフラグ方式）
			// ※Pro CupperMailDB は依頼元セッションで同時追加する（ミラー・定義一致を確認）。
			if (!ColumnExists(conn, "mails", "is_draft"))
			{
				using var cmd = conn.CreateCommand();
				cmd.CommandText = @"ALTER TABLE ""mails"" ADD COLUMN ""is_draft"" INTEGER NOT NULL DEFAULT 0;";
				cmd.ExecuteNonQuery();
				CpLog.Info("MailDbSchema: mails.is_draft カラムを追加しました。");
			}

			// account_options.junk_retention_days（迷惑メールの保持日数。0=自動削除しない）
			if (!ColumnExists(conn, "account_options", "junk_retention_days"))
			{
				using var cmd = conn.CreateCommand();
				cmd.CommandText = @"ALTER TABLE ""account_options"" ADD COLUMN ""junk_retention_days"" INTEGER NOT NULL DEFAULT 0;";
				cmd.ExecuteNonQuery();
				CpLog.Info("MailDbSchema: account_options.junk_retention_days カラムを追加しました。");
			}

			// mails.origin_hash（ノード間同期用の正準ハッシュ。SYNC_DESIGN D11/D14）
			// 受信/送信時の生 RFC822 からのみ計算できるためバックフィルしない（''＝レガシー行として自然キー統合対象）。
			// ※Pro 実 DB は CupperStorm 0.1.14.0 の MigrateSyncReadySchema で追加済み（Pro CupperMailDB ミラー不要）。
			if (!ColumnExists(conn, "mails", "origin_hash"))
			{
				using var cmd = conn.CreateCommand();
				cmd.CommandText = @"ALTER TABLE ""mails"" ADD COLUMN ""origin_hash"" TEXT NOT NULL DEFAULT '';";
				cmd.ExecuteNonQuery();
				CpLog.Info("MailDbSchema: mails.origin_hash カラムを追加しました。");
			}

			// mail_attributes.origin（属性の由来区分）の撤去。
			// 属性はすべて 1 つの同じ拡張属性という概念であり由来の区分そのものが不要と確定したため
			// （2026-07-31）、導入時（同 07-30）の追加ブロックごと削除方向へ差し替えている。
			// ※列を落とすだけで行は消さないこと。直下の MigrateRemoveStatusAttribute は
			//   mail_attributes.is_system の「存在」を廃止属性の回収対象の目印にしており、同じ方式
			//   （列の有無で行を消す）で書くと、将来 origin を再導入したときに属性行が消える。
			if (ColumnExists(conn, "mail_attributes", "origin"))
			{
				using var cmd = conn.CreateCommand();
				cmd.CommandText = @"ALTER TABLE ""mail_attributes"" DROP COLUMN ""origin"";";
				cmd.ExecuteNonQuery();
				CpLog.Info("MailDbSchema: mail_attributes.origin カラムを削除しました。");
			}

			// 廃止した標準属性「ステータス」の回収（旧版でシードされた既存 DB のみ対象。冪等）。
			MigrateRemoveStatusAttribute(conn);

			// 既存の平文 html_body / text_body を圧縮 BLOB へ移行（容量削減。冪等）。
			// text_body の圧縮は search_text バックフィル（上記）より後に実行する必要がある
			// （バックフィルは text_body を SQL から平文参照するため）。
			MigrateBodyColumnCompression(conn, "html_body");
			MigrateBodyColumnCompression(conn, "text_body");

			// 既存の base64 添付を BLOB（テキスト系のみ deflate）へ移行（容量削減。冪等）。
			MigrateAttachmentCompression(conn);

			// 旧形式の IMAP UID を新形式へ変換し、二重保存された行を統合する（冪等）。
			// account_type 列が無い最初期の DB には IMAP の行が存在し得ないため対象外。
			if (ColumnExists(conn, "mails", "account_type"))
				ImapUidMigration.Run(conn);

			// 同期準備スキーマ（共有テーブルの updated_at / sync_uid / touch トリガ）を圧縮移行より後に追加する。
			// ノード間同期（LWW）用。共有スキーマの正本は本 OSS。Pro CupperMailDB.MigrateSyncReadySchema と
			// 定義一致（contacts は Pro 単独テーブルのため OSS からは除外）。冪等。
			// 順序が重要：タッチトリガは「updated_at を明示更新しない UPDATE」で現在時刻を書く。
			// 圧縮移行の UPDATE は updated_at に触れないため、トリガが先に存在すると
			// 内部都合の書き換え（圧縮）だけで全メールの updated_at が「今」に化けてしまう。
			MigrateSyncReadySchema(conn);

			// 全文検索（FTS5）の用意
			EnsureFullTextSearch(conn);
		}

		/// <summary>
		/// ノード間同期（LWW＝最終更新勝ち）に備えた共有テーブルのスキーマを先行追加する。
		/// 追加対象：
		/// <list type="bullet">
		///   <item><description>各共有テーブルの <c>updated_at</c>＋タッチトリガ（アプリが updated_at を
		///   明示更新しない UPDATE のときだけ現在時刻を書く＝同期取込では発火しない）。</description></item>
		///   <item><description><c>folders.sync_uid</c> / <c>mail_attributes.sync_uid</c>（ノード間で安定な
		///   128bit ランダム hex。未設定行のみ冪等バックフィル）。</description></item>
		/// </list>
		/// <c>mails.origin_hash</c> は <see cref="MigrateSchema"/> で追加済みのため、ここでは扱わない。
		/// <c>contacts</c> は Pro 単独テーブルのため対象外（Pro CupperMailDB 側に残す）。冪等。
		/// </summary>
		private static void MigrateSyncReadySchema(SqliteConnection conn)
		{
			void Exec(string sql)
			{
				using var cmd = conn.CreateCommand();
				cmd.CommandText = sql;
				cmd.ExecuteNonQuery();
			}
			void AddColumn(string table, string column, string decl)
			{
				if (ColumnExists(conn, table, column)) return;
				Exec($@"ALTER TABLE ""{table}"" ADD COLUMN ""{column}"" {decl};");
				CpLog.Info($"MailDbSchema: {table}.{column} カラムを追加しました（同期準備）。");
			}

			try
			{
				// LWW 用の最終更新時刻（共有テーブル）。origin_hash は MigrateSchema で追加済み。
				AddColumn("mails", "updated_at", "INTEGER NOT NULL DEFAULT 0");
				AddColumn("accounts", "updated_at", "INTEGER NOT NULL DEFAULT 0");
				AddColumn("folders", "updated_at", "INTEGER NOT NULL DEFAULT 0");
				AddColumn("folder_rules", "updated_at", "INTEGER NOT NULL DEFAULT 0");
				AddColumn("mail_attributes", "updated_at", "INTEGER NOT NULL DEFAULT 0");
				AddColumn("mail_attribute_values", "updated_at", "INTEGER NOT NULL DEFAULT 0");

				// ノード間で安定なID。未設定行のみバックフィル（冪等）。contacts は除外。
				AddColumn("folders", "sync_uid", "TEXT NOT NULL DEFAULT ''");
				AddColumn("mail_attributes", "sync_uid", "TEXT NOT NULL DEFAULT ''");
				Exec(@"UPDATE ""folders"" SET ""sync_uid"" = lower(hex(randomblob(16))) WHERE ""sync_uid"" = '';");
				Exec(@"UPDATE ""mail_attributes"" SET ""sync_uid"" = lower(hex(randomblob(16))) WHERE ""sync_uid"" = '';");

				// タッチトリガ（単一PK "ID" のテーブル）。SQLite は既定で再帰トリガ無効＝内側の UPDATE では再発火しない。
				foreach (var table in new[] { "mails", "accounts", "folders", "folder_rules", "mail_attributes" })
				{
					Exec($@"
CREATE TRIGGER IF NOT EXISTS ""{table}_touch"" AFTER UPDATE ON ""{table}""
WHEN new.""updated_at"" = old.""updated_at""
BEGIN
    UPDATE ""{table}"" SET ""updated_at"" = strftime('%s','now') WHERE ""ID"" = new.""ID"";
END;");
				}
				// mail_attribute_values は複合PK（mail_id, attribute_id）
				Exec(@"
CREATE TRIGGER IF NOT EXISTS ""mail_attribute_values_touch"" AFTER UPDATE ON ""mail_attribute_values""
WHEN new.""updated_at"" = old.""updated_at""
BEGIN
    UPDATE ""mail_attribute_values"" SET ""updated_at"" = strftime('%s','now')
    WHERE ""mail_id"" = new.""mail_id"" AND ""attribute_id"" = new.""attribute_id"";
END;");
			}
			catch (Exception ex)
			{
				CpLog.Warn($"MailDbSchema: 同期準備スキーマの追加に失敗しました: {ex.Message}");
			}
		}

		/// <summary>
		/// 廃止した標準属性「ステータス」（旧 <c>mail_attributes.is_system=1</c>）を既存 DB から回収する。
		/// 回収対象は属性定義・その付与値（<c>mail_attribute_values</c>）・標準ビュー「後で対応」「対応済み」
		/// （条件が <c>attr:&lt;id&gt;</c> のシステムビュー）とそのルール。
		/// 標準ビュー配下にユーザーが作ったビューは削除せず、トップレベル（<c>parent_id=0</c>）へ付け替える。
		/// <c>is_system</c> 列が無い DB（新規作成分）では何もしない。冪等。
		/// ※Pro CupperMailDB ミラー不要（撤去を進めた 2026-07-29 の時点で Pro 側は対応済みと記録されている。
		/// 　`.local\TODO.md`「基盤・整理」参照）。同ファイルの他マイグレーションと記載を揃えるために追記した
		/// 　（2026-08-07。Pro 側実装の定義一致は本タスクでは未確認）。
		/// </summary>
		private static void MigrateRemoveStatusAttribute(SqliteConnection conn)
		{
			try
			{
				if (!TableExists(conn, "mail_attributes")) return;
				if (!ColumnExists(conn, "mail_attributes", "is_system")) return;

				long attributeId;
				using (var cmd = conn.CreateCommand())
				{
					cmd.CommandText = @"SELECT ""ID"" FROM ""mail_attributes"" WHERE ""is_system"" = 1 AND ""name"" = 'ステータス' LIMIT 1;";
					var found = cmd.ExecuteScalar();
					attributeId = found == null || found is DBNull ? 0L : Convert.ToInt64(found);
				}
				if (attributeId <= 0) return;

				// 回収対象の標準ビュー（条件に attr:<id> を持つシステムビュー）を先に特定する。
				var viewIds = new System.Collections.Generic.List<long>();
				using (var sel = conn.CreateCommand())
				{
					sel.CommandText = @"
SELECT f.""ID"" FROM ""folders"" f
WHERE f.""is_system"" = 1 AND f.""folder_type"" = 'view'
  AND EXISTS (SELECT 1 FROM ""folder_rules"" r WHERE r.""folder_id"" = f.""ID"" AND r.""field"" = @field);";
					var pf = sel.CreateParameter(); pf.ParameterName = "@field"; pf.Value = $"attr:{attributeId}"; sel.Parameters.Add(pf);
					using var r = sel.ExecuteReader();
					while (r.Read()) viewIds.Add(r.GetInt64(0));
				}

				int values;
				using (var tx = conn.BeginTransaction())
				{
					int Exec(string sql)
					{
						using var cmd = conn.CreateCommand();
						cmd.Transaction = tx;
						cmd.CommandText = sql;
						var pa = cmd.CreateParameter(); pa.ParameterName = "@attr_id"; pa.Value = attributeId; cmd.Parameters.Add(pa);
						return cmd.ExecuteNonQuery();
					}

					if (viewIds.Count > 0)
					{
						var ids = string.Join(",", viewIds);
						// 標準ビュー配下のユーザービューは削除せずトップレベルへ付け替える（ユーザーの資産を消さない）。
						Exec($@"UPDATE ""folders"" SET ""parent_id"" = 0 WHERE ""parent_id"" IN ({ids});");
						Exec($@"DELETE FROM ""folder_rules"" WHERE ""folder_id"" IN ({ids});");
						Exec($@"DELETE FROM ""folders"" WHERE ""ID"" IN ({ids});");
					}

					values = Exec(@"DELETE FROM ""mail_attribute_values"" WHERE ""attribute_id"" = @attr_id;");
					Exec(@"DELETE FROM ""mail_attributes"" WHERE ""ID"" = @attr_id;");

					tx.Commit();
				}

				CpLog.Info($"MailDbSchema: 廃止した標準属性「ステータス」を回収しました（付与値 {values} 件 / 標準ビュー {viewIds.Count} 件）。");
			}
			catch (Exception ex)
			{
				CpLog.Warn($"MailDbSchema: 廃止した標準属性「ステータス」の回収に失敗しました: {ex.Message}");
			}
		}

		/// <summary>
		/// 既存の base64 添付（<c>attachments.base64_content</c> の TEXT）を、生バイト BLOB
		/// （テキスト系 content_type のみ deflate 圧縮）へ移行する（容量削減）。base64 は生バイトより
		/// 約 33% 大きいため、BLOB 化だけで確実に縮む。<c>typeof='text'</c> の行のみ対象で冪等。
		/// 読み出しは <see cref="BodyCodec"/> と同様に <c>AttachmentCodec</c> が base64 へ透過復元する。
		/// 実ディスクの回収は <c>VACUUM</c>（<c>cupper db vacuum</c>）。
		/// </summary>
		private static void MigrateAttachmentCompression(SqliteConnection conn)
		{
			try
			{
				if (!TableExists(conn, "attachments")) return;
				if (!ColumnExists(conn, "attachments", "base64_content")) return;

				// 添付は 1 件が大きめなので本文よりバッチを小さくしてメモリ/WAL を抑える。
				const int batchSize = 100;
				long lastId = 0;
				int total = 0;

				while (true)
				{
					var batch = new System.Collections.Generic.List<(long Id, string B64, string Ct)>(batchSize);
					using (var sel = conn.CreateCommand())
					{
						sel.CommandText = @"SELECT ""ID"", ""base64_content"", ""content_type"" FROM ""attachments""
WHERE ""ID"" > @lastId AND typeof(""base64_content"") = 'text' AND ""base64_content"" <> ''
ORDER BY ""ID"" LIMIT @batch;";
						var pl = sel.CreateParameter(); pl.ParameterName = "@lastId"; pl.Value = lastId; sel.Parameters.Add(pl);
						var pn = sel.CreateParameter(); pn.ParameterName = "@batch"; pn.Value = batchSize; sel.Parameters.Add(pn);
						using var r = sel.ExecuteReader();
						while (r.Read())
							batch.Add((r.GetInt64(0),
								r.IsDBNull(1) ? string.Empty : r.GetString(1),
								r.IsDBNull(2) ? string.Empty : r.GetString(2)));
					}
					if (batch.Count == 0) break;

					using (var tx = conn.BeginTransaction())
					{
						foreach (var (id, b64, ct) in batch)
						{
							// 圧縮有無に関わらずカーソルを前進させる（無限ループ防止）。
							lastId = id;

							var encoded = AttachmentCodec.Encode(b64, ct);
							// 不正 base64 等で string のまま返った場合は書き換え不要（TEXT のまま）。
							if (encoded is not byte[]) continue;

							using var u = conn.CreateCommand();
							u.Transaction = tx;
							u.CommandText = @"UPDATE ""attachments"" SET ""base64_content"" = @b WHERE ""ID"" = @id;";
							var pb = u.CreateParameter(); pb.ParameterName = "@b"; pb.Value = encoded; u.Parameters.Add(pb);
							var pi = u.CreateParameter(); pi.ParameterName = "@id"; pi.Value = id; u.Parameters.Add(pi);
							u.ExecuteNonQuery();
							total++;
						}
						tx.Commit();
					}
				}

				if (total > 0)
					CpLog.Info($"MailDbSchema: 添付 {total} 件を BLOB 化/圧縮しました（実ディスク回収は VACUUM）。");
			}
			catch (Exception ex)
			{
				CpLog.Warn($"MailDbSchema: 添付圧縮移行に失敗しました: {ex.Message}");
			}
		}

		/// <summary>
		/// 既存の平文本文カラム（<c>html_body</c> / <c>text_body</c>・TEXT）を deflate 圧縮した BLOB へ
		/// 移行する（容量削減）。本文は検索（FTS / LIKE）が正規化済み <c>search_text</c> を索引するため、
		/// カラム自体を圧縮しても検索へ影響しない。<c>typeof(&lt;col&gt;)='text'</c> の行だけを対象にするため、
		/// 再実行しても圧縮済み（BLOB）はスキップされる（冪等）。読み出しは <see cref="BodyCodec"/> が
		/// 平文/圧縮の双方を透過的に扱う。
		/// 注意：圧縮でページは解放されるが SQLite はファイルを自動縮小しない。実ディスクの回収は
		/// <c>VACUUM</c>（<c>cupper db vacuum</c>）で行う。
		/// </summary>
		/// <param name="column">対象カラム名。内部定数のみ（<c>html_body</c> / <c>text_body</c>）。外部入力は渡さない。</param>
		private static void MigrateBodyColumnCompression(SqliteConnection conn, string column)
		{
			try
			{
				// カラムが未作成の極初期スキーマでは何もしない。
				if (!ColumnExists(conn, "mails", column)) return;

				// ID カーソルで一定件数ずつ処理する。全件をメモリに載せず、各バッチを独立トランザクションで
				// commit するため、大規模 DB（数十万件・大容量本文）でも WAL 肥大・ロック時間を抑えられる。
				// 閾値（BodyCodec の最小長 64 文字）未満は対象外。圧縮後は typeof='blob' となり再選択されない。
				const int batchSize = 200;
				long lastId = 0;
				int total = 0;

				while (true)
				{
					var batch = new System.Collections.Generic.List<(long Id, string Text)>(batchSize);
					using (var sel = conn.CreateCommand())
					{
						sel.CommandText = $@"SELECT ""ID"", ""{column}"" FROM ""mails""
WHERE ""ID"" > @lastId AND typeof(""{column}"") = 'text' AND length(""{column}"") >= 64
ORDER BY ""ID"" LIMIT @batch;";
						var pl = sel.CreateParameter(); pl.ParameterName = "@lastId"; pl.Value = lastId; sel.Parameters.Add(pl);
						var pn = sel.CreateParameter(); pn.ParameterName = "@batch"; pn.Value = batchSize; sel.Parameters.Add(pn);
						using var r = sel.ExecuteReader();
						while (r.Read())
							batch.Add((r.GetInt64(0), r.IsDBNull(1) ? string.Empty : r.GetString(1)));
					}
					if (batch.Count == 0) break;

					using (var tx = conn.BeginTransaction())
					{
						foreach (var (id, text) in batch)
						{
							// 圧縮有無に関わらずカーソルを前進させ、確実に進捗させる（無限ループ防止）。
							lastId = id;

							var encoded = BodyCodec.Encode(text);
							// 閾値未満で圧縮されず string のまま返った場合は書き換え不要（TEXT のまま）。
							if (encoded is not byte[]) continue;

							using var u = conn.CreateCommand();
							u.Transaction = tx;
							u.CommandText = $@"UPDATE ""mails"" SET ""{column}"" = @b WHERE ""ID"" = @id;";
							var pb = u.CreateParameter(); pb.ParameterName = "@b"; pb.Value = encoded; u.Parameters.Add(pb);
							var pi = u.CreateParameter(); pi.ParameterName = "@id"; pi.Value = id; u.Parameters.Add(pi);
							u.ExecuteNonQuery();
							total++;
						}
						tx.Commit();
					}
				}

				if (total > 0)
					CpLog.Info($"MailDbSchema: {column} を {total} 件圧縮しました（実ディスク回収は VACUUM）。");
			}
			catch (Exception ex)
			{
				CpLog.Warn($"MailDbSchema: {column} 圧縮移行に失敗しました: {ex.Message}");
			}
		}

		/// <summary>
		/// search_text が未投入（空）の行に、件名・差出人・宛先・本文から正規化テキストを生成して投入する。
		/// 正規化は C# の <see cref="SearchTextNormalizer"/> に揃える（この接続限定で SQLite ユーザー関数として登録）。
		/// </summary>
		private static void BackfillSearchText(SqliteConnection conn)
		{
			try
			{
				conn.CreateFunction<string?, string?, string?, string?, string?>(
					"cup_buildsearch",
					(subject, from, to, body) => SearchTextNormalizer.BuildSearchText(subject, from, to, body),
					isDeterministic: true);

				using var cmd = conn.CreateCommand();
				// text_body が圧縮 BLOB の行は cup_buildsearch（string 引数）に渡せないため除外する。
				// 通常この分岐は search_text 未投入の旧レコード（text_body は平文）だけに当たる（防御的ガード）。
				cmd.CommandText = @"
UPDATE ""mails""
SET ""search_text"" = cup_buildsearch(""subject"", ""mail_from"", ""mail_to"", ""text_body"")
WHERE (""search_text"" IS NULL OR ""search_text"" = '') AND typeof(""text_body"") IN ('text', 'null');";
				var n = cmd.ExecuteNonQuery();
				if (n > 0) CpLog.Info($"MailDbSchema: search_text を {n} 件バックフィルしました。");
			}
			catch (Exception ex)
			{
				CpLog.Warn($"MailDbSchema: search_text のバックフィルに失敗しました: {ex.Message}");
			}
		}

		/// <summary>
		/// 全文検索用の FTS5 仮想テーブル（message_fts）を用意する。
		/// mails を外部コンテンツとして参照し、トリガで自動同期する。日本語に対応するため
		/// trigram トークナイザを使用（部分一致・CJK 可）。既存分は作成時にバックフィルする。
		/// FTS5/trigram が利用できない環境では警告を出して検索無効のまま継続する。
		/// </summary>
		private static void EnsureFullTextSearch(SqliteConnection conn)
		{
			// 既に新スキーマ（search_text 単一列）が存在するなら何もしない。
			if (TableExists(conn, "message_fts") && ColumnExists(conn, "message_fts", "search_text"))
				return;

			try
			{
				// DROP〜バックフィルまでを 1 トランザクションで行う。途中でプロセスが落ちると
				// 「空の message_fts だけが残り、ガード条件（テーブル存在のみ判定）に阻まれて
				// 二度とバックフィルされない」状態が恒久化するため（過去メールだけ検索不能になる）。
				using var tx = conn.BeginTransaction();
				void Exec(string sql)
				{
					using var cmd = conn.CreateCommand();
					cmd.Transaction = tx;
					cmd.CommandText = sql;
					cmd.ExecuteNonQuery();
				}

				// 旧スキーマ（subject/mail_from/mail_to/body の4列）が残っていれば作り直す。
				Exec(@"DROP TRIGGER IF EXISTS ""mails_fts_ai"";");
				Exec(@"DROP TRIGGER IF EXISTS ""mails_fts_ad"";");
				Exec(@"DROP TRIGGER IF EXISTS ""mails_fts_au"";");
				Exec(@"DROP TABLE IF EXISTS ""message_fts"";");

				// 正規化済みテキスト（mails.search_text）を索引する外部コンテンツ FTS。
				Exec(@"
CREATE VIRTUAL TABLE ""message_fts"" USING fts5(
    search_text,
    content='mails', content_rowid='ID',
    tokenize='trigram'
);");

				// トリガは search_text を写すだけ（正規化は C# 書き込み時に完了済み）。
				Exec(@"
CREATE TRIGGER ""mails_fts_ai"" AFTER INSERT ON ""mails"" BEGIN
    INSERT INTO ""message_fts""(rowid, search_text)
    VALUES (new.""ID"", new.""search_text"");
END;");

				Exec(@"
CREATE TRIGGER ""mails_fts_ad"" AFTER DELETE ON ""mails"" BEGIN
    INSERT INTO ""message_fts""(""message_fts"", rowid, search_text)
    VALUES ('delete', old.""ID"", old.""search_text"");
END;");

				Exec(@"
CREATE TRIGGER ""mails_fts_au"" AFTER UPDATE ON ""mails"" BEGIN
    INSERT INTO ""message_fts""(""message_fts"", rowid, search_text)
    VALUES ('delete', old.""ID"", old.""search_text"");
    INSERT INTO ""message_fts""(rowid, search_text)
    VALUES (new.""ID"", new.""search_text"");
END;");

				// 既存メールをバックフィル（search_text は MigrateSchema で投入済み）
				Exec(@"
INSERT INTO ""message_fts""(rowid, search_text)
SELECT ""ID"", ""search_text"" FROM ""mails"";");

				tx.Commit();
				CpLog.Info("MailDbSchema: 全文検索（message_fts / FTS5 trigram・正規化インデックス）を作成しました。");
			}
			catch (Exception ex)
			{
				CpLog.Warn($"MailDbSchema: 全文検索（FTS5）の用意に失敗しました（検索は無効）: {ex.Message}");
			}
		}

		/// <summary>指定したテーブル/仮想テーブルが存在するかを返す。</summary>
		private static bool TableExists(SqliteConnection conn, string table)
		{
			using var cmd = conn.CreateCommand();
			cmd.CommandText = @"SELECT 1 FROM sqlite_master WHERE type IN ('table','virtual') AND name = @n LIMIT 1;";
			var p = cmd.CreateParameter();
			p.ParameterName = "@n";
			p.Value = table;
			cmd.Parameters.Add(p);
			using var reader = cmd.ExecuteReader();
			return reader.Read();
		}

		/// <summary>
		/// 指定したテーブルにカラムが存在するかを返す。
		/// </summary>
		private static bool ColumnExists(SqliteConnection conn, string table, string column)
		{
			using var cmd = conn.CreateCommand();
			cmd.CommandText = $@"PRAGMA table_info(""{table}"");";
			using var reader = cmd.ExecuteReader();
			while (reader.Read())
			{
				// PRAGMA table_info の 2列目 (name) を確認する
				if (string.Equals(reader.GetString(1), column, StringComparison.OrdinalIgnoreCase))
					return true;
			}
			return false;
		}

		// ===== スキーマ定義 =====

		private const string SchemaSQL = @"
CREATE TABLE IF NOT EXISTS ""accounts"" (
    ""ID""           INTEGER NOT NULL,
    ""account_type"" TEXT    NOT NULL,
    ""account_name"" TEXT    NOT NULL,
    ""mail_address"" TEXT    NOT NULL UNIQUE,
    ""password""     TEXT    NOT NULL,
    ""pop3_host""    TEXT    NOT NULL DEFAULT '',
    ""pop3_port""    INTEGER NOT NULL DEFAULT 0,
    ""pop3_ssl""     TEXT    NOT NULL DEFAULT 'None',
    ""imap_host""    TEXT    NOT NULL DEFAULT '',
    ""imap_port""    INTEGER NOT NULL DEFAULT 0,
    ""imap_ssl""     TEXT    NOT NULL DEFAULT 'None',
    ""smtp_host""    TEXT    NOT NULL DEFAULT '',
    ""smtp_port""    INTEGER NOT NULL DEFAULT 0,
    ""smtp_ssl""     TEXT    NOT NULL DEFAULT 'None',
    ""sort_order""   INTEGER NOT NULL DEFAULT 0,
    PRIMARY KEY(""ID"" AUTOINCREMENT)
);

CREATE TABLE IF NOT EXISTS ""account_options"" (
    ""ID""                INTEGER NOT NULL,
    ""account_id""        INTEGER NOT NULL,
    ""saving_option""     INTEGER NOT NULL DEFAULT 0,
    ""mail_saving_days""  INTEGER NOT NULL DEFAULT 7,
    ""mail_saving_mails"" INTEGER NOT NULL DEFAULT 100,
    ""mail_format""       TEXT    NOT NULL DEFAULT '',
    ""signature""         TEXT    NOT NULL DEFAULT '',
    ""view_format""       TEXT    NOT NULL DEFAULT 'text',
    ""detail_header_fields"" TEXT  NOT NULL DEFAULT 'subject,from,to,date',
    ""list_columns""       TEXT    NOT NULL DEFAULT 'starred,subject,from,to,date',
    ""junk_retention_days"" INTEGER NOT NULL DEFAULT 0,
    PRIMARY KEY(""ID"" AUTOINCREMENT)
);

-- 外部コンテンツ（画像等）の読み込みをユーザーが許可したドメイン（グローバル共通）
CREATE TABLE IF NOT EXISTS ""allowed_domains"" (
    ""domain""     TEXT    NOT NULL,
    ""allowed_at"" INTEGER NOT NULL DEFAULT 0,
    PRIMARY KEY(""domain"")
);

CREATE TABLE IF NOT EXISTS ""mails"" (
    ""ID""                 INTEGER NOT NULL,
    ""account_type""       TEXT    NOT NULL DEFAULT '',
    ""account_id""         INTEGER NOT NULL DEFAULT 0,
    ""headers""            TEXT    NOT NULL DEFAULT '',
    ""mail_from""          TEXT    NOT NULL DEFAULT '',
    ""mail_to""            TEXT    NOT NULL DEFAULT '',
    ""mail_cc""            TEXT    NOT NULL DEFAULT '',
    ""subject""            TEXT    NOT NULL DEFAULT '',
    ""text_body""          TEXT    NOT NULL DEFAULT '',
    ""html_body""          TEXT    NOT NULL DEFAULT '',
    ""sent_date_text""     TEXT    NOT NULL DEFAULT '',
    ""sent_date_tick""     INTEGER NOT NULL DEFAULT 0,
    ""received_date_text"" TEXT    NOT NULL DEFAULT '',
    ""received_date_tick"" INTEGER NOT NULL DEFAULT 0,
    ""message_id""         TEXT    NOT NULL DEFAULT '',
    ""pop3_uid""           TEXT    NOT NULL DEFAULT '',
    ""body_fetched""       INTEGER NOT NULL DEFAULT 0,
    ""is_read""            INTEGER NOT NULL DEFAULT 0,
    ""is_starred""         INTEGER NOT NULL DEFAULT 0,
    ""is_deleted""         INTEGER NOT NULL DEFAULT 0,
    ""is_sent""            INTEGER NOT NULL DEFAULT 0,
    ""is_draft""           INTEGER NOT NULL DEFAULT 0,
    ""spam_status""        INTEGER NOT NULL DEFAULT 0,
    PRIMARY KEY(""ID"" AUTOINCREMENT)
);

-- アカウントのフォルダ階層（システムフォルダ＝受信トレイ/送信済み/ごみ箱、将来はユーザーのビューフォルダ）。
-- parent_id=0 はアカウント直下。folder_type: inbox/sent/trash/view。is_system=1 は削除不可のシステムフォルダ。
CREATE TABLE IF NOT EXISTS ""folders"" (
    ""ID""          INTEGER NOT NULL,
    ""account_id""  INTEGER NOT NULL,
    ""parent_id""   INTEGER NOT NULL DEFAULT 0,
    ""folder_type"" TEXT    NOT NULL DEFAULT 'view',
    ""name""        TEXT    NOT NULL DEFAULT '',
    ""sort_order""  INTEGER NOT NULL DEFAULT 0,
    ""is_system""   INTEGER NOT NULL DEFAULT 1,
    ""created_at""  INTEGER NOT NULL DEFAULT 0,
    PRIMARY KEY(""ID"" AUTOINCREMENT)
);
CREATE INDEX IF NOT EXISTS ""idx_folders_account""
    ON ""folders"" (""account_id"", ""sort_order"");
CREATE INDEX IF NOT EXISTS ""idx_folders_parent""
    ON ""folders"" (""account_id"", ""parent_id"");

-- ビューフォルダ（folder_type='view'）の絞り込み条件。1フォルダに複数ルール（conj で結合）。
CREATE TABLE IF NOT EXISTS ""folder_rules"" (
    ""ID""          INTEGER NOT NULL,
    ""folder_id""   INTEGER NOT NULL,
    ""field""       TEXT    NOT NULL DEFAULT '',
    ""operator""    TEXT    NOT NULL DEFAULT '=',
    ""value""       TEXT    NOT NULL DEFAULT '',
    ""conj""        TEXT    NOT NULL DEFAULT 'AND',
    ""sort_order""  INTEGER NOT NULL DEFAULT 0,
    PRIMARY KEY(""ID"" AUTOINCREMENT)
);
CREATE INDEX IF NOT EXISTS ""idx_folder_rules_folder""
    ON ""folder_rules"" (""folder_id"", ""sort_order"");

-- 属性（カスタムフィールド）の定義。type: int/enum/bool/date/decimal/text。enum は options に選択肢。
CREATE TABLE IF NOT EXISTS ""mail_attributes"" (
    ""ID""          INTEGER NOT NULL,
    ""name""        TEXT    NOT NULL DEFAULT '',
    ""type""        TEXT    NOT NULL DEFAULT 'text',
    ""options""     TEXT    NOT NULL DEFAULT '',
    ""sort_order""  INTEGER NOT NULL DEFAULT 0,
    ""created_at""  INTEGER NOT NULL DEFAULT 0,
    PRIMARY KEY(""ID"" AUTOINCREMENT)
);

-- メールへの拡張属性の値（EAV）。value は TEXT 保持・型に応じて比較側で CAST。
CREATE TABLE IF NOT EXISTS ""mail_attribute_values"" (
    ""mail_id""      INTEGER NOT NULL,
    ""attribute_id"" INTEGER NOT NULL,
    ""value""        TEXT    NOT NULL DEFAULT '',
    PRIMARY KEY(""mail_id"", ""attribute_id"")
);
CREATE INDEX IF NOT EXISTS ""idx_mail_attr_values_attr""
    ON ""mail_attribute_values"" (""attribute_id"", ""value"");

-- ヘッダ由来の“長い尻尾”プロパティ（In-Reply-To/References/X-Priority/List-Id 等）。
-- よく分類に使う項目は mails の列に持ち、稀な項目はここに入れる（列を増やさず拡張）。
CREATE TABLE IF NOT EXISTS ""mail_fields"" (
    ""mail_id"" INTEGER NOT NULL,
    ""name""    TEXT    NOT NULL,
    ""value""   TEXT    NOT NULL DEFAULT '',
    PRIMARY KEY(""mail_id"", ""name"")
);

CREATE TABLE IF NOT EXISTS ""attachments"" (
    ""ID""                INTEGER NOT NULL,
    ""mail_id""           INTEGER NOT NULL,
    ""base64_content""    TEXT    NOT NULL DEFAULT '',
    ""content_type""      TEXT    NOT NULL DEFAULT '',
    ""file_name""         TEXT    NOT NULL DEFAULT '',
    ""file_size""         INTEGER NOT NULL DEFAULT 0,
    ""created_date_text"" TEXT    NOT NULL DEFAULT '',
    ""created_date_tick"" INTEGER NOT NULL DEFAULT 0,
    ""scan_status""       INTEGER NOT NULL DEFAULT 0,
    PRIMARY KEY(""ID"" AUTOINCREMENT)
);

-- 受信サイクルの記録（取り込み件数・状態・エラー）。受信ログ画面で表示する。
CREATE TABLE IF NOT EXISTS ""sync_logs"" (
    ""ID""                INTEGER NOT NULL,
    ""account_id""        INTEGER NOT NULL DEFAULT 0,
    ""account_type""      TEXT    NOT NULL DEFAULT '',
    ""account_name""      TEXT    NOT NULL DEFAULT '',
    ""started_at_tick""   INTEGER NOT NULL DEFAULT 0,
    ""finished_at_tick""  INTEGER NOT NULL DEFAULT 0,
    ""saved_count""       INTEGER NOT NULL DEFAULT 0,
    ""status""            TEXT    NOT NULL DEFAULT '',
    ""message""           TEXT    NOT NULL DEFAULT '',
    PRIMARY KEY(""ID"" AUTOINCREMENT)
);
CREATE INDEX IF NOT EXISTS ""idx_sync_logs_started""
    ON ""sync_logs"" (""started_at_tick"" DESC);

-- 完全削除したメールの識別番号。サーバーに残っている同じメールを、次の受信で取り込み直さないために使う。
-- 件名・本文・宛先は残さない。message_id は、POP3 で pop3_uid が空だったメールに限って残す。
-- sent_date_tick は、サーバー側の保存期限の判定に使う。
CREATE TABLE IF NOT EXISTS ""purged_mails"" (
    ""account_id""     INTEGER NOT NULL,
    ""pop3_uid""       TEXT    NOT NULL DEFAULT '',
    ""message_id""     TEXT    NOT NULL DEFAULT '',
    ""sent_date_tick"" INTEGER NOT NULL DEFAULT 0,
    PRIMARY KEY(""account_id"", ""pop3_uid"", ""message_id"")
);

-- 受信時の重複判定（message_id / account_id+pop3_uid）を高速化する
CREATE INDEX IF NOT EXISTS ""idx_mails_message_id""
    ON ""mails"" (""message_id"");
CREATE INDEX IF NOT EXISTS ""idx_mails_account_uid""
    ON ""mails"" (""account_id"", ""pop3_uid"");
CREATE INDEX IF NOT EXISTS ""idx_attachments_mail_id""
    ON ""attachments"" (""mail_id"");

-- mail_fields の検索高速化（スマートフォルダ/分類用）
CREATE INDEX IF NOT EXISTS ""idx_mail_fields_name_value""
    ON ""mail_fields"" (""name"", ""value"");
";
	}
}
