using System;
using Cupper.Mail.Models;

namespace Cupper.Mail.Events
{
    public class AccountUpdatedEventArg : EventArgs
    {
        private AccountDTO _accountUpdated;

        public AccountDTO AccountUpdated => _accountUpdated;

        public AccountUpdatedEventArg(AccountDTO accountUpdated)
        {
			_accountUpdated = accountUpdated;
        }
    }
}
