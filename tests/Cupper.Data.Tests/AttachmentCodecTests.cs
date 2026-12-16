using System;
using System.IO;
using System.Linq;
using System.Text;
using Cupper.Core;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Cupper.Data.Tests
{
	/// <summary>
	/// <see cref="AttachmentCodec"/>（添付の base64→BLOB＋テキスト系のみ圧縮）と、
	/// <see cref="MailDbSchema"/> による既存 base64 添付の移行の検証。完全オフライン。
	/// 往復は「復号後のバイト列が一致するか」で確認する（base64 の整形差は無視してよい）。
	/// </summary>
	public sealed class AttachmentCodecTests : IDisposable
	{
		private readonly string _root;

		public AttachmentCodecTests()
		{
			_root = Path.Combine(Path.GetTempPath(), "cupper-tests", Guid.NewGuid().ToString("N"));
			CupperHome.SetRoot(_root);
		}

		public void Dispose()
		{
			try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
			catch (IOException) { /* 一時領域のため無視 */ }
		}

		private static byte[] IncompressibleBytes(int n)
		{
			// 決定的だが圧縮しにくいバイト列（PDF/画像などの既圧縮形式を模す）。
			var b = new byte[n];
			for (int i = 0; i < n; i++) b[i] = (byte)((i * 73 + 17) ^ (i >> 3));
			return b;
		}

		[Fact]
		public void Encode_TextType_CompressesAndRoundTripsToSameBytes()
		{
			var raw = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("<svg><rect/></svg> テキスト添付 ", 100)));
			var base64 = Convert.ToBase64String(raw);

			var encoded = AttachmentCodec.Encode(base64, "image/svg+xml");

			encoded.Should().BeOfType<byte[]>();
			((byte[])encoded).Length.Should().BeLessThan(raw.Length, "テキスト系は deflate で生バイトより縮む");
			Convert.FromBase64String(AttachmentCodec.DecodeToBase64(encoded)).Should().Equal(raw);
		}

		[Fact]
		public void Encode_BinaryType_StoresRawBlob_SmallerThanBase64_AndRoundTrips()
		{
			var raw = IncompressibleBytes(3000);
			var base64 = Convert.ToBase64String(raw);

			var encoded = AttachmentCodec.Encode(base64, "application/pdf");

			encoded.Should().BeOfType<byte[]>();
			var blob = (byte[])encoded;
			blob[0].Should().Be(0x00, "既圧縮形式は生バイト（マーカー0x00）で保存");
			blob.Length.Should().Be(raw.Length + 1);
			blob.Length.Should().BeLessThan(base64.Length, "de-base64 だけでも base64(約4/3)より小さい");
			Convert.FromBase64String(AttachmentCodec.DecodeToBase64(encoded)).Should().Equal(raw);
		}

		[Fact]
		public void Encode_NullOrEmpty_ReturnsEmptyString()
		{
			AttachmentCodec.Encode(null, "application/pdf").Should().Be(string.Empty);
			AttachmentCodec.Encode(string.Empty, "text/plain").Should().Be(string.Empty);
		}

		[Fact]
		public void Encode_InvalidBase64_ReturnedUnchanged()
		{
			// base64 として不正な値は壊さずそのまま返す（string）。
			AttachmentCodec.Encode("not-valid-base64!!!", "text/plain").Should().Be("not-valid-base64!!!");
		}

		[Fact]
		public void Decode_LegacyBase64String_ReturnedAsIs()
		{
			var b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes("legacy"));
			AttachmentCodec.DecodeToBase64(b64).Should().Be(b64);
		}

		[Fact]
		public void MigrateAttachmentCompression_ConvertsBase64ToBlob_AndRoundTrips()
		{
			MailDbSchema.Initialize();

			// 圧縮系（svg）と非圧縮系（pdf）の 2 件を平文 base64 で直接挿入する。
			var svgRaw = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("<svg>圧縮対象</svg> ", 80)));
			var pdfRaw = IncompressibleBytes(2000);
			long svgId = InsertAttachment(Convert.ToBase64String(svgRaw), "image/svg+xml", "a.svg");
			long pdfId = InsertAttachment(Convert.ToBase64String(pdfRaw), "application/pdf", "b.pdf");

			using (var conn = new SqliteConnection(MailDbConnection.ConnectionString))
			{
				conn.Open();
				TypeOf(conn, svgId).Should().Be("text");
				TypeOf(conn, pdfId).Should().Be("text");
			}

			// 再初期化で添付移行を走らせる（冪等）。
			MailDbSchema.Initialize();

			using (var conn = new SqliteConnection(MailDbConnection.ConnectionString))
			{
				conn.Open();
				TypeOf(conn, svgId).Should().Be("blob");
				TypeOf(conn, pdfId).Should().Be("blob");
				Convert.FromBase64String(AttachmentCodec.DecodeToBase64(ReadContent(conn, svgId))).Should().Equal(svgRaw);
				Convert.FromBase64String(AttachmentCodec.DecodeToBase64(ReadContent(conn, pdfId))).Should().Equal(pdfRaw);
			}
		}

		private static long InsertAttachment(string base64, string contentType, string fileName)
		{
			using var conn = new SqliteConnection(MailDbConnection.ConnectionString);
			conn.Open();
			using var cmd = conn.CreateCommand();
			cmd.CommandText = @"INSERT INTO ""attachments"" (""mail_id"",""base64_content"",""content_type"",""file_name"",""file_size"",""created_date_text"",""created_date_tick"")
VALUES (1,@b,@ct,@fn,0,'',0); SELECT last_insert_rowid();";
			var pb = cmd.CreateParameter(); pb.ParameterName = "@b"; pb.Value = base64; cmd.Parameters.Add(pb);
			var pc = cmd.CreateParameter(); pc.ParameterName = "@ct"; pc.Value = contentType; cmd.Parameters.Add(pc);
			var pf = cmd.CreateParameter(); pf.ParameterName = "@fn"; pf.Value = fileName; cmd.Parameters.Add(pf);
			return Convert.ToInt64(cmd.ExecuteScalar());
		}

		private static string TypeOf(SqliteConnection conn, long id)
		{
			using var cmd = conn.CreateCommand();
			cmd.CommandText = @"SELECT typeof(""base64_content"") FROM ""attachments"" WHERE ""ID""=@id;";
			var p = cmd.CreateParameter(); p.ParameterName = "@id"; p.Value = id; cmd.Parameters.Add(p);
			return (string)cmd.ExecuteScalar()!;
		}

		private static object ReadContent(SqliteConnection conn, long id)
		{
			using var cmd = conn.CreateCommand();
			cmd.CommandText = @"SELECT ""base64_content"" FROM ""attachments"" WHERE ""ID""=@id;";
			var p = cmd.CreateParameter(); p.ParameterName = "@id"; p.Value = id; cmd.Parameters.Add(p);
			return cmd.ExecuteScalar()!;
		}
	}
}
