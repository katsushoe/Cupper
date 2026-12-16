using System.Collections.Specialized;
using Cupper.Http.Constants;
using Cupper.Http.Http;
using FluentAssertions;
using Xunit;

namespace Cupper.Data.Tests
{
	/// <summary>
	/// リクエストデータ解析（<see cref="ContentTypeHeaderParser"/> / <see cref="PostDataParser"/> /
	/// <see cref="HttpData"/> / <see cref="HttpRequestHeaders"/>）の検証（Phase 3「テスト拡充」）。
	///
	/// いずれも外部入力を直接受ける層であり、
	/// 「不正な入力で例外にせず、値なしとして扱う」ことと
	/// 「二重デコードしない」ことが要点。ネットワークには出ない。
	/// </summary>
	public sealed class HttpRequestDataTests
	{
		// ───────── ContentTypeHeaderParser ─────────

		[Theory]
		[InlineData("text/plain", EnumContentType.TextPlain)]
		[InlineData("application/x-www-form-urlencoded", EnumContentType.FormUrlEncoded)]
		[InlineData("application/json", EnumContentType.Json)]
		[InlineData("multipart/form-data", EnumContentType.MultipartFormData)]
		[InlineData("APPLICATION/JSON", EnumContentType.Json)]
		[InlineData("application/octet-stream", EnumContentType.Unknown)]
		public void ContentTypeHeaderParser_ResolvesType(string header, EnumContentType expected)
			=> ContentTypeHeaderParser.Parse(header).Type.Should().Be(expected);

		[Fact]
		public void ContentTypeHeaderParser_ReadsCharsetAndBoundaryTogether()
		{
			var ctype = ContentTypeHeaderParser.Parse("multipart/form-data; charset=utf-8; boundary=\"----abc\"");

			ctype.Type.Should().Be(EnumContentType.MultipartFormData);
			ctype.GetFieldValue("charset").Should().Be("utf-8");
			ctype.GetFieldValue("boundary").Should().Be("----abc", "quoted-string の引用符は外す");
		}

		[Fact]
		public void ContentTypeHeaderParser_IgnoresMalformedParametersInsteadOfThrowing()
		{
			// 外部入力のヘッダ1本で例外→500 にしない（不正なパラメータは捨てる）。
			var ctype = ContentTypeHeaderParser.Parse("application/json; broken; =noKey; charset=utf-8");

			ctype.Type.Should().Be(EnumContentType.Json);
			ctype.GetFieldValue("charset").Should().Be("utf-8");
			ctype.Attributes.Should().HaveCount(1, "壊れたパラメータは取り込まない");
		}

		[Fact]
		public void ContentTypeHeaderParser_ForNullHeader_ReturnsDefault()
			=> ContentTypeHeaderParser.Parse(null!).Type.Should().Be(EnumContentType.TextPlain);

		[Theory]
		[InlineData("application/json ; charset=utf-8")]
		[InlineData("  application/json; charset=utf-8")]
		[InlineData("application/json\t;charset=utf-8")]
		public void ContentTypeHeaderParser_AllowsWhitespaceAroundTheSemicolon(string header)
		{
			// RFC 9110 は "type/subtype" と ";" の間の OWS を許容する。
			// トリムしていなかった頃はここが Unknown になり、POST ボディが解析されないまま空になっていた。
			var ctype = ContentTypeHeaderParser.Parse(header);

			ctype.Type.Should().Be(EnumContentType.Json);
			ctype.GetFieldValue("charset").Should().Be("utf-8");
		}

		[Fact]
		public void ContentTypeHeaderParser_ParsesBodyAfterWhitespacePaddedHeader()
		{
			// 型解決だけでなく、実際にボディが解析されるところまで確認する。
			var ctype = ContentTypeHeaderParser.Parse("application/json ; charset=utf-8");

			var data = PostDataParser.Parse("""{"name":"太郎"}""", ctype);

			data.GetStringValue("name", string.Empty).Should().Be("太郎");
		}

		// ───────── PostDataParser: form-urlencoded ─────────

		[Fact]
		public void PostDataParser_FormUrlEncoded_DecodesExactlyOnce()
		{
			var ctype = ContentTypeHeaderParser.Parse("application/x-www-form-urlencoded");

			var data = PostDataParser.Parse("subject=a+b&body=%E6%97%A5%E6%9C%AC%E8%AA%9E&raw=100%25", ctype);

			data.GetStringValue("subject", string.Empty).Should().Be("a b", "'+' は空白1回だけデコードする");
			data.GetStringValue("body", string.Empty).Should().Be("日本語");
			data.GetStringValue("raw", string.Empty).Should().Be("100%", "二重デコードすると %25 が壊れる");
		}

		[Fact]
		public void PostDataParser_FormUrlEncoded_SkipsEntriesWithoutKey()
		{
			var ctype = ContentTypeHeaderParser.Parse("application/x-www-form-urlencoded");

			var data = PostDataParser.Parse("=novalue&a=1", ctype);

			data.Should().ContainKey("a");
			data.Should().HaveCount(1);
		}

		// ───────── PostDataParser: JSON ─────────

