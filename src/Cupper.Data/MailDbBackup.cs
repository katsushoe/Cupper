using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Data.Sqlite;

namespace Cupper.Data
{
	/// <summary>
	/// メールDB のバックアップと復元（<c>cupper db backup</c> / <c>cupper db restore</c>）。
	/// 暗号鍵（key.dat）は対象に含めない。
	/// </summary>
	public static class MailDbBackup
	{
		private const int SqliteBusy = 5, SqliteLocked = 6, SqliteCorrupt = 11, SqliteNotADb = 26;

		/// <summary>
		/// 使用中のメールDB から、ある時点の内容を1ファイルに書き出す。書き出し中も読み書きは続けられる。
		/// 途中で失敗したファイルを正常なバックアップと取り違えないよう、検査に合格してから目的の名前にする。
		/// </summary>
		/// <param name="outPath">書き出し先のファイル（絶対パス）。既存のファイルは上書きしない。</param>
		/// <returns>バックアップのサイズ（バイト）。</returns>
		/// <exception cref="IOException">同名のファイルがある、または書き出せない。</exception>
		public static long Create(string outPath)
		{
			if (Directory.Exists(outPath)) throw new IOException($"フォルダではなく、ファイル名まで指定してください: {outPath}");
			if (File.Exists(outPath)) throw new IOException($"同じ名前のファイルがあります。別の名前を指定してください: {outPath}");
			Directory.CreateDirectory(Path.GetDirectoryName(outPath)!);

			var temp = $"{outPath}.{Guid.NewGuid():N}.partial";
			try
			{
				using (var source = MailDbConnection.OpenConnection())
				using (var cmd = source.CreateCommand())
				{
					cmd.CommandText = "VACUUM INTO @path;";
					var p = cmd.CreateParameter();
					p.ParameterName = "@path";
					p.Value = temp;
					cmd.Parameters.Add(p);
					cmd.ExecuteNonQuery();
				}
				using (var conn = OpenFile(temp))
				{
					Scalar(conn, "PRAGMA journal_mode=DELETE;"); // -wal を伴わない1ファイルにする
					Verify(conn);
				}
				Flush(temp);
				File.Move(temp, outPath, overwrite: false);
				return new FileInfo(outPath).Length;
			}
			finally
			{
				DeleteSet(temp);
			}
		}

		/// <summary>
		/// バックアップの内容でメールDB を置き換える。元のDB は消さず、同じフォルダに別名で残す。
		/// 検査とスキーマの更新は複製に対して行い、すべて成功した後に差し替えるため、失敗しても元のDB は変わらない。
		/// 呼び出し側は、CupperStorm と同じ Mutex を取って起動を防いでおくこと。
		/// </summary>
		/// <param name="backupPath">バックアップファイル（変更しない）。</param>
		/// <returns>別名で残した元のDB のパス。元のDB が無かった場合は null。</returns>
		/// <exception cref="InvalidDataException">バックアップが壊れている、またはメールDB ではない。</exception>
		/// <exception cref="IOException">メールDB が使用中、またはファイルを操作できない。</exception>
		public static string? Restore(string backupPath)
		{
			var dbPath = Path.GetFullPath(MailDbConnection.MailDbFilePath);
			backupPath = Path.GetFullPath(backupPath);
			if (!File.Exists(backupPath)) throw new FileNotFoundException($"バックアップが見つかりません: {backupPath}");
			if (string.Equals(backupPath, dbPath, StringComparison.OrdinalIgnoreCase))
				throw new InvalidDataException("現在使っているメールDB 自身は指定できません。");
			// 使用中のDB をそのままコピーしたファイル。-wal にだけある変更を失うため受け付けない。
			if (new[] { "-wal", "-journal" }.Any(s => new FileInfo(backupPath + s) is { Exists: true, Length: > 0 }))
				throw new InvalidDataException($"書き込み途中の内容（-wal / -journal）が残っているため、バックアップとして使えません: {backupPath}");

			Directory.CreateDirectory(Path.GetDirectoryName(dbPath)!);
			var staging = $"{dbPath}.{Guid.NewGuid():N}.restoring";
			try
			{
				SqliteConnection.ClearAllPools(); // このプロセスのプールに残る接続が、差し替えを妨げないようにする
				File.Copy(backupPath, staging);
				File.SetAttributes(staging, FileAttributes.Normal); // 読み取り専用で保管されたバックアップにも対応する
				Prepare(staging);
				Flush(staging);
				return Swap(staging, dbPath);
			}
			finally
			{
				DeleteSet(staging);
			}
		}

