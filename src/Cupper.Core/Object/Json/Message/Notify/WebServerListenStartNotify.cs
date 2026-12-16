using Cupper.Core.Object.Json.Message;

namespace Cupper.Core.Object.Json.Message.Notify
{
    /**
     * Webサーバ開始通知
     */
    public class WebServerListenStartNotify : JsonMessage
    {
        /**
         * Webルート
         */
        public string Root { get; set; } = string.Empty;

        /**
         * ポート番号
         */
        public int Port { get; set; }

        /**
         * バリデーション
         */
        public override void Validate()
        {
            // NULLでないことを確認
            ThrowIfNull(Root, "Root");
            ThrowIfNull(Port, "Port");

            // 空ではないことを確認
            ThrowIfEmpty(Root, "Root");

            // 負でないことを確認
            ThrowIfMinus(Port, "Port");
        }
    }
}
