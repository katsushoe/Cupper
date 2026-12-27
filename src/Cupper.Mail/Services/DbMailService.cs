using Cupper.Mail.Constants;
using Cupper.Data;
using Cupper.Mail.Models;
using Microsoft.Data.Sqlite;
using System.Data.Common;

namespace Cupper.Mail.Services
{
	public class DbMailService : DbServiceBase, IDbMailService
	{
		public DbMailService(ConnectionProvider provider) : base(provider)
		{
		}

		public async Task<long> SaveEmailAsync(OpenedConnection conn, EmailDTO dto, CancellationToken cancellationToken = default)
		{
			// 既存レコードの検索は「同一アカウント内」で行う（account をまたいだ衝突を防ぐ）。
			// 1) pop3_uid があればそれで判定（最も確実）
			// 2) 無ければ message_id で判定。ただし「異なる非空 pop3_uid を持つ別メッセージ」を
			//    message_id だけで同一視（collapse）しない。message_id フォールバックが有効なのは
			//    「受信 DTO の pop3_uid が空」または「一致した既存行の pop3_uid が空」の場合に限る。
			//    ＝ UIDL 欠落/UIDVALIDITY 変更時の再受信で本文を潰さない目的（UpdateAsync の意図）は保つ一方、
			//      同一 Message-ID の重複メッセージは別行として INSERT し、各行が自分の uid を持つことで
			//      次サイクル以降 uid スキップに収束させる（受信スキップと保存判定の識別キー不一致の解消）。
			long existingId = 0;

			if (!string.IsNullOrEmpty(dto.Pop3Uid))
			{
				existingId = await FindIdByAccountUidAsync(conn, dto.AccountID, dto.Pop3Uid, cancellationToken);
			}
			if (existingId == 0 && !string.IsNullOrEmpty(dto.MessageId))
			{
				var (msgRowId, msgRowUid) = await FindIdAndUidByAccountMessageIdAsync(conn, dto.AccountID, dto.MessageId, cancellationToken);
				if (msgRowId != 0 && (string.IsNullOrEmpty(dto.Pop3Uid) || string.IsNullOrEmpty(msgRowUid)))
				{
					existingId = msgRowId;
				}
			}

			if (existingId == 0)
			{
				// 新規作成
				return await InsertAsync(conn, dto, cancellationToken);
			}

			// 既存IDを引き継ぎ、新しく受信した内容（pop3_uid 等）で更新する
			var updated = dto.CloneWithId(existingId);
			await UpdateAsync(conn, updated, cancellationToken);
			return existingId;
		}

		private async Task<long> FindIdByAccountUidAsync(OpenedConnection conn, long accountId, string uid, CancellationToken cancellationToken)
		{
			const string sql = @"SELECT ""ID"" FROM mails WHERE ""account_id"" = @account_id AND ""pop3_uid"" = @uid LIMIT 1;";
			await using var cmd = conn.CreateCommand();
			cmd.CommandText = sql;
			AddParameter(cmd, "@account_id", accountId);
			AddParameter(cmd, "@uid", uid);
			var r = await cmd.ExecuteScalarAsync(cancellationToken);
			return r == null || r == DBNull.Value ? 0 : Convert.ToInt64(r);
		}

		// message_id 一致の既存行の (ID, pop3_uid) を返す（無ければ (0, "")）。
		// pop3_uid は「別メッセージの collapse 防止」判定に使う（SaveEmailAsync 参照）。
		private async Task<(long Id, string Uid)> FindIdAndUidByAccountMessageIdAsync(OpenedConnection conn, long accountId, string messageId, CancellationToken cancellationToken)
		{
			const string sql = @"SELECT ""ID"", ""pop3_uid"" FROM mails WHERE ""account_id"" = @account_id AND ""message_id"" = @message_id LIMIT 1;";
			await using var cmd = conn.CreateCommand();
			cmd.CommandText = sql;
			AddParameter(cmd, "@account_id", accountId);
			AddParameter(cmd, "@message_id", messageId);
			await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
			if (!await reader.ReadAsync(cancellationToken)) return (0, string.Empty);
			var id = reader.IsDBNull(0) ? 0 : reader.GetInt64(0);
			var uid = reader.IsDBNull(1) ? string.Empty : reader.GetString(1);
			return (id, uid);
		}

		public async Task<long> InsertAsync(OpenedConnection conn, EmailDTO dto, CancellationToken cancellationToken = default)
		{
			// カラム名を "" で囲んでエスケープ
			const string sql = @"
INSERT INTO mails
(
    ""account_type"",
    ""account_id"",
    ""headers"",
    ""mail_from"",
    ""mail_to"",
    ""mail_cc"",
    ""subject"",
    ""text_body"",
    ""html_body"",
    ""sent_date_text"",
    ""sent_date_tick"",
    ""received_date_text"",
    ""received_date_tick"",
    ""message_id"",
    ""pop3_uid"",
    ""body_fetched"",
    ""is_read"",
    ""is_starred"",
    ""is_sent"",
    ""is_draft"",
    ""search_text"",
    ""origin_hash""
)
VALUES
(
    @account_type,
    @account_id,
    @headers,
    @mail_from,
    @mail_to,
    @mail_cc,
    @subject,
    @text_body,
    @html_body,
    @sent_date_text,
    @sent_date_tick,
    @received_date_text,
    @received_date_tick,
    @message_id,
    @pop3_uid,
    @body_fetched,
    @is_read,
    @is_starred,
    @is_sent,
    @is_draft,
    @search_text,
    @origin_hash
);
SELECT last_insert_rowid();";

			await using var cmd = conn.CreateCommand();
			cmd.CommandText = sql;

			AddParameter(cmd, "@account_type", dto.AccountType.ToString());
			AddParameter(cmd, "@account_id", dto.AccountID);
			AddParameter(cmd, "@headers", string.Join("\r\n", dto.Headers));
			AddParameter(cmd, "@mail_from", string.Join(",", dto.From));
			AddParameter(cmd, "@mail_to", string.Join(",", dto.To));
			AddParameter(cmd, "@mail_cc", string.Join(",", dto.Cc));
			AddParameter(cmd, "@subject", dto.Subject);
			// text_body / html_body は at-rest 圧縮（BodyCodec）。検索は正規化済み search_text（FTS/LIKE）を
			// 使うため、本文カラム自体は圧縮しても検索へ影響しない。
			AddParameter(cmd, "@text_body", BodyCodec.Encode(dto.TextBody));
			AddParameter(cmd, "@html_body", BodyCodec.Encode(dto.HtmlBody));
			AddParameter(cmd, "@sent_date_text", dto.SentDate.ToString("yyyy-MM-dd HH:mm:ss"));
			AddParameter(cmd, "@sent_date_tick", dto.SentDate.Ticks);
			AddParameter(cmd, "@received_date_text", dto.ReceivedDate.ToString("yyyy-MM-dd HH:mm:ss"));
			AddParameter(cmd, "@received_date_tick", dto.ReceivedDate.Ticks);
			AddParameter(cmd, "@message_id", dto.MessageId);
			AddParameter(cmd, "@pop3_uid", dto.Pop3Uid);
			AddParameter(cmd, "@body_fetched", dto.BodyFetched ? 1 : 0);
			AddParameter(cmd, "@is_read", dto.IsRead ? 1 : 0);
			AddParameter(cmd, "@is_starred", dto.IsStarred ? 1 : 0);
			AddParameter(cmd, "@is_sent", dto.IsSent ? 1 : 0);
			AddParameter(cmd, "@is_draft", dto.IsDraft ? 1 : 0);
			// 全文検索インデックス用の正規化済みテキスト
			AddParameter(cmd, "@search_text", SearchTextNormalizer.BuildSearchText(
				dto.Subject, string.Join(",", dto.From), string.Join(",", dto.To), dto.TextBody));
			// 同期用の正準ハッシュ（生 RFC822 由来。ヘッダのみ取得では空＝本文取得時に UpdateBody で投入）
			AddParameter(cmd, "@origin_hash", dto.OriginHash ?? string.Empty);

			var result = await cmd.ExecuteScalarAsync(cancellationToken);
			return Convert.ToInt64(result);
		}