		/// <summary>複製を検査し、現在の版のスキーマへ更新する。</summary>
		private static void Prepare(string staging)
		{
			try
			{
				using var conn = OpenFile(staging);
				Verify(conn);
				MailDbSchema.CreateSharedTables(conn);
				MailDbSchema.MigrateSchema(conn);
				Scalar(conn, "PRAGMA journal_mode=DELETE;");
			}
			catch (SqliteException ex) when (ex.SqliteErrorCode is SqliteCorrupt or SqliteNotADb)
			{
				throw new InvalidDataException("バックアップが壊れているか、メールDB ではありません。", ex);
			}
		}

		private static string? Swap(string staging, string dbPath)
		{
			if (!File.Exists(dbPath))
			{
				if (File.Exists(dbPath + "-wal")) throw new IOException($"メールDB が無いのに書き込み途中の内容が残っています: {dbPath}-wal");
				File.Move(staging, dbPath, overwrite: false);
				return null;
			}

			var saved = $"{dbPath}.before-restore-{DateTime.Now:yyyyMMdd-HHmmss}";
			if (File.Exists(saved)) throw new IOException($"同じ名前のファイルがあります: {saved}");

			var moved = new List<string>();
			try
			{
				CloseWal(dbPath);
				// 通常は残らない。壊れたDB の場合だけ、新しいDB に適用されないよう元のDB と一緒に別名へ移す。
				foreach (var suffix in new[] { "-wal", "-shm", "-journal" }.Where(s => File.Exists(dbPath + s)))
				{
					File.Move(dbPath + suffix, saved + suffix);
					moved.Add(suffix);
				}
				File.Replace(staging, dbPath, saved);
				return saved;
			}
			catch (Exception ex)
			{
				if (!File.Exists(dbPath) && File.Exists(saved)) File.Move(saved, dbPath);
				foreach (var suffix in moved) File.Move(saved + suffix, dbPath + suffix);
				if (ex is IOException or UnauthorizedAccessException)
					throw new IOException($"メールDB を置き換えられませんでした。CupperAgent など、メールDB を使うアプリを終了してください: {ex.Message}", ex);
				throw;
			}
		}

		/// <summary>
		/// 元のDB の -wal を本体へ反映して消す。WAL の解除には他の接続が無いことが必要なため、使用中の検出も兼ねる。
		/// </summary>
		private static void CloseWal(string dbPath)
		{
			try
			{
				using var conn = OpenFile(dbPath);
				var mode = Scalar(conn, "PRAGMA journal_mode=DELETE;");
				if (!string.Equals(mode, "delete", StringComparison.OrdinalIgnoreCase))
					throw new IOException("ほかのプロセスが使用中です。");
			}
			catch (SqliteException ex) when (ex.SqliteErrorCode is SqliteBusy or SqliteLocked)
			{
				throw new IOException("ほかのプロセスが使用中です。", ex);
			}
			catch (SqliteException ex) when (ex.SqliteErrorCode is SqliteCorrupt or SqliteNotADb)
			{
				// 壊れたDB からの復旧。反映できないので、そのまま別名で残す。
			}
		}

		private static void Verify(SqliteConnection conn)
		{
			string? result;
			try { result = Scalar(conn, "PRAGMA quick_check(1);"); }
			catch (SqliteException ex) when (ex.SqliteErrorCode is SqliteCorrupt or SqliteNotADb)
			{
				throw new InvalidDataException("バックアップが壊れているか、メールDB ではありません。", ex);
			}
			if (result != "ok") throw new InvalidDataException($"バックアップが壊れています: {result}");
			if (Scalar(conn, "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name IN ('mails', 'accounts');") != "2")
				throw new InvalidDataException("メールDB ではありません（メールまたはアカウントの表がありません）。");
		}

		/// <summary>ファイルを差し替えられるよう、閉じたときにハンドルを残さない接続で開く。</summary>
		private static SqliteConnection OpenFile(string path)
		{
			var conn = new SqliteConnection(new SqliteConnectionStringBuilder
			{
				DataSource = path, Mode = SqliteOpenMode.ReadWrite, Pooling = false, DefaultTimeout = 5,
			}.ToString());
			try { conn.Open(); return conn; }
			catch { conn.Dispose(); throw; }
		}

		private static string? Scalar(SqliteConnection conn, string sql)
		{
			using var cmd = conn.CreateCommand();
			cmd.CommandText = sql;
			return cmd.ExecuteScalar()?.ToString();
		}

		private static void Flush(string path)
		{
			using var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite);
			stream.Flush(flushToDisk: true);
		}

		private static void DeleteSet(string path)
		{
			foreach (var suffix in new[] { "", "-wal", "-shm", "-journal" }) File.Delete(path + suffix);
		}
	}
}
