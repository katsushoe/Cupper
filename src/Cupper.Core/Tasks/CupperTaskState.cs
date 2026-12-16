namespace Cupper.Core.Tasks
{
	/// <summary>
	/// CupperTask / CupperProcessor の実行状態。モニタ（プロセッサモニタ／タスクモニタ）表示に使う。
	/// </summary>
	public enum CupperTaskState
	{
		/// <summary>生成済み・未開始。</summary>
		Created,

		/// <summary>稼働中（コマンド処理中またはコマンド待ち）。</summary>
		Running,

		/// <summary>アイドル（一定時間コマンドが無く、資源を解放した状態）。</summary>
		Idle,

		/// <summary>停止要求を受けて停止処理中。</summary>
		Stopping,

		/// <summary>停止完了。</summary>
		Stopped,

		/// <summary>ループが例外で異常終了した。</summary>
		Faulted,
	}
}
