using System;

namespace Cupper.Http.Exceptions
{
    /**
     * RoutingMap未初期化例外
     * 
     * ルーターの仕様前にいずれかのタイミングでSetupRoutigns()を呼ばなければならない
     */
    public class RoutingMapNotInitializedException : Exception
    {
        /**
         * コンストラクタ
         */
        public RoutingMapNotInitializedException(string message) : base(message) 
        {
        }
        public RoutingMapNotInitializedException(string message, Exception cause) : base(message, cause)
        {
        }
    }
}
