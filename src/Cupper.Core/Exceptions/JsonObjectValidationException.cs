using System;

namespace Cupper.Core.Exceptions
{
    /**
     * バリデーション例外
     */
    public class JsonObjectValidationException : Exception
    {
        public JsonObjectValidationException(string message) : base(message)
        {
        }
    }
}
