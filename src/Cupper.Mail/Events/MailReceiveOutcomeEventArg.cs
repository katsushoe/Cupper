using System;
using Cupper.Mail.Constants;

namespace Cupper.Mail.Events
{
	/// <summary>
	/// 1アカウントの受信サイクルが終わったときの通知。
	/// 成功・失敗・スキップを問わず、1サイクルにつきちょうど1回だけ発生する。
	/// </summary>
	public class MailReceiveOutcomeEventArg : EventArgs
	{
		/// <summary>対象アカウント名。</summary>
		public string Account { get; }

		/// <summary>このサイクルの結末。</summary>
		public EnumReceiveResult Result { get; }

		/// <summary>失敗理由（<see cref="EnumReceiveResult.Failed"/> のときのみ非 null）。</summary>
		public string? Error { get; }

		/// <summary>このサイクルで保存した新着メール件数（失敗時は失敗するまでに保存した件数）。</summary>
		public int SavedCount { get; }

		/// <summary>この受信サイクルを実行した受信タスクの識別子（ログのタグ用）。</summary>
		public string TaskId { get; set; } = string.Empty;

		/// <summary>
		/// 認証エラーの連続回数（認証エラー以外の結末では 0）。
		/// 認証エラーは設定を直すまで解決しないため、受信タスクはこの回数に応じて自動受信を控える。
		/// </summary>
		public int ConsecutiveAuthFailures { get; init; }

		/// <summary>
		/// 認証エラーで自動受信を控えている場合の、次に自動受信を試みる時刻（UTC）。控えていなければ null。
		/// 手動受信（<c>AccountManager.ReceiveNow(ignoreBackoff: true)</c>）とアカウント設定の更新は、この時刻を待たない。
		/// </summary>
		public DateTimeOffset? NextAttemptAt { get; init; }

		/// <summary>
		/// このサイクルは認証エラーのバックオフ中のため、サーバーへ接続せずに見送ったか。
		/// true のとき <see cref="Result"/> は Failed、<see cref="Error"/> は直前の認証エラーの理由。
		/// </summary>
		public bool Deferred { get; init; }

		public MailReceiveOutcomeEventArg(string account, EnumReceiveResult result, string? error, int savedCount)
		{
			Account = account ?? string.Empty;
			Result = result;
			Error = error;
			SavedCount = savedCount;
		}
	}
}
