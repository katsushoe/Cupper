using System;

namespace Cupper.Http.Http
{
    /**
     * HTTP Postメソッドで送られたデータを保持するクラス
     */
    public class PostData : HttpData
    {
        /**
         * 文字列表現
         */
        public override string ToString()
        {
            return $"PostData({base.ToString()})";
        }
    }
}
