using System;
using System.IO;
using Cupper.Core;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Cupper.Data.Tests
{
	/// <summary>
	/// 廃止した標準属性「ステータス」の回収マイグレーション
	/// （<see cref="MailDbSchema"/> の <c>MigrateRemoveStatusAttribute</c>）の検証。
	/// 旧版でシードされた既存 DB の状態を手で作り、再初期化で属性定義・付与値・標準ビューが
	/// 回収され、標準ビュー配下のユーザービューが残ることを確認する（完全オフライン）。
	/// </summary>
	public sealed class StatusAttributeRemovalTests : IDisposable
	{
		private readonly string _root;

		public StatusAttributeRemovalTests()
		{
			_root = Path.Combine(Path.GetTempPath(), "cupper-tests", Guid.NewGuid().ToString("N"));
			CupperHome.SetRoot(_root);
			MailDbSchema.Initialize();
		}

		public void Dispose()
		{
			try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
			catch (IOException) { /* 一時領域のため無視 */ }
		}

		[Fact]
		public void Initialize_WhenLegacyStatusAttributeExists_RemovesAttributeAndValues()
		{
			// Arrange
			SeedLegacyStatus();

			// Act
			MailDbSchema.Initialize();

			// Assert
			Scalar(@"SELECT COUNT(*) FROM ""mail_attributes"" WHERE ""name"" = 'ステータス';").Should().Be(0);
			Scalar(@"SELECT COUNT(*) FROM ""mail_attribute_values"";").Should().Be(0);
		}

		[Fact]
		public void Initialize_WhenLegacyStatusAttributeExists_RemovesStandardViewsAndTheirRules()
		{
			// Arrange
			SeedLegacyStatus();

			// Act
			MailDbSchema.Initialize();

			// Assert
			Scalar(@"SELECT COUNT(*) FROM ""folders"" WHERE ""name"" IN ('後で対応', '対応済み');").Should().Be(0);
			Scalar(@"SELECT COUNT(*) FROM ""folder_rules"" WHERE ""field"" LIKE 'attr:%';").Should().Be(0);
		}

		[Fact]
		public void Initialize_WhenUserViewUnderStandardView_KeepsItAtTopLevel()
		{
			// Arrange
			SeedLegacyStatus();

			// Act
			MailDbSchema.Initialize();

			// Assert
			Scalar(@"SELECT COUNT(*) FROM ""folders"" WHERE ""name"" = 'ユーザービュー' AND ""parent_id"" = 0;")
				.Should().Be(1);
		}

		[Fact]
		public void Initialize_WhenAlreadyRemoved_IsIdempotent()
		{
			// Arrange
			SeedLegacyStatus();
			MailDbSchema.Initialize();

			// Act
			Action second = () => MailDbSchema.Initialize();

			// Assert
			second.Should().NotThrow();
			Scalar(@"SELECT COUNT(*) FROM ""mail_attributes"" WHERE ""name"" = 'ステータス';").Should().Be(0);
			Scalar(@"SELECT COUNT(*) FROM ""folders"" WHERE ""name"" = 'ユーザービュー' AND ""parent_id"" = 0;")
				.Should().Be(1);
		}

		[Fact]
		public void Initialize_WhenNoLegacyStatusAttribute_KeepsUserDefinedAttribute()
		{
			// Arrange（拡張属性だけがある DB＝回収対象なし）
			Exec(@"
INSERT INTO ""mail_attributes"" (""name"", ""type"", ""options"", ""sort_order"", ""created_at"")
VALUES ('優先度', 'enum', 'high,low', 0, 0);");

			// Act
			MailDbSchema.Initialize();

			// Assert
			Scalar(@"SELECT COUNT(*) FROM ""mail_attributes"" WHERE ""name"" = '優先度';").Should().Be(1);
		}

		/// <summary>旧版（530aff7）がシードしていた状態を手で作る：is_system 列＋標準属性＋付与値＋標準ビュー＋その配下のユーザービュー。</summary>
		private static void SeedLegacyStatus()
		{
			Exec(@"ALTER TABLE ""mail_attributes"" ADD COLUMN ""is_system"" INTEGER NOT NULL DEFAULT 0;");
			Exec(@"
INSERT INTO ""mail_attributes"" (""name"", ""type"", ""options"", ""sort_order"", ""created_at"", ""is_system"")
VALUES ('ステータス', 'enum', 'todo,later,done', -1, 0, 1);");

			var attrId = Scalar(@"SELECT ""ID"" FROM ""mail_attributes"" WHERE ""name"" = 'ステータス';");
			Exec($@"
INSERT INTO ""mail_attribute_values"" (""mail_id"", ""attribute_id"", ""value"") VALUES
    (1, {attrId}, 'todo'),
    (2, {attrId}, 'done');");

			Exec(@"
INSERT INTO ""folders"" (""account_id"", ""parent_id"", ""folder_type"", ""name"", ""sort_order"", ""is_system"", ""created_at"") VALUES
    (1, 0, 'view', '後で対応', 5, 1, 0),
    (1, 0, 'view', '対応済み', 6, 1, 0);");

			var doneId = Scalar(@"SELECT ""ID"" FROM ""folders"" WHERE ""name"" = '対応済み';");
			Exec($@"
INSERT INTO ""folder_rules"" (""folder_id"", ""field"", ""operator"", ""value"", ""conj"", ""sort_order"")
SELECT ""ID"", 'attr:{attrId}', '=', 'x', 'AND', 0 FROM ""folders"" WHERE ""name"" IN ('後で対応', '対応済み');");
			Exec($@"
INSERT INTO ""folders"" (""account_id"", ""parent_id"", ""folder_type"", ""name"", ""sort_order"", ""is_system"", ""created_at"")
VALUES (1, {doneId}, 'view', 'ユーザービュー', 0, 0, 0);");
		}

		private static void Exec(string sql)
		{
			using var conn = new SqliteConnection(MailDbConnection.ConnectionString);
			conn.Open();
			using var cmd = conn.CreateCommand();
			cmd.CommandText = sql;
			cmd.ExecuteNonQuery();
		}

		private static long Scalar(string sql)
		{
			using var conn = new SqliteConnection(MailDbConnection.ConnectionString);
			conn.Open();
			using var cmd = conn.CreateCommand();
			cmd.CommandText = sql;
			return Convert.ToInt64(cmd.ExecuteScalar());
		}
	}
}
