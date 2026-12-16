using Cupper.Http.Constants;
using System;
using System.IO;
using System.Net;

namespace Cupper.Http.RequestHandlers
{
    /**
     * RequestHandlerの基本クラス
     */
    public abstract class RequestHandlerBase
    {
        private EnumHttpStatusCode _status_code = EnumHttpStatusCode.OK;
        private string _status_message = "OK";

        // ルーティングマップ登録ハンドラは全リクエストで同一インスタンスが再利用され、
        // 応答をインスタンスフィールド（StatusCode / Result）経由で組み立てる。
        // 並行リクエストで応答が混線しないよう、HandleRequest 全体をこのロックで直列化すること。
        protected object HandleLock { get; } = new object();

        protected EnumHttpStatusCode StatusCode
        {
            get { return _status_code; }
            set { _status_code = value; }
        }
        protected string StatusMessage
        {
            get { return _status_message; }
            set { _status_message = value; }
        }

        protected abstract string ContentType { get; }

        /**
         * コンストラクタ
         */
        public RequestHandlerBase()
        {
        }

        /**
         * リセット
         */
        protected void Reset()
        {
            _status_code = EnumHttpStatusCode.OK;
            _status_message = HttpStatusMessages.OK;
        }

        /**
         * エラー応答（401/500 等）を書き込む（フォールバック用の最終手段）
         *
         * 注意:
         * このメソッド内では、別の RequestHandler.HandleRequest() を呼ばないこと。
         * エラー処理中に再度エラーが起きると無限再帰（StackOverflowException）の原因になる。
         */
        protected void TryWriteSimpleErrorResponse(HttpServerResponse response, int statusCode, string message)
        {
            try
            {
                string html =
                    "<!DOCTYPE html>" +
                    "<html>" +
                    "<head>" +
                    "<meta charset=\"UTF-8\">" +
                    $"<title>{EscapeHtml(message)}</title>" +
                    "</head>" +
                    "<body>" +
                    $"<h1>{EscapeHtml(message)}</h1>" +
                    "</body>" +
                    "</html>";

                byte[] buffer = System.Text.Encoding.UTF8.GetBytes(html);

                response.StatusCode = statusCode;
                response.StatusDescription = message;
                response.ContentType = "text/html; charset=UTF-8";

                response.Headers["Cache-Control"] = "no-cache, no-store, must-revalidate";
                response.Headers["Date"] = DateTime.Now.ToString("r");
                response.Headers["Last-Modified"] = DateTime.Now.ToString("r");

                response.ContentLength64 = buffer.Length;

                using (Stream output = response.OutputStream)
                {
                    output.Write(buffer, 0, buffer.Length);
                    output.Flush();
                }
            }
            catch (ObjectDisposedException ex)
            {
                CpLog.Warn("Failed to write error response. Response already disposed: " + ex.Message);
            }
            catch (HttpListenerException ex)
            {
                CpLog.Warn("Failed to write error response. HttpListenerException: " + ex.Message);
            }
            catch (IOException ex)
            {
                CpLog.Warn("Failed to write error response. IOException: " + ex.Message);
            }
            catch (Exception ex)
            {
                // ここでさらに別のハンドラを呼ばない。ログだけ出して終了する。
                CpLog.Err("Failed to write error response: " + ex.Message, ex);
            }
        }

        /**
         * HTMLエスケープ
         */
        protected static string EscapeHtml(string text)
        {
            if (text == null)
            {
                return "";
            }

            return text
                .Replace("&", "&amp;")
                .Replace("<", "&lt;")
                .Replace(">", "&gt;")
                .Replace("\"", "&quot;")
                .Replace("'", "&#39;");
        }

        /**
         * レスポンスを設定
         */
        protected void SetUpResponse(HttpServerResponse response)
        {
            // ステータスコード
            response.StatusCode = (int)_status_code;

            // ステータスメッセージ
            response.StatusDescription = _status_message;

            // Content-Type
            response.ContentType = ContentType;

            // キャッシュ無効化（開発中の www 更新が WebView に即反映されるように）
            response.Headers["Cache-Control"] = "no-store, no-cache, must-revalidate";
            response.Headers["Pragma"] = "no-cache";
        }
    }
}
