using System;
using Cupper.Mail.Models;

namespace Cupper.Mail.Events
{
    public class MailSavingProgressEventArg : EventArgs
    {
        private string _account;
		private int _current;
        private int _total;

        public string Account
        {
            get { return _account; }
            set { _account = value; }
		}

		public int Current {
            get { return _current; }
			set             {
                _current = value;
			}
		}
        public int Total
        {
            get { return _total; }
            set
            {
                _total = value;
			}
		}

        public MailSavingProgressEventArg()
        {
            _account = string.Empty;
			_current = 0;
            _total = 0;
		}

		public MailSavingProgressEventArg(string account, int current, int total)
        {
            _account = account ?? string.Empty;
			_current = current;
            _total = total;
		}
    }
}
