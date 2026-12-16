namespace Cupper.Core.Tasks
{
	/// <summary>
	/// コマンド失敗の記録（1件）。例外実体は保持せず文字列化して持つため、
	/// メモリを抱え込まず、そのままモニタ API で JSON 配信できる。
	/// </summary>
	/// <param name="CommandName">失敗したコマンド名（ループ自体の失敗は "&lt;loop&gt;"）。</param>
	/// <param name="Message">例外メッセージ。</param>
	/// <param name="StackTrace">スタックトレース（無ければ null）。</param>
	/// <param name="At">発生時刻。</param>
	public record TaskFailure(string CommandName, string Message, string? StackTrace, DateTime At);
}
