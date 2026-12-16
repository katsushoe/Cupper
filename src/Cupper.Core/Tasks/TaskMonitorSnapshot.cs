namespace Cupper.Core.Tasks
{
	/// <summary>
	/// CupperTask / CupperProcessor の処理状況スナップショット。
	/// 将来の CupperMail「プロセッサモニタ／タスクモニタ」ダイアログ表示用に、
	/// CupperService の API（例: GET /api/tasks）で配信することを想定する。
	/// </summary>
	public record TaskMonitorSnapshot
	{
		/// <summary>インスタンス識別子。</summary>
		public Guid Id { get; init; }

		/// <summary>表示名。</summary>
		public string Name { get; init; } = string.Empty;

		/// <summary>種別（"Task" / "Processor"）。</summary>
		public string Kind { get; init; } = "Task";

		/// <summary>実行状態。</summary>
		public CupperTaskState State { get; init; }

		/// <summary>高優先レーンの未処理コマンド数。</summary>
		public int HighQueueDepth { get; init; }

		/// <summary>通常レーンの未処理コマンド数。</summary>
		public int NormalQueueDepth { get; init; }

		/// <summary>実行中コマンド名（無ければ null）。</summary>
		public string? CurrentCommand { get; init; }

		/// <summary>これまでに処理を試みたコマンド総数。</summary>
		public long ProcessedCount { get; init; }

		/// <summary>これまでに失敗したコマンド総数。</summary>
		public long FailedCount { get; init; }

		/// <summary>直近のエラー履歴（新しい順・上限あり）。先頭が最新エラー。</summary>
		public IReadOnlyList<TaskFailure> RecentErrors { get; init; } = Array.Empty<TaskFailure>();

		/// <summary>このスナップショットの取得時刻。</summary>
		public DateTime UpdatedAt { get; init; }
	}
}
