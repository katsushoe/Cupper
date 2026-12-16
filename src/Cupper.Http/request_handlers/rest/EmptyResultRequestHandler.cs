
using Cupper.Http.Http;
using Cupper.Core.Object.Json;

namespace Cupper.Http.RequestHandlers.Rest
{
    /**
     * REST APIで空ののJsonを返すRequestHandler
     */
    public class EmptyResultRequestHandler : RestApiResultRequestHandlerBase<EmptyJson>
    {
        protected override string ContentType
        {
            get { return "text/json; charset=UTF-8"; }
        }

        /**
         * コンストラクタ
         */
        public EmptyResultRequestHandler() : base() 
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
            SetSuccessResponse(new EmptyJson());
        }
    }
}
