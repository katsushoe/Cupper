using System;
using System.Collections.Specialized;
using System.Text.RegularExpressions;

namespace Cupper.Http.Http
{
    /**
     * ヘッダ情報
     */
    public class HttpRequestHeaders : NameValueCollection
    {
        /**
         * コンストラクタ
         */
        public HttpRequestHeaders()
        {
        }
        public HttpRequestHeaders(NameValueCollection headers) : base(headers)
        {
        }

        /**
         * 正規表現で検索する
         *
         * ヘッダ名は大文字小文字を区別せずに照合する（RFC 9110。field name は case-insensitive）。
         * 以前は完全一致で比較しており、呼び出し側が HttpListener の正規化済みの名前を
         * 渡す前提になっていた（2026-08-07 修正）。
         */
        public HttpRequestHeaderMatchResult? Match(string header_key, string pattern)
        {
            for(int i=0; i<this.Count; i++)
            {
                string k = this.GetKey(i) ?? string.Empty;
                string v = this[i] ?? string.Empty;

                if (!string.Equals(k, header_key, StringComparison.OrdinalIgnoreCase)) continue;

                var m = Regex.Match(v, pattern);

                if (m.Success)
                {
                    return new HttpRequestHeaderMatchResult(k, v, m);
                }
            }

            return null;
        }
    }
}
