using System;
using System.Collections.Generic;

namespace Cupper.Mail.Events
{
	/// <summary>
	/// 全アカウントの受信処理が完了したときの通知。失敗したアカウントの一覧を持つ。
	/// </summary>
	public class MailReceiveCompletedEventArg : EventArgs
	{
		/// <summary>受信に失敗したアカウントの一覧（成功のみなら空）。</summary>
		public IReadOnlyList<MailLoadingFailedEventArg> Failures { get; }

		public MailReceiveCompletedEventArg()
		{
			Failures = Array.Empty<MailLoadingFailedEventArg>();
		}

		public MailReceiveCompletedEventArg(IReadOnlyList<MailLoadingFailedEventArg> failures)
		{
			Failures = failures ?? Array.Empty<MailLoadingFailedEventArg>();
		}
	}
}
