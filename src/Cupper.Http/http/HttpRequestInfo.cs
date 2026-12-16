using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using Microsoft.AspNetCore.Http;

namespace Cupper.Http.Http
{
    /**
     * HTTPリクエストに付随する情報
     */
    public class HttpRequestInfo
    {
        private const int USERAGENT_MAX_TOSTRING_LENGTH = 1000;

        // raw url
        public string RawUrl { get; set; }

        // URL
        public Uri Url { get; set; }

        // HTTP method
        public HttpMethod HttpMethod { get; set; }

        // GET data
        public GetData GetData { get; set; }

        // POST data
        public PostData PostData { get; set; }

        // headers
        public HttpRequestHeaders Headers { get; set; }

        // IP address
        public IPAddress IPAddress { get; set; }

        // SSL
        public bool IsSSL { get; set; }

        // Web socket
        public bool IsWebSocket { get; set; }

        // KeepAlive
        public bool KeepAlive { get; set; }

        // protocol version
        public Version ProtocolVersion { get; set; }

        // user agent
        public string UserAgent { get; set; }

        // cookies
        public CookieCollection Cookies { get; set; }

        /**
         * コンストラクタ
         */
        public HttpRequestInfo(HttpRequest request, GetData get_data, PostData post_data)
        {
            ArgumentNullException.ThrowIfNull(request);
            RawUrl = request.PathBase + request.Path + request.QueryString;
            Url = new Uri($"{request.Scheme}://{request.Host}{request.PathBase}{request.Path}{request.QueryString}");
            HttpMethod = new HttpMethod(request.Method);
            GetData = get_data;
            PostData = post_data;
            Headers = new HttpRequestHeaders();
            foreach (var header in request.Headers) Headers[header.Key] = header.Value.ToString();
            IPAddress = request.HttpContext.Connection.RemoteIpAddress ?? IPAddress.None;
            IsSSL = request.IsHttps;
            IsWebSocket = request.HttpContext.WebSockets.IsWebSocketRequest;
            KeepAlive = !string.Equals(request.Headers.Connection, "close", StringComparison.OrdinalIgnoreCase);
            ProtocolVersion = ParseProtocolVersion(request.Protocol);
            string userAgent = request.Headers.UserAgent.ToString();
            UserAgent = userAgent.Length <= USERAGENT_MAX_TOSTRING_LENGTH
                ? userAgent
                : userAgent[..USERAGENT_MAX_TOSTRING_LENGTH];
            Cookies = new CookieCollection();
            foreach (var cookie in request.Cookies) Cookies.Add(new Cookie(cookie.Key, cookie.Value));
        }

        private static Version ParseProtocolVersion(string protocol)
        {
            const string prefix = "HTTP/";
            return protocol.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                && Version.TryParse(protocol[prefix.Length..], out Version? version)
                    ? version
                    : HttpVersion.Version11;
        }

        /**
         * 文字列表現
         */
        public override string ToString()
        {
            List<string> lines = new List<string>()
            {
                "RawUrl: " + RawUrl,
                "Url: " + Url?.ToString(),
                "HttpMethod: " + HttpMethod?.ToString(),
                "GetData: " + GetData?.ToString(),
                "PostData: " + PostData?.ToString(),
                "IPAddress: " + IPAddress?.ToString(),
                "IsSecure: " + (IsSSL ? "Yes" : "No"),
                "IsWebSocket: " + (IsWebSocket ? "Yes" : "No"),
                "KeepAlive: " + (KeepAlive ? "Yes" : "No"),
                "ProtocolVersion: " + ProtocolVersion?.ToString(),
                "UserAgent: " + UserAgent,
            };

            return string.Join("\n", lines);
        }
    }
}
