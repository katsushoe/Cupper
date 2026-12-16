using Cupper.Http.Constants;
using Cupper.Core.Object.Json;
using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

#nullable enable

namespace Cupper.Http.API
{
    public class RestApiListResult<S, T> : JsonObject
        where S : IList<T>
        where T : JsonObject
	{
        [JsonConverter(typeof(JsonStringEnumConverter))]
        public EnumRestApiResultCode Result { get; set; } = EnumRestApiResultCode.Unknown;

        public string Message { get; set; } = string.Empty;

        public S? Payload { get; set; }
    }
}
