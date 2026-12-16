using Cupper.Core.Object.Json.Message;

namespace Cupper.Core.Object.Json.Message.Notify
{
    public class WebServerRequestReceivedNotify : JsonMessage
    {
        /**
         * HTTPメソッド
         */
        public string HttpMethod { get; set; } = string.Empty;

        /**
         * URL
         */
        public string URL { get; set; } = string.Empty;

        /**
         * プロトコルバージョン
         */
        public string ProtocolVersion { get; set; } = string.Empty;

        /**
         * リモートIP
         */
        public string RemoteEndPoint { get; set; } = string.Empty;

        /**
         * バリデーション
         */
        public override void Validate()
        {
            // NULLでないことを確認
            ThrowIfNull(HttpMethod, "HttpMethod");
            ThrowIfNull(URL, "URL");
            ThrowIfNull(ProtocolVersion, "ProtocolVersion");
            ThrowIfNull(RemoteEndPoint, "RemoteEndPoint");

            // 空ではないことを確認
            ThrowIfEmpty(HttpMethod, "HttpMethod");
            ThrowIfEmpty(URL, "URL");
            ThrowIfEmpty(ProtocolVersion, "ProtocolVersion");
            ThrowIfEmpty(RemoteEndPoint, "RemoteEndPoint");

        }
    }
}
