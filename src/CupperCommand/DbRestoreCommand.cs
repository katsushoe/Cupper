using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using Cupper.Core.Ipc;
using Cupper.Data;

namespace CupperCommand
{
	/// <summary>
	/// <c>cupper db restore &lt;file&gt; -y</c>。メールDB のファイルを差し替えるため、
	/// migrate と同じく、CupperStorm が停止しているときだけ CLI が直接実行する。
	/// </summary>
	internal static class DbRestoreCommand
	{
		public static int Run(string[] args)
		{
			var rest = args.Skip(2).ToArray();
			var yes = rest.Any(a => a is "-y" or "--yes");
			var files = rest.Where(a => a is not ("-y" or "--yes")).ToArray();
			if (files.Length != 1 || files[0].StartsWith('-'))
			{
				Console.Error.WriteLine("使い方: cupper db restore <バックアップファイル> -y");
				return 1;
			}

			var backup = Path.GetFullPath(files[0]);
			var dbPath = MailDbConnection.MailDbFilePath;
			using var dbLock = new Mutex(false, CupperSingleInstance.ForMailDb(dbPath), out bool acquired);
			if (!acquired)
			{
				Console.Error.WriteLine($"このメールDB を使用中のプロセスがあります: {dbPath}");
				Console.Error.WriteLine("CupperAgent を終了し、CupperStorm を停止してから実行してください（`cupper stop`）。");
				return 7;
			}
			if (!File.Exists(backup))
			{
				Console.Error.WriteLine($"NG: バックアップが見つかりません: {backup}");
				return 1;
			}
			if (!yes)
			{
				Console.Error.WriteLine($"メールDB を、{File.GetLastWriteTime(backup):yyyy-MM-dd HH:mm} のバックアップの内容に置き換えます。");
				Console.Error.WriteLine($"  対象: {dbPath}");
				Console.Error.WriteLine($"  バックアップ: {backup}");
				Console.Error.WriteLine("メール・アカウント・設定がすべてバックアップ時点に戻ります。現在のメールDB は、同じフォルダに別名で残します。");
				Console.Error.WriteLine("実行するには -y を付けてください。何も変更していません。");
				return 1;
			}

			try
			{
				var sw = Stopwatch.StartNew();
				var saved = MailDbBackup.Restore(backup);
				var node = new JsonObject
				{
					["path"] = dbPath,
					["restoredFrom"] = backup,
					["previousDb"] = saved,
					["elapsedMs"] = sw.ElapsedMilliseconds,
				};
				Console.WriteLine(node.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
				return 0;
			}
			catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException
				or Microsoft.Data.Sqlite.SqliteException)
			{
				Console.Error.WriteLine($"NG: 復元できませんでした。{ex.Message}");
				return 1;
			}
		}
	}
}
