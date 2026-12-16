using System;
using Cupper.Mail.Models;

namespace Cupper.Mail.Events
{
    public class MailSavingFinishedEventArg : EventArgs
    {
        private string _account;
        private int _total;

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

        public MailSavingFinishedEventArg()
        {
            _account = string.Empty;
            _total = 0;
		}

		public MailSavingFinishedEventArg(string account, int total)
        {
            _account = account ?? string.Empty;
            _total = total;
		}
    }
}
