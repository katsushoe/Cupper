using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Text;
using Cupper.Core.Object.Json.Message.Notify;
using Cupper.Http.Constants;
using Cupper.Http.@event;
using Cupper.Http.Http;
using Cupper.Http.Routing;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Cupper.Http;

/// <summary>IPv4/IPv6ループバック専用のKestrel HTTPサーバ。</summary>
public sealed class LocalHttpServer : IHttpServer
{
	/// <summary>HTTPバージョン。</summary>
	public const string HTTP_VER = "HTTP/1.1";

	/// <summary>リクエストボディの上限。</summary>
	public const long MAX_REQUEST_BODY_BYTES = 10 * 1024 * 1024;

	private readonly string _webRoot;
	private readonly int _port;
	private readonly Router _router;
	private readonly Func<HttpRequestInfo, int>? _requestGate;
	private readonly HttpServerEventDispatcher _dispatcher = new();
	private WebApplication? _application;

	/// <summary>HTTPサーバイベント。</summary>
	public delegate void HttpServerEventHandler(object sender, HttpServerEventArgs args);

	/// <summary>HTTPサーバを構築する。</summary>
	public LocalHttpServer(string webRoot, int port, Router router, Func<HttpRequestInfo, int>? requestGate = null)
	{
		ArgumentException.ThrowIfNullOrEmpty(webRoot);
		ArgumentNullException.ThrowIfNull(router);
		if (port is < IPEndPoint.MinPort or > IPEndPoint.MaxPort) throw new ArgumentOutOfRangeException(nameof(port));

		_webRoot = webRoot;
		_port = port;
		_router = router;
		_requestGate = requestGate;
	}

	/// <inheritdoc />
	public string WebRoot => _webRoot;

	/// <inheritdoc />
	public int Port => _port;

	/// <summary>イベントハンドラを登録する。</summary>
	public void AddHttpServerEventHandler(HttpServerEventHandler handler) => _dispatcher.AddHttpServerEventHandler(handler);

	/// <inheritdoc />
	public async Task<bool> StartAsync(CancellationToken cancellationToken = default)
	{
		await StopAsync(cancellationToken).ConfigureAwait(false);

		try
		{
			WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
			builder.WebHost.ConfigureKestrel(options =>
			{
				options.AllowSynchronousIO = true;
				options.Listen(IPAddress.Loopback, _port);
				options.Listen(IPAddress.IPv6Loopback, _port);
			});

			WebApplication application = builder.Build();
			application.Run(HandleRequestAsync);
			_application = application;
			await application.StartAsync(cancellationToken).ConfigureAwait(false);

			CpLog.Debug($"HTTP server started at port: {_port}, root={_webRoot}");
			var notify = new WebServerListenStartNotify { Root = _webRoot, Port = _port };
			_dispatcher.FireHttpServerEvent(EnumHttpServerEvent.StartListen, notify.ToJson());
			return true;
		}
		catch (Exception ex)
		{
			CpLog.Err($"HTTP server failed to start at port {_port}: {ex.Message}", ex);
			await StopAsync(CancellationToken.None).ConfigureAwait(false);
			return false;
		}
	}

	/// <inheritdoc />
	public async Task StopAsync(CancellationToken cancellationToken = default)
	{
		WebApplication? application = Interlocked.Exchange(ref _application, null);
		if (application == null) return;

		try
		{
			await application.StopAsync(cancellationToken).ConfigureAwait(false);
			await application.DisposeAsync().ConfigureAwait(false);
			_dispatcher.FireHttpServerEvent(EnumHttpServerEvent.Stopped);
			CpLog.Debug("HTTP server stopped.");
		}
		catch (Exception ex)
		{
			CpLog.Err($"HTTP server failed to stop at port {_port}: {ex.Message}", ex);
		}
	}

	private async Task HandleRequestAsync(HttpContext context)
	{
		HttpRequest request = context.Request;
		HttpServerResponse response = new(context.Response);
		GetData getData = ParseGetData(request);
		HttpRequestInfo info = new(request, getData, new PostData());

		var notify = new WebServerRequestReceivedNotify
		{
			HttpMethod = request.Method,
			URL = info.Url.ToString(),
			ProtocolVersion = request.Protocol,
			RemoteEndPoint = context.Connection.RemoteIpAddress?.ToString() ?? string.Empty,
		};
		_dispatcher.FireHttpServerEvent(EnumHttpServerEvent.RequestReceived, notify.ToJson());

		try
		{
			int gate = _requestGate?.Invoke(info) ?? 0;
			if (gate != 0)
			{
				context.Response.StatusCode = gate;
				context.Response.ContentType = "text/plain; charset=UTF-8";
				return;
			}

			if (request.ContentLength > MAX_REQUEST_BODY_BYTES)
			{
				context.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
				return;
			}

			string requestBody = await ReadBodyAsync(request, context.RequestAborted).ConfigureAwait(false);
			ContentType contentType = ContentTypeHeaderParser.Parse(request.ContentType ?? string.Empty);
			info.PostData = PostDataParser.Parse(requestBody, contentType);
			_router.Route(info, response);
		}
		catch (RequestBodyTooLargeException)
		{
			context.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
		}
		catch (Exception ex)
		{
			CpLog.Err($"HTTP request failed: {ex.Message}", ex);
			if (!context.Response.HasStarted)
			{
				context.Response.StatusCode = StatusCodes.Status500InternalServerError;
				context.Response.ContentType = "text/plain; charset=UTF-8";
				await context.Response.WriteAsync("Internal Server Error", context.RequestAborted).ConfigureAwait(false);
			}
		}
	}

	private static GetData ParseGetData(HttpRequest request)
	{
		var result = new GetData();
		foreach ((string key, Microsoft.Extensions.Primitives.StringValues value) in request.Query)
		{
			result[key] = value.ToString();
		}
		return result;
	}

	private static async Task<string> ReadBodyAsync(HttpRequest request, CancellationToken cancellationToken)
	{
		using var buffer = new MemoryStream();
		byte[] chunk = new byte[81920];
		long total = 0;
		int read;
		while ((read = await request.Body.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)) > 0)
		{
			total += read;
			if (total > MAX_REQUEST_BODY_BYTES) throw new RequestBodyTooLargeException();
			await buffer.WriteAsync(chunk.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
		}
		return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
	}

	private sealed class RequestBodyTooLargeException : Exception;
}
