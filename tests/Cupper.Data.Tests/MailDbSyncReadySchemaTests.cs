using System;
using System.Collections.Generic;
using System.IO;
using Cupper.Core;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Cupper.Data.Tests
{
	/// <summary>
	/// 同期準備スキーマ（<see cref="MailDbSchema"/> の MigrateSyncReadySchema 相当）の検証。
	/// 共有テーブルに updated_at / sync_uid 列と *_touch トリガが冪等に追加され、
	/// Pro 単独テーブル（contacts）は OSS 経路で作られないことを確認する。完全オフライン。
	/// </summary>
	public sealed class MailDbSyncReadySchemaTests : IDisposable
	{
		// updated_at を持つべき共有テーブル。
		private static readonly string[] UpdatedAtTables =
		{
			"mails", "accounts", "folders", "folder_rules",
			"mail_attributes", "mail_attribute_values",
		};

		// *_touch トリガを持つべきテーブル。
		private static readonly string[] TouchTriggers =
		{
			"mails_touch", "accounts_touch", "folders_touch", "folder_rules_touch",
			"mail_attributes_touch", "mail_attribute_values_touch",
		};

		private readonly string _root;

		public MailDbSyncReadySchemaTests()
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
				// 後始末の失敗はテスト結果に影響させない（一時領域のため）。
			}
		}

		[Fact]
		public void Initialize_AddsUpdatedAtToAllSharedTables()
		{
			MailDbSchema.Initialize();

			foreach (var table in UpdatedAtTables)
				ColumnExists(table, "updated_at").Should().BeTrue($"{table} は updated_at を持つべき");
		}

		[Fact]
		public void Initialize_AddsSyncUidToFoldersAndMailAttributes()
		{
			MailDbSchema.Initialize();

			ColumnExists("folders", "sync_uid").Should().BeTrue();
			ColumnExists("mail_attributes", "sync_uid").Should().BeTrue();
		}

		[Fact]
		public void Initialize_CreatesTouchTriggers()
		{
			MailDbSchema.Initialize();

			var triggers = ReadTriggerNames();
			triggers.Should().Contain(TouchTriggers);
		}

		[Fact]
		public void Initialize_DoesNotCreateContactsTable()
		{
			// contacts は Pro 単独テーブル。OSS 経路では作られない。
			MailDbSchema.Initialize();

			ReadObjectNames().Should().NotContain("contacts");
			ReadTriggerNames().Should().NotContain("contacts_touch");
		}

		[Fact]
		public void Initialize_CalledTwice_DoesNotDuplicateColumnsOrTriggers()
		{
			MailDbSchema.Initialize();
			Action second = () => MailDbSchema.Initialize();

			second.Should().NotThrow();
			foreach (var table in UpdatedAtTables)
				ColumnExists(table, "updated_at").Should().BeTrue();
			ReadTriggerNames().Should().Contain(TouchTriggers);
		}

		[Fact]
		public void Initialize_WhenBodyCompressionRunsOnPreMigrationDb_DoesNotStampUpdatedAt()
		{
			// 旧版DB（同期準備スキーマ未適用・text_body が平文のまま）を模して、mails テーブルだけを
			// 最小構成で先に作っておく（search_text バックフィルが参照する列だけは用意する）。
			// 圧縮対象になる長さ（BodyCodec の閾値 64 文字以上）の text_body を1件入れる。
			var dbDir = Path.GetDirectoryName(MailDbConnection.MailDbFilePath)!;
			Directory.CreateDirectory(dbDir);
			using (var conn = new SqliteConnection(MailDbConnection.ConnectionString))
			{
				conn.Open();
				using (var cmd = conn.CreateCommand())
				{
					cmd.CommandText = @"
CREATE TABLE ""mails"" (
    ""ID""        INTEGER NOT NULL,
    ""subject""   TEXT NOT NULL DEFAULT '',
    ""mail_from"" TEXT NOT NULL DEFAULT '',
    ""mail_to""   TEXT NOT NULL DEFAULT '',
    ""text_body"" TEXT NOT NULL DEFAULT '',
    ""html_body"" TEXT NOT NULL DEFAULT '',
    PRIMARY KEY(""ID"" AUTOINCREMENT)
);";
					cmd.ExecuteNonQuery();
				}
				using (var cmd = conn.CreateCommand())
				{
					cmd.CommandText = @"INSERT INTO ""mails""(""text_body"") VALUES (@t);";
					var p = cmd.CreateParameter();
					p.ParameterName = "@t";
					p.Value = new string('x', 100);
					cmd.Parameters.Add(p);
					cmd.ExecuteNonQuery();
				}
			}

			// Act：実運用の初回起動と同じ経路（1回のフルマイグレーション）で流す。
			MailDbSchema.Initialize();

			// Assert：圧縮は実際に走った（text_body が BLOB 化＝typeof が変わる）うえで、
			// 内部都合の書き換えでしかない圧縮のせいで updated_at がスプリアスに書き換わっていないこと。
			// （タッチトリガより先に圧縮が走る順序でなければ、ここが 0 でなくなる＝回帰ガード）
			using var check = new SqliteConnection(MailDbConnection.ConnectionString);
			check.Open();
			using var sel = check.CreateCommand();
			sel.CommandText = @"SELECT typeof(""text_body""), ""updated_at"" FROM ""mails"" LIMIT 1;";
			using var r = sel.ExecuteReader();
			r.Read().Should().BeTrue();
			r.GetString(0).Should().Be("blob", "圧縮移行が実際に走ったことの確認");
			r.GetInt64(1).Should().Be(0,
				"圧縮移行は内部都合の書き換えであり、タッチトリガでスプリアスに updated_at を書き換えてはならない");
		}

		[Fact]
		public void TouchTrigger_SetsUpdatedAt_WhenAppDoesNotSpecifyIt()
		{
			MailDbSchema.Initialize();

			using var conn = new SqliteConnection(MailDbConnection.ConnectionString);
			conn.Open();

			// folders に1行入れて updated_at=0 を確認 → updated_at 非指定の UPDATE でトリガが現在時刻を書く。
			Exec(conn, @"INSERT INTO ""folders""(""account_id"",""name"") VALUES (1, 'inbox');");
			ReadLong(conn, @"SELECT ""updated_at"" FROM ""folders"" LIMIT 1;").Should().Be(0);

			Exec(conn, @"UPDATE ""folders"" SET ""name"" = 'inbox2';");
			ReadLong(conn, @"SELECT ""updated_at"" FROM ""folders"" LIMIT 1;").Should().BeGreaterThan(0);
		}

		[Fact]
		public void TouchTrigger_DoesNotFire_WhenAppSpecifiesUpdatedAt()
		{
			// 同期取込（相手の updated_at を明示指定）では発火しない＝指定値が保持される。
			MailDbSchema.Initialize();

			using var conn = new SqliteConnection(MailDbConnection.ConnectionString);
			conn.Open();

			Exec(conn, @"INSERT INTO ""folders""(""account_id"",""name"") VALUES (1, 'inbox');");
			Exec(conn, @"UPDATE ""folders"" SET ""name"" = 'x', ""updated_at"" = 12345;");
			ReadLong(conn, @"SELECT ""updated_at"" FROM ""folders"" LIMIT 1;").Should().Be(12345);
		}

		private static void Exec(SqliteConnection conn, string sql)
		{
			using var cmd = conn.CreateCommand();
			cmd.CommandText = sql;
			cmd.ExecuteNonQuery();
		}

		private static long ReadLong(SqliteConnection conn, string sql)
		{
			using var cmd = conn.CreateCommand();
			cmd.CommandText = sql;
			return Convert.ToInt64(cmd.ExecuteScalar());
		}

		private static bool ColumnExists(string table, string column)
		{
			using var conn = new SqliteConnection(MailDbConnection.ConnectionString);
			conn.Open();
			using var cmd = conn.CreateCommand();
			cmd.CommandText = $@"PRAGMA table_info(""{table}"");";
			using var reader = cmd.ExecuteReader();
			while (reader.Read())
			{
				if (string.Equals(reader.GetString(1), column, StringComparison.OrdinalIgnoreCase))
					return true;
			}
			return false;
		}

		private static List<string> ReadTriggerNames()
		{
			return ReadNames("SELECT name FROM sqlite_master WHERE type = 'trigger';");
		}

		private static List<string> ReadObjectNames()
		{
			return ReadNames(
				"SELECT name FROM sqlite_master WHERE type IN ('table','virtual') AND name NOT LIKE 'sqlite_%';");
		}

		private static List<string> ReadNames(string sql)
		{
			using var conn = new SqliteConnection(MailDbConnection.ConnectionString);
			conn.Open();
			using var cmd = conn.CreateCommand();
			cmd.CommandText = sql;
			using var reader = cmd.ExecuteReader();
			var names = new List<string>();
			while (reader.Read())
				names.Add(reader.GetString(0));
			return names;
		}
	}
}