		[Fact]
		public void PostDataParser_Json_FlattensScalarPropertiesAsStrings()
		{
			var ctype = ContentTypeHeaderParser.Parse("application/json");

			var data = PostDataParser.Parse(
				"""{"name":"太郎","count":12,"ratio":1.5,"ok":true,"ng":false}""", ctype);

			data.GetStringValue("name", string.Empty).Should().Be("太郎");
			data.GetIntValue("count", -1).Should().Be(12);
			data.GetDoubleValue("ratio", -1).Should().Be(1.5);
			data.GetStringValue("ok", string.Empty).Should().Be("true", "真偽値もフォーム値と同じ文字列で持つ");
			data.GetStringValue("ng", string.Empty).Should().Be("false");
		}

		[Fact]
		public void PostDataParser_Json_SkipsNestedAndNullValues()
		{
			var ctype = ContentTypeHeaderParser.Parse("application/json");

			var data = PostDataParser.Parse(
				"""{"flat":"v","obj":{"a":1},"arr":[1,2],"nil":null}""", ctype);

			data.Should().ContainKey("flat");
			data.Should().NotContainKey("obj");
			data.Should().NotContainKey("arr");
			data.Should().NotContainKey("nil");
		}

		[Theory]
		[InlineData("")]
		[InlineData("   ")]
		[InlineData("{ broken")]
		[InlineData("[1,2,3]")]
		[InlineData("\"just a string\"")]
		public void PostDataParser_Json_ForUnusableBody_ReturnsEmptyInsteadOfThrowing(string body)
		{
			var ctype = ContentTypeHeaderParser.Parse("application/json");

			PostDataParser.Parse(body, ctype).Should().BeEmpty();
		}

		[Fact]
		public void PostDataParser_ForUnsupportedContentType_ReturnsEmpty()
		{
			var ctype = ContentTypeHeaderParser.Parse("application/octet-stream");

			PostDataParser.Parse("a=1", ctype).Should().BeEmpty();
		}

		[Fact]
		public void PostDataParser_ForNullContentType_ReturnsEmpty()
			=> PostDataParser.Parse("a=1", null!).Should().BeEmpty();

		// ───────── HttpData ─────────

		[Fact]
		public void HttpData_GetValue_FallsBackToDefaultForMissingOrUnparsableValues()
		{
			var data = new GetData { ["n"] = "12", ["d"] = "1.5", ["bad"] = "abc" };

			data.GetStringValue("n", "-").Should().Be("12");
			data.GetStringValue("missing", "-").Should().Be("-");
			data.GetIntValue("n", -1).Should().Be(12);
			data.GetIntValue("bad", -1).Should().Be(-1, "数値にならない値は既定値へ倒す");
			data.GetIntValue("missing", -1).Should().Be(-1);
			data.GetDoubleValue("d", -1).Should().Be(1.5);
			data.GetDoubleValue("bad", -1).Should().Be(-1);
			data.GetDoubleValue("missing", -1).Should().Be(-1);
		}

		[Fact]
		public void HttpData_ToString_DoesNotExposeValues()
		{
			// ToString はリクエストログへ出るため、値そのものを含めてはならない
			// （パスワード・メール本文などが残る）。キーと文字数だけを出す。
			var data = new GetData { ["password"] = "p@ssw0rd", ["body"] = "秘密の本文" };

			var text = data.ToString();

			text.Should().NotContain("p@ssw0rd");
			text.Should().NotContain("秘密の本文");
			text.Should().Contain("[password]=<8 chars>");
			text.Should().Contain("[body]=<5 chars>");
		}

		// ───────── HttpRequestHeaders ─────────

		[Fact]
		public void HttpRequestHeaders_Match_ReturnsTheMatchedHeaderAndGroups()
		{
			var raw = new NameValueCollection { { "Authorization", "Bearer abc123" }, { "Accept", "*/*" } };
			var headers = new HttpRequestHeaders(raw);

			var result = headers.Match("Authorization", @"^Bearer\s+(?<token>\S+)$");

			result.Should().NotBeNull();
			result!.Match.Groups["token"].Value.Should().Be("abc123");
		}

		[Fact]
		public void HttpRequestHeaders_Match_ReturnsNullWhenKeyOrPatternDoesNotMatch()
		{
			var raw = new NameValueCollection { { "Authorization", "Bearer abc123" } };
			var headers = new HttpRequestHeaders(raw);

			headers.Match("Authorization", @"^Basic\s").Should().BeNull("値が一致しない");
			headers.Match("X-None", @".*").Should().BeNull("キーが無い");
		}

		[Theory]
		[InlineData("authorization")]
		[InlineData("AUTHORIZATION")]
		[InlineData("Authorization")]
		public void HttpRequestHeaders_Match_IgnoresCaseOnTheHeaderName(string lookupKey)
		{
			// RFC 9110: field name は case-insensitive。
			// 以前は完全一致だったため、呼び出し側が正規化済みの名前を渡す前提になっていた。
			var headers = new HttpRequestHeaders(new NameValueCollection { { "Authorization", "Bearer abc" } });

			headers.Match(lookupKey, @"^Bearer\s+(?<token>\S+)$")!.Match.Groups["token"].Value
				.Should().Be("abc");
		}

		[Fact]
		public void HttpRequestHeaders_Match_StillRequiresTheValueToMatch()
		{
			var headers = new HttpRequestHeaders(new NameValueCollection { { "Authorization", "Bearer abc" } });

			headers.Match("authorization", @"^Basic\s").Should().BeNull("名前の大小を無視しても、値の照合は緩めない");
		}
	}
}
