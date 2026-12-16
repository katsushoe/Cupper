using Cupper.Core.Tasks;
using Cupper.Mail.Models;
using MailKit;
using MailKit.Net.Imap;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace Cupper.Mail.Services.Imap
{
	/// <summary>
	/// 1つの IMAP アカウント専用の IDLE 監視タスク。<see cref="ImapProcessor"/>（通常コマンド用の常設接続）
	/// とは別の専用接続で IMAP IDLE（RFC 2177）を回し、サーバがプッシュした変化（新着・削除・フラグ変更）を
	/// 検知したら <c>onChanged</c> を呼ぶ。役目はそれだけで、DB にも呼び出し元のポーリング実装にも触れない
	/// （<c>onChanged</c> の中身は呼び出し側の責務。通常は <c>MailReader.TriggerNow()</c> を渡す）。
	///
	/// 別接続にしているのは、<see cref="ImapProcessor"/>（単一コンシューマの命令キュー）へ IDLE を
	/// 割り込ませると「サーバからの非同期プッシュ」と「ローカルの新規コマンド」を同時に待つ仕組みが要り、
	/// 共通基盤 <see cref="CupperProcessor{TResource}"/>（DB writer/reader・SMTP 送信も使う）に手を入れる
	/// ことになって影響範囲が大きくなるため。IDLE はあくまでポーリング（既定5分間隔）を早める最適化であり、
	/// 接続できない・IDLE 非対応でも受信自体は従来どおり成立する（このタスクが止まっても致命化しない）。
	/// </summary>
	public sealed class ImapIdleWatcher : CupperTask
	{
		// RFC 2177 の慣例（サーバ側タイムアウト・NAT/FW のコネクション維持のため、30分未満で再発行する）。
		private static readonly TimeSpan IdleReissueInterval = TimeSpan.FromMinutes(28);
		private static readonly TimeSpan ReconnectDelay = TimeSpan.FromSeconds(30);

		private readonly long _accountId;
		private readonly BaseAccountDTO _baseacc;
		private readonly ImapAccountDTO _imapacc;
		private readonly Action _onChanged;

		public ImapIdleWatcher(long accountId, BaseAccountDTO baseacc, ImapAccountDTO imapacc, Action onChanged)
			: base($"ImapIdle[{accountId}]")
		{
			_accountId = accountId;
			_baseacc = baseacc;
			_imapacc = imapacc;
			_onChanged = onChanged;
		}

		protected override string Kind => "ImapIdle";

		/// <summary>失敗ログの先頭に <c>[IMAP4]</c> を付け、IMAP の診断ログにも残るようにする。</summary>
		protected override void LogFailure(string commandName, Exception ex)
			=> CpLog.Err($"[IMAP4][{Name}] コマンド '{commandName}' が失敗しました: {ex.Message}", ex);

		protected override async Task RunLoopAsync()
		{
			while (!StopToken.IsCancellationRequested)
			{
				try
				{
					await WatchOnceAsync().ConfigureAwait(false);
					return; // IDLE 非対応など「監視しない」と判断した場合はループを抜ける（受信は通常のポーリングで成立する）
				}
				catch (OperationCanceledException)
				{
					break;
				}
				catch (MailKit.Security.AuthenticationException ex)
				{
					// 認証エラーは設定を直すまで解決しないため、30秒ごとの再接続（＝認証試行）を続けない。
					// 受信自体はポーリング（MailReader。認証エラー時はバックオフ）が担い、アカウント設定を
					// 更新すると AccountManager が受信タスクごと IDLE 監視を開始し直す。
					CpLog.Warn($"[IMAP4] 認証エラーのため IDLE 監視を停止しました（アカウント設定の更新で再開します）(acct={_accountId}): {ex.Message}");
					return;
				}
				catch (Exception ex)
				{
					OnFailure("ImapIdle", ex);
					try { await Task.Delay(ReconnectDelay, StopToken).ConfigureAwait(false); }
					catch (OperationCanceledException) { break; }
					// ループ先頭へ戻って再接続する（ポーリングは並行して効き続けるため致命化しない）。
				}
			}
		}

		/// <summary>
		/// 1本の接続を確立して IDLE を回し続ける。接続・IDLE がエラーで終わったら例外を投げて
		/// 呼び出し元（RunLoopAsync）の再接続ループへ委ねる。IDLE 非対応サーバでは正常終了する。
		/// </summary>
		private async Task WatchOnceAsync()
		{
			using var client = new ImapClient();
			await ImapConnection.ConnectAndAuthenticateAsync(client, _baseacc, _imapacc, _accountId, StopToken).ConfigureAwait(false);

			if (!client.Capabilities.HasFlag(ImapCapabilities.Idle))
			{
				CpLog.Info($"[IMAP4] IDLE 非対応のサーバのため IDLE 監視を行いません（受信はポーリングのみで動作します）(acct={_accountId})。");
				return;
			}

			var inbox = client.Inbox
				?? throw new InvalidOperationException("IMAP の INBOX を取得できませんでした。");
			await inbox.OpenAsync(FolderAccess.ReadOnly, StopToken).ConfigureAwait(false);

			// 新着・削除（EXISTS 変化）と、他クライアントによるフラグ変更の両方を拾う。
			// フラグ変更も拾うのは、フラグ双方向同期（pull）がより早く効くようにするため。
			void OnChanged(object? s, EventArgs e) => _onChanged();
			inbox.CountChanged += OnChanged;
			inbox.MessageFlagsChanged += OnChanged;
			try
			{
				CpLog.Debug($"[IMAP4] IDLE 監視を開始しました(acct={_accountId})。");
				while (!StopToken.IsCancellationRequested)
				{
					using var doneCts = CancellationTokenSource.CreateLinkedTokenSource(StopToken);
					doneCts.CancelAfter(IdleReissueInterval);
					await client.IdleAsync(doneCts.Token, StopToken).ConfigureAwait(false);
				}
			}
			finally
			{
				inbox.CountChanged -= OnChanged;
				inbox.MessageFlagsChanged -= OnChanged;
				try { if (client.IsConnected) await client.DisconnectAsync(quit: true, StopToken).ConfigureAwait(false); }
				catch (Exception ex) { CpLog.Warn($"[IMAP4] IDLE 監視の切断に失敗しました(acct={_accountId}): {ex.Message}"); }
			}
		}
	}
}
