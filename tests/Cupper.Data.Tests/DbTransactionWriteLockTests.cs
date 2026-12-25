using System;
using System.IO;
using System.Threading.Tasks;
using Cupper.Core;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Cupper.Data.Tests
{
	/// <summary>
	/// 別プロセス（CupperAgent など）が同じ DB へ書き込んでも、検索してから書き込むトランザクションが
	/// 失敗しないことの検証。遅延開始の BEGIN では、検索と書き込みの間に別接続がコミットすると
	/// SQLITE_BUSY_SNAPSHOT になり、待っても成功しない（2026-12-25 の保存失敗）。完全オフライン。
	/// </summary>
	public sealed class DbTransactionWriteLockTests : IDisposable
	{
		private readonly string _root;

		public DbTransactionWriteLockTests()
		{
			_root = Path.Combine(Path.GetTempPath(), "cupper-tests", Guid.NewGuid().ToString("N"));
			CupperHome.SetRoot(_root);
			MailDbSchema.Initialize();
			using var conn = Open();
			Execute(conn, "CREATE TABLE lock_check (id INTEGER PRIMARY KEY, name TEXT NOT NULL);");
		}

		public void Dispose()
		{
			SqliteConnection.ClearAllPools();
			try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
			catch (IOException) { /* 一時領域のため無視 */ }
		}

		// 既定の30秒を待たずに失敗を判定できるよう、ロック待ちの上限を2秒にする。
		private static SqliteConnection NewConnection() =>
			new SqliteConnection(MailDbConnection.ConnectionString.TrimEnd(';') + ";Default Timeout=2;Pooling=False");

		private static OpenedConnection Open() => new OpenedConnection(NewConnection());

		private static void Execute(OpenedConnection conn, string sql)
		{
			using var cmd = conn.CreateCommand();
			cmd.CommandText = sql;
			cmd.ExecuteNonQuery();
		}

		private static long Count(OpenedConnection conn)
		{
			using var cmd = conn.CreateCommand();
			cmd.CommandText = "SELECT COUNT(*) FROM lock_check;";
			return Convert.ToInt64(cmd.ExecuteScalar());
		}

		[Fact]
		public async Task Transaction_WhenAnotherConnectionWritesAfterRead_BothWritesSucceed()
		{
			using var storm = Open();
			using var agent = Open();

			var tx = storm.BeginTransaction();
			Count(storm).Should().Be(0);

			var other = Task.Run(() => Execute(agent, "INSERT INTO lock_check (name) VALUES ('agent');"));
			// 別接続が書き込める状態なら、ここで書き込みが終わる。書き込めない状態なら待ち続ける。
			await Task.WhenAny(other, Task.Delay(300));

			Action save = () => Execute(storm, "INSERT INTO lock_check (name) VALUES ('storm');");
			save.Should().NotThrow();
			tx.Commit();

			await other;
			Count(storm).Should().Be(2);
		}

		[Fact]
		public void BorrowedTransaction_WhenWriteLockIsHeld_ThrowsAndKeepsConnectionUsable()
		{
			using var holder = Open();
			using var conn = Open();
			var held = holder.BeginTransaction();
			Execute(holder, "INSERT INTO lock_check (name) VALUES ('holder');");

			Action begin = () => conn.BeginTransaction();
			begin.Should().Throw<SqliteException>().Which.SqliteErrorCode.Should().Be(5);

			held.Commit();
			var tx = conn.BeginTransaction();
			Execute(conn, "INSERT INTO lock_check (name) VALUES ('next');");
			tx.Commit();
			Count(conn).Should().Be(2);
		}

		[Fact]
		public void OwningTransaction_WhenWriteLockIsHeld_ThrowsAndClosesItsConnection()
		{
			using var holder = Open();
			var held = holder.BeginTransaction();
			Execute(holder, "INSERT INTO lock_check (name) VALUES ('holder');");

			var own = NewConnection();
			Action begin = () => _ = new Transaction(own);
			begin.Should().Throw<SqliteException>().Which.SqliteErrorCode.Should().Be(5);
			own.State.Should().Be(System.Data.ConnectionState.Closed);

			held.Commit();
		}
	}
}
