namespace Cupper.Mail.Services.Smtp
{
	/// <summary>SMTP 送信ジョブの段階。</summary>
	public enum SmtpSendStage
	{
		/// <summary>キュー待ち。</summary>
		Queued,
		/// <summary>サーバー接続中。</summary>
		Connecting,
		/// <summary>認証中。</summary>
		Authenticating,
		/// <summary>送信中。</summary>
		Sending,
		/// <summary>完了。</summary>
		Done,
		/// <summary>失敗。</summary>
		Failed
	}
}