		public async Task<bool> UpdateAsync(OpenedConnection conn, EmailDTO dto, CancellationToken cancellationToken = default)
		{
			// 本文未取得（ヘッダのみ）の DTO による更新では、取得済みの text_body / html_body /
			// body_fetched を上書きしない。UIDL 欠落や UIDVALIDITY 変更による再受信は
			// ヘッダのみの DTO で既存行に到達するため、無条件上書きだとダウンロード済み本文が
			// 空に戻ってしまう。
			var bodyText = dto.TextBody;
			if (!dto.BodyFetched)
			{
				// search_text は新しいヘッダ＋既存本文で再構築する
				bodyText = await GetTextBodyAsync(conn, dto.ID, cancellationToken);
			}

			string sql = $@"
UPDATE mails
SET
    ""account_type"" = @account_type,
    ""account_id"" = @account_id,
    ""headers"" = @headers,
    ""mail_from"" = @mail_from,
    ""mail_to"" = @mail_to,
    ""mail_cc"" = @mail_cc,
    ""subject"" = @subject,
{(dto.BodyFetched ? @"    ""text_body"" = @text_body,
    ""html_body"" = @html_body,
    ""body_fetched"" = 1,
    ""origin_hash"" = CASE WHEN @origin_hash <> '' THEN @origin_hash ELSE ""origin_hash"" END,
" : string.Empty)}    ""sent_date_text"" = @sent_date_text,
    ""sent_date_tick"" = @sent_date_tick,
    ""received_date_text"" = @received_date_text,
    ""received_date_tick"" = @received_date_tick,
    ""message_id"" = @message_id,
    ""pop3_uid"" = @pop3_uid,
    ""search_text"" = @search_text
WHERE ""ID"" = @id;";

			await using var cmd = conn.CreateCommand();
			cmd.CommandText = sql;

			AddParameter(cmd, "@id", dto.ID);
			AddParameter(cmd, "@account_type", dto.AccountType.ToString());
			AddParameter(cmd, "@account_id", dto.AccountID);
			AddParameter(cmd, "@headers", string.Join("\r\n", dto.Headers));
			AddParameter(cmd, "@mail_from", string.Join(",", dto.From));
			AddParameter(cmd, "@mail_to", string.Join(",", dto.To));
			AddParameter(cmd, "@mail_cc", string.Join(",", dto.Cc));
			AddParameter(cmd, "@subject", dto.Subject);
			if (dto.BodyFetched)
			{
				// text_body / html_body とも at-rest 圧縮（BodyCodec）。
				AddParameter(cmd, "@text_body", BodyCodec.Encode(dto.TextBody));
				AddParameter(cmd, "@html_body", BodyCodec.Encode(dto.HtmlBody));
				// origin_hash は空でない値のみ反映（既存の確定ハッシュを '' で潰さない）
				AddParameter(cmd, "@origin_hash", dto.OriginHash ?? string.Empty);
			}
			AddParameter(cmd, "@sent_date_text", dto.SentDate.ToString("yyyy-MM-dd HH:mm:ss"));
			AddParameter(cmd, "@sent_date_tick", dto.SentDate.Ticks);
			AddParameter(cmd, "@received_date_text", dto.ReceivedDate.ToString("yyyy-MM-dd HH:mm:ss"));
			AddParameter(cmd, "@received_date_tick", dto.ReceivedDate.Ticks);
			AddParameter(cmd, "@message_id", dto.MessageId);
			AddParameter(cmd, "@pop3_uid", dto.Pop3Uid);
			// 全文検索インデックス用の正規化済みテキスト
			AddParameter(cmd, "@search_text", SearchTextNormalizer.BuildSearchText(
				dto.Subject, string.Join(",", dto.From), string.Join(",", dto.To), bodyText));

			var affected = await cmd.ExecuteNonQueryAsync(cancellationToken);
			return affected > 0;
		}

		/// <summary>既存行の text_body を読み出す（ヘッダのみ更新時の search_text 再構築用）。</summary>
		private async Task<string> GetTextBodyAsync(OpenedConnection conn, long id, CancellationToken cancellationToken)
		{
			const string sql = @"SELECT ""text_body"" FROM mails WHERE ""ID"" = @id;";
			await using var cmd = conn.CreateCommand();
			cmd.CommandText = sql;
			AddParameter(cmd, "@id", id);
			var r = await cmd.ExecuteScalarAsync(cancellationToken);
			// text_body は圧縮 BLOB または旧・平文 TEXT。BodyCodec が両方を復元する。
			return BodyCodec.Decode(r);
		}

		public async Task<EmailDTO?> GetByIdAsync(OpenedConnection conn, int id, CancellationToken cancellationToken = default)
		{
			const string sql = @"
SELECT
    ""ID"",
    ""account_type"",
    ""account_id"",
    ""headers"",
    ""mail_from"",
    ""mail_to"",
    ""mail_cc"",
    ""subject"",
    ""text_body"",
    ""html_body"",
    ""sent_date_tick"",
    ""received_date_tick"",
    ""message_id"",
    ""pop3_uid"",
    ""body_fetched"",
    ""is_read"",
    ""is_starred"",
    ""is_draft""
FROM mails
WHERE ""ID"" = @id;";

			await using var cmd = conn.CreateCommand();
			cmd.CommandText = sql;

			AddParameter(cmd, "@id", id);

			await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);

			if (!await reader.ReadAsync(cancellationToken))
				return null;

			return Map(reader);
		}

		public async Task<EmailDTO?> GetByMessageIdAsync(OpenedConnection conn, string messageId, CancellationToken cancellationToken = default)
		{
			const string sql = @"
SELECT
    ""ID"",
    ""account_type"",
    ""account_id"",
    ""headers"",
    ""mail_from"",
    ""mail_to"",
    ""mail_cc"",
    ""subject"",
    ""text_body"",
    ""html_body"",
    ""sent_date_tick"",
    ""received_date_tick"",
    ""message_id"",
    ""pop3_uid"",
    ""body_fetched"",
    ""is_read"",
    ""is_starred"",
    ""is_draft""
FROM mails
WHERE ""message_id"" = @messageId;";

			await using var cmd = conn.CreateCommand();
			cmd.CommandText = sql;

			AddParameter(cmd, "@messageId", messageId);

			await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);

			if (!await reader.ReadAsync(cancellationToken))
				return null;

			return Map(reader);
		}

