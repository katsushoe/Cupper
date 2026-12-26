using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Cupper.App;
using Cupper.Core;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Cupper.Data.Tests
{
	/// <summary><c>cupper db backup</c> / <c>cupper db restore</c> の本体（<see cref="MailDbBackup"/>）の検証。</summary>
	public sealed class MailDbBackupTests : IDisposable
	{
		private readonly string _root = Path.Combine(Path.GetTempPath(), "cupper-tests", Guid.NewGuid().ToString("N"));
		private readonly HeldMailDb _heldDb;
		private readonly string _db;
		private readonly string _backup;

		public MailDbBackupTests()
		{
			CupperHome.SetRoot(_root);
			_heldDb = new HeldMailDb();
			_db = MailDbConnection.MailDbFilePath;
			DeleteSaved();
			_backup = Path.Combine(_root, "退避 先", "mail's.db");
			MailDbSchema.Initialize();
			AddMail("一通目");
		}

		public void Dispose()
		{
			_heldDb.Dispose();
			DeleteSaved();
			if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
		}

		/// <summary>「cupper_mail.db.＜何か＞」のファイル。検索パターンの ".*" は拡張子のない本体にも一致するため、名前でも絞る。</summary>
		private string[] Leftovers() => Directory.GetFiles(Path.GetDirectoryName(_db)!, Path.GetFileName(_db) + ".*")
			.Where(f => Path.GetFileName(f).StartsWith(Path.GetFileName(_db) + ".", StringComparison.Ordinal)).ToArray();

		private void DeleteSaved()
		{
			foreach (var f in Leftovers()) File.Delete(f);
		}

		private static void Exec(string sql, string? path = null)
		{
			using var conn = Open(path);
			using var cmd = conn.CreateCommand();
			cmd.CommandText = sql;
			cmd.ExecuteNonQuery();
		}

		private static SqliteConnection Open(string? path = null)
		{
			var conn = new SqliteConnection($"Data Source={path ?? MailDbConnection.MailDbFilePath};Pooling=False");
			conn.Open();
			return conn;
		}

		private static void AddMail(string subject)
			=> Exec($"INSERT INTO mails (account_type, account_id, subject, updated_at) VALUES ('POP3', 1, '{subject}', 0)");

		private static List<string> Subjects(string? path = null)
		{
			using var conn = Open(path);
			using var cmd = conn.CreateCommand();
			cmd.CommandText = "SELECT subject FROM mails ORDER BY ID";
			using var reader = cmd.ExecuteReader();
			var list = new List<string>();
			while (reader.Read()) list.Add(reader.GetString(0));
			return list;
		}

		[Fact]
		public void Create_WhileOtherConnectionsAreOpen_WritesCommittedContentToSingleFile()
		{
			using var reader = Open(); // -wal を残したまま使用中にする
			AddMail("二通目");
			using var writer = Open();
			using var tx = writer.BeginTransaction();
			using (var cmd = writer.CreateCommand())
			{
				cmd.Transaction = tx;
				cmd.CommandText = "INSERT INTO mails (account_type, account_id, subject, updated_at) VALUES ('POP3', 1, '未確定', 0)";
				cmd.ExecuteNonQuery();
			}

			var bytes = MailDbBackup.Create(_backup);

			tx.Rollback();
			bytes.Should().Be(new FileInfo(_backup).Length).And.BePositive();
			Directory.GetFiles(Path.GetDirectoryName(_backup)!).Should().Equal(_backup);
			Subjects(_backup).Should().Equal("一通目", "二通目");
		}

		[Fact]
		public void Create_ExistingFile_IsNotOverwritten()
		{
			Directory.CreateDirectory(Path.GetDirectoryName(_backup)!);
			File.WriteAllText(_backup, "大事なファイル");

			((Action)(() => MailDbBackup.Create(_backup))).Should().Throw<IOException>().WithMessage("*同じ名前*");

			File.ReadAllText(_backup).Should().Be("大事なファイル");
		}

		[Fact]
		public void Restore_ReplacesContent_AndKeepsPreviousDb()
		{
			MailDbBackup.Create(_backup);
			var original = File.ReadAllBytes(_backup);
			AddMail("後から届いた");

			var saved = MailDbBackup.Restore(_backup);

			Subjects().Should().Equal("一通目");
			Subjects(saved).Should().Equal("一通目", "後から届いた");
			Leftovers().Should().Equal(saved);
			File.ReadAllBytes(_backup).Should().Equal(original, "バックアップは変更しない");
			((Action)MailDbSchema.Initialize).Should().NotThrow("復元したDB で起動できる");
		}

		[Fact]
		public void Restore_WhenDbIsMissing_CreatesIt()
		{
			MailDbBackup.Create(_backup);
			SqliteConnection.ClearAllPools();
			foreach (var s in new[] { "", "-wal", "-shm" }) File.Delete(_db + s);

			MailDbBackup.Restore(_backup).Should().BeNull();

			Subjects().Should().Equal("一通目");
		}

		[Fact]
		public void Restore_OlderSchema_IsUpdatedBeforeReplacing()
		{
			MailDbBackup.Create(_backup);
			Exec("ALTER TABLE mails DROP COLUMN origin_hash", _backup);

			MailDbBackup.Restore(_backup);

			Exec("SELECT origin_hash FROM mails");
		}

		[Fact]
		public void Restore_WhileDbIsInUse_FailsAndChangesNothing()
		{
			MailDbBackup.Create(_backup);
			AddMail("後から届いた");
			using (var other = Open())
			using (var cmd = other.CreateCommand())
			{
				cmd.CommandText = "SELECT COUNT(*) FROM mails";
				cmd.ExecuteScalar();

				((Action)(() => MailDbBackup.Restore(_backup))).Should().Throw<IOException>().WithMessage("*使用中*");
			}

			Subjects().Should().Equal("一通目", "後から届いた");
			Leftovers().Should().BeEmpty();
		}

		[Fact]
		public void Restore_CorruptCurrentDb_KeepsItWithItsWalAndRecovers()
		{
			MailDbBackup.Create(_backup);
			SqliteConnection.ClearAllPools();
			File.WriteAllText(_db, new string('x', 8192));
			File.WriteAllText(_db + "-wal", "壊れた WAL");

			var saved = MailDbBackup.Restore(_backup);

			Subjects().Should().Equal("一通目");
			File.ReadAllText(saved!).Should().StartWith("xxx");
			File.Exists(_db + "-wal").Should().BeFalse("古い WAL を新しいDB に適用させない");
		}

		[Theory]
		[InlineData("text")]
		[InlineData("empty")]
		[InlineData("other")]
		[InlineData("truncated")]
		[InlineData("wal")]
		[InlineData("self")]
		[InlineData("missing")]
		public void Restore_InvalidBackup_FailsAndChangesNothing(string kind)
		{
			var file = Path.Combine(_root, "bad.db");
			Directory.CreateDirectory(_root);
			switch (kind)
			{
				case "text": File.WriteAllText(file, new string('x', 8192)); break;
				case "empty": File.WriteAllText(file, ""); break;
				case "other": Exec("CREATE TABLE t (a)", file); break;
				case "truncated":
					MailDbBackup.Create(file);
					using (var f = new FileStream(file, FileMode.Open)) f.SetLength(f.Length / 2);
					break;
				case "wal":
					MailDbBackup.Create(file);
					File.WriteAllText(file + "-wal", "x");
					break;
				case "self": file = _db; break;
			}

			var act = () => MailDbBackup.Restore(file);

			act.Should().Throw<Exception>().Which.Should().Match(e => e is InvalidDataException || e is FileNotFoundException);
			Subjects().Should().Equal("一通目");
			Leftovers().Should().BeEmpty();
		}

		[Fact]
		public async Task Command_Backup_ReturnsPathAndSize()
		{
			var r = await CliData.HandleAsync("db.backup", new Dictionary<string, object> { ["out"] = _backup });

			r.Ok.Should().BeTrue(r.Error);
			var data = JsonDocument.Parse(JsonSerializer.Serialize(r.Data)).RootElement;
			data.GetProperty("path").GetString().Should().Be(_backup);
			data.GetProperty("bytes").GetInt64().Should().Be(new FileInfo(_backup).Length);
		}

		[Theory]
		[InlineData(null, null, "--out")]
		[InlineData("out", "true", "--out")]
		[InlineData("out", "relative.db", "絶対パス")]
		[InlineData("to", "x", "--to")]
		public async Task Command_Backup_InvalidArguments_Fail(string? key, string? value, string expected)
		{
			var args = new Dictionary<string, object>();
			if (key != null) args[key] = value!;

			var r = await CliData.HandleAsync("db.backup", args);

			r.Ok.Should().BeFalse();
			r.Error.Should().Contain(expected);
		}
	}
}
