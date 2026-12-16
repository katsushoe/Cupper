using System.Text.Json.Serialization;
using Cupper.Mail.Constants;

namespace Cupper.Mail.Models
{
	/// <summary>
	/// ビューフォルダ（<c>folders.folder_type='view'</c>）の絞り込み条件1件（<c>folder_rules</c>）。
	/// 1フォルダに複数ルールを持ち、<see cref="Conj"/> で直前ルールと結合し、<see cref="SortOrder"/> 順に評価する。
	/// </summary>
	public record FolderRuleDTO
	{
		[JsonPropertyName("id")]
		public long ID { get; set; }

		[JsonPropertyName("folder_id")]
		public long FolderId { get; set; }

		/// <summary>対象フィールド。組み込み（<see cref="RuleFieldNames"/>）または <c>attr:&lt;id&gt;</c>。</summary>
		[JsonPropertyName("field")]
		public string Field { get; set; } = string.Empty;

		/// <summary>比較演算子（<see cref="RuleOperatorNames"/>）。</summary>
		[JsonPropertyName("operator")]
		public string Operator { get; set; } = RuleOperatorNames.Equal;

		/// <summary>比較値（TEXT 保持。between は「下限,上限」、is_empty は不要）。</summary>
		[JsonPropertyName("value")]
		public string Value { get; set; } = string.Empty;

		/// <summary>直前ルールとの結合（<see cref="RuleConjNames"/>。先頭ルールでは無視）。</summary>
		[JsonPropertyName("conj")]
		public string Conj { get; set; } = RuleConjNames.And;

		[JsonPropertyName("sort_order")]
		public int SortOrder { get; set; }
	}
}
