using System;

namespace Cupper.Http.Http
{
    /**
     * HTTP Getメソッドで送られたデータを保持するクラス
     */
    public class GetData : HttpData
    {
        /**
         * 文字列表現
         */
        public override string ToString()
        {
            return $"GetData({base.ToString()})";
        }
    }
}
