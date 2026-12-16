using System;
using System.Collections.Generic;
using System.Text;

namespace Cupper.Http.Http
{
    /**
     * HTTP Get/Postで送られてきたデータを保持するクラス
     */
    public abstract class HttpData : Dictionary<string, string>
    {
        /**
         * 文字列データを取得
         */
        public string GetStringValue(string key, string default_value)
        {
            if (!this.ContainsKey(key))
            {
                return default_value;
            }
            return this[key];
        }

        /**
         * 整数データを取得
         */
        public int GetIntValue(string key, int default_value)
        {
            if (!this.ContainsKey(key))
            {
                return default_value;
            }
            int value = 0;
            if (Int32.TryParse(this[key], out value))
            {
                return value;
            }
            return default_value;
        }

        /**
         * doble整数データを取得
         */
        public double GetDoubleValue(string key, int default_value)
        {
            if (!this.ContainsKey(key))
            {
                return default_value;
            }
            double value = 0;
            if (Double.TryParse(this[key], out value))
            {
                return value;
            }
            return default_value;
        }

        /**
         * 文字列表現
         *
         * 値は出力しない（キーと文字数のみ）。ToString はリクエストログ
         * （HttpRequestInfo.ToString 経由の CpLog.Debug 等）に使われるため、
         * 値を含めるとパスワード・メール本文などの機微情報がログに残る。
         */
        public override string ToString()
        {
            StringBuilder sb = new StringBuilder();
            foreach (var key in this.Keys)
            {
                string value = this[key];
                sb.Append($"[{key}]=<{value?.Length ?? 0} chars>;");
            }
            return sb.ToString();
        }
    }
}
