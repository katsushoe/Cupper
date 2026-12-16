using System.Text.Json.Serialization;

namespace Cupper.Mail.Models
{
	/// <summary>
	/// 受信サイクル1回分の記録（sync_logs）。取り込み件数・状態・エラーを保持する。
	/// </summary>
	public record SyncLogDTO
	{
		/// <summary>主キーID</summary>
		[JsonPropertyName("ID")]
		public long ID { get; set; }

		/// <summary>アカウントID</summary>
		[JsonPropertyName("account_id")]
		public long AccountId { get; set; }

		/// <summary>アカウント種別（POP3/IMAP）</summary>
		[JsonPropertyName("account_type")]
		public string AccountType { get; set; } = string.Empty;

		/// <summary>アカウント名（表示用）</summary>
		[JsonPropertyName("account_name")]
		public string AccountName { get; set; } = string.Empty;

		/// <summary>受信開始時刻（Tick, UTC）</summary>
		[JsonPropertyName("started_at_tick")]
		public long StartedAtTick { get; set; }

		/// <summary>受信終了時刻（Tick, UTC）</summary>
		[JsonPropertyName("finished_at_tick")]
		public long FinishedAtTick { get; set; }

		/// <summary>新規取り込み件数</summary>
		[JsonPropertyName("saved_count")]
		public int SavedCount { get; set; }

		/// <summary>状態（ok / error / offline）</summary>
		[JsonPropertyName("status")]
		public string Status { get; set; } = string.Empty;

		/// <summary>メッセージ（エラー理由など）</summary>
		[JsonPropertyName("message")]
		public string Message { get; set; } = string.Empty;
	}
}
