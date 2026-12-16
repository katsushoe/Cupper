using System;

namespace Cupper.Http.Constants
{
    public enum EnumContentType
    {
        Unknown,

        TextPlain,          // Content-Type: text/plain; charset=xxx;
        FormUrlEncoded,     // Content-Type: application/x-www-form-urlencoded;
        Json,               // Content-Type: application/json;
        MultipartFormData,  // Content-Type: multipart/form-data; boundary=xxx;
    }
}
