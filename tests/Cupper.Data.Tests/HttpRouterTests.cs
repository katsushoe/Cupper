using System;
using System.IO;
using Cupper.Http;
using Cupper.Http.Http;
using Cupper.Http.RequestHandlers.Css;
using Cupper.Http.RequestHandlers.Error;
using Cupper.Http.RequestHandlers.Html;
using Cupper.Http.RequestHandlers.Image;
using Cupper.Http.RequestHandlers.Js;
using Cupper.Http.RequestHandlers.Json;
using Cupper.Http.RequestHandlers.Rest;
using Cupper.Http.Routing;
using FluentAssertions;
using Xunit;

namespace Cupper.Data.Tests
{
	/// <summary>
	/// <see cref="Router"/> のハンドラ解決の検証（Phase 3「テスト拡充」）。
	///
	/// 検証対象は 3 つ：
	/// ・wwwroot 配下の静的ファイル配信（拡張子ごとのハンドラ選択）
	/// ・<b>パストラバーサル防御</b>（<c>..</c> で wwwroot の外へ出るパスを配信しない）
	/// ・ダイナミックルートの照合（セグメント数一致・型付きパラメータ・不一致ルートによる GetData 汚染防止）
	///
	/// 応答の組み立て（<c>HttpListenerResponse</c>）は実リスナが要るため、
	/// 解決結果だけを見る <c>LookUpHandler</c> を直接叩く。ソケットは開かない。
	/// </summary>
	public sealed class HttpRouterTests : IDisposable
	{
		private readonly string _wwwroot;

		public HttpRouterTests()
		{
			_wwwroot = Path.Combine(Path.GetTempPath(), "cupper-tests", Guid.NewGuid().ToString("N"), "www");
			Directory.CreateDirectory(_wwwroot);
		}

		public void Dispose()
		{
			var parent = Path.GetDirectoryName(_wwwroot);
			try { if (parent != null && Directory.Exists(parent)) Directory.Delete(parent, recursive: true); }
			catch (IOException) { /* 一時領域のため無視 */ }
		}

		/// <summary>ルーティング表をテストから差し込めるようにした Router。</summary>
		private sealed class TestRouter : Router
		{
			private readonly RoutingMap _static;
			private readonly RoutingMap _dynamic;

			public TestRouter(string wwwroot, RoutingMap? staticRoutes = null, RoutingMap? dynamicRoutes = null)
				: base(wwwroot)
			{
				_static = staticRoutes ?? new RoutingMap();
				_dynamic = dynamicRoutes ?? new RoutingMap();
				SetupRoutigns();
			}

			public override RoutingMap SetupStaticRoutings() => _static;
			public override RoutingMap SetupDynamicRoutings() => _dynamic;
		}

		private void WriteWww(string relativePath, string content)
		{
			var full = Path.Combine(_wwwroot, relativePath);
			Directory.CreateDirectory(Path.GetDirectoryName(full)!);
			File.WriteAllText(full, content);
		}

		// ───────── 静的ファイル配信 ─────────

		[Theory]
		[InlineData("index.html", typeof(HtmlResultRequestHandler))]
		[InlineData("style.css", typeof(TextCssResultRequestHandler))]
		[InlineData("app.js", typeof(JavaScriptResultRequestHandler))]
		[InlineData("data.json", typeof(JsonResultRequestHandler))]
		[InlineData("logo.svg", typeof(SvgResultRequestHandler))]
		public void LookUpHandler_ServesFileUnderWwwroot_ByExtension(string fileName, Type expected)
		{
			WriteWww(fileName, "x");
			var router = new TestRouter(_wwwroot);

			var handler = router.LookUpHandler("/" + fileName, new GetData());

			handler.Should().BeOfType(expected);
		}

		[Fact]
		public void LookUpHandler_ServesFileInSubDirectory()
		{
			WriteWww(Path.Combine("assets", "sub.html"), "<p>ok</p>");
			var router = new TestRouter(_wwwroot);

			router.LookUpHandler("/assets/sub.html", new GetData()).Should().BeOfType<HtmlResultRequestHandler>();
		}

