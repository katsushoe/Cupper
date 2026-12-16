using System;
using System.IO;
using System.Threading.Tasks;
using Cupper.Core;
using Cupper.Mail.Services;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Cupper.Data.Tests
{
	/// <summary>
	/// <see cref="DbAllowedDomainService"/>（外部コンテンツの読み込みを許可したドメイン）の検証（Phase 3「テスト拡充」）。
	///
	/// この一覧は「どのドメインの画像等をメール本文から読みに行ってよいか」を決めるため、
	/// <b>広く一致しすぎないこと</b>が要件になる。照合の正規化（小文字化）と、
	/// サブドメインへ許可が波及しないことを主眼に置く。一時DB上で完結し、ネットワークには出ない。
	/// </summary>
	public sealed class DbAllowedDomainServiceTests : IDisposable
	{
		private readonly string _root;
		private readonly DbAllowedDomainService _svc;

		public DbAllowedDomainServiceTests()
		{
			_root = Path.Combine(Path.GetTempPath(), "cupper-tests", Guid.NewGuid().ToString("N"));
			CupperHome.SetRoot(_root);
			MailDbSchema.Initialize();
			_svc = new DbAllowedDomainService(new ConnectionProvider(MailDbConnection.ConnectionString));
		}

		public void Dispose()
		{
			SqliteConnection.ClearAllPools();
			try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
			catch (IOException) { /* 一時領域のため無視 */ }
		}

		private static OpenedConnection Open() =>
			new OpenedConnection(new SqliteConnection(MailDbConnection.ConnectionString));

		private static long Scalar(OpenedConnection conn, string sql)
		{
			using var cmd = conn.CreateCommand();
			cmd.CommandText = sql;
			return Convert.ToInt64(cmd.ExecuteScalar());
		}

		private static string Text(OpenedConnection conn, string sql)
		{
			using var cmd = conn.CreateCommand();
			cmd.CommandText = sql;
			return Convert.ToString(cmd.ExecuteScalar()) ?? string.Empty;
		}

		[Fact]
		public async Task Add_ThenIsAllowed_ReturnsTrue()
		{
			using var conn = Open();
			await _svc.AddAsync(conn, "example.com");

			(await _svc.IsAllowedAsync(conn, "example.com")).Should().BeTrue();
			(await _svc.IsAllowedAsync(conn, "other.com")).Should().BeFalse();
		}

		[Fact]
		public async Task Add_NormalizesToLowerCase_AndMatchesRegardlessOfCase()
		{
			using var conn = Open();
			await _svc.AddAsync(conn, "EXAMPLE.Com");

			Text(conn, @"SELECT ""domain"" FROM ""allowed_domains""")
				.Should().Be("example.com", "保存時に小文字へ正規化する");
			(await _svc.IsAllowedAsync(conn, "example.com")).Should().BeTrue();
			(await _svc.IsAllowedAsync(conn, "Example.COM")).Should().BeTrue("照合側も小文字化してから引く");
		}

		[Fact]
		public async Task IsAllowed_DoesNotMatchSubdomainsOrSuffixes()
		{
			using var conn = Open();
			await _svc.AddAsync(conn, "example.com");

			(await _svc.IsAllowedAsync(conn, "sub.example.com")).Should().BeFalse(
				"完全一致のみ。親ドメインの許可を子へ波及させない");
			(await _svc.IsAllowedAsync(conn, "notexample.com")).Should().BeFalse();
			(await _svc.IsAllowedAsync(conn, "example.com.evil.test")).Should().BeFalse();
		}

		[Fact]
		public async Task Add_Twice_KeepsOneRow_AndDoesNotRefreshTheTimestamp()
		{
			using var conn = Open();
			await _svc.AddAsync(conn, "example.com");
			var firstTick = Scalar(conn, @"SELECT ""allowed_at"" FROM ""allowed_domains"" WHERE ""domain""='example.com'");

			await _svc.AddAsync(conn, "EXAMPLE.COM");

			Scalar(conn, @"SELECT COUNT(*) FROM ""allowed_domains""").Should().Be(1, "既存なら無視する（ON CONFLICT DO NOTHING）");
			Scalar(conn, @"SELECT ""allowed_at"" FROM ""allowed_domains"" WHERE ""domain""='example.com'")
				.Should().Be(firstTick, "最初に許可した時刻を保つ");
		}

		[Fact]
		public async Task Add_RecordsWhenItWasAllowed()
		{
			using var conn = Open();
			var before = DateTime.UtcNow.Ticks;
			await _svc.AddAsync(conn, "example.com");

			Scalar(conn, @"SELECT ""allowed_at"" FROM ""allowed_domains""")
				.Should().BeGreaterThanOrEqualTo(before, "許可した時刻（UTC Tick）を記録する");
		}

		[Fact]
		public async Task Add_WithBlankDomain_IsANoOp()
		{
			using var conn = Open();
			await _svc.AddAsync(conn, "");
			await _svc.AddAsync(conn, "   ");
			await _svc.AddAsync(conn, null!);

			Scalar(conn, @"SELECT COUNT(*) FROM ""allowed_domains""").Should().Be(0, "空の許可エントリを作らない");
		}

		[Fact]
		public async Task IsAllowed_WithBlankDomain_ReturnsFalse()
		{
			using var conn = Open();
			(await _svc.IsAllowedAsync(conn, "")).Should().BeFalse();
			(await _svc.IsAllowedAsync(conn, "   ")).Should().BeFalse();
			(await _svc.IsAllowedAsync(conn, null!)).Should().BeFalse();
		}

		[Fact]
		public async Task GetAll_ReturnsEveryDomain_AndLooksUpCaseInsensitively()
		{
			using var conn = Open();
			await _svc.AddAsync(conn, "example.com");
			await _svc.AddAsync(conn, "Images.Example.NET");

			var all = await _svc.GetAllAsync(conn);

			all.Should().BeEquivalentTo(new[] { "example.com", "images.example.net" });
			all.Contains("EXAMPLE.COM").Should().BeTrue("返す集合は大文字小文字を区別しない");
		}

		[Fact]
		public async Task GetAll_WhenEmpty_ReturnsEmptySet()
		{
			using var conn = Open();
			(await _svc.GetAllAsync(conn)).Should().BeEmpty();
		}
	}
}
