using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Cupper.Http;
using Cupper.Http.Constants;
using Cupper.Http.@event;
using Cupper.Http.Http;
using Cupper.Http.Routing;
using Cupper.Http.RequestHandlers.Rest;
using FluentAssertions;
using Xunit;

namespace Cupper.Data.Tests
{
	/// <summary>
	/// <see cref="LocalHttpServer"/>（実ソケット）の検証（Phase 3 テスト拡充・最終弾）。
	///
	/// <see cref="HttpRouterTests"/>／<see cref="HttpRequestDataTests"/> がルーティング解決・
	/// Content-Type/POST ボディ解析をソケット無しで検証済みのため、ここでは
	/// <c>LocalHttpServer</c> 固有の振る舞い（実際に listen する・イベント発行・
	/// requestGate によるルーティング前拒否・ハンドラ例外時の 500 応答・停止）に絞る。
	/// 各テストごとに空きポートを確保して専用インスタンスを起動するため、テスト間の干渉はない。
	///
	/// 10MB 超の本文送信で <c>MAX_REQUEST_BODY_BYTES</c> の 413 応答を検証することも検討したが、
	/// 未読の本文を残したまま接続を閉じる経路は Windows の http.sys 側の挙動に依存し、
	/// 自動テストとしては非現実的な時間・不安定さになるため見送った（現行実装は据え置き）。
	/// </summary>
	public sealed class LocalHttpServerTests : IDisposable
	{
		private readonly string _wwwroot;
		private readonly HttpClient _http = new HttpClient();

		public LocalHttpServerTests()
		{
			_wwwroot = Path.Combine(Path.GetTempPath(), "cupper-tests", Guid.NewGuid().ToString("N"), "www");
			Directory.CreateDirectory(_wwwroot);
		}

		public void Dispose()
		{
			_http.Dispose();
			var parent = Path.GetDirectoryName(_wwwroot);
			try { if (parent != null && Directory.Exists(parent)) Directory.Delete(parent, recursive: true); }
			catch (IOException) { /* 一時領域のため無視 */ }
		}

		/// <summary>ルーティング表をテストから差し込めるようにした Router（HttpRouterTests と同じ方式）。</summary>
		private sealed class TestRouter : Router
		{
			private readonly RoutingMap _static;

			public TestRouter(string wwwroot, RoutingMap staticRoutes) : base(wwwroot)
			{
				_static = staticRoutes;
				SetupRoutigns();
			}

			public override RoutingMap SetupStaticRoutings() => _static;
		}

		/// <summary>本番の RestApiResultRequestHandlerBase を経由せず直接例外を投げるハンドラ（500 経路の検証用）。</summary>
		private sealed class ThrowingRequestHandler : PathRequestHandler
		{
			public void HandleRequest(HttpRequestInfo info, HttpServerResponse response)
				=> throw new InvalidOperationException("秘密の内部パス: C:\\Users\\internal\\key.dat");
		}

		/// <summary>呼び出し回数と最後に受け取った PostData を記録するハンドラ（gate 短絡・本文到達の検証用）。</summary>
		private sealed class RecordingRequestHandler : PathRequestHandler
		{
			public int CallCount { get; private set; }
			public PostData? LastPostData { get; private set; }

			public void HandleRequest(HttpRequestInfo info, HttpServerResponse response)
			{
				CallCount++;
				LastPostData = info.PostData;
				response.StatusCode = 200;
				response.ContentType = "text/plain";
				response.Close();
			}
		}

		/// <summary>OS にポートを選ばせて空きポートを確保する（bind 直後に解放。以後の再利用はテストの前提として許容）。</summary>
		private static int GetFreePort()
		{
			var listener = new TcpListener(IPAddress.Loopback, 0);
			listener.Start();
			try { return ((IPEndPoint)listener.LocalEndpoint).Port; }
			finally { listener.Stop(); }
		}

		private async Task<(LocalHttpServer Server, int Port)> StartServerAsync(
			RoutingMap routes, Func<HttpRequestInfo, int>? requestGate = null)
		{
			var port = GetFreePort();
			var router = new TestRouter(_wwwroot, routes);
			var server = new LocalHttpServer(_wwwroot, port, router, requestGate);
			(await server.StartAsync()).Should().BeTrue();
			return (server, port);
		}

		// ───────── 起動・応答 ─────────

