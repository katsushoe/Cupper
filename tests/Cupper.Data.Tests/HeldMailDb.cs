using System;
using System.IO;
using FluentAssertions;
using Microsoft.Data.Sqlite;

namespace Cupper.Data.Tests
{
	/// <summary>
	/// <see cref="MailDbConnection.OpenConnection"/> で DB を開くコードを検証するための補助。
	/// OpenConnection() は、プロセスで最初に使った DB のパスを保持し続ける。テストごとにルートを変えると
	/// 片付け済みの DB を開いてしまうため、テスト中のメール DB を保持済みのパスに合わせる。
	/// CupperHome.SetRoot の後、MailDbSchema.Initialize の前に作り、接続をすべて閉じてから Dispose する。
	/// </summary>
	internal sealed class HeldMailDb : IDisposable
	{
		private const string OverrideName = "CUPPER_MAILDB";
		private readonly string? _originalOverride = Environment.GetEnvironmentVariable(OverrideName);
		private readonly string _path;

		public HeldMailDb()
		{
			Environment.SetEnvironmentVariable(OverrideName, null);
			using (var held = MailDbConnection.Provider.GetConnection())
				_path = new SqliteConnectionStringBuilder(held.ConnectionString).DataSource;
			// 後始末でこのファイルを消すため、実際のメール DB を指していたら何もせずに失敗させる。
			_path.Should().StartWith(Path.Combine(Path.GetTempPath(), "cupper-tests"));

			Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
			DeleteFiles();
			Environment.SetEnvironmentVariable(OverrideName, _path);
		}

		public void Dispose()
		{
			Environment.SetEnvironmentVariable(OverrideName, _originalOverride);
			SqliteConnection.ClearAllPools();
			DeleteFiles(); // 次のテストへ残さない
		}

		private void DeleteFiles()
		{
			foreach (var suffix in new[] { "", "-wal", "-shm" }) File.Delete(_path + suffix);
		}
	}
}
