using Cupper.Http.Constants;
using Cupper.Http.Http;
using Cupper.Http.RequestHandlers.Html;
using System;

namespace Cupper.Http.RequestHandlers.Error
{
    /**
     * 「404 Not Found」を返すRequestHandler
     */
    public class NotFoundRequestHandler : HtmlResultRequestHandler
	{
        /**
         * コンストラクタ
         */
        public NotFoundRequestHandler() : base() 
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
            StatusCode = EnumHttpStatusCode.NOT_FOUND;

            Content = "404 Not Found";
        }
    }
}
