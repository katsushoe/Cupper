using Cupper.Http.Constants;
using Cupper.Http.Http;
using Cupper.Http.RequestHandlers.Html;
using System;

namespace Cupper.Http.RequestHandlers.Error
{
    /**
     * 「500 public Server Error」を返すRequestHandler
     */
    public class ServerErrorRequestHandler : HtmlResultRequestHandler
	{
        /**
         * コンストラクタ
         */
        public ServerErrorRequestHandler() : base()
        {
        }

        /**
         * ヘッダ受信処理
         */
        protected override void ProcessHeaders(HttpRequestInfo info)
        {
        }

        /**
         * データ受信処理
         */
        protected override void ProcessData(HttpRequestInfo info)
        {
            StatusCode = EnumHttpStatusCode.INTERNAL_SERVER_ERROR;

            Content = "500 public Server Error";
        }
    }
}
