using Cupper.Core.Tasks;
using Cupper.Mail.Constants;
using Cupper.Mail.Services.Imap;
using Cupper.Mail.Events;
using Cupper.Mail.Models;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Cupper.Mail.Services
{
	/// <summary>
	/// IMAP アクセスの窓口。アカウントごとに <see cref="ImapProcessor"/>（単一コンシューマ＝
	/// ベルトコンベア）を保持し、全コマンドをアカウント単位で逐次実行する。
	/// これにより複数スレッドからの同時アクセスによるサーバ側セッション競合・状態破壊を防ぐ。
	/// 基本実装のため対象は INBOX のみ（IDLE/複数フォルダは対象外＝Beta）。
	/// フラグ同期は is_read/is_starred（\Seen/\Flagged）のみ双方向対応。is_deleted は対象外
	/// （IMAP の \Deleted はローカルの論理削除と意味が異なるため。複数フォルダ対応と合わせて別途）。
	/// </summary>
	public class ImapService : Service, IImapService
	{
		public event EventHandler<MailLoadingProgressEventArg> MailLoadingProgress = delegate { };

		// アカウントIDキーで排他（1アカウント=1プロセッサ＝1 IMAP セッション）
		private readonly ExclusiveProcessorMap<long, ImapProcessor> _processors = new();

		// IDLE 監視（アカウントIDキー）。通常コマンド用の _processors とは別接続・別ライフサイクル
		// （アカウント削除等で個別に停止できる必要があるため、生成しっぱなしの ExclusiveProcessorMap ではなく
		// AccountManager._mailReaders と同じ「Dictionary + ロックで個別に start/stop する」形にしている）。
		private readonly object _idleLock = new();
		private readonly Dictionary<long, ImapIdleWatcher> _idleWatchers = new();

		public ImapService()
		{
		}

		/// <summary>アカウント用プロセッサを取得（無ければ生成）し、認証情報を最新化する。</summary>
		private ImapProcessor GetProcessor(long accountId, BaseAccountDTO baseacc, ImapAccountDTO imapacc)
		{
			var processor = _processors.GetOrAdd(accountId, id =>
			{
				var proc = new ImapProcessor(id, baseacc, imapacc);
				proc.Progress += (account, current, total) =>
					MailLoadingProgress(this, new MailLoadingProgressEventArg
					{
						Account = account,
						Current = current,
						Total = total
					});
				return proc;
			});

			processor.UpdateCredentials(baseacc, imapacc);
			return processor;
		}

		/// <summary>
		/// IMAP サーバーの INBOX からメールのヘッダーを受信する（1件ごとに onReceived で逐次保存）。
		/// 戻り値は新規受信件数。低優先で逐次実行される。
		/// </summary>
		public Task<int> ReceiveMailListAsync(long accountId, BaseAccountDTO baseacc, ImapAccountDTO imapacc, ISet<string> existingUids, Func<EmailDTO, Task> onReceived)
			=> GetProcessor(accountId, baseacc, imapacc).ReceiveHeadersAsync(existingUids, onReceived, baseacc.AccountName);

		/// <summary>
		/// Sent/Trash/Junk（システムフォルダ限定の複数フォルダ対応）のヘッダーを受信する（1件ごとに onReceived で逐次保存）。
		/// フラグ（is_sent/is_deleted/spam_status）の反映は呼び出し元の責務。戻り値は新規受信件数。
		/// </summary>
		public Task<int> ReceiveSystemFolderMailListAsync(long accountId, BaseAccountDTO baseacc, ImapAccountDTO imapacc, EnumImapSystemFolder folder, ISet<string> existingUids, Func<EmailDTO, Task> onReceived)
			=> GetProcessor(accountId, baseacc, imapacc).ReceiveSystemFolderAsync(folder, existingUids, onReceived, baseacc.AccountName);

		/// <summary>
		/// 指定 UID のメール本文・添付を取得する（オンデマンド）。見つからなければ null。
		/// 高優先で実行され、受信・先読み中でも割り込んで処理される。
		/// </summary>
		public Task<EmailDTO?> FetchMailBodyAsync(long accountId, BaseAccountDTO baseacc, ImapAccountDTO imapacc, string uid, CancellationToken cancellationToken = default)
			=> GetProcessor(accountId, baseacc, imapacc).FetchBodyAsync(uid, cancellationToken);

		/// <summary>
		/// 指定した複数 UID の本文・添付をまとめて先読み取得する（低優先）。
		/// 1件取得するごとに onFetched を呼ぶ。戻り値は取得できた件数。
		/// </summary>
		public Task<int> PrefetchMailBodiesAsync(long accountId, BaseAccountDTO baseacc, ImapAccountDTO imapacc, IReadOnlyList<(long Id, string Uid)> targets, Func<long, EmailDTO, Task> onFetched, CancellationToken cancellationToken = default)
			=> GetProcessor(accountId, baseacc, imapacc).PrefetchBodiesAsync(targets, onFetched, cancellationToken);

		/// <inheritdoc/>
		public async Task TestConnectionAsync(long accountId, BaseAccountDTO baseacc, ImapAccountDTO imapacc, CancellationToken cancellationToken = default)
		{
			using var client = new MailKit.Net.Imap.ImapClient();
			await ImapConnection.ConnectAndAuthenticateAsync(client, baseacc, imapacc, accountId, cancellationToken).ConfigureAwait(false);
			await client.DisconnectAsync(true, cancellationToken).ConfigureAwait(false);
		}

		/// <summary>
		/// 保存オプションに基づき、期限切れメールを INBOX からサーバ削除する（低優先・逐次）。
		/// 削除前に saveFullBeforeDelete で本文・添付をローカル保存させる。戻り値は削除件数。
		/// </summary>
		public Task<int> ApplyRetentionAsync(BaseAccountDTO baseacc, ImapAccountDTO imapacc, long accountId, Func<string, bool> shouldDelete, Func<EmailDTO, Task> saveFullBeforeDelete, CancellationToken cancellationToken = default)
			=> GetProcessor(accountId, baseacc, imapacc).ApplyRetentionAsync(shouldDelete, saveFullBeforeDelete, cancellationToken);

		/// <summary>指定 UID 群の現在のサーバ側フラグ（\Seen/\Flagged）を取得する（フラグ同期の pull）。</summary>
		public Task<Dictionary<string, (bool IsRead, bool IsStarred)>> FetchFlagsAsync(long accountId, BaseAccountDTO baseacc, ImapAccountDTO imapacc, IReadOnlyCollection<string> uids, CancellationToken cancellationToken = default)
			=> GetProcessor(accountId, baseacc, imapacc).FetchFlagsAsync(uids, cancellationToken);

		/// <summary>指定 UID の \Seen/\Flagged フラグをサーバへ反映する（フラグ同期の push）。</summary>
		public Task<bool> PushFlagsAsync(long accountId, BaseAccountDTO baseacc, ImapAccountDTO imapacc, string uid, bool? seen, bool? starred, CancellationToken cancellationToken = default)
			=> GetProcessor(accountId, baseacc, imapacc).PushFlagsAsync(uid, seen, starred, cancellationToken);

		/// <inheritdoc/>
		public void StartIdleWatch(long accountId, BaseAccountDTO baseacc, ImapAccountDTO imapacc, Action onChanged)
		{
			lock (_idleLock)
			{
				if (_idleWatchers.ContainsKey(accountId)) return; // 多重開始は無視
				var watcher = new ImapIdleWatcher(accountId, baseacc, imapacc, onChanged);
				_idleWatchers[accountId] = watcher;
				watcher.Start();
			}
		}

		/// <inheritdoc/>
		public async Task StopIdleWatchAsync(long accountId)
		{
			ImapIdleWatcher? watcher;
			lock (_idleLock)
			{
				if (!_idleWatchers.TryGetValue(accountId, out watcher)) return;
				_idleWatchers.Remove(accountId);
			}
			await watcher.DisposeAsync().ConfigureAwait(false);
		}

		/// <summary>生成済みのアカウント別プロセッサ一覧（`cupper tasks list` 用。IDLE 監視も含む）。</summary>
		public IReadOnlyCollection<CupperTask> GetProcessors()
		{
			var list = new List<CupperTask>(_processors.All);
			lock (_idleLock) list.AddRange(_idleWatchers.Values);
			return list;
		}

		public async ValueTask DisposeAsync()
		{
			await _processors.DisposeAsync().ConfigureAwait(false);

			List<ImapIdleWatcher> watchers;
			lock (_idleLock)
			{
				watchers = new List<ImapIdleWatcher>(_idleWatchers.Values);
				_idleWatchers.Clear();
			}
			foreach (var w in watchers)
				await w.DisposeAsync().ConfigureAwait(false);
		}
	}
}
