using System;
using System.IO;
using System.Text;
using Cupper.Core;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Cupper.Data.Tests
{
	/// <summary>
	/// <see cref="BodyCodec"/>（html_body の at-rest 圧縮）と、
	/// <see cref="MailDbSchema"/> による既存 html_body の圧縮移行の検証。
	/// 実メール環境・ネットワークには依存しない（完全オフライン）。
	/// </summary>
	public sealed class BodyCodecTests : IDisposable
	{
		private readonly string _root;

		public BodyCodecTests()
		{
			_root = Path.Combine(Path.GetTempPath(), "cupper-tests", Guid.NewGuid().ToString("N"));
			CupperHome.SetRoot(_root);
		}

		public void Dispose()
		{
			try
			{
				if (Directory.Exists(_root))
					Directory.Delete(_root, recursive: true);
			}
			catch (IOException)
			{
				// 一時領域のため後始末の失敗は無視。
			}
		}

		[Fact]
		public void Encode_LargeText_ProducesCompressedBlobThatRoundTrips()
		{
			// Arrange: 圧縮閾値を超え、かつ圧縮が効く反復的な HTML。
			var html = "<html><body>" + string.Concat(System.Linq.Enumerable.Repeat("<p>あいうえお ABC 12345</p>", 200)) + "</body></html>";

			// Act
			var encoded = BodyCodec.Encode(html);

			// Assert: BLOB（byte[]）で保存され、元より小さく、往復で一致する。
			encoded.Should().BeOfType<byte[]>();
			var blob = (byte[])encoded;
			blob.Length.Should().BeLessThan(Encoding.UTF8.GetByteCount(html));
			BodyCodec.Decode(blob).Should().Be(html);
		}

		[Fact]
		public void Encode_NullOrEmpty_ReturnsEmptyString()
		{
			BodyCodec.Encode(null).Should().Be(string.Empty);
			BodyCodec.Encode(string.Empty).Should().Be(string.Empty);
		}

		[Fact]
		public void Encode_ShortText_StaysPlainStringBelowThreshold()
		{
			// 閾値未満は圧縮せず平文（string）のまま（マーカー分の無駄を避ける）。
			var s = "<p>hi</p>";
			var encoded = BodyCodec.Encode(s);
			encoded.Should().BeOfType<string>();
			encoded.Should().Be(s);
			BodyCodec.Decode(encoded).Should().Be(s);
		}

		[Fact]
		public void Decode_LegacyPlainString_ReturnedAsIs()
		{
			// 旧・平文 TEXT（string）は後方互換でそのまま返す。
			BodyCodec.Decode("<html>legacy 平文</html>").Should().Be("<html>legacy 平文</html>");
		}

		[Fact]
		public void Decode_NullAndDbNull_ReturnEmpty()
		{
			BodyCodec.Decode(null).Should().Be(string.Empty);
			BodyCodec.Decode(DBNull.Value).Should().Be(string.Empty);
		}

		[Fact]
		public void Decode_UnknownBlob_FallsBackToUtf8()
		{
			// マーカーの無い BLOB は UTF-8 平文とみなす（保険パス）。
			var raw = Encoding.UTF8.GetBytes("素の UTF-8 バイト列");
			BodyCodec.Decode(raw).Should().Be("素の UTF-8 バイト列");
		}

		[Fact]
		public void MigrateHtmlBodyCompression_ConvertsExistingPlainHtmlToBlob_AndRoundTrips()
		{
			// Arrange: 初期化して mails に「平文 TEXT の大きな html_body」を直接挿入する。
			MailDbSchema.Initialize();
			var original = "<html><body>" + string.Concat(System.Linq.Enumerable.Repeat("<div>圧縮対象 content line ABC</div>", 300)) + "</body></html>";
			long id;
			using (var conn = new SqliteConnection(MailDbConnection.ConnectionString))
			{
				conn.Open();
				using var ins = conn.CreateCommand();
				ins.CommandText = @"INSERT INTO ""mails"" (""account_type"",""account_id"",""headers"",""mail_from"",""mail_to"",""mail_cc"",""subject"",""text_body"",""html_body"",""sent_date_tick"",""received_date_tick"",""message_id"",""search_text"")
VALUES ('IMAP',1,'','a@example.com','b@example.com','','件名','text',@html,0,0,'mid-1','');
SELECT last_insert_rowid();";
				var p = ins.CreateParameter(); p.ParameterName = "@html"; p.Value = original; ins.Parameters.Add(p);
				id = Convert.ToInt64(ins.ExecuteScalar());

				// 挿入直後は平文 TEXT である。
				GetTypeOfHtml(conn, id).Should().Be("text");
			}

			// Act: 再初期化で圧縮移行を走らせる（冪等）。
			MailDbSchema.Initialize();

			// Assert: BLOB 化され、復元すると元と一致する。
			using (var conn = new SqliteConnection(MailDbConnection.ConnectionString))
			{
				conn.Open();
				GetTypeOfHtml(conn, id).Should().Be("blob");

				using var sel = conn.CreateCommand();
				sel.CommandText = @"SELECT ""html_body"" FROM ""mails"" WHERE ""ID"" = @id;";
				var pi = sel.CreateParameter(); pi.ParameterName = "@id"; pi.Value = id; sel.Parameters.Add(pi);
				var value = sel.ExecuteScalar();
				BodyCodec.Decode(value).Should().Be(original);
			}
		}

		[Fact]
		public void MigrateBodyColumnCompression_HandlesManyRows_BothColumns_AndIsIdempotent()
		{
			MailDbSchema.Initialize();
			var bodies = new System.Collections.Generic.Dictionary<long, (string Text, string Html)>();
			using (var conn = new SqliteConnection(MailDbConnection.ConnectionString))
			{
				conn.Open();
				for (int i = 0; i < 5; i++)
				{
					var text = string.Concat(System.Linq.Enumerable.Repeat($"row {i} 本文テキスト content ", 10));
					var html = "<html>" + string.Concat(System.Linq.Enumerable.Repeat($"<p>row {i} 本文 HTML</p>", 20)) + "</html>";
					using var ins = conn.CreateCommand();
					ins.CommandText = @"INSERT INTO ""mails"" (""account_type"",""account_id"",""headers"",""mail_from"",""mail_to"",""mail_cc"",""subject"",""text_body"",""html_body"",""sent_date_tick"",""received_date_tick"",""message_id"",""search_text"")
VALUES ('IMAP',1,'','a@example.com','b@example.com','','件名',@text,@html,0,0,@mid,'');
SELECT last_insert_rowid();";
					var pt = ins.CreateParameter(); pt.ParameterName = "@text"; pt.Value = text; ins.Parameters.Add(pt);
					var ph = ins.CreateParameter(); ph.ParameterName = "@html"; ph.Value = html; ins.Parameters.Add(ph);
					var pm = ins.CreateParameter(); pm.ParameterName = "@mid"; pm.Value = "mid-batch-" + i; ins.Parameters.Add(pm);
					bodies[Convert.ToInt64(ins.ExecuteScalar())] = (text, html);
				}
			}

			// 再初期化でバッチ移行（text_body / html_body 双方）を走らせる。
			MailDbSchema.Initialize();

			using (var conn = new SqliteConnection(MailDbConnection.ConnectionString))
			{
				conn.Open();
				foreach (var kv in bodies)
				{
					using var sel = conn.CreateCommand();
					sel.CommandText = @"SELECT typeof(""text_body""), typeof(""html_body""), ""text_body"", ""html_body"" FROM ""mails"" WHERE ""ID""=@id;";
					var pi = sel.CreateParameter(); pi.ParameterName = "@id"; pi.Value = kv.Key; sel.Parameters.Add(pi);
					using var r = sel.ExecuteReader();
					r.Read();
					r.GetString(0).Should().Be("blob"); // text_body
					r.GetString(1).Should().Be("blob"); // html_body
					BodyCodec.Decode(r.GetValue(2)).Should().Be(kv.Value.Text);
					BodyCodec.Decode(r.GetValue(3)).Should().Be(kv.Value.Html);
				}
			}

			// 対象ゼロでの再実行は冪等（例外なく完了）。
			Action third = () => MailDbSchema.Initialize();
			third.Should().NotThrow();
		}

		private static string GetTypeOfHtml(SqliteConnection conn, long id)
		{
			using var cmd = conn.CreateCommand();
			cmd.CommandText = @"SELECT typeof(""html_body"") FROM ""mails"" WHERE ""ID"" = @id;";
			var p = cmd.CreateParameter(); p.ParameterName = "@id"; p.Value = id; cmd.Parameters.Add(p);
			return (string)cmd.ExecuteScalar()!;
		}
	}
}
