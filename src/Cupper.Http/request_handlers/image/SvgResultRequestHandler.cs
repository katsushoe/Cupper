using Cupper.Http.Constants;
using Cupper.Http.Exceptions;
using Cupper.Http.Http;
using Cupper.Http.RequestHandlers.Error;
using System;
using System.IO;
using System.Net;

namespace Cupper.Http.RequestHandlers.Image
{
    /**
     * レスポンスとして SVG（image/svg+xml）を返す RequestHandler。
     * SVG はテキスト（XML）なので UTF-8 で送出する。
     */
    public class SvgResultRequestHandler : RequestHandlerBase, PathRequestHandler
    {
        private string _content = "";

        public string Content
        {
            get { return _content; }
            set { _content = value; }
        }

        protected override string ContentType
        {
            get { return "image/svg+xml"; }
        }

        public SvgResultRequestHandler() : base()
        {
        }

        public void HandleRequest(HttpRequestInfo info, HttpServerResponse response)
        {
            try
            {
                Reset();

                StatusMessage = HttpStatusMessages.FromStatusCode(StatusCode);

                SetUpResponse(response);

                response.AddHeader("Date", DateTime.Now.ToString("r"));
                response.AddHeader("Last-Modified", DateTime.Now.ToString("r"));
                response.AddHeader("Cache-Control", "no-cache, no-store, must-revalidate");

                byte[] buffer = System.Text.Encoding.UTF8.GetBytes(_content);
                response.ContentLength64 = buffer.Length;

                // OutputStream の using は最後の書き込みだけを包む（例外時に 200 空応答で確定させない）
                using (Stream responseOutput = response.OutputStream)
                {
                    responseOutput.Write(buffer, 0, buffer.Length);
                    responseOutput.Flush();
                }
            }
            catch (ObjectDisposedException ex)
            {
                CpLog.Warn("ObjectDisposedException: " + ex.Message);
                CpLog.Warn(ex.ToString());
            }
            catch (HttpListenerException ex)
            {
                CpLog.Warn("HttpListenerException: " + ex.Message);
                CpLog.Warn(ex.ToString());
            }
            catch (IOException ex)
            {
                CpLog.Warn("IOException: " + ex.Message);
                CpLog.Warn(ex.ToString());
            }
            catch (Exception ex)
            {
                CpLog.Err("Exception: " + ex.Message, ex);

                // 別ハンドラの HandleRequest は呼ばない（エラー処理中の再帰防止）。
                TryWriteSimpleErrorResponse(response, 500, "500 Internal Server Error");
            }
        }
    }
}
