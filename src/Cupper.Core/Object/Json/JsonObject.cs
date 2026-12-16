using System;
using System.Text.Json.Serialization;

namespace Cupper.Core.Object.Json
{
	/**
     * Jsonオブジェクトの基本クラス
     * 
     * =>ToJson()メソッドによってJSONテキストに変換できるクラス
     */
	public abstract class JsonObject : CpObject
    {
        [JsonIgnore]
        public override Guid GUID { get; set; }

        /**
         * コンストラクタ
         */
        public JsonObject()
        {
            GUID = base.GUID;
        }
        public JsonObject(Guid guid)
        {
            GUID = guid;
        }

        /**
         * Json化
         * 
         * こちらのシリアライザは「実行時シリアライザ」。コンパイル時ではなく「実行時にコールされたオブジェクトのクラス」でシリアライズを行います。
         * 
         * ※中間の継承クラスや全く継承関係のないクラスでシリアライズすることはできないことに注意
         * 
         * 例）
         * class Item : JsonObject
         * {
         *    public int Price = 100;
         * }
         * class Book : Item
         * {
         *    public int Pages = 50;
         * }
         * Console.WriteLine(new Book().ToJson());           // { "Price": 100, "Pages": 50 }
         */
        public string ToJson()
        {
            return CpJsonSerializer.Serialize(this, GetType());
        }

        /**
         * 文字列化
         */
        public override string ToString()
        {
            return ToJson();
        }
    }
}
