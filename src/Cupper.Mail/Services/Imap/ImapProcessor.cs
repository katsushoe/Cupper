using Cupper.Core.Tasks;
using Cupper.Mail.Constants;
using Cupper.Mail.Models;
using Cupper.Mail.Services.Commands.Imap;
using MailKit;
using MailKit.Net.Imap;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Cupper.Mail.Services.Imap
{
	/// <summary>
	/// 1つの IMAP アカウント専用の逐次処理プロセッサ（ベルトコンベア）。
	/// 共通基盤 <see cref="CupperProcessor{TResource}"/>（資源＝<see cref="ImapClient"/>）に載せ、
	/// キュー・2レーン優先・アイドル切断・高優先割り込み・失敗集約は基底に委ねる。
	///
	/// ・<see cref="ImapClient"/> は非スレッドセーフのため、アカウントごとに 1 接続・単一コンシューマで
	///   全コマンドを逐次実行する。
	/// ・接続は再利用し、初回のみ connect/auth/INBOX open。一定時間アイドルなら切断、次コマンドで再接続。
	/// ・基本実装のため対象は INBOX のみ（複数フォルダ・IDLE は対象外）。フラグ同期は is_read/is_starred
	///   （\Seen/\Flagged）のみ対応、is_deleted は対象外。通常コマンドは読み取り専用で開き、
	///   フラグ反映・保存期限削除のときだけ ReadWrite へ切り替える。
	/// </summary>
	public sealed class ImapProcessor : CupperProcessor<ImapClient>
	{
		private static readonly TimeSpan IdleTimeoutValue = TimeSpan.FromMinutes(5);

		private readonly long _accountId;
		private volatile BaseAccountDTO _baseacc;
		private volatile ImapAccountDTO _imapacc;

		private readonly ImapClient _client = new ImapClient();

		/// <summary>受信進捗通知（accountName, current, total）。</summary>
		public event Action<string, int, int>? Progress;

		public ImapProcessor(long accountId, BaseAccountDTO baseacc, ImapAccountDTO imapacc)
			: base($"IMAP[{accountId}]")
		{
			_accountId = accountId;
			_baseacc = baseacc;
			_imapacc = imapacc;
			Start();
		}

		// ===== 基底へのフック =====

		/// <inheritdoc/>
		protected override ImapClient Resource => _client;

		/// <inheritdoc/>
		protected override TimeSpan IdleTimeout => IdleTimeoutValue;

		/// <inheritdoc/>
		protected override Task OnIdleAsync() => SafeDisconnectAsync(quit: true);

		/// <summary>最新の認証情報に更新する（アカウント編集後など）。</summary>
		public void UpdateCredentials(BaseAccountDTO baseacc, ImapAccountDTO imapacc)
		{
			_baseacc = baseacc;
			_imapacc = imapacc;
		}

		/// <summary>
		/// 失敗ログの先頭に <c>[IMAP4]</c> を付け、種別別の診断ログ（Pro の受信状況ダイアログ「ログ」タブ）にも残るようにする
		/// （振り分けはメッセージ先頭のプレフィックスで行う契約。CupperPro CR-2026-08-10-imap-diag-log-prefix）。
		/// 認証エラーはスタックトレースを出さず1行に留める（設定を直すまで毎回同じ例外になり、ログを埋めるため）。
		/// 連続回数と次回の自動受信時刻は受信タスク（MailReader）がログに出す。
		/// </summary>
		protected override void LogFailure(string commandName, Exception ex)
		{
			if (ex is MailKit.Security.AuthenticationException)
				CpLog.Warn($"[IMAP4]認証に失敗(acct={_accountId}, command={commandName}): {ex.Message}");
			else
				CpLog.Err($"[IMAP4][{Name}] コマンド '{commandName}' が失敗しました: {ex.Message}", ex);
		}

		// ===== 公開 API（専用コマンドを生成して積む） =====

		public Task<EmailDTO?> FetchBodyAsync(string uid, CancellationToken ct)
			=> Enqueue(new ImapFetchBodyCommand(this, uid, ct));

		public Task<int> ReceiveHeadersAsync(ISet<string> existingUids, Func<EmailDTO, Task> onReceived, string accountName)
			=> Enqueue(new ImapReceiveHeadersCommand(this, existingUids, onReceived, accountName));

		/// <summary>Sent/Trash/Junk（システムフォルダ限定）のヘッダーを受信する。サーバ非対応フォルダは 0 件で終える。</summary>
		public Task<int> ReceiveSystemFolderAsync(EnumImapSystemFolder folder, ISet<string> existingUids, Func<EmailDTO, Task> onReceived, string accountName)
			=> Enqueue(new ImapReceiveSystemFolderCommand(this, folder, existingUids, onReceived, accountName));

		public Task<int> PrefetchBodiesAsync(IReadOnlyList<(long Id, string Uid)> targets, Func<long, EmailDTO, Task> onFetched, CancellationToken ct)
			=> Enqueue(new ImapPrefetchBodiesCommand(this, targets, onFetched, ct));

		public Task<int> ApplyRetentionAsync(Func<string, bool> shouldDelete, Func<EmailDTO, Task> saveBeforeDelete, CancellationToken ct)
			=> Enqueue(new ImapApplyRetentionCommand(this, shouldDelete, saveBeforeDelete, ct));

		/// <summary>指定 UID 群の現在のサーバ側 \Seen/\Flagged を取得する（pull）。</summary>
		public Task<Dictionary<string, (bool IsRead, bool IsStarred)>> FetchFlagsAsync(IReadOnlyCollection<string> uids, CancellationToken ct)
			=> Enqueue(new ImapFetchFlagsCommand(this, uids, ct));

		/// <summary>指定 UID の \Seen/\Flagged をサーバへ反映する（push。null は現状維持）。</summary>
		public Task<bool> PushFlagsAsync(string uid, bool? seen, bool? starred, CancellationToken ct)
			=> Enqueue(new ImapPushFlagsCommand(this, uid, seen, starred, ct));

		// ===== コマンドが利用する internal ヘルパ =====

		/// <summary>このプロセッサが担当するアカウント ID。</summary>
		internal long AccountId => _accountId;

		/// <summary>保存期限削除の途中で切断されたとき、再接続までの待ち時間（続けて切断されるほど延ばす）。</summary>
		internal TimeSpan RetentionReconnectDelay { get; set; } = TimeSpan.FromSeconds(2);

		/// <summary>長時間コマンドの合間に高優先コマンドを同一接続で割り込み実行する。</summary>
		internal Task DrainHighAsync(CancellationToken ct) => DrainHighPriorityAsync(ct);

		/// <summary>受信進捗を発火する。</summary>
		internal void RaiseProgress(string accountName, int current, int total) => Progress?.Invoke(accountName, current, total);

		/// <summary>接続・認証・INBOX オープンを確保し、読み取り用の INBOX フォルダを返す。</summary>
		internal Task<IMailFolder> EnsureInboxAsync(CancellationToken ct)
			=> EnsureInboxAsync(FolderAccess.ReadOnly, ct);

		/// <summary>
		/// 接続・認証のみを確保する（INBOX は開かない）。Sent/Trash/Junk 等、INBOX 以外のフォルダを
		/// 開く前段として使う。
		/// </summary>
		internal Task EnsureConnectedAsync(CancellationToken ct)
			=> ImapConnection.ConnectAndAuthenticateAsync(_client, _baseacc, _imapacc, _accountId, ct);

		/// <summary>
		/// 接続・認証・INBOX オープンを確保する。<paramref name="access"/> が ReadWrite で
		/// 現在 ReadOnly で開いている場合は ReadWrite で開き直す（保存期限削除の \Deleted/EXPUNGE 用）。
		/// ReadOnly 要求時に既に ReadWrite で開いていればそのまま返す（ReadWrite ⊇ ReadOnly）。
		/// </summary>
		internal async Task<IMailFolder> EnsureInboxAsync(FolderAccess access, CancellationToken ct)
		{
			await ImapConnection.ConnectAndAuthenticateAsync(_client, _baseacc, _imapacc, _accountId, ct).ConfigureAwait(false);

			var inbox = _client.Inbox
				?? throw new InvalidOperationException("IMAP の INBOX を取得できませんでした。");
			if (!inbox.IsOpen || (access == FolderAccess.ReadWrite && inbox.Access != FolderAccess.ReadWrite))
				await inbox.OpenAsync(access, ct).ConfigureAwait(false);

			return inbox;
		}

		/// <summary>接続していれば切断する（失敗は警告ログのみ）。</summary>
		internal async Task SafeDisconnectAsync(bool quit)
		{
			try
			{
				if (_client.IsConnected)
					await _client.DisconnectAsync(quit).ConfigureAwait(false);
			}
			catch (Exception ex)
			{
				CpLog.Warn($"[IMAP4] IMAP切断に失敗(acct={_accountId}): {ex.Message}");
			}
		}

		// ===== 破棄 =====

		/// <inheritdoc/>
		public override async ValueTask DisposeAsync()
		{
			await base.DisposeAsync().ConfigureAwait(false);
			_client.Dispose();
		}
	}
}
