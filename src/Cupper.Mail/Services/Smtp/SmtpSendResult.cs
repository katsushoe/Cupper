namespace Cupper.Mail.Services.Smtp
{
	/// <summary>
	/// SMTP 送信の結果。送信控え（SaveSentCopy）の保存に使う値を運ぶ。
	/// </summary>
	/// <param name="OriginHash">送信した RFC822 メッセージの同期用ハッシュ（SYNC_DESIGN D14）。</param>
	/// <param name="MessageId">MimeKit が生成した実 Message-ID（&lt;&gt; 無しの素の ID。受信フル取得パスの保存形式と同じ）。</param>
	public readonly record struct SmtpSendResult(string OriginHash, string MessageId);
}
