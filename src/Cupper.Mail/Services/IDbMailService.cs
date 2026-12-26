using Cupper.Data;
using Cupper.Mail.Constants;
using Cupper.Mail.Models;

namespace Cupper.Mail.Services
{
	/// <summary>
	/// アカウント単位のメール集計（ダッシュボード用）。Total/Unread/Starred は受信トレイ
	/// （送信済み・スパム・下書き除外）。Junk は未削除のスパム（spam_status=2）件数、
	/// Draft は未削除の下書き（is_draft=1）件数。
	/// </summary>
	public readonly record struct MailCounts(long Total, long Unread, long Starred, long Trash, long Sent, long Junk, long Draft);

	/// <summary>mails テーブルのデータアクセス。</summary>
	public interface IDbMailService
	{
		Task<long> SaveEmailAsync(OpenedConnection conn, EmailDTO dto, CancellationToken cancellationToken = default);
		Task<long> InsertAsync(OpenedConnection conn, EmailDTO dto, CancellationToken cancellationToken = default);

		/// <summary>
		/// 下書き（is_draft=1）を upsert する。<paramref name="draft"/>.ID==0 で新規 INSERT（採番 ID を返す）、
		/// ID&gt;0 で既存下書き行を UPDATE（同 ID を返す）。mails 行のみを扱い、fields・添付は呼び出し元が入れ替える。
		/// </summary>
		Task<long> UpsertDraftAsync(OpenedConnection conn, EmailDTO draft, CancellationToken cancellationToken = default);
		Task<bool> UpdateAsync(OpenedConnection conn, EmailDTO dto, CancellationToken cancellationToken = default);
		Task<EmailDTO?> GetByIdAsync(OpenedConnection conn, int id, CancellationToken cancellationToken = default);
		Task<EmailDTO?> GetByMessageIdAsync(OpenedConnection conn, string messageId, CancellationToken cancellationToken = default);
		Task<List<EmailDTO>> GetAllAsync(OpenedConnection conn, CancellationToken cancellationToken = default);
		Task<List<EmailDTO>> FindByPage(OpenedConnection conn, EnumAccountType accountType, long accountId, long offset, long length, string folderType = FolderTypeNames.Inbox, CancellationToken cancellationToken = default);

		/// <summary>
		/// ビューフォルダ（保存検索）の一覧。親システムフォルダの範囲（<paramref name="parentFolderType"/>）に
		/// <paramref name="query"/>（<see cref="ViewFolderQueryBuilder"/> 生成）の条件を AND して動的に絞り込む。
		/// </summary>
		Task<List<EmailDTO>> FindByViewFolderAsync(OpenedConnection conn, EnumAccountType accountType, long accountId,
			string parentFolderType, ViewFolderQuery query, long offset, long length, CancellationToken cancellationToken = default);

		/// <summary>ビューフォルダの合致件数（バッジ/ダッシュボード用）。条件は <see cref="FindByViewFolderAsync"/> と同一。</summary>
		Task<long> CountByViewFolderAsync(OpenedConnection conn, EnumAccountType accountType, long accountId,
			string parentFolderType, ViewFolderQuery query, CancellationToken cancellationToken = default);
		Task<List<EmailDTO>> SearchAsync(OpenedConnection conn, string query, int limit = 200,
			long? accountId = null, bool? isDeleted = false, CancellationToken cancellationToken = default);
		Task<List<(long Id, string Uid)>> GetUnfetchedTargetsAsync(OpenedConnection conn, EnumAccountType accountType, long accountId, int limit, CancellationToken cancellationToken = default);
		Task<long> CountAsync(OpenedConnection conn, EnumAccountType accountType, long accountId, CancellationToken cancellationToken = default);
		Task<MailCounts> GetCountsAsync(OpenedConnection conn, EnumAccountType accountType, long accountId, CancellationToken cancellationToken = default);
		Task<bool> DeleteAsync(OpenedConnection conn, int id, CancellationToken cancellationToken = default);
		/// <summary>
		/// 本文（text/html）を更新し body_fetched=1 にする。<paramref name="originHash"/> は
		/// 全文取得時に生 RFC822 から計算した同期用ハッシュ（空文字なら既存値を保持）。
		/// </summary>
		Task<bool> UpdateBodyAsync(OpenedConnection conn, long id, string textBody, string htmlBody, string originHash = "", CancellationToken cancellationToken = default);
		Task<List<(long Id, string Uid, long SentTick, bool IsStarred)>> GetRetentionInfoAsync(OpenedConnection conn, long accountId, CancellationToken cancellationToken = default);

		/// <summary>IMAP フラグ同期（pull）用：UID を持つ全メールの現在のローカル既読・スター状態を返す。</summary>
		Task<List<(long Id, string Uid, bool IsRead, bool IsStarred)>> GetFlagSyncInfoAsync(OpenedConnection conn, long accountId, CancellationToken cancellationToken = default);
		Task<bool> SetStarredAsync(OpenedConnection conn, long id, bool starred, CancellationToken cancellationToken = default);
		Task<bool> SetReadAsync(OpenedConnection conn, long id, bool read, CancellationToken cancellationToken = default);

		/// <summary>迷惑メール判定結果を設定する（0=未判定/1=正常（判定済み）/2=スパム）。</summary>
		Task<bool> SetSpamStatusAsync(OpenedConnection conn, long id, int status, CancellationToken cancellationToken = default);

		/// <summary>
		/// 迷惑メール判定が未実施（spam_status=0）の受信メールを ID 順に返す（判定バッチ用）。
		/// <paramref name="bodyFetchedOnly"/> が true なら、件数の上限をかける前に本文を取得済みのメールだけに絞る。
		/// </summary>
		Task<List<EmailDTO>> GetSpamCheckPendingAsync(OpenedConnection conn, int limit, CancellationToken cancellationToken = default, bool bodyFetchedOnly = false);
		Task<bool> SetDeletedAsync(OpenedConnection conn, long id, bool deleted, CancellationToken cancellationToken = default);
		Task<HashSet<string>> GetExistingUidsAsync(OpenedConnection conn, long accountId, CancellationToken cancellationToken = default);

		/// <summary>指定アカウントの既保存 message_id（非空）集合を取得する（空UIDL 再受信回避の第2キー）。</summary>
		Task<HashSet<string>> GetExistingMessageIdsAsync(OpenedConnection conn, long accountId, CancellationToken cancellationToken = default);
	}
}
