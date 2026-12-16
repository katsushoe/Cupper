using System;
using System.IO;
using System.Linq;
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
	/// <see cref="DbSyncLogService"/>（受信サイクルの記録 <c>sync_logs</c>）の検証（Phase 3「テスト拡充」）。
	///
	/// 受信ログ画面は <c>GetRecentAsync</c> の並びと件数制限だけを頼りにするため、そこを主眼に置く。
	/// 一時DB上で完結し、ネットワークには出ない。
	/// </summary>
	public sealed class DbSyncLogServiceTests : IDisposable
	{
		private readonly string _root;
		private readonly DbSyncLogService _svc;

		public DbSyncLogServiceTests()
		{
			_root = Path.Combine(Path.GetTempPath(), "cupper-tests", Guid.NewGuid().ToString("N"));
			CupperHome.SetRoot(_root);
			MailDbSchema.Initialize();
			_svc = new DbSyncLogService(new ConnectionProvider(MailDbConnection.ConnectionString));
		}

		public void Dispose()
		{
			SqliteConnection.ClearAllPools();
			try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
			catch (IOException) { /* 一時領域のため無視 */ }
		}

		private static OpenedConnection Open() =>
			new OpenedConnection(new SqliteConnection(MailDbConnection.ConnectionString));

		private static SyncLogDTO Log(string accountName, long startedAt, string status = "ok", int saved = 0) => new()
		{
			AccountId = 1,
			AccountType = "POP3",
			AccountName = accountName,
			StartedAtTick = startedAt,
			FinishedAtTick = startedAt + 1000,
			SavedCount = saved,
			Status = status,
			Message = string.Empty,
		};

		[Fact]
		public async Task Insert_ThenGetRecent_RoundTripsEveryField()
		{
			using var conn = Open();
			await _svc.InsertAsync(conn, new SyncLogDTO
			{
				AccountId = 42,
				AccountType = "IMAP",
				AccountName = "仕事用",
				StartedAtTick = 1000,
				FinishedAtTick = 2000,
				SavedCount = 7,
				Status = "error",
				Message = "接続できませんでした",
			});

			var got = (await _svc.GetRecentAsync(conn)).Should().ContainSingle().Subject;

			got.ID.Should().BeGreaterThan(0, "採番された ID を読み戻す");
			got.AccountId.Should().Be(42);
			got.AccountType.Should().Be("IMAP");
			got.AccountName.Should().Be("仕事用");
			got.StartedAtTick.Should().Be(1000);
			got.FinishedAtTick.Should().Be(2000);
			got.SavedCount.Should().Be(7);
			got.Status.Should().Be("error");
			got.Message.Should().Be("接続できませんでした");
		}

		[Fact]
		public async Task Insert_WithNullTexts_StoresEmptyStrings()
		{
			using var conn = Open();
			await _svc.InsertAsync(conn, new SyncLogDTO
			{
				AccountType = null!,
				AccountName = null!,
				Status = null!,
				Message = null!,
			});

			var got = (await _svc.GetRecentAsync(conn)).Should().ContainSingle().Subject;

			got.AccountType.Should().BeEmpty("各 TEXT 列は NOT NULL のため空文字へ寄せる");
			got.AccountName.Should().BeEmpty();
			got.Status.Should().BeEmpty();
			got.Message.Should().BeEmpty();
		}

		[Fact]
		public async Task GetRecent_ReturnsNewestFirst()
		{
			using var conn = Open();
			await _svc.InsertAsync(conn, Log("古い", 100));
			await _svc.InsertAsync(conn, Log("新しい", 300));
			await _svc.InsertAsync(conn, Log("中間", 200));

			(await _svc.GetRecentAsync(conn)).Select(l => l.AccountName)
				.Should().Equal(new[] { "新しい", "中間", "古い" }, "started_at_tick の降順");
		}

		[Fact]
		public async Task GetRecent_WithLimit_KeepsTheNewest()
		{
			using var conn = Open();
			await _svc.InsertAsync(conn, Log("古い", 100));
			await _svc.InsertAsync(conn, Log("新しい", 300));
			await _svc.InsertAsync(conn, Log("中間", 200));

			(await _svc.GetRecentAsync(conn, 2)).Select(l => l.AccountName)
				.Should().Equal(new[] { "新しい", "中間" }, "打ち切るのは古い側");
		}

		[Fact]
		public async Task GetRecent_WithZeroLimit_ReturnsNothing()
		{
			using var conn = Open();
			await _svc.InsertAsync(conn, Log("A", 100));

			(await _svc.GetRecentAsync(conn, 0)).Should().BeEmpty();
		}

		[Fact]
		public async Task GetRecent_WithNegativeLimit_ReturnsEverything()
		{
			using var conn = Open();
			await _svc.InsertAsync(conn, Log("A", 100));
			await _svc.InsertAsync(conn, Log("B", 200));

			// SQLite は負の LIMIT を「上限なし」と解釈する。呼び出し側が件数を計算して
			// 負値を渡すと、意図せず全件読み出すことになる。現行挙動として固定しておく。
			(await _svc.GetRecentAsync(conn, -1)).Should().HaveCount(2);
		}

		[Fact]
		public async Task GetRecent_WhenEmpty_ReturnsEmptyList()
		{
			using var conn = Open();
			(await _svc.GetRecentAsync(conn)).Should().BeEmpty();
		}

		[Fact]
		public async Task GetRecent_IsNotScopedToAnAccount()
		{
			using var conn = Open();
			await _svc.InsertAsync(conn, Log("A", 100) with { AccountId = 1 });
			await _svc.InsertAsync(conn, Log("B", 200) with { AccountId = 2 });

			// 受信ログ画面は全アカウントを1つの時系列で見せる。アカウント別に絞る API は無い。
			(await _svc.GetRecentAsync(conn)).Should().HaveCount(2);
		}
	}
}
