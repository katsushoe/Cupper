using System;

namespace Cupper.App
{
    public class MailReaderException : Exception
    {
        public MailReaderException() { }
        public MailReaderException(string message) : base(message) { }
        public MailReaderException(string message, Exception inner) : base(message, inner) { }
    }
}
