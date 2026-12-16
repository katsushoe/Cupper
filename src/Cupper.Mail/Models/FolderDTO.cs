using System.Text.Json.Serialization;

namespace Cupper.Mail.Models
{
	/// <summary>
	/// アカウントのフォルダ1件（システムフォルダ＝受信トレイ/送信済み/ごみ箱、または将来のビューフォルダ）。
	/// folder_type は小文字文字列（inbox/sent/trash/view）。parent_id=0 はアカウント直下。
	/// </summary>
	public record FolderDTO
	{
		[JsonPropertyName("id")]
		public long ID { get; set; }

		[JsonPropertyName("account_id")]
		public long AccountId { get; set; }

		[JsonPropertyName("parent_id")]
		public long ParentId { get; set; }

		[JsonPropertyName("folder_type")]
		public string FolderType { get; set; } = string.Empty;

		[JsonPropertyName("name")]
		public string Name { get; set; } = string.Empty;

		[JsonPropertyName("sort_order")]
		public int SortOrder { get; set; }

		[JsonPropertyName("is_system")]
		public bool IsSystem { get; set; } = true;

		[JsonPropertyName("created_at_tick")]
		public long CreatedAtTick { get; set; }
	}
}
