using Cupper.Mail.Models;

namespace Cupper.Mail.Services.Smtp
{
	/// <summary>SMTP 送信ジョブ（キュー1件）。状態はプロセッサが更新する。</summary>
	public sealed class SmtpSendJob
	{
		/// <summary>ジョブ連番ID。</summary>
		public long Id { get; init; }

		/// <summary>呼び出し側（WebUI 等）との対応付けトークン（作成タブの doc.id 等）。</summary>
		public string ClientToken { get; init; } = string.Empty;

		/// <summary>表示用：宛先（先頭など要約）。</summary>
		public string ToText { get; init; } = string.Empty;

		/// <summary>表示用：件名。</summary>
		public string Subject { get; init; } = string.Empty;

		/// <summary>送信元アカウント情報。</summary>
		public BaseAccountDTO Base { get; init; } = default!;

		/// <summary>SMTP 設定。</summary>
		public SmtpAccountDTO Smtp { get; init; } = default!;

		/// <summary>送信内容。</summary>
		public SendMessageDTO Message { get; init; } = default!;

		/// <summary>現在の段階。</summary>
		public SmtpSendStage Stage { get; set; } = SmtpSendStage.Queued;

		/// <summary>失敗時の理由。</summary>
		public string? Error { get; set; }

		/// <summary>
		/// 送信した RFC822 メッセージの同期用ハッシュ（SYNC_DESIGN D14）。送信成功時にプロセッサが設定し、
		/// 送信控え（SaveSentCopy）の保存に使う。失敗時は空文字。
		/// </summary>
		public string OriginHash { get; set; } = string.Empty;

		/// <summary>
		/// 送信した RFC822 メッセージの実 Message-ID（&lt;&gt; 無し）。送信成功時にプロセッサが設定し、
		/// 送信控えの message_id 保存（スレッド連鎖用）に使う。失敗時は空文字。
		/// </summary>
		public string MessageId { get; set; } = string.Empty;
	}
}
