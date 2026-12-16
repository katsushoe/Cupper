using System.Text.Json.Serialization;

namespace Cupper.Mail.Models
{
	/// <summary>
	/// メールへ付与した拡張属性の値（EAV・<c>mail_attribute_values</c>）。
	/// PK=(mail_id, attribute_id)。<see cref="Value"/> は TEXT 保持で、型に応じて比較側で CAST する。
	/// </summary>
	public record MailAttributeValueDTO
	{
		[JsonPropertyName("mail_id")]
		public long MailId { get; set; }

		[JsonPropertyName("attribute_id")]
		public long AttributeId { get; set; }

		[JsonPropertyName("value")]
		public string Value { get; set; } = string.Empty;
	}
}
