using Cupper.Http.Constants;
using Cupper.Core.Object.Json;

#nullable enable

using System.Text.Json.Serialization;

namespace Cupper.Http.API
{
    public class RestApiResult<T> : JsonObject
        where T : JsonObject
	{
        [JsonConverter(typeof(JsonStringEnumConverter))]
        public EnumRestApiResultCode Result { get; set; } = EnumRestApiResultCode.Unknown;

        public string Message { get; set; } = string.Empty;

        public T? Payload { get; set; }
    }
}
