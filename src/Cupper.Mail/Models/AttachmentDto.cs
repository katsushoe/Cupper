using System.Text.Json.Serialization;

namespace Cupper.Mail.Models
{
	public record AttachmentDto
	{
		/// <summary>
		/// 主キーID
		/// </summary>
		[JsonPropertyName("ID")]
		public long ID { get; set; }

		/// <summary>
		/// メールID
		/// </summary>
		[JsonPropertyName("mail_id")]
		public long MailId { get; set; }

		/// <summary>
		/// Base64エンコードされたファイル内容
		/// </summary>
		[JsonPropertyName("base64_content")]
		public string Base64Content { get; set; } = string.Empty;

		/// <summary>
		/// MIMEタイプ
		/// </summary>
		[JsonPropertyName("content_type")]
		public string ContentType { get; set; } = string.Empty;

		/// <summary>
		/// ファイル名
		/// </summary>
		[JsonPropertyName("file_name")]
		public string FileName { get; set; } = string.Empty;

		/// <summary>
		/// ファイルサイズ（バイト）
		/// </summary>
		[JsonPropertyName("file_size")]
		public long FileSize { get; set; }

		/// <summary>
		/// 作成日時（テキスト）
		/// </summary>
		[JsonPropertyName("created_date_text")]
		public string CreatedDateText { get; set; } = string.Empty;

		/// <summary>
		/// 作成日時（Tick）
		/// </summary>
		[JsonPropertyName("created_date_tick")]
		public long CreatedDateTick { get; set; }

		/// <summary>
		/// ウイルススキャン結果。0=未スキャン / 1=クリーン / 2=検出。
		/// 一度スキャンしたら保存し、再スキャンしない。
		/// </summary>
		[JsonPropertyName("scan_status")]
		public int ScanStatus { get; set; }
	}
}