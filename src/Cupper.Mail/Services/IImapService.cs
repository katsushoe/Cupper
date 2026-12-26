using Cupper.Core.Tasks;
using Cupper.Mail.Constants;
using Cupper.Mail.Events;
using Cupper.Mail.Models;
using System.Collections.Generic;

namespace Cupper.Mail.Services
{
	/// <summary>IMAP によるメール受信（基本実装：INBOX のヘッダ先行同期＋本文オンデマンド取得）。</summary>
	public interface IImapService : IAsyncDisposable
	{
		/// <summary>メール読み込みの進捗通知。</summary>
		event EventHandler<MailLoadingProgressEventArg> MailLoadingProgress;

		/// <summary>生成済みのアカウント別プロセッサ一覧（キュー残件モニタ用）。</summary>
		IReadOnlyCollection<CupperTask> GetProcessors();

		Task<int> ReceiveMailListAsync(long accountId, BaseAccountDTO baseacc, ImapAccountDTO imapacc, ISet<string> existingUids, Func<EmailDTO, Task> onReceived);

		/// <summary>
		/// Sent/Trash/Junk（システムフォルダ限定の複数フォルダ対応）のヘッダーを受信する。
		/// フラグ（is_sent/is_deleted/spam_status）の反映は呼び出し元の責務（このメソッドは行わない）。
		/// サーバが対象フォルダを公開していない場合は 0 件で終える（致命化しない）。
		/// </summary>
		Task<int> ReceiveSystemFolderMailListAsync(long accountId, BaseAccountDTO baseacc, ImapAccountDTO imapacc, EnumImapSystemFolder folder, ISet<string> existingUids, Func<EmailDTO, Task> onReceived);

		Task<EmailDTO?> FetchMailBodyAsync(long accountId, BaseAccountDTO baseacc, ImapAccountDTO imapacc, string uid, CancellationToken cancellationToken = default);
		Task<int> PrefetchMailBodiesAsync(long accountId, BaseAccountDTO baseacc, ImapAccountDTO imapacc, IReadOnlyList<(long Id, string Uid)> targets, Func<long, EmailDTO, Task> onFetched, CancellationToken cancellationToken = default);

		/// <summary>接続と認証だけを行う（失敗時は例外）。受信用とは別の接続を使い、終わったら切断する。</summary>
		Task TestConnectionAsync(long accountId, BaseAccountDTO baseacc, ImapAccountDTO imapacc, CancellationToken cancellationToken = default);

		/// <summary>
		/// 保存オプションに基づき、期限切れメールを INBOX からサーバ削除する（\Deleted＋EXPUNGE）。
		/// 削除前に <paramref name="saveFullBeforeDelete"/> で本文・添付をローカル保存させる（消失防止）。
		/// <paramref name="shouldDelete"/> の照合キーは受信パスと同じ "uidvalidity:uid" 形式。戻り値は削除件数。
		/// 注意: IMAP のサーバ削除は全クライアント共通（他端末からも見えなくなる）。
		/// </summary>
		Task<int> ApplyRetentionAsync(BaseAccountDTO baseacc, ImapAccountDTO imapacc, long accountId, Func<string, bool> shouldDelete, Func<EmailDTO, Task> saveFullBeforeDelete, CancellationToken cancellationToken = default);

		/// <summary>
		/// 指定 UID 群の現在のサーバ側フラグ（is_read/is_starred 相当）を取得する（フラグ同期の pull）。
		/// 戻り値のキーは受信・保存時と同じ UID 形式（"uidvalidity:uid"）。
		/// </summary>
		Task<Dictionary<string, (bool IsRead, bool IsStarred)>> FetchFlagsAsync(long accountId, BaseAccountDTO baseacc, ImapAccountDTO imapacc, IReadOnlyCollection<string> uids, CancellationToken cancellationToken = default);

		/// <summary>
		/// 指定 UID の \Seen/\Flagged フラグをサーバへ反映する（フラグ同期の push。ユーザー操作起因）。
		/// <paramref name="seen"/>/<paramref name="starred"/> は null なら現状維持。
		/// </summary>
		Task<bool> PushFlagsAsync(long accountId, BaseAccountDTO baseacc, ImapAccountDTO imapacc, string uid, bool? seen, bool? starred, CancellationToken cancellationToken = default);

		/// <summary>
		/// 指定アカウントの IMAP IDLE 監視を開始する（通常コマンド用の接続とは別の専用接続）。
		/// サーバが新着・削除・フラグ変更をプッシュしたら <paramref name="onChanged"/> を呼ぶ
		/// （呼び出し側で受信サイクルの即時実行等に使う）。同一アカウントへの多重開始は無視する。
		/// IDLE 非対応サーバでは監視を行わない（受信自体はポーリングのみで成立するため致命化しない）。
		/// </summary>
		void StartIdleWatch(long accountId, BaseAccountDTO baseacc, ImapAccountDTO imapacc, Action onChanged);

		/// <summary>指定アカウントの IMAP IDLE 監視を停止する（未開始なら何もしない）。</summary>
		Task StopIdleWatchAsync(long accountId);
	}
}