		[Fact]
		public async Task Start_ServesStaticRoute_ReturnsSuccessJsonOverRealSocket()
		{
			var (server, port) = await StartServerAsync(new RoutingMap { { "/api/ping", new EmptyResultRequestHandler() } });
			try
			{
				var res = await _http.GetAsync($"http://localhost:{port}/api/ping");
				var body = await res.Content.ReadAsStringAsync();

				res.StatusCode.Should().Be(HttpStatusCode.OK);
				var node = JsonNode.Parse(body)!.AsObject();
				node["Result"]!.GetValue<string>().Should().Be("OK");
			}
			finally { await server.StopAsync(); }
		}

		[Fact]
		public async Task UnknownRoute_Returns404()
		{
			var (server, port) = await StartServerAsync(new RoutingMap());
			try
			{
				var res = await _http.GetAsync($"http://localhost:{port}/no-such-route");

				res.StatusCode.Should().Be(HttpStatusCode.NotFound);
			}
			finally { await server.StopAsync(); }
		}

		[Fact]
		public async Task PostJson_ReachesHandler_WithParsedPostData()
		{
			// HttpRequestDataTests が PostDataParser 自体は検証済み。ここでは実ソケット越しに
			// GetData/PostData 解析 → ルーティング → ハンドラ到達までがつながることを確認する。
			var handler = new RecordingRequestHandler();
			var (server, port) = await StartServerAsync(new RoutingMap { { "/api/echo", handler } });
			try
			{
				var content = new StringContent("{\"name\":\"cupper\"}", Encoding.UTF8, "application/json");
				var res = await _http.PostAsync($"http://localhost:{port}/api/echo", content);

				res.StatusCode.Should().Be(HttpStatusCode.OK);
				handler.CallCount.Should().Be(1);
				handler.LastPostData.Should().NotBeNull();
				handler.LastPostData!["name"].Should().Be("cupper");
			}
			finally { await server.StopAsync(); }
		}

		// ───────── イベント発行 ─────────

		[Fact]
		public async Task Start_FiresStartListenEvent_WithWebRootAndPort()
		{
			var port = GetFreePort();
			var router = new TestRouter(_wwwroot, new RoutingMap());
			var server = new LocalHttpServer(_wwwroot, port, router);
			HttpServerEventArgs? captured = null;
			server.AddHttpServerEventHandler((s, e) => { if (e.Type == EnumHttpServerEvent.StartListen) captured = e; });

			try
			{
				(await server.StartAsync()).Should().BeTrue();

				captured.Should().NotBeNull();
				var node = JsonNode.Parse(captured!.Message)!.AsObject();
				node["Root"]!.GetValue<string>().Should().Be(_wwwroot);
				node["Port"]!.GetValue<int>().Should().Be(port);
			}
			finally { await server.StopAsync(); }
		}

		[Fact]
		public async Task Request_FiresRequestReceivedEvent_WithMethodAndUrl()
		{
			var (server, port) = await StartServerAsync(new RoutingMap { { "/api/ping", new EmptyResultRequestHandler() } });
			HttpServerEventArgs? captured = null;
			var seen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
			server.AddHttpServerEventHandler((s, e) =>
			{
				if (e.Type != EnumHttpServerEvent.RequestReceived) return;
				captured = e;
				seen.TrySetResult();
			});

			try
			{
				await _http.GetAsync($"http://localhost:{port}/api/ping");
				await Task.WhenAny(seen.Task, Task.Delay(TimeSpan.FromSeconds(5)));

				captured.Should().NotBeNull();
				captured!.Message.Should().Contain("GET").And.Contain("/api/ping");
			}
			finally { await server.StopAsync(); }
		}

		// ───────── requestGate（ルーティング前拒否） ─────────

		[Fact]
		public async Task RequestGate_RejectsBeforeRouting_AndHandlerIsNeverInvoked()
		{
			var handler = new RecordingRequestHandler();
			var (server, port) = await StartServerAsync(
				new RoutingMap { { "/api/secure", handler } },
				requestGate: _ => (int)HttpStatusCode.Forbidden);
			try
			{
				var res = await _http.GetAsync($"http://localhost:{port}/api/secure");

				res.StatusCode.Should().Be(HttpStatusCode.Forbidden);
				handler.CallCount.Should().Be(0, "gate が 0 以外を返した時点でルーティングへ進んではならない");
			}
			finally { await server.StopAsync(); }
		}

