using System;
using System.Linq;

namespace Cupper.Http.Http
{
    /**
     * ヘッダ文字列のコンテントタイプをパースするクラス
     * 
     * 【例】
     * Content-Type: application/x-www-form-urlencoded; charset=utf-8
     */
    public class ContentTypeHeaderParser
    {
        public static ContentType Parse(string header_value)
        {
            if (header_value == null) return ContentType.Default;

            // ;で区切る
            string[] parts = header_value.Split(';');

            // 最初の部分は種類(text/plainなど）
            string str_type = parts.FirstOrDefault<string>() ?? string.Empty;

            // コンテントタイプを生成
            ContentType ctype = ContentType.FromString(str_type);

            // 2個目以降のパラメータを全て解釈する（charset と boundary の併記等）。
            // "=" を含まない・キーが空のパラメータは不正として無視する
            // （外部入力のヘッダ1本で例外→500 にしない）。
            for (int i = 1; i < parts.Length; i++)
            {
                string str_attributes = parts[i];
                int pos = str_attributes.IndexOf('=');
                if (pos <= 0) continue;

                string key = str_attributes.Substring(0, pos).Trim();
                string value = str_attributes.Substring(pos + 1).Trim().Trim('"'); // quoted-string 対応

                if (key.Length == 0) continue;
                ctype.Attributes[key] = value;
            }

            return ctype;
        }
    }
}
