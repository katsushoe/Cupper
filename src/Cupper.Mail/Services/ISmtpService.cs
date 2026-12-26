using Cupper.Mail.Models;
using Cupper.Mail.Services.Smtp;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace Cupper.Mail.Services
{
	/// <summary>SMTP 送信サービス。</summary>
	public interface ISmtpService
	{
		/// <summary>
		/// 指定アカウントの SMTP 設定でメールを送信する（失敗時は例外）。
		/// <paramref name="onStage"/> を渡すと接続/認証/送信などの段階を通知する（任意・バックグラウンドスレッド）。
		/// 戻り値は送信控えの保存に使う値（同期用 origin_hash＝SYNC_DESIGN D14、および実 Message-ID）。
		/// </summary>
		Task<SmtpSendResult> SendAsync(BaseAccountDTO baseacc, SmtpAccountDTO smtpacc, SendMessageDTO message,
			Action<SmtpSendStage>? onStage = null, CancellationToken cancellationToken = default);

		/// <summary>
		/// .eml ファイルの内容をそのまま送信する（失敗時は例外）。宛先は .eml の To / Cc / Bcc。
		/// </summary>
		Task<SmtpSendResult> SendEmlAsync(BaseAccountDTO baseacc, SmtpAccountDTO smtpacc, OutgoingEml eml,
			CancellationToken cancellationToken = default);

		/// <summary>送信と同じ手順で接続と認証だけを行う（失敗時は例外）。メールは送信しない。</summary>
		Task TestConnectionAsync(BaseAccountDTO baseacc, SmtpAccountDTO smtpacc, CancellationToken cancellationToken = default);
	}
}