		[Fact]
		public async Task RequestGate_WhenAllowed_ProceedsToRouting()
		{
			var handler = new RecordingRequestHandler();
			var (server, port) = await StartServerAsync(
				new RoutingMap { { "/api/secure", handler } },
				requestGate: _ => 0);
			try
			{
				var res = await _http.GetAsync($"http://localhost:{port}/api/secure");

				res.StatusCode.Should().Be(HttpStatusCode.OK);
				handler.CallCount.Should().Be(1);
			}
			finally { await server.StopAsync(); }
		}

		// ───────── ハンドラ例外時の 500 応答 ─────────

		[Fact]
		public async Task HandlerThrows_Returns500WithGenericMessage_AndDoesNotLeakExceptionDetails()
		{
			var (server, port) = await StartServerAsync(new RoutingMap { { "/api/boom", new ThrowingRequestHandler() } });
			try
			{
				var res = await _http.GetAsync($"http://localhost:{port}/api/boom");
				var body = await res.Content.ReadAsStringAsync();

				res.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
				body.Should().Be("Internal Server Error");
				body.Should().NotContain("秘密").And.NotContain("key.dat").And.NotContain("InvalidOperationException",
					"例外詳細・内部パスはログ限りで、レスポンスには汎用メッセージのみ返す契約のため");
			}
			finally { await server.StopAsync(); }
		}

		// ───────── 停止 ─────────

		[Fact]
		public async Task Stop_ClosesListener_SubsequentRequestsFail()
		{
			var (server, port) = await StartServerAsync(new RoutingMap { { "/api/ping", new EmptyResultRequestHandler() } });
			await server.StopAsync();

			var act = async () => await _http.GetAsync($"http://localhost:{port}/api/ping");

			await act.Should().ThrowAsync<HttpRequestException>("停止後は listen していないため接続できない");
		}

		[Fact]
		public async Task Stop_FiresStoppedEvent()
		{
			var (server, _) = await StartServerAsync(new RoutingMap());
			HttpServerEventArgs? captured = null;
			server.AddHttpServerEventHandler((s, e) => { if (e.Type == EnumHttpServerEvent.Stopped) captured = e; });

			await server.StopAsync();

			captured.Should().NotBeNull();
		}

		[Fact]
		public async Task Start_WhenPortIsOccupied_ReturnsFalse_AndReleasesPartialListeners()
		{
			var port = GetFreePort();
			var occupied = new TcpListener(IPAddress.Loopback, port);
			occupied.Start();
			var server = new LocalHttpServer(_wwwroot, port, new TestRouter(_wwwroot, new RoutingMap()));

			try
			{
				(await server.StartAsync()).Should().BeFalse();
				await server.StopAsync();
			}
			finally
			{
				occupied.Stop();
			}

			try
			{
				(await server.StartAsync()).Should().BeTrue("起動失敗時にIPv6側を含む部分的な待受を残してはならない");
			}
			finally
			{
				await server.StopAsync();
			}
		}

		[Fact]
		public async Task Start_AfterStop_CanRestartOnSamePort()
		{
			var port = GetFreePort();
			var server = new LocalHttpServer(_wwwroot, port, new TestRouter(_wwwroot, new RoutingMap()));

			try
			{
				(await server.StartAsync()).Should().BeTrue();
				await server.StopAsync();
				(await server.StartAsync()).Should().BeTrue();
			}
			finally
			{
				await server.StopAsync();
			}
		}

		[Theory]
		[InlineData("127.0.0.1")]
		[InlineData("[::1]")]
		public async Task Start_ListensOnIpv4AndIpv6Loopback(string host)
		{
			var (server, port) = await StartServerAsync(new RoutingMap { { "/api/ping", new EmptyResultRequestHandler() } });
			try
			{
				var response = await _http.GetAsync($"http://{host}:{port}/api/ping");
				response.StatusCode.Should().Be(HttpStatusCode.OK);
			}
			finally
			{
				await server.StopAsync();
			}
		}

		[Fact]
		public async Task Start_DoesNotListenOnNonLoopbackAddress()
		{
			IPAddress? nonLoopback = Dns.GetHostAddresses(Dns.GetHostName())
				.FirstOrDefault(address => address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(address));
			if (nonLoopback == null) return;

			var (server, port) = await StartServerAsync(new RoutingMap { { "/api/ping", new EmptyResultRequestHandler() } });
			try
			{
				var act = async () => await _http.GetAsync($"http://{nonLoopback}:{port}/api/ping");
				await act.Should().ThrowAsync<HttpRequestException>("Kestrelはループバック以外へbindしてはならない");
			}
			finally
			{
				await server.StopAsync();
			}
		}
	}
}
