using System;
using System.IO;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;
using Cupper.Core;
using Cupper.Data;

namespace CupperCommand
{
	/// <summary>
	/// <c>cupper config get|set|path</c>。CupperStorm の設定ファイルを直接扱うため、停止中でも使える。
	/// </summary>
	internal static class ConfigCommand
	{
		public static int Run(string[] args)
		{
			var rest = args.Skip(2).ToArray();
			try
			{
				var settings = new StormSettings(CupperHome.Root);
				switch (args.Length >= 2 ? args[1].Trim().ToLowerInvariant() : string.Empty)
				{
					case "get" when rest.Length == 0:
						return Print(settings.GetAll().Select(View));
					case "get" when rest.Length == 1:
						return Print(View(settings.Get(rest[0])));
					case "set" when rest.Length == 2:
						var value = rest[1] == "--default" ? null
							: rest[0].Equals("LogDirectory", StringComparison.OrdinalIgnoreCase) && rest[1].Length > 0
								? Path.GetFullPath(rest[1]) : rest[1];
						if (value?.StartsWith("--") == true) break;
						var result = Print(View(settings.Set(rest[0], value)));
						Console.Error.WriteLine("CupperStorm の次回の起動から有効になります。稼働中なら `cupper stop` と `cupper start` で再起動してください。");
						return result;
					case "path" when rest.Length == 0:
						return Print(new
						{
							root = CupperHome.Root,
							config = settings.FilePath,
							configExists = File.Exists(settings.FilePath),
							mailDb = MailDbConnection.MailDbFilePath,
							logs = settings.LogDirectory,
						});
				}
			}
			catch (Exception ex) when (ex is ArgumentException or InvalidDataException or IOException or UnauthorizedAccessException)
			{
				Console.Error.WriteLine($"NG: {ex.Message}");
				return 1;
			}
			Console.Error.WriteLine("使い方: cupper config get [項目] | config set <項目> <値|--default> | config path");
			Console.Error.WriteLine($"項目: {string.Join(" / ", StormSettings.Keys)}");
			return 1;
		}

		private static object View(StormSetting s) => new { key = s.Key, value = s.Value, isDefault = s.IsDefault };

		private static int Print(object data)
		{
			Console.WriteLine(JsonSerializer.Serialize(data, new JsonSerializerOptions
			{
				WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
			}));
			return 0;
		}
	}
}
