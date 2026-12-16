using System;
using System.IO;
using System.Threading.Tasks;
using Cupper.Core;
using Cupper.Mail.Constants;
using Cupper.Mail.Models;
using Cupper.Mail.Services;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Cupper.Data.Tests
{
	/// <summary>
	/// 廃止した属性の由来区分（<c>mail_attributes.origin</c>）の撤去を固定する。
	/// 新規 DB では列を作らず、既存 DB からは列だけを落とす（行は消さない）。冪等であること。
	/// 完全オフラインで確認する。
	/// </summary>
	public sealed class MailAttributeOriginRemovalTests : IDisposable
	{
		private readonly string _root;
		private readonly DbMailAttributeService _dbAttr;

		public MailAttributeOriginRemovalTests()
		{
			_root = Path.Combine(Path.GetTempPath(), "cupper-tests", Guid.NewGuid().ToString("N"));
			CupperHome.SetRoot(_root);
			MailDbSchema.Initialize();
			_dbAttr = new DbMailAttributeService(new ConnectionProvider(MailDbConnection.ConnectionString));
		}

		public void Dispose()
		{
			try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
			catch (IOException) { /* 一時領域のため無視 */ }
		}

		[Fact]
		public void Initialize_DoesNotCreateOriginColumn()
		{
			ColumnExists("mail_attributes", "origin").Should().BeFalse();
		}

		[Fact]
		public void Initialize_WhenOriginColumnExists_DropsItWithoutDeletingRows()
		{
			// origin を持つ旧 DB を再現する（列を戻し、user/system 双方の行を入れる）。
			Exec(@"ALTER TABLE ""mail_attributes"" ADD COLUMN ""origin"" TEXT NOT NULL DEFAULT 'user';");
			Exec(@"INSERT INTO ""mail_attributes"" (""name"", ""type"", ""origin"") VALUES ('ユーザー属性', 'text', 'user');");
			Exec(@"INSERT INTO ""mail_attributes"" (""name"", ""type"", ""origin"") VALUES ('拡張属性', 'text', 'system');");
			var before = Scalar(@"SELECT COUNT(*) FROM ""mail_attributes"";");

			MailDbSchema.Initialize();

			ColumnExists("mail_attributes", "origin").Should().BeFalse("列だけを落とす");
			Scalar(@"SELECT COUNT(*) FROM ""mail_attributes"";")
				.Should().Be(before, "列の撤去で属性行を巻き添えにしてはならない（is_system 回収マイグレーションと同じ方式にしない）");
		}

		[Fact]
		public void Initialize_CalledTwiceAfterDrop_DoesNotThrow()
		{
			Exec(@"ALTER TABLE ""mail_attributes"" ADD COLUMN ""origin"" TEXT NOT NULL DEFAULT 'user';");

			Action twice = () =>
			{
				MailDbSchema.Initialize();   // 列あり → DROP
				MailDbSchema.Initialize();   // 列なし → 何もしない
			};

			twice.Should().NotThrow("削除マイグレーションは冪等であること");
			ColumnExists("mail_attributes", "origin").Should().BeFalse();
		}

		[Fact]
		public async Task InsertAndGetAll_StillWorkWithoutOriginColumn()
		{
			// SELECT / INSERT の列リストから origin を外した後も、定義の読み書きが従来どおり動くこと。
			using var conn = Open();

			var id = await _dbAttr.InsertAsync(conn, new MailAttributeDTO
			{
				Name = "納期",
				Type = AttributeTypeNames.Date,
				Options = string.Empty,
				SortOrder = 3,
				CreatedAtTick = 1,
			});

			var all = await _dbAttr.GetAllAsync(conn);

			var saved = all.Should().ContainSingle(a => a.ID == id).Subject;
			saved.Name.Should().Be("納期");
			saved.Type.Should().Be(AttributeTypeNames.Date);
			saved.SortOrder.Should().Be(3);
			saved.CreatedAtTick.Should().Be(1);
		}

		private static OpenedConnection Open() =>
			new OpenedConnection(new SqliteConnection(MailDbConnection.ConnectionString));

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
	}
}
