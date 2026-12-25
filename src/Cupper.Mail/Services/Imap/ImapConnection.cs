using Cupper.Mail.Models;
using Cupper.Mail.Services.Pop3;
using MailKit.Net.Imap;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace Cupper.Mail.Services.Imap
{
	/// <summary>
	/// IMAP の接続・認証ロジック（正本）。<see cref="ImapProcessor"/>（通常コマンド用の常設接続）と
	/// <see cref="ImapIdleWatcher"/>（IDLE 監視専用の別接続）の両方から呼ばれる。
	/// ログイン処理を複製すると、将来の認証方式変更（SASL 対応・フォールバック調整等）が
	/// 片方だけに反映される事故につながるため、ここへ一本化する。
	/// </summary>
	internal static class ImapConnection
	{
		/// <summary>
		/// 未接続なら接続し、未認証なら認証する（既に接続・認証済みならそれぞれ何もしない）。
		/// </summary>
		public static async Task ConnectAndAuthenticateAsync(
			ImapClient client, BaseAccountDTO baseacc, ImapAccountDTO imapacc, long accountId, CancellationToken ct)
		{
			if (string.IsNullOrWhiteSpace(imapacc.ImapHost))
				throw new InvalidOperationException("IMAP ホスト名が指定されていません。");

			if (!client.IsConnected)
			{
				await client.ConnectAsync(imapacc.ImapHost, imapacc.ImapPort,
					Pop3Protocol.ToSecureSocketOptions(imapacc.ImapSsl), ct).ConfigureAwait(false);
			}

			if (!client.IsAuthenticated)
			{
				// 診断: 実際に送るログイン名・接続先を出力（パスワードやその長さは出さない）。
				CpLog.Info($"[IMAP4]IMAP認証を試行: user='{baseacc.MailAddress}', host={imapacc.ImapHost}:{imapacc.ImapPort}, ssl={imapacc.ImapSsl} (acct={accountId})");

				// 非 TLS 接続では LOGIN が平文でネットワークに流れる。ローカル/テストサーバ用途以外では危険。
				if (!client.IsSecure)
					CpLog.Warn($"[IMAP4] 暗号化されていない接続で認証します。パスワードが平文で送信されます(acct={accountId}, host={imapacc.ImapHost}:{imapacc.ImapPort}, ssl={imapacc.ImapSsl})。SSL/StartTLS の使用を強く推奨します。");

				// SASL 非対応／不安定なサーバー向けに、基本の IMAP LOGIN へフォールバックする
				// （POP3 と同様。一部サーバーは SASL AUTHENTICATE で予期せず切断するため）。
				// 全機構を捨てず、OAuth2 系（XOAUTH2/OAUTHBEARER）だけ候補に残す（将来の OAuth2 対応の余地。
				// パスワード認証の挙動は変わらない。詳細は SaslMechanismPolicy）。
				SaslMechanismPolicy.RestrictToOAuthFamily(client.AuthenticationMechanisms);
				await client.AuthenticateAsync(baseacc.MailAddress, baseacc.Password, ct).ConfigureAwait(false);
			}
		}
	}
}
