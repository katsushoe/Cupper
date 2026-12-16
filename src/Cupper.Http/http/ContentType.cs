using System;
using System.Collections.Generic;
using System.Text;
using Cupper.Http.Constants;

namespace Cupper.Http.Http
{
    /**
     * コンテントタイプ(EnumContentType)のラッパークラス
     */
    public class ContentType
    {
        private EnumContentType _type;
        private Dictionary<string, string> _attributes = new Dictionary<string, string>();

        public EnumContentType Type
        {
            get { return _type; }
        }
        public Dictionary<string, string> Attributes
        {
            get { return _attributes; }
        }

        /**
         * コンストラクタ
         */
        public ContentType(EnumContentType type)
        {
            _type = type;
        }

        /**
         * デフォルトのContent-Type
         */
        public static ContentType Default
        {
            get { return new ContentType(EnumContentType.TextPlain); }
        }

        /**
         * フィールド値を取得
         */
        public string? GetFieldValue(string key, string? default_value = null)
        {
            return _attributes.ContainsKey(key) ? _attributes[key] : default_value;
        }

        /**
         * 文字列からコンテントタイプを取得
         *
         * 前後の空白は落とす。RFC 9110 は "type/subtype" と ";" の間の OWS を許容しており、
         * トリムしないと `application/json ; charset=utf-8` のようなヘッダが Unknown になって
         * ボディが解析されないまま空になる（2026-08-07 修正）。
         */
        public static ContentType FromString(string str)
        {
            switch ((str ?? string.Empty).Trim().ToLower())
            {
                case "text/plain":
                    return new ContentType(EnumContentType.TextPlain);

                case "application/x-www-form-urlencoded":
                    return new ContentType(EnumContentType.FormUrlEncoded);

                case "application/json":
                    return new ContentType(EnumContentType.Json);

                case "multipart/form-data":
                    return new ContentType(EnumContentType.MultipartFormData);
            }

            return new ContentType(EnumContentType.Unknown);
        }

        /**
         * 文字列表現
         */
        public override string ToString()
        {
            StringBuilder sb = new StringBuilder();
            foreach(var key in _attributes.Keys)
            {
                string value = _attributes[key];
                sb.Append($"[{key}]={value};");
            }
            return $"{_type};{sb}";
        }
    }
}
