using Cupper.Http.Constants;
using Cupper.Http.Exceptions;
using Cupper.Http.Http;
using System;
using System.IO;
using System.Net;

namespace Cupper.Http.RequestHandlers.Html
{
	/**
     * レスポンスとしてHTMLを返すRequestHandler
     */
	public class HtmlResultRequestHandler : RequestHandlerBase, PathRequestHandler
	{
		private string _content = "";

		public string Content
		{
			get { return _content; }
			set { _content = value ?? ""; }
		}

		protected override string ContentType
		{
			get { return "text/html; charset=UTF-8"; }
		}

		/**
         * コンストラクタ
         */
		public HtmlResultRequestHandler() : base()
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
				CpLog.Debug($"REST API Request : {info} ");

				// 初期値
				Reset();

				// ヘッダ受信処理
				// Bearer認証の場合、認証エラーが発生したらこの中でUnauthorizedExceptionをスローすること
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

				// HTMLを返す
				WriteHtmlResponse(response, _content, StatusCode);
			}
			catch (UnauthorizedException ex)
			{
				CpLog.Err("UnauthorizedException: " + ex.Message, ex);

				// 重要:
				// ここで UnauthorizedErrorRequestHandler.HandleRequest() を呼ばない。
				// それを呼ぶと、同じ HtmlResultRequestHandler.HandleRequest() に戻って再帰する可能性がある。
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

				// 重要:
				// ここで ServerErrorRequestHandler.HandleRequest() を呼ばない。
				// それを呼ぶと、エラー応答の生成中にまた例外が出た場合に無限再帰する。
				TryWriteSimpleErrorResponse(response, 500, "500 Internal Server Error");
			}
		}

		/**
         * 通常のHTMLレスポンスを書き込む
         */
		private void WriteHtmlResponse(HttpServerResponse response, string html, EnumHttpStatusCode statusCode)
		{
			byte[] buffer = System.Text.Encoding.UTF8.GetBytes(html ?? "");

			response.StatusCode = (int)statusCode;
			response.ContentType = ContentType;
			response.ContentLength64 = buffer.Length;

			using (Stream responseOutput = response.OutputStream)
			{
				responseOutput.Write(buffer, 0, buffer.Length);
				responseOutput.Flush();
			}
		}

		// エラー応答の書き込みは基底の TryWriteSimpleErrorResponse を使用する
		// （CSS/JS/PNG/ICO ハンドラと共通化。別ハンドラの HandleRequest を呼ぶ再帰は禁止）。
	}
}
