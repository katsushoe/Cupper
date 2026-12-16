using Cupper.Http.Constants;
using Cupper.Http.Exceptions;
using Cupper.Http.Http;
using Cupper.Http.RequestHandlers.Error;
using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading;

namespace Cupper.Http.RequestHandlers.Image
{
    /**
     * アイコン画像(image/x-icon)を返すRequestHandler
     *
     * .ico ファイルはデコード・再エンコードせず、ファイルのバイト列をそのまま配信する
     * （旧実装は SkiaSharp で PNG に再エンコードしており、ICO をデコードできない環境では
     * 200 空応答になるうえ、SKBitmap/SKData のネイティブリソースがリクエストごとにリークしていた）。
     */
    public class ImageIconResultRequestHandler : RequestHandlerBase, PathRequestHandler
    {
        private const string ERROR_IMAGE_PATH = "error.png";

        private string _image_path = string.Empty;

        protected override string ContentType
        {
            get { return "image/x-icon"; }
        }

        /**
         * コンストラクタ
         */
        public ImageIconResultRequestHandler() : base() 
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
         * 失敗レスポンス
         */
        public PathRequestHandler SetFailureResponse(string error_image_path = ERROR_IMAGE_PATH)
        {
            if (error_image_path == string.Empty || !File.Exists(error_image_path))
            {
                error_image_path = ERROR_IMAGE_PATH;
            }

            _image_path = error_image_path;

            return this;
        }

        /**
         * 成功レスポンス
         */
        public PathRequestHandler SetSuccessResponse(string image_path)
        {
            if (!File.Exists(image_path))
            {
                throw new ImageNotFoundException($"Image file not found: {image_path}");
            }

            _image_path = image_path;

            return this;
        }

        /**
         * リクエスト処理
         */
        public void HandleRequest(HttpRequestInfo info, HttpServerResponse response)
        {
            try
            {
                CpLog.Debug($"ICO Request : {info} ");

                // 初期値
                Reset();

                // ヘッダ受信処理(Bearer認証の場合、認証エラーが発生したらこの中でUnauthorizedExceptionをスローすること)
                ProcessHeaders(info);

                // データ処理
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

                // アイコンファイルをそのまま配信する（未設定・消失時は 200 空応答ではなく 404 を返す）
                if (string.IsNullOrEmpty(_image_path) || !File.Exists(_image_path))
                {
                    CpLog.Warn($"アイコンファイルが見つかりません: '{_image_path}'");
                    TryWriteSimpleErrorResponse(response, 404, "404 Not Found");
                    return;
                }

                byte[] buffer = File.ReadAllBytes(_image_path);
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
