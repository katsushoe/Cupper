namespace Cupper.Core.Tasks
{
	/// <summary>
	/// コマンドの優先度レーン。High はユーザー起因の即応処理（例: クリック時の本文取得）、
	/// Normal はバックグラウンド処理（例: 受信・先読み・保存期限）に使う。
	/// </summary>
	public enum CommandPriority
	{
		/// <summary>高優先レーン。長時間コマンドの合間に割り込んで先に実行される。</summary>
		High,

		/// <summary>通常レーン。</summary>
		Normal,
	}
}
