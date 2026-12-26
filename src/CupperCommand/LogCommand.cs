using System;
using System.IO;
using System.Threading.Tasks;
using Cupper.Core;

namespace CupperCommand
{
	/// <summary>
	/// <c>cupper log tail</c>。CupperStorm のログファイルを直接読むため、停止中でも使える。
	/// ログは1行ずつの文字列なので、ほかのコマンドと違い JSON にせずそのまま出力する。
	/// </summary>
	internal static class LogCommand
	{
		private const int DefaultLines = 50, MaxLines = 10_000, FollowIntervalMs = 500;

		public static async Task<int> RunAsync(string[] args)
		{
			string? type = null;
			var lines = DefaultLines;
			var follow = false;
			var valid = args.Length >= 2 && args[1].Equals("tail", StringComparison.OrdinalIgnoreCase);
			for (var i = 2; valid && i < args.Length; i++)
			{
				switch (args[i])
				{
					case "--follow": follow = true; break;
					case "--type" when i + 1 < args.Length: type = args[++i]; break;
					case "--lines" when i + 1 < args.Length:
						valid = int.TryParse(args[++i], out lines) && lines is > 0 and <= MaxLines;
						break;
					default: valid = false; break;
				}
			}
			if (!valid)
			{
				Console.Error.WriteLine($"使い方: cupper log tail [--type pop3|imap|smtp] [--lines <1～{MaxLines}>] [--follow]");
				return 1;
			}

			try
			{
				var directory = new StormSettings(CupperHome.Root).LogDirectory;
				var reader = new StormLogReader(directory, type);
				var text = reader.ReadTail(lines);
				if (text == null)
				{
					Console.Error.WriteLine($"ログがありません: {directory}");
					if (!follow) return 1;
				}
				Console.Write(text);
				while (follow) // Ctrl+C で終了する
				{
					await Task.Delay(FollowIntervalMs);
					Console.Write(reader.ReadNew());
				}
				return 0;
			}
			catch (Exception ex) when (ex is ArgumentException or InvalidDataException or IOException or UnauthorizedAccessException)
			{
				Console.Error.WriteLine($"NG: {ex.Message}");
				return 1;
			}
		}
	}
}
