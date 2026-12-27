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
	/// <see cref="MailDbSchema.Initialize"/> の検証。
	/// テストごとに一時ディレクトリをルート（$ROOT）に設定し、$ROOT\DB\cupper_mail.db を新規作成させる。
	/// 実メール環境・ネットワークには依存しない（完全オフライン）。
	/// </summary>
	public sealed class MailDbSchemaTests : IDisposable
	{
		// SchemaSQL が定義する基本テーブル（FTS5 仮想テーブルは別途検証）。
		private static readonly string[] BaseTables =
		{
			"accounts", "account_options", "allowed_domains", "mails",
			"folders", "folder_rules", "mail_attributes", "mail_attribute_values",
			"mail_fields", "attachments", "sync_logs", "purged_mails",
		};

		private readonly string _root;

		public MailDbSchemaTests()
		{
			// 一意な一時ルートを用意し、CupperHome に設定する。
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
		public void Initialize_WhenDbMissing_CreatesDbFileUnderRootDbDir()
		{
			// Act
			MailDbSchema.Initialize();

			// Assert
			File.Exists(MailDbConnection.MailDbFilePath).Should().BeTrue();
			MailDbConnection.MailDbFilePath.Should().StartWith(Path.Combine(_root, CupperHome.Db));
		}

		[Fact]
		public void Initialize_WhenDbMissing_CreatesAllBaseTables()
		{
			// Act
			MailDbSchema.Initialize();

			// Assert
			var tables = ReadObjectNames();
			tables.Should().Contain(BaseTables);
		}

		[Fact]
		public void Initialize_WhenDbMissing_CreatesFullTextSearchTable()
		{
			// Act
			MailDbSchema.Initialize();

			// Assert
			ReadObjectNames().Should().Contain("message_fts");
		}

		[Fact]
		public void Initialize_CalledTwice_IsIdempotentAndKeepsTables()
		{
			// Arrange
			MailDbSchema.Initialize();

			// Act
			Action second = () => MailDbSchema.Initialize();

			// Assert
			second.Should().NotThrow();
			ReadObjectNames().Should().Contain(BaseTables);
		}

		[Fact]
		public void CreateSharedTablesThenMigrateSchema_MatchesInitialize()
		{
			// CupperPro が自前のスキーマ初期化へ共有スキーマを取り込む想定の呼び方
			// （CreateSharedTables → 自プロダクト固有テーブル → MigrateSchema）を、
			// Initialize() を呼んだ場合と同じ終端状態になることで裏付ける。
			var dir = Path.GetDirectoryName(MailDbConnection.MailDbFilePath)!;
			Directory.CreateDirectory(dir);

			using (var conn = new SqliteConnection(MailDbConnection.ConnectionString))
			{
				conn.Open();
				OpenedConnection.ApplyPragmas(conn);
				MailDbSchema.CreateSharedTables(conn);
				MailDbSchema.MigrateSchema(conn);
			}

			var tables = ReadObjectNames();
			tables.Should().Contain(BaseTables);
			tables.Should().Contain("message_fts");
		}

		/// <summary>cupper_mail.db に存在するテーブル/仮想テーブル名を取得する（sqlite 内部表は除外）。</summary>
		private static List<string> ReadObjectNames()
		{
			using var conn = new SqliteConnection(MailDbConnection.ConnectionString);
			conn.Open();
			using var cmd = conn.CreateCommand();
			cmd.CommandText =
				"SELECT name FROM sqlite_master WHERE type IN ('table','virtual') AND name NOT LIKE 'sqlite_%';";
			using var reader = cmd.ExecuteReader();
			var names = new List<string>();
			while (reader.Read())
				names.Add(reader.GetString(0));
			return names;
		}
	}
}
