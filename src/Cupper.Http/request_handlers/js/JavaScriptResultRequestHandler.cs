using Cupper.Http.Constants;
using Cupper.Http.Exceptions;
using Cupper.Http.Http;
using Cupper.Http.RequestHandlers.Error;
using System;
using System.Collections.Specialized;
using System.IO;
using System.Net;
using System.Net.Http;

namespace Cupper.Http.RequestHandlers.Js
{
    /**
     * レスポンスとしてjsを返すRequestHandler
     *
     * ※2026-08-07 に名前空間を Cupper.Http.RequestHandlers.Css から
     * 　Cupper.Http.RequestHandlers.Js へ修正した（ファイル配置は js\ で、Css は付け間違い）。
     * 　OSS 内の参照は Router / JsonResultRequestHandler の 2 箇所のみで、CupperPro からの参照は無い。
     */
    public class JavaScriptResultRequestHandler : RequestHandlerBase, PathRequestHandler
    {
        private string _content = "";

        public string Content
        {
            get { return _content; }
            set { _content = value; }
        }

        protected override string ContentType 
        { 
            get{ return "text/javascript"; } 
        }

        /**
         * コンストラクタ
         */
        public JavaScriptResultRequestHandler() : base()
        {
        }

        /**
         * ヘッダ受信処理
         */
        protected virtual void ProcessHeaders(HttpRequestInfo info)
        {
        }

        /**
         * データ受信処理
         */
        protected virtual void ProcessData(HttpRequestInfo info)
        {
        }

        /**
         * リクエスト処理
         */
        public void HandleRequest(HttpRequestInfo info, HttpServerResponse response)
        {
            try
            {
                CpLog.Debug($"JS Request : {info} ");

                // 初期値
                Reset();

                // ヘッダ受信処理(Bearer認証の場合、認証エラーが発生したらこの中でUnauthorizedExceptionをスローすること)
                ProcessHeaders(info);

                // データ受信処理
                ProcessData(info);

                // ステータスメッセージ
                StatusMessage = HttpStatusMessages.FromStatusCode(StatusCode);

                // レスポンスを設定
                SetUpResponse(response);

                // 最終更新日付
                response.AddHeader("Date", DateTime.Now.ToString("r"));
                response.AddHeader("Last-Modified", DateTime.Now.ToString("r"));

                // キャッシュしない
                response.AddHeader("Cache-Control", "no-cache, no-store, must-revalidate");

                byte[] buffer = System.Text.Encoding.UTF8.GetBytes(_content);
                response.ContentLength64 = buffer.Length;

                // OutputStream の using は最後の書き込みだけを包む。処理全体を包むと、
                // ProcessHeaders の認証例外（401）より先にストリームが破棄され
                // 既定の 200 空応答で確定してしまう。
                using (Stream responseOutput = response.OutputStream)
                {
                    responseOutput.Write(buffer, 0, buffer.Length);
                    responseOutput.Flush();
                }
            }
            catch (UnauthorizedException ex)
            {
                CpLog.Err("UnauthorizedException: " + ex.Message, ex);

                // 別ハンドラの HandleRequest は呼ばない（エラー処理中の再帰防止）。
                TryWriteSimpleErrorResponse(response, 401, "401 Unauthorized");
            }
            catch (ObjectDisposedException ex)
            {
                // クライアントが切断した場合はログを出力して終了
                CpLog.Warn("ObjectDisposedException: " + ex.Message);
                CpLog.Warn(ex.ToString());
            }
            catch (HttpListenerException ex)
            {
                // クライアント切断や通信系エラー
                CpLog.Warn("HttpListenerException: " + ex.Message);
                CpLog.Warn(ex.ToString());
            }
            catch (IOException ex)
            {
                // クライアント切断などで OutputStream への書き込みに失敗することがある
                CpLog.Warn("IOException: " + ex.Message);
                CpLog.Warn(ex.ToString());
            }
            catch (Exception ex)
            {
                CpLog.Err("Exception: " + ex.Message, ex);
                TryWriteSimpleErrorResponse(response, 500, "500 Internal Server Error");
            }
        }
    }
}
