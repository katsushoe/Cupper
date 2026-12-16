using Cupper.Http.Constants;
using System;
using System.Collections.Specialized;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Web;

namespace Cupper.Http.Http
{
    /**
     * HTTP Postで送信されたデータをパースするクラス
     */
    public class PostDataParser
    {
        public static PostData Parse(string request_body, ContentType ctype)
        {
            PostData data = new PostData();

            if (ctype == null)
            {
                return data;
            }


            switch (ctype.Type)
            {
                case EnumContentType.TextPlain:
                    {
                        string? charset = ctype.GetFieldValue("charset");

                        if (charset != null)
                        {
                        }
                    }
                    break;

                case EnumContentType.FormUrlEncoded:
                    {
                        // ParseQueryString がキー・値とも URL デコード済みの値を返す。
                        // ここで再度 UrlDecode すると二重デコードになり、"+" や "%xx" を含む値が化ける。
                        NameValueCollection map = HttpUtility.ParseQueryString(request_body);

                        foreach (var key in map.AllKeys)
                        {
                            string value = map[key] ?? string.Empty;

                            if (key != null && key != string.Empty)
                            {
                                data[key] = value;
                            }
                        }
                    }
                    break;

                case EnumContentType.Json:
                    ParseJsonBody(request_body, data);
                    break;
            }

            return data;
        }

        /// <summary>
        /// JSON ボディ（application/json）のトップレベルオブジェクトを PostData へ平坦化する。
        /// 文字列はそのまま、数値/真偽値は文字列表現で格納する（フォーム値と同じ扱いにするため）。
        /// オブジェクト/配列/null はスキップする。解析失敗時は何もしない（空のまま）。
        /// </summary>
        private static void ParseJsonBody(string request_body, PostData data)
        {
            if (string.IsNullOrWhiteSpace(request_body))
            {
                return;
            }

            try
            {
                using var doc = JsonDocument.Parse(request_body);
                if (doc.RootElement.ValueKind != JsonValueKind.Object)
                {
                    return;
                }

                foreach (var prop in doc.RootElement.EnumerateObject())
                {
                    string? value = prop.Value.ValueKind switch
                    {
                        JsonValueKind.String => prop.Value.GetString(),
                        JsonValueKind.Number => prop.Value.GetRawText(),
                        JsonValueKind.True => "true",
                        JsonValueKind.False => "false",
                        _ => null,
                    };

                    if (value != null && !string.IsNullOrEmpty(prop.Name))
                    {
                        data[prop.Name] = value;
                    }
                }
            }
            catch (JsonException)
            {
                // 不正な JSON は無視（呼び出し側が「値なし」として扱う）
            }
        }

        private static string ConvertEncoding(string input, Encoding from_encoding, Encoding to_encoding)
        {
            return to_encoding.GetString(
                    Encoding.Convert(
                    from_encoding,
                    to_encoding,
                    from_encoding.GetBytes(input)));
        }
    }
}
