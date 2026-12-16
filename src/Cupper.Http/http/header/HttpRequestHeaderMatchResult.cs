using System;
using System.Text.RegularExpressions;

namespace Cupper.Http.Http
{
    /**
     * ヘッダ情報検索結果
     */
    public class HttpRequestHeaderMatchResult
    {
        private string _key;
        private string _value;
        private Match _match;

        /**
         * ヘッダキー
         */
        public string Key
        {
            get { return _key; }
        }

        /**
         * ヘッダ値
         */
        public string Value
        {
            get { return _value; }
        }

        /**
         * マッチ情報
         */
        public Match Match
        {
            get { return _match; } 
        }

        /**
         * コンストラクタ
         */
        public HttpRequestHeaderMatchResult(string key, string value, Match match)
        {
            _key = key;
            _value = value;
            _match = match;
        }
    }
}
