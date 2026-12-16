using System;

namespace Cupper.Http.Exceptions
{
    /**
     * 未認証例外
     * 
     * Bearer認証で不正なトークンが指定された、またはヘッダがなかったなどの場合に発生する例外
     */
    public class UnauthorizedException : Exception
    {
        /**
         * コンストラクタ
         */
        public UnauthorizedException(string message) : base(message) 
        {
        }
        public UnauthorizedException(string message, Exception cause) : base(message, cause)
        {
        }
    }
}
