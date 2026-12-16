using System;
using Cupper.Mail.Models;

namespace Cupper.Mail.Events
{
    public class MailLoadingFinishedEventArg : EventArgs
    {
        private string _account;
        private int _total;

        /// <summary>この受信完了を発生させた受信タスクの識別子（ログのタグ用）。</summary>
        public string TaskId { get; set; } = string.Empty;

        public string Account
        {
            get { return _account; }
            set { _account = value; }
		}

        public int Total
        {
            get { return _total; }
            set
            {
                _total = value;
			}
		}

        public MailLoadingFinishedEventArg()
        {
            _account = string.Empty;
            _total = 0;
		}

		public MailLoadingFinishedEventArg(string account, int total)
        {
            _account = account ?? string.Empty;
            _total = total;
		}
    }
}
