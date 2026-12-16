using System;
using System.Net;

namespace Cupper.Core.Object.Json.Message
{
    /**
     * JSONメッセージ
     * 
     * JsonObjectにバリデーション機能を追加したもの。受信直後、送信直前にバリデーションを行う。
     */
    public abstract class JsonMessage : ValidatableJsonObject
    {
        /**
         * JSONデシリアライズ
         */
        public static T JsonDeserialize<T>(string text) where T : JsonMessage
        {
            T obj = CpJsonSerializer.Deserialize<T>(text);

            obj.Validate();

            return obj;
        }

        /**
         * コンストラクタ
         */
        public JsonMessage() : base()
        {
        }
        public JsonMessage(Guid guid) : base(guid)
        {
        }
    }
}
