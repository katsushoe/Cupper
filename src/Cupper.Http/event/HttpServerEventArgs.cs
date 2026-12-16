
using Cupper.Http.Constants;
using System;

namespace Cupper.Http.@event
{
    public class HttpServerEventArgs : EventArgs
    {
        private EnumHttpServerEvent _type;
        private string _message;

        public HttpServerEventArgs(EnumHttpServerEvent type, string message)
        {
            _type = type;
            _message = message;
        }

        public EnumHttpServerEvent Type
        {
            get { return _type; }
        }

        public string Message
        {
            get { return _message; }
        }
    }
}
