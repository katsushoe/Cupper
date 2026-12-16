using Cupper.Http.Constants;
using Cupper.Http.Exceptions;
using Cupper.Http.API;
using Cupper.Http.Http;
using Cupper.Http.RequestHandlers.Error;
using Cupper.Core.Object.Json;
using System;
using System.Net;

namespace Cupper.Http.RequestHandlers.Rest
{
    /**
     * REST APIでJsonObjectの配列を返すRequestHandler
     */
    public abstract class RestApiListResultRequestHandlerBase<T, S> :
        RequestHandlerBase, PathRequestHandler
        where T : List<S>, new()
        where S : JsonObject
	{
        private RestApiListResult<T, S> _result = new();
        protected RestApiListResult<T, S> Result
        {
            get { return _result; }
            set { _result = value; }
        }

        protected override string ContentType
        {
            get { return "text/json; charset=UTF-8"; }
        }

        /**
         * コンストラクタ
         */
        public RestApiListResultRequestHandlerBase() : base()
        {
        }

        /**
         * ヘッダ受信処理
         */
        protected abstract void ProcessHeaders(HttpRequestInfo info);

        /**
         * データ受信処理
         */
        protected abstract void ProcessData(HttpRequestInfo info);

        /**
         * 失敗レスポンス
         */
        protected void SetFailureResponse(string error_message)
        {
            _result = new RestApiListResult<T, S>()
            {
                Result = EnumRestApiResultCode.NG,
                Message = error_message,
                Payload = null
            };
        }

        /**
         * 成功レスポンス
         */
        protected void SetSuccessResponse(T? result = null)
        {
            _result = new RestApiListResult<T, S>()
            {
                Result = EnumRestApiResultCode.OK,
                Message = "OK",
                Payload = result
            };
        }

        /**
         * リクエスト処理
         */
        public void HandleRequest(HttpRequestInfo info, HttpServerResponse response)
        {
            // 共有インスタンスの _result / StatusCode を使うため、リクエスト単位で直列化する
            lock (HandleLock)
            {
            try
            {
                CpLog.Debug($"REST API Request : {info} ");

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

                // 返却用JSONデータを取得
                string json = _result.ToJson();

                // レスポンス JSON はメール本文等を含むためログに全文を出さない（サイズのみ）
                CpLog.Debug($"HandleRequest result(json): {json.Length} chars");

                // JSONを返す
                byte[] buffer = System.Text.Encoding.UTF8.GetBytes(json);

                response.ContentLength64 = buffer.Length;

                response.OutputStream.Write(buffer, 0, buffer.Length);
                response.OutputStream.Flush();

            }
            catch (UnauthorizedException ex)
            {
                // 認証例外が発生したら401レスポンスを返す
                (new UnauthorizedErrorRequestHandler()).HandleRequest(info, response);

                CpLog.Err($"Exception: " + ex.Message, ex);
            }
            catch (ObjectDisposedException ex)
            {
                // クライアントが切断した場合はログを出力して終了
                CpLog.Warn($"Exception: " + ex.Message);
                CpLog.Warn(ex.ToString());
            }
            catch (Exception ex)
            {
                // その他の例外が発生したら500レスポンスを返す
                new ServerErrorRequestHandler().HandleRequest(info, response);

                CpLog.Err($"Exception: " + ex.Message, ex);
            }
            finally
            {
                response.OutputStream.Close();
            }
            }
        }
    }
}
