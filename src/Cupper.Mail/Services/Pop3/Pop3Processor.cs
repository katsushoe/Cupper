using Cupper.Core.Tasks;
using Cupper.Mail.Models;
using Cupper.Mail.Services.Commands.Pop3;
using MailKit.Net.Pop3;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Cupper.Mail.Services.Pop3
{
	/// <summary>
	/// 1つの POP3 アカウント専用の逐次処理プロセッサ（ベルトコンベア）。
	/// 共通基盤 <see cref="CupperProcessor{TResource}"/>（資源＝<see cref="Pop3Client"/>）に載せ、
	/// キュー・2レーン優先・アイドル切断・高優先割り込み・失敗集約は基底に委ねる。
	///
	/// 各操作は専用コマンドクラス（<see cref="FetchBodyCommand"/> 等）として実装し、公開 API は
	/// コマンドを生成して <see cref="CupperProcessor{TResource}.Enqueue{TResult}(CommandBase{TResource,TResult})"/>
	/// に積むだけ。コマンドが必要とする接続管理・高優先ドレイン・進捗通知は internal で提供する。
	///
	/// ・POP3 は「1メールボックスにつき1セッション」が基本のため、アカウントごとに
	///   1接続・単一コンシューマで全コマンドを逐次実行し、サーバ側ロック競合や受信途中状態の破壊を防ぐ。
	/// ・1回の操作単位（受信サイクル・単発の本文取得等）は「接続→処理→QUIT」で完結させる
	///   （<see cref="BeginSessionAsync"/>）。POP3 の maildrop はログイン時にロック・固定されるため、
	///   接続を保持し続けるとセッション中に届いた新着が永遠に見えない（RFC 1939）。毎操作で
	///   新しいセッション＝新しいスナップショットにすることで新着を確実に取り込み、QUIT で
	///   maildrop ロックも毎回解放する。受信サイクル中の高優先割り込み（クリック本文取得）は
	///   同一セッションを共有する（切断しない）。
	/// </summary>
	public sealed class Pop3Processor : CupperProcessor<Pop3Client>
	{
		private readonly long _accountId;
		private volatile BaseAccountDTO _baseacc;
		private volatile Pop3AccountDTO _pop3acc;

		private readonly Pop3Client _client = new Pop3Client();

		/// <summary>受信進捗通知（accountName, current, total）。</summary>
		public event Action<string, int, int>? Progress;

		public Pop3Processor(long accountId, BaseAccountDTO baseacc, Pop3AccountDTO pop3acc)
			: base($"POP3[{accountId}]")
		{
			_accountId = accountId;
			_baseacc = baseacc;
			_pop3acc = pop3acc;
			Start();
		}

		// ===== 基底へのフック =====

		/// <inheritdoc/>
		protected override Pop3Client Resource => _client;

		// 接続はセッションスコープ（BeginSessionAsync）が各操作の終わりに QUIT で閉じるため、
		// アイドルタイマーによる切断（旧: 5分アイドルで OnIdleAsync 切断）は不要＝基底既定のまま。

		/// <summary>最新の認証情報に更新する（アカウント編集後など）。</summary>
		public void UpdateCredentials(BaseAccountDTO baseacc, Pop3AccountDTO pop3acc)
		{
			_baseacc = baseacc;
			_pop3acc = pop3acc;
		}

		/// <summary>
		/// 失敗ログの先頭に <c>[POP3]</c> を付け、種別別の診断ログ（Pro の受信状況ダイアログ「ログ」タブ）にも残るようにする
		/// （振り分けはメッセージ先頭のプレフィックスで行う契約。CupperPro CR-2026-08-10-imap-diag-log-prefix）。
		/// 認証エラーはスタックトレースを出さず1行に留める（設定を直すまで毎回同じ例外になり、ログを埋めるため）。
		/// 連続回数と次回の自動受信時刻は受信タスク（MailReader）がログに出す。
		/// </summary>
		protected override void LogFailure(string commandName, Exception ex)
		{
			if (ex is MailKit.Security.AuthenticationException)
				CpLog.Warn($"[POP3]認証に失敗(acct={_accountId}, command={commandName}): {ex.Message}");
			else
				CpLog.Err($"[POP3][{Name}] コマンド '{commandName}' が失敗しました: {ex.Message}", ex);
		}

		// ===== 公開 API（専用コマンドを生成して積む） =====

		public Task<EmailDTO?> FetchBodyAsync(string uid, CancellationToken ct)
			=> Enqueue(new FetchBodyCommand(this, uid, ct));

		public Task<int> ReceiveHeadersAsync(ISet<string> existingUids, ISet<string> existingMessageIds, Func<EmailDTO, Task> onReceived, string accountName)
			=> Enqueue(new ReceiveHeadersCommand(this, existingUids, existingMessageIds, onReceived, accountName));

		public Task<int> PrefetchBodiesAsync(IReadOnlyList<(long Id, string Uid)> targets, Func<long, EmailDTO, Task> onFetched, CancellationToken ct)
			=> Enqueue(new PrefetchBodiesCommand(this, targets, onFetched, ct));

		public Task<int> ApplyRetentionAsync(Func<string, bool> shouldDelete, Func<EmailDTO, Task> saveBeforeDelete, CancellationToken ct)
			=> Enqueue(new ApplyRetentionCommand(this, shouldDelete, saveBeforeDelete, ct));

		/// <summary>
		/// 接続と認証だけを行う。メールボックスは同時に1接続しか開けないサーバーが多いため、受信と同じキューに積む。
		/// 受信が長引いても <paramref name="ct"/> で待つのをやめる（キャンセル後に順番が来ても接続しない）。
		/// </summary>
		public Task<bool> TestConnectionAsync(CancellationToken ct)
			=> Enqueue(new TestConnectionCommand(this, ct)).WaitAsync(ct);

		// ===== コマンドが利用する internal ヘルパ =====

		/// <summary>このプロセッサが担当するアカウント ID。</summary>
		internal long AccountId => _accountId;

		/// <summary>長時間コマンドの合間に高優先コマンドを同一接続で割り込み実行する。</summary>
		internal Task DrainHighAsync(CancellationToken ct) => DrainHighPriorityAsync(ct);

		/// <summary>受信進捗を発火する。</summary>
		internal void RaiseProgress(string accountName, int current, int total) => Progress?.Invoke(accountName, current, total);

		/// <summary>接続し直すたびに増える番号。メッセージ番号の一覧が今の接続のものかの判定に使う。</summary>
		internal int ConnectionGeneration { get; private set; }

		/// <summary>一括処理の途中で切断されたとき、再接続までの待ち時間（続けて切断されるほど延ばす）。</summary>
		internal TimeSpan ReconnectDelay { get; set; } = TimeSpan.FromSeconds(2);

		/// <summary>直前のセッションが、QUIT する前にサーバ側から切断されたか（接続できなかった場合も true）。</summary>
		internal bool LastSessionCut { get; private set; }

		// セッション所有フラグ。単一コンシューマ（ベルトスレッド）のみが触るため同期不要。
		// 高優先割り込み（DrainHighAsync 経由）で実行されたコマンドは true を見て
		// 「入れ子」となり、外側コマンドのセッションを共有する（切断しない）。
		private bool _sessionActive;

		/// <summary>
		/// 1操作単位の POP3 セッションを開始する（接続＋認証）。返るスコープの
		/// <see cref="Pop3Session.DisposeAsync"/> で QUIT 切断し、maildrop ロックを解放する。
		/// 既にセッション中（受信サイクル中の高優先割り込み等）は同一セッションを共有し、
		/// 入れ子スコープの Dispose では切断しない。
		/// </summary>
		internal async Task<Pop3Session> BeginSessionAsync(CancellationToken ct)
		{
			if (_sessionActive)
			{
				await EnsureConnectedAsync(ct).ConfigureAwait(false);
				return new Pop3Session(this, ownsSession: false);
			}
			try
			{
				await EnsureConnectedAsync(ct).ConfigureAwait(false);
			}
			finally
			{
				LastSessionCut = !_client.IsConnected;
			}
			_sessionActive = true;
			return new Pop3Session(this, ownsSession: true);
		}

		/// <summary>セッションスコープの終端処理（所有スコープのみ QUIT 切断）。</summary>
		internal async ValueTask EndSessionAsync(bool ownsSession)
		{
			if (!ownsSession) return;
			_sessionActive = false;
			LastSessionCut = !_client.IsConnected;
			await SafeDisconnectAsync(quit: true).ConfigureAwait(false);
		}

		/// <summary>接続・認証を確保する（未接続/未認証なら接続）。</summary>
		private async Task EnsureConnectedAsync(CancellationToken ct)
		{
			var pop3acc = _pop3acc;
			var baseacc = _baseacc;

			if (string.IsNullOrWhiteSpace(pop3acc.Pop3Host))
				throw new InvalidOperationException("POP3 ホスト名が指定されていません。");

			if (!_client.IsConnected)
			{
				await _client.ConnectAsync(pop3acc.Pop3Host, pop3acc.Pop3Port,
					Pop3Protocol.ToSecureSocketOptions(pop3acc.Pop3Ssl), ct).ConfigureAwait(false);
				ConnectionGeneration++;
			}

			if (!_client.IsAuthenticated)
			{
				// 非 TLS 接続では USER/PASS が平文でネットワークに流れる。ローカル/テストサーバ用途以外では危険。
				if (!_client.IsSecure)
					CpLog.Warn($"[POP3] 暗号化されていない接続で認証します。パスワードが平文で送信されます(acct={_accountId}, host={pop3acc.Pop3Host}:{pop3acc.Pop3Port}, ssl={pop3acc.Pop3Ssl})。SSL/StartTLS の使用を強く推奨します。");

				// SASL 非対応サーバー向けに plain USER/PASS へフォールバック。
				// 全機構を捨てず、OAuth2 系（XOAUTH2/OAUTHBEARER）だけ候補に残す（挙動は変わらない。詳細は SaslMechanismPolicy）。
				SaslMechanismPolicy.RestrictToOAuthFamily(_client.AuthenticationMechanisms);
				await _client.AuthenticateAsync(baseacc.MailAddress, baseacc.Password, ct).ConfigureAwait(false);
			}
		}

		/// <summary>接続していれば切断する（失敗は警告ログのみ）。QUIT で DELE を確定し maildrop ロックを解放する。</summary>
		private async Task SafeDisconnectAsync(bool quit)
		{
			try
			{
				if (_client.IsConnected)
					await _client.DisconnectAsync(quit).ConfigureAwait(false);
			}
			catch (Exception ex)
			{
				CpLog.Warn($"[POP3] POP3切断に失敗(acct={_accountId}): {ex.Message}");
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

	/// <summary>
	/// 1操作単位の POP3 セッションスコープ（<see cref="Pop3Processor.BeginSessionAsync"/> が返す）。
	/// 所有スコープの Dispose で QUIT 切断する。入れ子（高優先割り込み）は切断しない。
	/// </summary>
	internal readonly struct Pop3Session : IAsyncDisposable
	{
		private readonly Pop3Processor _owner;
		private readonly bool _ownsSession;

		internal Pop3Session(Pop3Processor owner, bool ownsSession)
		{
			_owner = owner;
			_ownsSession = ownsSession;
		}

		public ValueTask DisposeAsync() => _owner.EndSessionAsync(_ownsSession);
	}
}
