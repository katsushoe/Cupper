using Cupper.Http.Constants;
using Cupper.Http.Http;
using Cupper.Http.RequestHandlers.Html;
using System;

namespace Cupper.Http.RequestHandlers.Error
{
    /**
     * 「401 Unauthorized」を返すRequestHandler
     */
    public class UnauthorizedErrorRequestHandler : HtmlResultRequestHandler
	{
        /**
         * コンストラクタ
         */
        public UnauthorizedErrorRequestHandler() : base() 
        { 
        }

        /**
         * ヘッダ受信処理
         */
        protected override void ProcessHeaders(HttpRequestInfo info)
        {
        }

        /**
         * 受信データ処理
         */
        protected override void ProcessData(HttpRequestInfo info)
        {
            StatusCode = EnumHttpStatusCode.UNAUTHORIZED;

            Content = "401 Unauthorized";
        }
    }
}
