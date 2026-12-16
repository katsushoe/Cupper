using Cupper.Http.Constants;
using System;
using static Cupper.Http.LocalHttpServer;

namespace Cupper.Http.@event
{
    public class HttpServerEventDispatcher : EventArgs
    {
        private event HttpServerEventHandler? _client_event;

        public HttpServerEventDispatcher()
        {
        }

        /**
         * イベントハンドラ登録
         */
        public void AddHttpServerEventHandler(HttpServerEventHandler handler)
        {
            _client_event += handler;
        }

        /**
         * イベント発行
         *
         * 購読側（アプリのハンドラ）の例外はここで吸収する。発火元は ThreadPool 上の
         * 待ち受けコールバック（LocalHttpServer.OnRequested 等）のため、例外を素通しすると
         * 未処理例外としてプロセスごと落ちる。ハンドラ単位で捕捉し、1つの購読者の失敗で
         * 他の購読者への通知が止まらないようにする。
         */
        public void FireHttpServerEvent(EnumHttpServerEvent type, string message = "")
        {
            var handlers = _client_event;
            if (handlers == null) return;

            HttpServerEventArgs args = new HttpServerEventArgs(type, message);
            foreach (HttpServerEventHandler handler in handlers.GetInvocationList())
            {
                try
                {
                    handler(this, args);
                }
                catch (Exception ex)
                {
                    CpLog.Err($"HttpServerEvent({type}) のハンドラで例外が発生しました: {ex.Message}", ex);
                }
            }
        }

    }
}