		[Fact]
		public void LookUpHandler_ForMissingFile_FallsThroughToNotFound()
		{
			var router = new TestRouter(_wwwroot);

			router.LookUpHandler("/missing.html", new GetData()).Should().BeOfType<NotFoundRequestHandler>();
		}

		[Fact]
		public void LookUpHandler_ForUnhandledExtension_FallsThroughToNotFound()
		{
			// 拡張子が対象外のファイルは、実在しても静的配信しない（任意ファイルの配信防止）。
			WriteWww("secret.txt", "secret");
			var router = new TestRouter(_wwwroot);

			router.LookUpHandler("/secret.txt", new GetData()).Should().BeOfType<NotFoundRequestHandler>();
		}

		// ───────── パストラバーサル防御 ─────────

		[Fact]
		public void LookUpHandler_DoesNotServeFilesOutsideWwwroot()
		{
			// wwwroot の 1 つ上に置いたファイルを ".." で取りにいく。
			var outsidePath = Path.Combine(Path.GetDirectoryName(_wwwroot)!, "outside.html");
			File.WriteAllText(outsidePath, "<p>秘密</p>");
			File.Exists(outsidePath).Should().BeTrue("前提: 対象ファイルは実在する");

			var router = new TestRouter(_wwwroot);

			router.LookUpHandler("/../outside.html", new GetData())
				.Should().BeOfType<NotFoundRequestHandler>("wwwroot の外は配信しない");
		}

		[Fact]
		public void LookUpHandler_DoesNotServeFilesOutsideWwwroot_ViaNestedTraversal()
		{
			var outsidePath = Path.Combine(Path.GetDirectoryName(_wwwroot)!, "outside.html");
			File.WriteAllText(outsidePath, "<p>秘密</p>");
			WriteWww(Path.Combine("assets", "keep.html"), "x");
			var router = new TestRouter(_wwwroot);

			router.LookUpHandler("/assets/../../outside.html", new GetData())
				.Should().BeOfType<NotFoundRequestHandler>();
		}

		// ───────── スタティックルート ─────────

		[Fact]
		public void LookUpHandler_MatchesStaticRouteExactly()
		{
			var routes = new RoutingMap { { "/api/status", new EmptyResultRequestHandler() } };
			var router = new TestRouter(_wwwroot, staticRoutes: routes);

			router.LookUpHandler("/api/status", new GetData()).Should().BeOfType<EmptyResultRequestHandler>();
			router.LookUpHandler("/api/statuses", new GetData()).Should().BeOfType<NotFoundRequestHandler>();
		}

		[Fact]
		public void LookUpHandler_IgnoresQueryStringWhenMatchingRoutes()
		{
			var routes = new RoutingMap { { "/api/status", new EmptyResultRequestHandler() } };
			var router = new TestRouter(_wwwroot, staticRoutes: routes);

			router.LookUpHandler("/api/status?verbose=1", new GetData())
				.Should().BeOfType<EmptyResultRequestHandler>("クエリ文字列はルート照合に含めない");
		}

		// ───────── ダイナミックルート ─────────

		[Fact]
		public void LookUpHandler_MatchesIntParameterAndFillsGetData()
		{
			var routes = new RoutingMap { { "/api/mail/{id:int}", new EmptyResultRequestHandler() } };
			var router = new TestRouter(_wwwroot, dynamicRoutes: routes);
			var get = new GetData();

			router.LookUpHandler("/api/mail/12", get).Should().BeOfType<EmptyResultRequestHandler>();
			get.GetIntValue("id", -1).Should().Be(12);
		}

		[Fact]
		public void LookUpHandler_DoesNotMatchIntParameterWithNonNumericSegment()
		{
			var routes = new RoutingMap { { "/api/mail/{id:int}", new EmptyResultRequestHandler() } };
			var router = new TestRouter(_wwwroot, dynamicRoutes: routes);

			router.LookUpHandler("/api/mail/abc", new GetData()).Should().BeOfType<NotFoundRequestHandler>();
		}

