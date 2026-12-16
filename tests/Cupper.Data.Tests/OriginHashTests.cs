using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Cupper.Core;
using Cupper.Mail.Models;
using Cupper.Mail.Services;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Cupper.Data.Tests
{
	/// <summary>
	/// <see cref="OriginHash"/>（同期用の正準ハッシュ・SYNC_DESIGN D11/D14）と、
	/// <see cref="DbMailService"/> による mails.origin_hash の保存規則の検証。完全オフライン。
	/// 規則: SHA-256( 生RFC822 を CRLF→LF 正規化したバイト列 ) の小文字hex（64桁）。
	/// </summary>
	public sealed class OriginHashTests : IDisposable
	{
		private readonly string _root;

		public OriginHashTests()
		{
			_root = Path.Combine(Path.GetTempPath(), "cupper-tests", Guid.NewGuid().ToString("N"));
			CupperHome.SetRoot(_root);
		}

		public void Dispose()
		{
			try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
			catch (IOException) { /* 一時領域のため無視 */ }
		}

		// ───────── ハッシュ規則 ─────────

		[Fact]
		public void Compute_CrlfAndLfVariants_ProduceSameHash()
		{
			// 同一メッセージの CRLF 版と LF 版は同じハッシュ（受信ライブラリ間の改行差を吸収）。
			var crlf = Encoding.ASCII.GetBytes("Subject: test\r\nFrom: a@example.com\r\n\r\nbody line1\r\nline2\r\n");
			var lf   = Encoding.ASCII.GetBytes("Subject: test\nFrom: a@example.com\n\nbody line1\nline2\n");

			var h1 = OriginHash.Compute(crlf);
			var h2 = OriginHash.Compute(lf);

			h1.Should().Be(h2);
		}

		[Fact]
		public void Compute_MatchesReferenceSha256OfLfNormalizedBytes()
		{
			// 規則の正準性: CRLF→LF 正規化後のバイト列の SHA-256 小文字 hex と一致する。
			var crlf = Encoding.ASCII.GetBytes("A: 1\r\n\r\nhello\r\n");
			var normalized = Encoding.ASCII.GetBytes("A: 1\n\nhello\n");
			var expected = Convert.ToHexString(SHA256.HashData(normalized)).ToLowerInvariant();

			OriginHash.Compute(crlf).Should().Be(expected);
		}

		[Fact]
		public void Compute_Returns64LowercaseHex()
		{
			var h = OriginHash.Compute(Encoding.ASCII.GetBytes("x"));
			h.Should().MatchRegex("^[0-9a-f]{64}$");
		}

		[Fact]
		public void Compute_LoneCrOrLoneLf_NotNormalized()
		{
			// 正規化は CRLF ペアのみ。単独 CR は保持されるため LF 版とは別ハッシュになる。
			var loneCr = OriginHash.Compute(Encoding.ASCII.GetBytes("a\rb"));
			var loneLf = OriginHash.Compute(Encoding.ASCII.GetBytes("a\nb"));
			loneCr.Should().NotBe(loneLf);
		}

		[Fact]
		public void Compute_TrailingCrAtEnd_IsPreserved()
		{
			// 末尾の単独 CR（CRLF でない）は落とさない。
			var withCr = OriginHash.Compute(Encoding.ASCII.GetBytes("abc\r"));
			var without = OriginHash.Compute(Encoding.ASCII.GetBytes("abc"));
			withCr.Should().NotBe(without);
		}

		[Fact]
		public async Task RawMessageLoader_ReturnsSameHashForCrlfAndLfStreams_AndParses()
		{
			var crlf = Encoding.ASCII.GetBytes("Subject: hello\r\nFrom: a@example.com\r\n\r\nbody\r\n");
			var lf   = Encoding.ASCII.GetBytes("Subject: hello\nFrom: a@example.com\n\nbody\n");

			var (m1, h1) = await RawMessageLoader.LoadWithHashAsync(new MemoryStream(crlf), default);
			var (m2, h2) = await RawMessageLoader.LoadWithHashAsync(new MemoryStream(lf), default);

			h1.Should().Be(h2);
			h1.Should().MatchRegex("^[0-9a-f]{64}$");
			m1.Subject.Should().Be("hello");
			m2.Subject.Should().Be("hello");
		}

		// ───────── DB 保存規則 ─────────

		private static OpenedConnection Open() =>
			new OpenedConnection(new SqliteConnection(MailDbConnection.ConnectionString));

		private static EmailDTO NewMail(string mid, bool bodyFetched, string originHash) => new EmailDTO
		{
			AccountType = Cupper.Mail.Constants.EnumAccountType.IMAP,
			AccountID = 1,
			Headers = new[] { "" },
			From = new[] { "a@example.com" },
			To = new[] { "b@example.com" },
			Cc = Array.Empty<string>(),
			Subject = "s",
			TextBody = bodyFetched ? "t" : "",
			HtmlBody = "",
			MessageId = mid,
			BodyFetched = bodyFetched,
			OriginHash = originHash,
			SentDate = new DateTime(2026, 1, 1),
			ReceivedDate = new DateTime(2026, 1, 1),
		};

		private static string ReadHash(long id)
		{
			using var conn = new SqliteConnection(MailDbConnection.ConnectionString);
			conn.Open();
			using var cmd = conn.CreateCommand();
			cmd.CommandText = @"SELECT ""origin_hash"" FROM ""mails"" WHERE ""ID""=@id;";
			var p = cmd.CreateParameter(); p.ParameterName = "@id"; p.Value = id; cmd.Parameters.Add(p);
			return (string)cmd.ExecuteScalar()!;
		}

		[Fact]
		public void Initialize_AddsOriginHashColumn()
		{
			MailDbSchema.Initialize();
			using var conn = new SqliteConnection(MailDbConnection.ConnectionString);
			conn.Open();
			using var cmd = conn.CreateCommand();
			cmd.CommandText = @"SELECT COUNT(*) FROM pragma_table_info('mails') WHERE name='origin_hash';";
			Convert.ToInt64(cmd.ExecuteScalar()).Should().Be(1);
		}

		[Fact]
		public async Task Insert_SavesOriginHash_AndHeaderOnlyStaysEmpty()
		{
			MailDbSchema.Initialize();
			var svc = new DbMailService(new ConnectionProvider(MailDbConnection.ConnectionString));
			var hash = OriginHash.Compute(Encoding.ASCII.GetBytes("full message"));

			using var conn = Open();
			var fullId = await svc.InsertAsync(conn, NewMail("mid-full", bodyFetched: true, originHash: hash));
			var headerId = await svc.InsertAsync(conn, NewMail("mid-header", bodyFetched: false, originHash: ""));

			ReadHash(fullId).Should().Be(hash);
			ReadHash(headerId).Should().Be(string.Empty, "ヘッダのみ取得では計算しない");
		}

		[Fact]
		public async Task UpdateBody_SetsOriginHash_AndEmptyHashKeepsExisting()
		{
			MailDbSchema.Initialize();
			var svc = new DbMailService(new ConnectionProvider(MailDbConnection.ConnectionString));
			var hash = OriginHash.Compute(Encoding.ASCII.GetBytes("on-demand body"));

			using var conn = Open();
			// ヘッダ先行同期の行（origin_hash=''）→ 本文取得で値が入る。
			var id = await svc.InsertAsync(conn, NewMail("mid-1", bodyFetched: false, originHash: ""));
			await svc.UpdateBodyAsync(conn, id, "text", "<p>html</p>", hash);
			ReadHash(id).Should().Be(hash);

			// 空ハッシュでの再更新は既存値を保持（'' で潰さない）。
			await svc.UpdateBodyAsync(conn, id, "text2", "<p>html2</p>", "");
			ReadHash(id).Should().Be(hash);
		}

		[Fact]
		public async Task Update_WithBodyFetched_SetsHash_ButEmptyKeepsExisting()
		{
			MailDbSchema.Initialize();
			var svc = new DbMailService(new ConnectionProvider(MailDbConnection.ConnectionString));
			var hash = OriginHash.Compute(Encoding.ASCII.GetBytes("re-received"));

			using var conn = Open();
			var id = await svc.InsertAsync(conn, NewMail("mid-2", bodyFetched: true, originHash: hash));

			// 再受信（UpdateAsync・BodyFetched=true・ハッシュ空）でも既存ハッシュを保持する。
			var again = NewMail("mid-2", bodyFetched: true, originHash: "").CloneWithId(id);
			await svc.UpdateAsync(conn, again);
			ReadHash(id).Should().Be(hash);
		}
	}
}
