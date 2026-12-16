using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Cupper.Mail.Models
{
	/// <summary>送信するメールの内容（Alpha 基本：宛先・件名・本文）。</summary>
	public record SendMessageDTO
	{
		/// <summary>宛先（To）。メールアドレスのリスト。</summary>
		[JsonPropertyName("to")]
		public List<string> To { get; set; } = new();

		/// <summary>Cc。</summary>
		[JsonPropertyName("cc")]
		public List<string> Cc { get; set; } = new();

		/// <summary>Bcc。</summary>
		[JsonPropertyName("bcc")]
		public List<string> Bcc { get; set; } = new();

		/// <summary>件名。</summary>
		[JsonPropertyName("subject")]
		public string Subject { get; set; } = string.Empty;

		/// <summary>本文。<see cref="IsHtml"/> が true のときは HTML、false のときはプレーンテキスト。</summary>
		[JsonPropertyName("body")]
		public string Body { get; set; } = string.Empty;

		/// <summary>本文が HTML かどうか（true=HTML, false=テキスト）。</summary>
		[JsonPropertyName("isHtml")]
		public bool IsHtml { get; set; }

		/// <summary>
		/// 返信元メールの Message-ID（例: "&lt;abc@example.com&gt;"）。空なら In-Reply-To を付けない。
		/// 値の組み立ては呼び出し側の責務（OSS は非空なら設定するだけ）。
		/// </summary>
		[JsonPropertyName("inReplyTo")]
		public string InReplyTo { get; set; } = string.Empty;

		/// <summary>
		/// References ヘッダ値（空白区切りの Message-ID 列。返信元の References + 返信元 Message-ID）。
		/// 空なら付けない。値の組み立ては呼び出し側の責務。
		/// </summary>
		[JsonPropertyName("references")]
		public string References { get; set; } = string.Empty;

		/// <summary>添付ファイル。HTML本文から cid 参照されているものはインライン(LinkedResource)、
		/// それ以外は通常の添付として送信される。</summary>
		[JsonPropertyName("attachments")]
		public List<SendAttachmentDTO> Attachments { get; set; } = new();
	}

	/// <summary>送信メールの添付ファイル1件（データは Base64）。</summary>
	public record SendAttachmentDTO
	{
		/// <summary>ファイル名。</summary>
		[JsonPropertyName("fileName")]
		public string FileName { get; set; } = string.Empty;

		/// <summary>MIME タイプ（例: image/png）。空なら application/octet-stream 扱い。</summary>
		[JsonPropertyName("mimeType")]
		public string MimeType { get; set; } = string.Empty;

		/// <summary>Content-ID。HTML本文の <c>cid:</c> 参照と突き合わせる。</summary>
		[JsonPropertyName("contentId")]
		public string ContentId { get; set; } = string.Empty;

		/// <summary>ファイル内容（Base64）。</summary>
		[JsonPropertyName("data")]
		public string Data { get; set; } = string.Empty;
	}
}
