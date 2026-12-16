using Cupper.Http.Http;
using System;

namespace Cupper.Http
{
    /**
     * パスごとのリクエストハンドラインターフェース
     * 
     * 戻り値がある場合はリダイレクト。
     */
    public interface PathRequestHandler
    {
        /**
         * リクエストを処理する
         */
        void HandleRequest(HttpRequestInfo info, HttpServerResponse response);
    }
}
