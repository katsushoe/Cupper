using System;

namespace Cupper.Http.Constants
{
    /**
     * HTTPステータスコード
     */
    public enum EnumHttpStatusCode
    {
        Unknown,

        OK = 200,
        UNAUTHORIZED = 401,
        NOT_FOUND = 404,
        INTERNAL_SERVER_ERROR = 500,
    }
}
