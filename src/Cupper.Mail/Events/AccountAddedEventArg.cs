using System;
using Cupper.Mail.Models;

namespace Cupper.Mail.Events
{
    public class AccountAddedEventArg : EventArgs
    {
        private AccountDTO _accountAdded;

        public AccountDTO AccountAdded => _accountAdded;

        public AccountAddedEventArg(AccountDTO accountAdded)
        {
            _accountAdded = accountAdded;
        }
    }
}
