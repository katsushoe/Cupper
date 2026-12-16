using System;
using System.Net;
using Cupper.Core.Exceptions;

namespace Cupper.Core.Object.Json
{
    /**
     * Validateの機能を持つJsonオブジェクト
     */
    public abstract class ValidatableJsonObject : JsonObject
    {
        /**
         * コンストラクタ
         */
        public ValidatableJsonObject() : base()
        {

        }
        public ValidatableJsonObject(Guid guid) : base(guid)
        {

        }

        /**
         * バリデーション
         */
        public virtual void Validate()
        {
        }

        /**
         * 整数がゼロなら例外をスロー
         */
        public void ThrowIfZero(long value, string field_name)
        {
            var clazz = this.GetType().FullName;
            if (value == 0) throw new JsonObjectValidationException($"[{clazz}] '{field_name}' is not allowed to be zero: value={value}");
        }

        /**
         * 整数がマイナスなら例外をスロー
         */
        public void ThrowIfMinus(long value, string field_name)
        {
            var clazz = this.GetType().FullName;
            if (value < 0) throw new JsonObjectValidationException($"[{clazz}] '{field_name}' is not allowed to be minus: value={value}");
        }

        /**
         * 整数がゼロ以下なら例外をスロー
         */
        public void ThrowIfZeroOrMinus(long value, string field_name)
        {
            var clazz = this.GetType().FullName;
            if (value <= 0) throw new JsonObjectValidationException($"[{clazz}] '{field_name}' is not allowed to be zero nor minus: value={value}");
        }

        /**
         * NULLなら例外をスロー
         */
        public void ThrowIfNull(object? value, string field_name)
        {
            var clazz = this.GetType().FullName;
            if (value == null) throw new JsonObjectValidationException($"[{clazz}] '{field_name}' is not allowed to be null.");
        }

        /**
         * 文字列が空なら例外をスロー
         */
        public void ThrowIfEmpty(string value, string field_name)
        {
            var clazz = this.GetType().FullName;
            if (value.Length == 0) throw new JsonObjectValidationException($"[{clazz}] '{field_name}'(string) is not allowed to be empty.");
        }

        /**
         * enum値が定義されていない場合は例外をスロー
         */
        public void ThrowIfNotEnumDefined(Type type, string value, string field_name)
        {
            var clazz = this.GetType().FullName;
            if (!Enum.IsDefined(type, value)) throw new JsonObjectValidationException($"[{clazz}] '{value}' is not defined in enum: {type}: field='{field_name}'");
        }

        /**
         * IPアドレスでないなら例外をスロー
         */
        public void ThrowIfNotIpAddress(string value, string field_name)
        {
            var clazz = this.GetType().FullName;
            if (!IPAddress.TryParse(value, out _)) throw new JsonObjectValidationException($"[{clazz}] '{field_name}' must be an IP address.");
        }
    }
}
