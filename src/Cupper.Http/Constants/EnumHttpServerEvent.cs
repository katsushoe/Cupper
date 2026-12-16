using System;

namespace Cupper.Http.Constants
{
    public enum EnumHttpServerEvent
    {
        StartListen,        // 接続受け付け開始
        Accepted,           // クライアント接続
        RequestReceived,    // リクエスト受信
        Stopped,            // サーバ停止
    }
}
