using System;
using System.Diagnostics;
using System.IO;
using System.Text.Json;

namespace Cupper.Core
{
	/// <summary>
	/// CupperStorm が書き出す storm_proc.dat（暗号化）の読み取り・検証ユーティリティ。
	/// Port / UpdatedAt / Pid / ExePath を保持し、「記録された PID が実在し ExePath が一致する」
	/// ことを確認してクラッシュ残骸（古い storm_proc.dat）を無効化する。
	/// </summary>
	public static class StormProcDat
	{
		/// <summary>ファイル名。</summary>
		public const string FileName = "storm_proc.dat";

		private static string? _initedKeyPath;
		private static readonly object _lock = new();

		/// <summary>storm_proc.dat の内容。</summary>
		public sealed class Info
		{
			public int Port { get; init; }
			public long UpdatedAt { get; init; }
			public int Pid { get; init; }
			public string ExePath { get; init; } = "";
			public string Version { get; init; } = "";
			public string Token { get; init; } = "";
		}

		/// <summary>storm_proc.dat を復号して読む。存在しない/復号失敗時は null。</summary>
		public static Info? Read(string datDir, string keyPath)
		{
			try
			{
				var path = Path.Combine(datDir, FileName);
				if (!File.Exists(path)) return null;

				EnsureKey(keyPath);
				var json = CryptoUtil.Decrypt(File.ReadAllText(path));
				using var doc = JsonDocument.Parse(json);
				var r = doc.RootElement;

				return new Info
				{
					Port      = GetInt(r, "Port"),
					UpdatedAt = GetLong(r, "UpdatedAt"),
					Pid       = GetInt(r, "Pid"),
					ExePath   = (r.TryGetProperty("ExePath", out var e) && e.ValueKind == JsonValueKind.String)
						? e.GetString() ?? "" : "",
					Version   = (r.TryGetProperty("Version", out var ver) && ver.ValueKind == JsonValueKind.String)
						? ver.GetString() ?? "" : "",
					Token     = (r.TryGetProperty("Token", out var tk) && tk.ValueKind == JsonValueKind.String)
						? tk.GetString() ?? "" : "",
				};
			}
			catch
			{
				return null;
			}
		}

		/// <summary>
		/// 記録された PID が実在し、その実行ファイルパスが ExePath と一致するか。
		/// パスを取得できない場合は「PID が存在する」ことのみで生存とみなす（best-effort）。
		/// </summary>
		public static bool IsProcessAlive(Info info)
		{
			if (info.Pid <= 0) return false;
			try
			{
				using var p = Process.GetProcessById(info.Pid);
				if (p.HasExited) return false;
				if (string.IsNullOrEmpty(info.ExePath)) return true;

				string? path = null;
				try { path = p.MainModule?.FileName; }
				catch { /* 権限不足・別ビットネス等。存在で判定にフォールバック */ }

				if (string.IsNullOrEmpty(path)) return true;
				return string.Equals(Path.GetFullPath(path), Path.GetFullPath(info.ExePath),
					StringComparison.OrdinalIgnoreCase);
			}
			catch (ArgumentException)
			{
				return false; // 該当 PID のプロセスが存在しない
			}
			catch
			{
				return false;
			}
		}

		/// <summary>読み取り＋生存検証。有効（=Storm が待ち受け中）なら Info、無効なら null。</summary>
		public static Info? ReadValidated(string datDir, string keyPath)
		{
			var info = Read(datDir, keyPath);
			return (info != null && IsProcessAlive(info)) ? info : null;
		}

		// ===== private =====

		private static void EnsureKey(string keyPath)
		{
			lock (_lock)
			{
				if (_initedKeyPath == keyPath) return;

				// CryptoUtil の鍵は static 単一。アプリが既に別の鍵で初期化済みの場合にここで
				// Init し直すと、プロセス全体の鍵がすり替わりアカウントパスワード等の復号が
				// サイレントに壊れる。その場合は差し替えず、既存の鍵のまま復号を試みる
				// （鍵が実際に異なれば Read() の復号が失敗して null になるだけで、被害は波及しない）。
				var current = CryptoUtil.InitializedKeyPath;
				if (current != null && !CryptoUtil.PathsEqual(current, keyPath))
				{
					CpLog.Warn($"StormProcDat: 既に別の鍵（{current}）で初期化済みのため、鍵の差し替えは行いません（要求: {keyPath}）。");
					return;
				}

				CryptoUtil.Init(keyPath);
				_initedKeyPath = keyPath;
			}
		}

		private static int GetInt(JsonElement r, string name)
			=> r.TryGetProperty(name, out var v) && v.TryGetInt32(out var i) ? i : 0;

		private static long GetLong(JsonElement r, string name)
			=> r.TryGetProperty(name, out var v) && v.TryGetInt64(out var l) ? l : 0;
	}
}
