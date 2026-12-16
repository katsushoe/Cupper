using Cupper.Core.Exceptions;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;

namespace Cupper.Core.Object
{

    /**
     * Jsonのシリアライズ・デシリアライズを行うクラス
     * 
     * 【重要】
     * 他のライブラリまたアプリはJsonのシリアライズ・デシリアライズをJsonSerializer経由で行わず、必ずこのクラス経由でシリアライズ・デシリアライズすること。
     * （JsonIncludeなどのアノテーションの書き方を統一する意味もある）
     */
    public static class CpJsonSerializer
    {
        /**
         * double変換クラス: doucle値の小数点以下を4桁にする
         *
         * ・4桁表記で値が失われない場合のみ短縮表記（従来の見た目を維持）。
         *   精度が落ちる値は完全表現で出力する（往復で値が変わらないこと優先）。
         * ・NaN / Infinity は JSON の数値として表現できないため文字列で出力し、Read 側で復元する
         *   （従来は WriteRawValue が不正 JSON として例外になっていた）。
         */
        public class JsonConverterDouble : JsonConverter<double>
        {
            public override double Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
            {
                if (reader.TokenType == JsonTokenType.String)
                {
                    return reader.GetString() switch
                    {
                        "NaN" => double.NaN,
                        "Infinity" => double.PositiveInfinity,
                        "-Infinity" => double.NegativeInfinity,
                        var s => double.Parse(s ?? "0", CultureInfo.InvariantCulture),
                    };
                }
                return reader.GetDouble();
            }
            public override void Write(Utf8JsonWriter writer, double value, JsonSerializerOptions options)
            {
                if (double.IsNaN(value) || double.IsInfinity(value))
                {
                    writer.WriteStringValue(value.ToString(CultureInfo.InvariantCulture));
                    return;
                }

                var s = value.ToString("0.####", CultureInfo.InvariantCulture);
                if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var roundTripped) && roundTripped == value)
                {
                    writer.WriteRawValue(s);
                }
                else
                {
                    writer.WriteNumberValue(value); // 4桁では表現できない値は精度を落とさず出力
                }
            }
        }

        /**
         * デフォルト値を設定後にJsonSerializer.Serializeでシリアライズする
         * 
         * ジェネリックス版。コンパイル時に型引数で指定したクラスでシリアライズされる。
         * 
         * @param T src     シリアライズ対象のオブジェクト
         * 
         * @throws JsonSerializationException
         */
        public static string Serialize<T>(T src)
        {
            string result;
            try
            {
                result = JsonSerializer.Serialize<T>(src, SerializerOptions);
            }
            catch (Exception ex)
            {
                CpLog.Err("[CpJsonSerializer]Exception:" + ex.Message, ex);

                throw new JsonSerializationException("Failed to serialize object: " + src, ex);
            }
            return result;
        }

        /**
         * デフォルト値を設定後にJsonSerializer.Serializeでシリアライズする
         * 
         * 非ジェネリックス版。コンパイル時ではなく実行時に引数で渡した型情報でシリアライズをする。
         * 
         * @param object obj     シリアライズ対象のオブジェクト
         * @param Type type     シリアライズ対象のオブジェクトの型情報
         * 
         * @throws JsonSerializationException
         */
        public static string Serialize(object obj, Type type)
        {
            string result;
            try
            {
                result = JsonSerializer.Serialize(obj, type, SerializerOptions);
            }
            catch (Exception ex)
            {
                CpLog.Err("[CpJsonSerializer]Exception:" + ex.Message, ex);

                throw new JsonSerializationException("Failed to serialize object: " + obj, ex);
            }
            return result;
        }

        /**
         * デフォルト値を設定後にJsonSerializer.Deserializeでデシリアライズする
         * 
         * @param string json     デシリアライズ対象のjson文字列
         * 
         * @throws JsonSerializationException
         */
        public static T Deserialize<T>(string json)
        {
            T? result;

            if (json.Length == 0)
            {
                json = "{}";        // 空文字だとSystem.Json.Text ver.8でエラーになる
            }

            try
            {
                result = JsonSerializer.Deserialize<T>(json, SerializerOptions);
            }
            catch (Exception ex)
            {
                CpLog.Err("[CpJsonSerializer]Exception:" + ex.Message, ex);
                CpLog.Err("[JSON]" + json);

                throw new JsonSerializationException("Failed to deserialize json: " + json, ex);
            }
            if (result == null)
            {
                throw new JsonSerializationException("Failed to deserialize json: " + json);
            }
            return result;
        }

        /**
         * シリアライザオプション
         *
         * JsonSerializerOptions はインスタンス単位で型メタデータをキャッシュするため、
         * 呼び出しごとに new すると毎回リフレクションからやり直しになり大きく遅くなる。
         * 必ず単一インスタンスを使い回すこと（本クラスは読み取り専用利用のためスレッド安全）。
         */
        private static readonly JsonSerializerOptions _serializerOptions = new JsonSerializerOptions
        {
            IncludeFields = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            WriteIndented = true,
            Converters = { new JsonConverterDouble() }
        };

        private static JsonSerializerOptions SerializerOptions => _serializerOptions;
    }
}
