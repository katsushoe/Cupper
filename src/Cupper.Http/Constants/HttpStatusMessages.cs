using System;
using System.Collections.Generic;

namespace Cupper.Http.Constants
{
    /**
     * HTTPステータメッセージ
     */
    public class HttpStatusMessages
    {
        public static readonly string UNKNOWN = "Unknown";

        public static readonly string OK = "OK";
        public static readonly string NOT_FOUND = "Not Found";
        public static readonly string INTERNAL_SERVER_ERROR = "public Server Error";

        private static Dictionary<EnumHttpStatusCode, string> _map = new Dictionary<EnumHttpStatusCode, string>()
        {
            { EnumHttpStatusCode.OK, OK },
            { EnumHttpStatusCode.NOT_FOUND, NOT_FOUND },
            { EnumHttpStatusCode.INTERNAL_SERVER_ERROR, INTERNAL_SERVER_ERROR },
        };

        public static string FromStatusCode(EnumHttpStatusCode status)
        {
            return _map.ContainsKey(status) ? _map[status] : UNKNOWN;
        }
    }
}
