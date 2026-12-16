using System.Text.Json.Serialization;
using Cupper.Mail.Constants;

namespace Cupper.Mail.Models
{
	/// <summary>
	/// 属性（カスタムフィールド）の定義1件（<c>mail_attributes</c>）。
	/// ユーザーが属性名と型を自由に定義し、メールに値を付与してビューフォルダの絞り込みに使う。
	/// </summary>
	public record MailAttributeDTO
	{
		[JsonPropertyName("id")]
		public long ID { get; set; }

		/// <summary>表示名（例: 対応フラグ／得意先フラグ／納期）。</summary>
		[JsonPropertyName("name")]
		public string Name { get; set; } = string.Empty;

		/// <summary>値型（<see cref="AttributeTypeNames"/>: int/enum/bool/date/decimal/text）。</summary>
		[JsonPropertyName("type")]
		public string Type { get; set; } = AttributeTypeNames.Text;

		/// <summary>enum の選択肢（CSV/JSON）。enum 以外は空。</summary>
		[JsonPropertyName("options")]
		public string Options { get; set; } = string.Empty;

		[JsonPropertyName("sort_order")]
		public int SortOrder { get; set; }

		[JsonPropertyName("created_at_tick")]
		public long CreatedAtTick { get; set; }

		/// <summary>型名を列挙へ。</summary>
		[JsonIgnore]
		public EnumAttributeType TypeEnum => AttributeTypeNames.Parse(Type);
	}
}