		public async Task<List<EmailDTO>> GetAllAsync(OpenedConnection conn, CancellationToken cancellationToken = default)
		{
			const string sql = @"
SELECT
    ""ID"",
    ""account_type"",
    ""account_id"",
    ""headers"",
    ""mail_from"",
    ""mail_to"",
    ""mail_cc"",
    ""subject"",
    ""text_body"",
    ""html_body"",
    ""sent_date_tick"",
    ""received_date_tick"",
    ""message_id"",
    ""pop3_uid"",
    ""body_fetched"",
    ""is_read"",
    ""is_starred"",
    ""is_draft""
FROM mails
ORDER BY ""sent_date_tick"" DESC;";

			var list = new List<EmailDTO>();

			await using var cmd = conn.CreateCommand();
			cmd.CommandText = sql;

			await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);

			while (await reader.ReadAsync(cancellationToken))
			{
				list.Add(Map(reader));
			}

			return list;
		}

		/// <summary>
		/// フォルダ種別（inbox/sent/trash/junk/draft）に対応する mails の絞り込み条件を返す。
		/// 受信トレイ＝未削除・未送信・非スパム・非下書き、送信済み＝未削除かつ送信、ごみ箱＝削除済み、
		/// 迷惑メール＝未削除かつスパム（spam_status=2）、下書き＝未削除かつ下書き（is_draft=1）。
		/// 未知の種別は受信トレイ扱い。フォルダ所属は物理移動ではなくフラグでの見え方切替。
		/// </summary>
		internal static string FolderWhere(string folderType) => folderType switch
		{
			FolderTypeNames.Sent  => @"""is_deleted"" = 0 AND ""is_sent"" = 1",
			FolderTypeNames.Trash => @"""is_deleted"" = 1",
			FolderTypeNames.Junk  => @"""is_deleted"" = 0 AND ""spam_status"" = 2",
			FolderTypeNames.Draft => @"""is_deleted"" = 0 AND ""is_draft"" = 1",
			_                     => @"""is_deleted"" = 0 AND ""is_sent"" = 0 AND ""spam_status"" <> 2 AND ""is_draft"" = 0",
		};

		public async Task<List<EmailDTO>> FindByPage(OpenedConnection conn, EnumAccountType accountType, long accountId, long offset, long length, string folderType = FolderTypeNames.Inbox, CancellationToken cancellationToken = default)
		{
			string sql = $@"
SELECT
    ""ID"",
    ""account_type"",
    ""account_id"",
    ""headers"",
    ""mail_from"",
    ""mail_to"",
    ""mail_cc"",
    ""subject"",
    ""text_body"",
    ""html_body"",
    ""sent_date_tick"",
    ""received_date_tick"",
    ""message_id"",
    ""pop3_uid"",
    ""body_fetched"",
    ""is_read"",
    ""is_starred"",
    ""is_draft"",
    (SELECT COUNT(*) FROM attachments a WHERE a.""mail_id"" = mails.""ID"") AS ""attachment_count""
FROM mails
WHERE ""account_type"" = @account_type AND ""account_id"" = @account_id AND {FolderWhere(folderType)}
ORDER BY ""sent_date_tick"" DESC
LIMIT @length OFFSET @offset;";

			var list = new List<EmailDTO>();

			await using var cmd = conn.CreateCommand();
			cmd.CommandText = sql;

			AddParameter(cmd, "@account_type", accountType.ToString());
			AddParameter(cmd, "@account_id", accountId);
			AddParameter(cmd, "@length", length);
			AddParameter(cmd, "@offset", offset);

			await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);

			var ordAttCount = reader.GetOrdinal("attachment_count");
			while (await reader.ReadAsync(cancellationToken))
			{
				var dto = Map(reader);
				var cnt = reader.IsDBNull(ordAttCount) ? 0 : Convert.ToInt32(reader.GetValue(ordAttCount));
				list.Add(dto with { AttachmentCount = cnt });
			}

			return list;
		}

		/// <inheritdoc/>
		public async Task<List<EmailDTO>> FindByViewFolderAsync(OpenedConnection conn, EnumAccountType accountType, long accountId,
			string parentFolderType, ViewFolderQuery query, long offset, long length, CancellationToken cancellationToken = default)
		{
			// 親システムフォルダの範囲（受信トレイ/送信済み/ごみ箱）にビュー条件を AND する。
			string sql = $@"
SELECT {SearchColumns},
    (SELECT COUNT(*) FROM attachments a WHERE a.""mail_id"" = m.""ID"") AS ""attachment_count""
FROM ""mails"" m
WHERE m.""account_type"" = @account_type AND m.""account_id"" = @account_id
  AND ({FolderWhere(parentFolderType)})
  AND ({query.WhereSql})
ORDER BY m.""sent_date_tick"" DESC
LIMIT @length OFFSET @offset;";

			var list = new List<EmailDTO>();
			await using var cmd = conn.CreateCommand();
			cmd.CommandText = sql;

			AddParameter(cmd, "@account_type", accountType.ToString());
			AddParameter(cmd, "@account_id", accountId);
			AddParameter(cmd, "@length", length);
			AddParameter(cmd, "@offset", offset);
			foreach (var (name, value) in query.Parameters)
				AddParameter(cmd, name, value);

			await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
			var ordAttCount = reader.GetOrdinal("attachment_count");
			while (await reader.ReadAsync(cancellationToken))
			{
				var dto = Map(reader);
				var cnt = reader.IsDBNull(ordAttCount) ? 0 : Convert.ToInt32(reader.GetValue(ordAttCount));
				list.Add(dto with { AttachmentCount = cnt });
			}
			return list;
		}

		/// <inheritdoc/>
		public async Task<long> CountByViewFolderAsync(OpenedConnection conn, EnumAccountType accountType, long accountId,
			string parentFolderType, ViewFolderQuery query, CancellationToken cancellationToken = default)
		{
			string sql = $@"
SELECT COUNT(*)
FROM ""mails"" m
WHERE m.""account_type"" = @account_type AND m.""account_id"" = @account_id
  AND ({FolderWhere(parentFolderType)})
  AND ({query.WhereSql});";

			await using var cmd = conn.CreateCommand();
			cmd.CommandText = sql;
			AddParameter(cmd, "@account_type", accountType.ToString());
			AddParameter(cmd, "@account_id", accountId);
			foreach (var (name, value) in query.Parameters)
				AddParameter(cmd, name, value);

			var result = await cmd.ExecuteScalarAsync(cancellationToken);
			return Convert.ToInt64(result);
		}

		/// <summary>
		/// 指定アカウントで本文が未取得（body_fetched=0）のメールのうち、
		/// 一覧表示順（sent_date_tick DESC）で先頭 limit 件の (ID, pop3_uid) を返す。
		/// 一覧の表示範囲を先読みダウンロードする用途で使用する。
		/// </summary>
		public async Task<List<(long Id, string Uid)>> GetUnfetchedTargetsAsync(
			OpenedConnection conn, EnumAccountType accountType, long accountId, int limit, CancellationToken cancellationToken = default)
		{
			const string sql = @"
SELECT ""ID"", ""pop3_uid""
FROM mails
WHERE ""account_type"" = @account_type
  AND ""account_id"" = @account_id
  AND ""body_fetched"" = 0
  AND ""is_deleted"" = 0
  AND ""pop3_uid"" <> ''
ORDER BY ""sent_date_tick"" DESC
LIMIT @limit;";

			var list = new List<(long, string)>();

			await using var cmd = conn.CreateCommand();
			cmd.CommandText = sql;

			AddParameter(cmd, "@account_type", accountType.ToString());
			AddParameter(cmd, "@account_id", accountId);
			AddParameter(cmd, "@limit", limit);

			await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
			while (await reader.ReadAsync(cancellationToken))
			{
				var id = reader.GetInt64(0);
				var uid = reader.IsDBNull(1) ? string.Empty : reader.GetString(1);
				list.Add((id, uid));
			}

			return list;
		}

		public async Task<long> CountAsync(OpenedConnection conn, EnumAccountType accountType, long accountId, CancellationToken cancellationToken = default)
		{
			const string sql = @"
SELECT COUNT(*)
FROM mails
WHERE ""account_type"" = @account_type AND ""account_id"" = @account_id AND ""is_deleted"" = 0;";

			await using var cmd = conn.CreateCommand();
			cmd.CommandText = sql;

			AddParameter(cmd, "@account_type", accountType.ToString());
			AddParameter(cmd, "@account_id", accountId);

			var result = await cmd.ExecuteScalarAsync(cancellationToken);
			return Convert.ToInt64(result);
		}

		// 検索で返す mails の列（Map と一致させる）
		private const string SearchColumns = @"
    m.""ID"", m.""account_type"", m.""account_id"", m.""headers"",
    m.""mail_from"", m.""mail_to"", m.""mail_cc"", m.""subject"",
    m.""text_body"", m.""html_body"", m.""sent_date_tick"", m.""received_date_tick"",
    m.""message_id"", m.""pop3_uid"", m.""body_fetched"", m.""is_read"", m.""is_starred"", m.""is_draft""";

		/// <summary>
		/// 全文検索。subject/from/to/body を対象に、削除済みを除いて返す。
		/// クエリは空白（半角/全角）区切りで複数語に分割し、全語を含むもの（AND 検索）を返す。
		/// 全語が3文字以上なら FTS5（trigram・rank 順、空白＝AND）で検索し、0件なら LIKE 部分一致で
		/// 再検索する（取りこぼし対策＝二段検索）。短い語（2文字以下）を含む場合は
		/// trigram が効かないため最初から LIKE 部分一致（新しい順・各語 AND）にフォールバックする。
		/// </summary>
		public async Task<List<EmailDTO>> SearchAsync(OpenedConnection conn, string query, int limit = 200,
			long? accountId = null, bool? isDeleted = false, CancellationToken cancellationToken = default)
		{
			if (string.IsNullOrWhiteSpace(query)) return new List<EmailDTO>();

			var terms = Tokenize(query);
			if (terms.Count == 0) return new List<EmailDTO>();

			// 全語が3文字以上のときだけ FTS（trigram）が使える。
			if (terms.TrueForAll(t => t.Length >= 3))
			{
				List<EmailDTO> fts;
				try
				{
					fts = await RunFtsSearchAsync(conn, terms, limit, accountId, isDeleted, cancellationToken);
				}
				catch (Exception ex)
				{
					// FTS5 が無効／message_fts 未作成などの場合は LIKE へフォールバック。
					CpLog.Warn($"FTS検索に失敗したため LIKE で再検索します: {ex.Message}");
					fts = new List<EmailDTO>();
				}

				if (fts.Count > 0) return fts;
				// FTS が0件 → LIKE で再検索（取りこぼし対策）
			}

			return await RunLikeSearchAsync(conn, terms, limit, accountId, isDeleted, cancellationToken);
		}

		/// <summary>
		/// 検索の絞り込み条件（アカウント・削除状態）を SQL 断片にして cmd にパラメータを追加する。
		/// isDeleted: null=受信トレイ+ごみ箱の両方 / false=受信トレイのみ / true=ごみ箱のみ。
		/// accountId: 指定時はそのアカウントのみ。
		/// </summary>
		private void AppendSearchFilter(System.Data.Common.DbCommand cmd, long? accountId, bool? isDeleted, System.Text.StringBuilder sql)
		{
			if (isDeleted.HasValue)
			{
				sql.Append(" AND m.\"is_deleted\" = @flt_del");
				AddParameter(cmd, "@flt_del", isDeleted.Value ? 1 : 0);
			}
			if (accountId.HasValue)
			{
				sql.Append(" AND m.\"account_id\" = @flt_acc");
				AddParameter(cmd, "@flt_acc", accountId.Value);
			}
		}

		/// <summary>クエリを空白（半角/全角/タブ/改行）で分割し、空要素を除いた語の一覧を返す。</summary>
		private static List<string> Tokenize(string query)
		{
			var parts = query.Split(
				new[] { ' ', '\t', '　', '\r', '\n' },
				StringSplitOptions.RemoveEmptyEntries);
			return new List<string>(parts);
		}

		/// <summary>FTS5（message_fts / trigram）で検索する。複数語は空白区切り＝AND。</summary>
		private async Task<List<EmailDTO>> RunFtsSearchAsync(OpenedConnection conn, List<string> terms, int limit,
			long? accountId, bool? isDeleted, CancellationToken cancellationToken)
		{
			var list = new List<EmailDTO>();
			await using var cmd = conn.CreateCommand();
			var sql = new System.Text.StringBuilder();
			sql.Append($@"
SELECT {SearchColumns}
FROM ""mails"" m
JOIN ""message_fts"" ON ""message_fts"".rowid = m.""ID""
WHERE ""message_fts"" MATCH @q");
			AppendSearchFilter(cmd, accountId, isDeleted, sql);
			sql.Append(@"
ORDER BY rank
LIMIT @limit;");
			cmd.CommandText = sql.ToString();
			// message_fts は正規化済みテキスト（search_text）を索引しているため、
			// クエリ側も同じ正規化を適用してから各語をフレーズ化し、空白連結＝FTS5 の暗黙 AND。
			var match = string.Join(" ", terms.ConvertAll(t =>
				"\"" + SearchTextNormalizer.Normalize(t).Replace("\"", "\"\"") + "\""));
			AddParameter(cmd, "@q", match);
			AddParameter(cmd, "@limit", limit);

			await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
			while (await reader.ReadAsync(cancellationToken))
			{
				list.Add(Map(reader));
			}
			return list;
		}

		/// <summary>SQLite ユーザー関数 cup_norm（検索用正規化）の登録名。</summary>
		private const string NormalizeFunctionName = "cup_norm";

		/// <summary>
		/// LIKE 部分一致で検索する（新しい順）。複数語は各語を AND 結合する。
		/// 3文字以上の語は正規化済み <c>search_text</c>（subject/from/to/body を連結・正規化＝FTS と
		/// 同じ索引対象）に一致すれば良い。2文字以下の短い語はヘッダ（subject/from/to）のみを対象とする。
		/// text_body は at-rest 圧縮のため直接参照せず、本文の全文一致は search_text 経由で維持する。
		/// 表記ゆれ（全角半角・ひらがな⇄カタカナ・英字大小）はヘッダ側を SQLite ユーザー関数 cup_norm で、
		/// 本文側は生成時に正規化済みの search_text で吸収する。SqliteConnection でない場合はヘッダを
		/// 素の LIKE にフォールバックする。
		/// </summary>
		private async Task<List<EmailDTO>> RunLikeSearchAsync(OpenedConnection conn, List<string> terms, int limit,
			long? accountId, bool? isDeleted, CancellationToken cancellationToken)
		{
			var list = new List<EmailDTO>();

			var normalized = conn.Connection is SqliteConnection;
			if (normalized)
			{
				// 同名で再登録しても問題ない（決定的関数として登録）。
				((SqliteConnection)conn.Connection).CreateFunction<string?, string?>(
					NormalizeFunctionName,
					s => SearchTextNormalizer.Normalize(s),
					isDeterministic: true);
			}

			string Col(string name) => normalized ? $"{NormalizeFunctionName}(m.\"{name}\")" : $"m.\"{name}\"";
			var subject = Col("subject");
			var from = Col("mail_from");
			var to = Col("mail_to");

			await using var cmd = conn.CreateCommand();

			// 各語ごとに「いずれかの列に一致」グループを作り、語同士は AND で結合する。
			var groups = new List<string>(terms.Count);
			for (var i = 0; i < terms.Count; i++)
			{
				var p = "@p" + i;

				// 【#6 負荷制御】2文字以下の短い語は本文の全行スキャンを避け、
				// ヘッダ系（subject/from/to）のみを対象にする（巨大な本文との部分一致は重く・ノイズも多い）。
				if (terms[i].Length < 3)
				{
					var pattern = normalized ? SearchTextNormalizer.Normalize(terms[i]) : terms[i];

					// 【#7 ガード】正規化後に空になった語（記号のみ等）は LIKE %% で全件一致になるためスキップ。
					if (string.IsNullOrEmpty(pattern)) continue;

					groups.Add($"( {subject} LIKE {p} ESCAPE '\\' OR {from} LIKE {p} ESCAPE '\\' OR {to} LIKE {p} ESCAPE '\\' )");
					AddParameter(cmd, p, "%" + EscapeLike(pattern) + "%");
				}
				else
				{
					// 本文（text_body）は at-rest 圧縮のため直接 LIKE できない。正規化済みの
					// search_text（subject/from/to/body を連結・正規化済み＝FTS と同じ索引対象）に
					// 対して一致させる。これで本文を含む全文の部分一致を圧縮後も維持する。
					var norm = SearchTextNormalizer.Normalize(terms[i]);

					// 【#7 ガード】正規化後に空になった語はスキップ。
					if (string.IsNullOrEmpty(norm)) continue;

					groups.Add($"( m.\"search_text\" LIKE {p} ESCAPE '\\' )");
					AddParameter(cmd, p, "%" + EscapeLike(norm) + "%");
				}
			}

			// 【#7 ガード】有効な語が1つも無ければ（全語が空になった）空の結果を返す。
			if (groups.Count == 0) return list;

			var sql = new System.Text.StringBuilder();
			sql.Append($@"
SELECT {SearchColumns}
FROM ""mails"" m
WHERE 1=1");
			AppendSearchFilter(cmd, accountId, isDeleted, sql);
			sql.Append($@"
  AND {string.Join("\n  AND ", groups)}
ORDER BY m.""sent_date_tick"" DESC
LIMIT @limit;");
			cmd.CommandText = sql.ToString();
			AddParameter(cmd, "@limit", limit);

			await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
			while (await reader.ReadAsync(cancellationToken))
			{
				list.Add(Map(reader));
			}
			return list;
		}

		/// <summary>LIKE 用に %, _, \ をエスケープする（ESCAPE '\' と併用）。</summary>
		private static string EscapeLike(string s)
			=> s.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");

		public async Task<MailCounts> GetCountsAsync(OpenedConnection conn, EnumAccountType accountType, long accountId, CancellationToken cancellationToken = default)
		{
			// 受信トレイ系の集計は送信済み(is_sent=1)・スパム(spam_status=2)・下書き(is_draft=1)を除外する。
			// 送信済み・ごみ箱・迷惑メール・下書きは別に数える。
			const string sql = @"
SELECT
    SUM(CASE WHEN ""is_deleted"" = 0 AND ""is_sent"" = 0 AND ""spam_status"" <> 2 AND ""is_draft"" = 0 THEN 1 ELSE 0 END) AS total,
    SUM(CASE WHEN ""is_deleted"" = 0 AND ""is_sent"" = 0 AND ""spam_status"" <> 2 AND ""is_draft"" = 0 AND ""is_read""    = 0 THEN 1 ELSE 0 END) AS unread,
    SUM(CASE WHEN ""is_deleted"" = 0 AND ""is_sent"" = 0 AND ""spam_status"" <> 2 AND ""is_draft"" = 0 AND ""is_starred"" = 1 THEN 1 ELSE 0 END) AS starred,
    SUM(CASE WHEN ""is_deleted"" = 1 THEN 1 ELSE 0 END) AS trash,
    SUM(CASE WHEN ""is_deleted"" = 0 AND ""is_sent"" = 1 THEN 1 ELSE 0 END) AS sent,
    SUM(CASE WHEN ""is_deleted"" = 0 AND ""spam_status"" = 2 THEN 1 ELSE 0 END) AS junk,
    SUM(CASE WHEN ""is_deleted"" = 0 AND ""is_draft"" = 1 THEN 1 ELSE 0 END) AS draft
FROM mails
WHERE ""account_type"" = @account_type AND ""account_id"" = @account_id;";

			await using var cmd = conn.CreateCommand();
			cmd.CommandText = sql;

			AddParameter(cmd, "@account_type", accountType.ToString());
			AddParameter(cmd, "@account_id", accountId);

			await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
			if (await reader.ReadAsync(cancellationToken))
			{
				long ReadOrZero(int i) => reader.IsDBNull(i) ? 0L : Convert.ToInt64(reader.GetValue(i));
				return new MailCounts(ReadOrZero(0), ReadOrZero(1), ReadOrZero(2), ReadOrZero(3), ReadOrZero(4), ReadOrZero(5), ReadOrZero(6));
			}
			return new MailCounts(0, 0, 0, 0, 0, 0, 0);
		}

		public async Task<bool> DeleteAsync(OpenedConnection conn, int id, CancellationToken cancellationToken = default)
		{
			const string sql = @"
DELETE FROM mails
WHERE ""ID"" = @id;";

			await using var cmd = conn.CreateCommand();
			cmd.CommandText = sql;

			AddParameter(cmd, "@id", id);

			var affected = await cmd.ExecuteNonQueryAsync(cancellationToken);
			return affected > 0;
		}

		/// <summary>
		/// 下書き（is_draft=1）を upsert する。<paramref name="draft"/>.ID==0 なら新規 INSERT（採番 ID を返す）、
		/// ID&gt;0 なら既存下書き行を UPDATE（件名/宛先/本文などを丸ごと差し替え・同 ID を返す）。
		/// 本メソッドは mails 行のみを扱う（mail_fields・添付の入れ替えは呼び出し元コマンドが担当する）。
		/// </summary>
		public async Task<long> UpsertDraftAsync(OpenedConnection conn, EmailDTO draft, CancellationToken cancellationToken = default)
		{
			// 新規は通常の INSERT 経路を流用（is_draft は dto から 1 が入る）。
			if (draft.ID == 0)
				return await InsertAsync(conn, draft, cancellationToken);

			// 既存下書きの更新：作成タブの現在値で丸ごと差し替える。
			// message_id / pop3_uid は下書きでは空のまま保持し、フラグは冪等に再設定する。
			const string sql = @"
UPDATE mails
SET
    ""account_type"" = @account_type,
    ""account_id"" = @account_id,
    ""mail_from"" = @mail_from,
    ""mail_to"" = @mail_to,
    ""mail_cc"" = @mail_cc,
    ""subject"" = @subject,
    ""text_body"" = @text_body,
    ""html_body"" = @html_body,
    ""sent_date_text"" = @sent_date_text,
    ""sent_date_tick"" = @sent_date_tick,
    ""received_date_text"" = @received_date_text,
    ""received_date_tick"" = @received_date_tick,
    ""body_fetched"" = 1,
    ""is_read"" = 1,
    ""is_sent"" = 0,
    ""is_draft"" = 1,
    ""search_text"" = @search_text
WHERE ""ID"" = @id;";

			await using var cmd = conn.CreateCommand();
			cmd.CommandText = sql;

			AddParameter(cmd, "@id", draft.ID);
			AddParameter(cmd, "@account_type", draft.AccountType.ToString());
			AddParameter(cmd, "@account_id", draft.AccountID);
			AddParameter(cmd, "@mail_from", string.Join(",", draft.From));
			AddParameter(cmd, "@mail_to", string.Join(",", draft.To));
			AddParameter(cmd, "@mail_cc", string.Join(",", draft.Cc));
			AddParameter(cmd, "@subject", draft.Subject);
			// text_body / html_body とも at-rest 圧縮（BodyCodec）。
			AddParameter(cmd, "@text_body", BodyCodec.Encode(draft.TextBody));
			AddParameter(cmd, "@html_body", BodyCodec.Encode(draft.HtmlBody));
			AddParameter(cmd, "@sent_date_text", draft.SentDate.ToString("yyyy-MM-dd HH:mm:ss"));
			AddParameter(cmd, "@sent_date_tick", draft.SentDate.Ticks);
			AddParameter(cmd, "@received_date_text", draft.ReceivedDate.ToString("yyyy-MM-dd HH:mm:ss"));
			AddParameter(cmd, "@received_date_tick", draft.ReceivedDate.Ticks);
			AddParameter(cmd, "@search_text", SearchTextNormalizer.BuildSearchText(
				draft.Subject, string.Join(",", draft.From), string.Join(",", draft.To), draft.TextBody));

			await cmd.ExecuteNonQueryAsync(cancellationToken);
			return draft.ID;
		}

		private static void AddParameter(DbCommand cmd, string name, object? value)
		{
			var p = cmd.CreateParameter();
			p.ParameterName = name;
			p.Value = value ?? DBNull.Value;
			cmd.Parameters.Add(p);
		}

		private static EmailDTO Map(DbDataReader reader)
		{
			var ordId = reader.GetOrdinal("ID");
			var ordAccountType = reader.GetOrdinal("account_type");
			var ordAccountId = reader.GetOrdinal("account_id");
			var ordHeaders = reader.GetOrdinal("headers");
			var ordFrom = reader.GetOrdinal("mail_from");
			var ordTo = reader.GetOrdinal("mail_to");
			var ordCc = reader.GetOrdinal("mail_cc");
			var ordSubject = reader.GetOrdinal("subject");
			var ordTextBody = reader.GetOrdinal("text_body");
			var ordHtmlBody = reader.GetOrdinal("html_body");
			var ordSentTick = reader.GetOrdinal("sent_date_tick");
			var ordReceivedTick = reader.GetOrdinal("received_date_tick");
			var ordMessageId = reader.GetOrdinal("message_id");
			var ordPop3Uid = reader.GetOrdinal("pop3_uid");
			var ordBodyFetched = reader.GetOrdinal("body_fetched");
			var ordIsRead = reader.GetOrdinal("is_read");
			var ordIsStarred = reader.GetOrdinal("is_starred");
			var ordIsDraft = reader.GetOrdinal("is_draft");
			return new EmailDTO(
				reader.GetInt32(ordId),
				reader.GetString(ordAccountType) switch
				{
					"IMAP" => EnumAccountType.IMAP,
					"POP3" => EnumAccountType.POP3,
					_ => throw new InvalidOperationException($"Unknown account type: {reader.GetString(ordAccountType)}")
				},
				reader.GetInt64(ordAccountId),
				reader.GetString(ordHeaders).Split("\r\n"),
				reader.GetString(ordMessageId),
				reader.GetString(ordFrom).Split(','),
				reader.GetString(ordTo).Split(','),
				reader.IsDBNull(ordCc) ? Enumerable.Empty<string>() : reader.GetString(ordCc).Split(','),
				reader.GetString(ordSubject),
				// text_body / html_body は圧縮 BLOB または旧・平文 TEXT。BodyCodec が両方を透過復元する。
				BodyCodec.Decode(reader.GetValue(ordTextBody)),
				BodyCodec.Decode(reader.GetValue(ordHtmlBody)),
				new DateTime(reader.GetInt64(ordSentTick)),
				new DateTime(reader.GetInt64(ordReceivedTick))
			)
			{
				Pop3Uid = reader.IsDBNull(ordPop3Uid) ? string.Empty : reader.GetString(ordPop3Uid),
				BodyFetched = !reader.IsDBNull(ordBodyFetched) && Convert.ToInt32(reader.GetValue(ordBodyFetched)) != 0,
				IsRead = !reader.IsDBNull(ordIsRead) && Convert.ToInt32(reader.GetValue(ordIsRead)) != 0,
				IsStarred = !reader.IsDBNull(ordIsStarred) && Convert.ToInt32(reader.GetValue(ordIsStarred)) != 0,
				IsDraft = !reader.IsDBNull(ordIsDraft) && Convert.ToInt32(reader.GetValue(ordIsDraft)) != 0
			};
		}

		/// <summary>
		/// 既存メールの本文（text/html）を更新し、取得済みフラグを立てる。
		/// ヘッダー先行同期後、オンデマンドで本文を取得したときに呼ぶ。
		/// <paramref name="originHash"/> は全文取得時に生 RFC822 から計算した同期用ハッシュ
		/// （空文字なら既存値を保持＝上書きしない）。
		/// </summary>
		public async Task<bool> UpdateBodyAsync(OpenedConnection conn, long id, string textBody, string htmlBody, string originHash = "", CancellationToken cancellationToken = default)
		{
			// 本文が変わるので全文検索インデックス（search_text）も再構築する。
			// 件名・差出人・宛先は既存値を読み出し、新しい本文と合わせて正規化する。
			var header = await GetSearchHeaderAsync(conn, id, cancellationToken);
			var searchText = SearchTextNormalizer.BuildSearchText(
				header.Subject, header.From, header.To, textBody);

			const string sql = @"
UPDATE mails
SET ""text_body"" = @text_body,
    ""html_body"" = @html_body,
    ""body_fetched"" = 1,
    ""search_text"" = @search_text,
    ""origin_hash"" = CASE WHEN @origin_hash <> '' THEN @origin_hash ELSE ""origin_hash"" END
WHERE ""ID"" = @id;";

			await using var cmd = conn.CreateCommand();
			cmd.CommandText = sql;
			AddParameter(cmd, "@id", id);
			// text_body / html_body とも at-rest 圧縮（BodyCodec）。
			AddParameter(cmd, "@text_body", BodyCodec.Encode(textBody));
			AddParameter(cmd, "@html_body", BodyCodec.Encode(htmlBody));
			AddParameter(cmd, "@search_text", searchText);
			// 同期用の正準ハッシュ（空なら既存値を保持）
			AddParameter(cmd, "@origin_hash", originHash ?? string.Empty);

			var affected = await cmd.ExecuteNonQueryAsync(cancellationToken);
			return affected > 0;
		}

		/// <summary>search_text 再構築用に件名・差出人・宛先を読み出す。</summary>
		private async Task<(string Subject, string From, string To)> GetSearchHeaderAsync(OpenedConnection conn, long id, CancellationToken cancellationToken)
		{
			const string sql = @"SELECT ""subject"", ""mail_from"", ""mail_to"" FROM mails WHERE ""ID"" = @id;";
			await using var cmd = conn.CreateCommand();
			cmd.CommandText = sql;
			AddParameter(cmd, "@id", id);

			await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
			if (!await reader.ReadAsync(cancellationToken))
				return (string.Empty, string.Empty, string.Empty);

			return (
				reader.IsDBNull(0) ? string.Empty : reader.GetString(0),
				reader.IsDBNull(1) ? string.Empty : reader.GetString(1),
				reader.IsDBNull(2) ? string.Empty : reader.GetString(2));
		}

		/// <summary>
		/// 保存期限判定用の軽量メタ情報（ID・UID・送信日時tick・スター）を返す。
		/// 完全削除したメールも、サーバーに残り続けないよう ID=0 で含める。
		/// </summary>
		public async Task<List<(long Id, string Uid, long SentTick, bool IsStarred)>> GetRetentionInfoAsync(OpenedConnection conn, long accountId, CancellationToken cancellationToken = default)
		{
			const string sql = @"
SELECT ""ID"", ""pop3_uid"", ""sent_date_tick"", ""is_starred""
FROM mails
WHERE ""account_id"" = @account_id AND ""pop3_uid"" <> ''
UNION ALL
SELECT 0, p.""pop3_uid"", p.""sent_date_tick"", 0
FROM purged_mails p
WHERE p.""account_id"" = @account_id AND p.""pop3_uid"" <> ''
  AND NOT EXISTS (SELECT 1 FROM mails m WHERE m.""account_id"" = p.""account_id"" AND m.""pop3_uid"" = p.""pop3_uid"");";

			var list = new List<(long, string, long, bool)>();

			await using var cmd = conn.CreateCommand();
			cmd.CommandText = sql;
			AddParameter(cmd, "@account_id", accountId);

			await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
			while (await reader.ReadAsync(cancellationToken))
			{
				list.Add((reader.GetInt64(0), reader.GetString(1), reader.GetInt64(2), Convert.ToInt32(reader.GetValue(3)) != 0));
			}

			return list;
		}

		/// <summary>
		/// IMAP フラグ同期（pull）用：UID を持つ全メールの現在のローカル既読・スター状態を返す。
		/// </summary>
		public async Task<List<(long Id, string Uid, bool IsRead, bool IsStarred)>> GetFlagSyncInfoAsync(OpenedConnection conn, long accountId, CancellationToken cancellationToken = default)
		{
			const string sql = @"
SELECT ""ID"", ""pop3_uid"", ""is_read"", ""is_starred""
FROM mails
WHERE ""account_id"" = @account_id AND ""pop3_uid"" <> '';";

			var list = new List<(long, string, bool, bool)>();

			await using var cmd = conn.CreateCommand();
			cmd.CommandText = sql;
			AddParameter(cmd, "@account_id", accountId);

			await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
			while (await reader.ReadAsync(cancellationToken))
			{
				list.Add((reader.GetInt64(0), reader.GetString(1),
					Convert.ToInt32(reader.GetValue(2)) != 0, Convert.ToInt32(reader.GetValue(3)) != 0));
			}

			return list;
		}

		/// <summary>
		/// メールのスターフラグを設定する（ユーザー操作）。
		/// </summary>
		public async Task<bool> SetStarredAsync(OpenedConnection conn, long id, bool starred, CancellationToken cancellationToken = default)
		{
			const string sql = @"UPDATE mails SET ""is_starred"" = @v WHERE ""ID"" = @id;";
			await using var cmd = conn.CreateCommand();
			cmd.CommandText = sql;
			AddParameter(cmd, "@v", starred ? 1 : 0);
			AddParameter(cmd, "@id", id);
			return await cmd.ExecuteNonQueryAsync(cancellationToken) > 0;
		}

		/// <summary>
		/// メールの既読フラグを設定する（ユーザー操作）。
		/// </summary>
		public async Task<bool> SetReadAsync(OpenedConnection conn, long id, bool read, CancellationToken cancellationToken = default)
		{
			const string sql = @"UPDATE mails SET ""is_read"" = @v WHERE ""ID"" = @id;";
			await using var cmd = conn.CreateCommand();
			cmd.CommandText = sql;
			AddParameter(cmd, "@v", read ? 1 : 0);
			AddParameter(cmd, "@id", id);
			return await cmd.ExecuteNonQueryAsync(cancellationToken) > 0;
		}

		/// <summary>
		/// メールの迷惑メール判定結果を設定する（0=未判定/1=正常（判定済み）/2=スパム）。
		/// 判定は Pro 側の受信後バッチが行い、結果だけを永続化する（attachments.scan_status と同じ1回方式）。
		/// </summary>
		public async Task<bool> SetSpamStatusAsync(OpenedConnection conn, long id, int status, CancellationToken cancellationToken = default)
		{
			const string sql = @"UPDATE mails SET ""spam_status"" = @v WHERE ""ID"" = @id;";
			await using var cmd = conn.CreateCommand();
			cmd.CommandText = sql;
			AddParameter(cmd, "@v", status);
			AddParameter(cmd, "@id", id);
			return await cmd.ExecuteNonQueryAsync(cancellationToken) > 0;
		}

		/// <summary>
		/// 迷惑メール判定が未実施（spam_status=0）の受信メールを ID 順に返す（判定バッチの取得元）。
		/// 本文は Map の復号経路を通る（判定側が差出人/件名/本文からドメイン・URL を抽出するため）。
		/// <paramref name="bodyFetchedOnly"/> が true なら本文を取得済みのメールだけに絞る。件数の上限より
		/// 先に絞るため、本文のない古いメールがたまっても新しいメールが取り出されなくなることはない。
		/// </summary>
		public async Task<List<EmailDTO>> GetSpamCheckPendingAsync(OpenedConnection conn, int limit, CancellationToken cancellationToken = default, bool bodyFetchedOnly = false)
		{
			string bodyFilter = bodyFetchedOnly ? @" AND m.""body_fetched"" = 1" : string.Empty;
			string sql = $@"
SELECT {SearchColumns}
FROM ""mails"" m
WHERE m.""spam_status"" = 0 AND m.""is_sent"" = 0 AND m.""is_draft"" = 0{bodyFilter}
ORDER BY m.""ID""
LIMIT @limit;";

			var list = new List<EmailDTO>();
			await using var cmd = conn.CreateCommand();
			cmd.CommandText = sql;
			AddParameter(cmd, "@limit", limit);

			await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
			while (await reader.ReadAsync(cancellationToken))
			{
				list.Add(Map(reader));
			}
			return list;
		}

		/// <summary>
		/// メールのソフト削除フラグを設定する（1=ゴミ箱相当で一覧非表示。物理削除はしない）。
		/// </summary>
		public async Task<bool> SetDeletedAsync(OpenedConnection conn, long id, bool deleted, CancellationToken cancellationToken = default)
		{
			const string sql = @"UPDATE mails SET ""is_deleted"" = @v WHERE ""ID"" = @id;";
			await using var cmd = conn.CreateCommand();
			cmd.CommandText = sql;
			AddParameter(cmd, "@v", deleted ? 1 : 0);
			AddParameter(cmd, "@id", id);
			return await cmd.ExecuteNonQueryAsync(cancellationToken) > 0;
		}

		/// <summary>
		/// 指定アカウントで既に保存済みの POP3 UID 一覧を返す（完全削除したメールの UID を含む）。
		/// （UIDL による重複受信スキップに使う）
		/// </summary>
		public async Task<HashSet<string>> GetExistingUidsAsync(OpenedConnection conn, long accountId, CancellationToken cancellationToken = default)
		{
			const string sql = @"
SELECT ""pop3_uid"" FROM mails WHERE ""account_id"" = @account_id AND ""pop3_uid"" <> ''
UNION ALL
SELECT ""pop3_uid"" FROM purged_mails WHERE ""account_id"" = @account_id AND ""pop3_uid"" <> '';";

			var set = new HashSet<string>();

			await using var cmd = conn.CreateCommand();
			cmd.CommandText = sql;
			AddParameter(cmd, "@account_id", accountId);

			await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
			while (await reader.ReadAsync(cancellationToken))
			{
				set.Add(reader.GetString(0));
			}

			return set;
		}

		/// <summary>
		/// 指定アカウントで既に保存済みの非空 message_id 一覧を返す（UID が空のまま完全削除したメールを含む）。
		/// POP3 の空UIDL メッセージ（pop3_uid が空）を毎サイクル再受信・再保存しないよう、
		/// 受信スキップ判定の第2キー（uid が空のとき message_id で既知判定）に使う。
		/// </summary>
		public async Task<HashSet<string>> GetExistingMessageIdsAsync(OpenedConnection conn, long accountId, CancellationToken cancellationToken = default)
		{
			const string sql = @"
SELECT ""message_id"" FROM mails WHERE ""account_id"" = @account_id AND ""message_id"" <> ''
UNION ALL
SELECT ""message_id"" FROM purged_mails WHERE ""account_id"" = @account_id AND ""message_id"" <> '';";

			var set = new HashSet<string>();

			await using var cmd = conn.CreateCommand();
			cmd.CommandText = sql;
			AddParameter(cmd, "@account_id", accountId);

			await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
			while (await reader.ReadAsync(cancellationToken))
			{
				set.Add(reader.GetString(0));
			}

			return set;
		}
	}
}