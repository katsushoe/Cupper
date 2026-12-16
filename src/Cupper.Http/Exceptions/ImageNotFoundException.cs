using System;

namespace Cupper.Http.Exceptions
{
    /**
     * 画像データが見つからなかった場合の例外
     */
    public class ImageNotFoundException : Exception
    {
        /**
         * コンストラクタ
         */
        public ImageNotFoundException(string message) : base(message) 
        {
        }
        public ImageNotFoundException(string message, Exception cause) : base(message, cause)
        {
        }
    }
}
