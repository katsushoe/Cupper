using System;

namespace Cupper.Mail.Events
{
	/// <summary>
	/// メール受信が失敗（接続・認証エラー等）したときの通知。
	/// </summary>
	public class MailLoadingFailedEventArg : EventArgs
	{
		/// <summary>対象アカウント名。</summary>
		public string Account { get; set; }

		/// <summary>失敗理由（例外メッセージ）。</summary>
		public string Message { get; set; }

		/// <summary>この失敗を発生させた受信タスクの識別子（ログのタグ用）。</summary>
		public string TaskId { get; set; } = string.Empty;

		public MailLoadingFailedEventArg()
		{
			Account = string.Empty;
			Message = string.Empty;
		}

		public MailLoadingFailedEventArg(string account, string message)
		{
			Account = account ?? string.Empty;
			Message = message ?? string.Empty;
		}
	}
}
