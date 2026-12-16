using System;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Xml;

namespace Cupper.Core
{
    public static class CsExtension
    {
        /// <summary>
        /// JSON
        /// </summary>
        /// <param name="obj"></param>
        /// <param name="indented"></param>
        /// <returns></returns>
        // JsonSerializerOptions は型メタデータをインスタンス単位でキャッシュするため、
        // 呼び出しごとに new せず、設定の組み合わせごとに使い回す。
        private static readonly JsonSerializerOptions _indentedOptions = new JsonSerializerOptions
        {
            WriteIndented = true,
            // Unicodeエスケープ（\uXXXX）を無効化し、日本語をそのまま出力する
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };
        private static readonly JsonSerializerOptions _compactOptions = new JsonSerializerOptions
        {
            WriteIndented = false,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };

        public static string ToJson(this object obj, bool indented = true)
        {
            return JsonSerializer.Serialize(obj, indented ? _indentedOptions : _compactOptions);
        }

        public static int ToInt(this JsonElement val)
        {
            if (val.ValueKind != JsonValueKind.Number) return -1;
            return val.GetInt32();

		}
    }
}