		[Theory]
		[InlineData("str")]
		[InlineData("string")]
		public void LookUpHandler_MatchesStringParameter(string typeName)
		{
			var routes = new RoutingMap { { "/api/folder/{name:" + typeName + "}", new EmptyResultRequestHandler() } };
			var router = new TestRouter(_wwwroot, dynamicRoutes: routes);
			var get = new GetData();

			router.LookUpHandler("/api/folder/inbox", get).Should().BeOfType<EmptyResultRequestHandler>();
			get.GetStringValue("name", string.Empty).Should().Be("inbox");
		}

		[Fact]
		public void LookUpHandler_DoesNotMatchUnknownParameterType()
		{
			var routes = new RoutingMap { { "/api/flag/{on:bool}", new EmptyResultRequestHandler() } };
			var router = new TestRouter(_wwwroot, dynamicRoutes: routes);

			router.LookUpHandler("/api/flag/true", new GetData())
				.Should().BeOfType<NotFoundRequestHandler>("未知の型指定は一致させない（誤って全部を通さない）");
		}

		[Fact]
		public void LookUpHandler_RequiresTheSameSegmentCount()
		{
			var routes = new RoutingMap { { "/api/mail/{id:int}", new EmptyResultRequestHandler() } };
			var router = new TestRouter(_wwwroot, dynamicRoutes: routes);

			router.LookUpHandler("/api/mail", new GetData())
				.Should().BeOfType<NotFoundRequestHandler>("id 無しで {id:int} に一致してはならない");
			router.LookUpHandler("/api/mail/12/body", new GetData())
				.Should().BeOfType<NotFoundRequestHandler>();
		}

		[Fact]
		public void LookUpHandler_DoesNotLeakParametersFromRoutesThatDidNotMatch()
		{
			// 先に評価される候補が途中まで一致しても、最終的に不一致なら GetData を汚してはならない。
			var routes = new RoutingMap
			{
				{ "/api/{group:str}/{id:int}", new NotFoundRequestHandler() },
				{ "/api/{group:str}/{name:str}", new EmptyResultRequestHandler() },
			};
			var router = new TestRouter(_wwwroot, dynamicRoutes: routes);
			var get = new GetData();

			var handler = router.LookUpHandler("/api/folder/inbox", get);

			handler.Should().BeOfType<EmptyResultRequestHandler>("id:int は inbox に一致しないので次の候補へ進む");
			get.ContainsKey("id").Should().BeFalse();
			get.GetStringValue("group", string.Empty).Should().Be("folder");
			get.GetStringValue("name", string.Empty).Should().Be("inbox");
		}

		[Fact]
		public void LookUpHandler_PrefersStaticRouteOverDynamicRoute()
		{
			var statics = new RoutingMap { { "/api/mail/latest", new EmptyResultRequestHandler() } };
			var dynamics = new RoutingMap { { "/api/mail/{name:str}", new NotFoundRequestHandler() } };
			var router = new TestRouter(_wwwroot, statics, dynamics);

			router.LookUpHandler("/api/mail/latest", new GetData())
				.Should().BeOfType<EmptyResultRequestHandler>("完全一致のスタティックルートを優先する");
		}

		// ───────── RoutingMap ─────────

		[Fact]
		public void RoutingMap_Merge_OverwritesExistingKeys()
		{
			var map = new RoutingMap { { "/a", new EmptyResultRequestHandler() }, { "/b", new EmptyResultRequestHandler() } };

			map.Merge(new RoutingMap { { "/b", new NotFoundRequestHandler() }, { "/c", new NotFoundRequestHandler() } });

			map.Should().HaveCount(3);
			map["/a"].Should().BeOfType<EmptyResultRequestHandler>();
			map["/b"].Should().BeOfType<NotFoundRequestHandler>("同じキーは後から与えた側で上書きする");
			map["/c"].Should().BeOfType<NotFoundRequestHandler>();
		}
	}
}
