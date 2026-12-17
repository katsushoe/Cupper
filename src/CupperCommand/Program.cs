using Cupper.Core.Ipc;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;

namespace CupperCommand
{
	/// <summary>
	/// Cupper のローカルコマンド CLI（実行ファイル名: cupper）。
	/// CupperStorm とローカル IPC（.NET 名前付きパイプ）で通信する。TCP を開かずローカル限定。
	/// 名前付きパイプはクロスプラットフォーム（Windows=名前付きパイプ / Unix=ドメインソケット）。
	///
	/// 使い方:
	///   cupper start     CupperStorm を起動する（既に起動済みなら何もしない）
	///   cupper status    稼働情報を表示する
	///   cupper ping      疎通確認
	/// </summary>
	internal static class Program
	{
		private const int ConnectTimeoutMs = 3000;
		private const int PingTimeoutMs = 600;

		private static async Task<int> Main(string[] args)
		{
			// CupperHome = cupper.exe（$ROOT\bin）の 1 つ上 = $ROOT
			try { return await RunAsync(args); }
			catch (Exception ex)
			{
				Console.Error.WriteLine(JsonSerializer.Serialize(new { error = ex.GetType().Name, message = ex.Message }));
				return 1;
			}
		}

		private static async Task<int> RunAsync(string[] args)
		{
			Cupper.Core.CupperHome.SetRootFromExecutable(1);
			if (OperatingSystem.IsWindows() && WindowsService.InstalledLayout)
				Cupper.Core.CupperHome.SetRoot(Path.Combine(AppContext.BaseDirectory, "..", "data"));

			if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
			{
				PrintUsage();
				return args.Length == 0 ? 1 : 0;
			}

			if (args[0] is "-v" or "--version" or "version")
			{
				PrintVersion();
				return 0;
			}

			var cmd = args[0].Trim().ToLowerInvariant();

			// CupperStorm（Pro・UI配信）のプロセス制御
			if (cmd == "start")  return await StartBackendAsync();
			if (cmd == "stop")   return await StopBackendAsync();
			if (cmd == "status") return await StatusCommandAsync();
			if (cmd == "kill")   return await KillCommandAsync();

			// CupperService（OSS バックエンド）のライフサイクル
			if (cmd == "service")
			{
				var verb = (args.Length >= 2 ? args[1] : string.Empty).Trim().ToLowerInvariant();
				if (OperatingSystem.IsWindows() && WindowsService.InstalledLayout)
					return await WindowsService.ControlAsync(verb);

				switch (verb)
				{
					case "start":  return await ServiceStartAsync();
					case "stop":   return await ServiceSendAsync("stop", "CupperService は起動していません。");
					case "status": return await ServiceStatusAsync();
					default:
						Console.Error.WriteLine("使い方: cupper service start|stop|status|pause|resume|register|unregister");
						return 1;
				}
			}

			// 暗号鍵の状態表示・PC 間移行（バックエンド不要・ローカルの鍵ストアを直接操作）。
			if (cmd == "key") return KeyCommand(args);

			// スキーマ初期化/マイグレーション（バックエンド不要・ローカルの DB を直接開く）。
			// db 群の他の動作（vacuum/stats）は DB 単独所有者であるバックエンドへ委譲するため、
			// migrate だけをここで横取りする。
			if (cmd == "db" && args.Length >= 2 && args[1].Trim().ToLowerInvariant() == "migrate")
				return DbMigrateCommand();

			// データコマンドは CupperService（単一バックエンド＝DB所有・単一ライタ）へ取り次ぐ。
			// CupperService が起動していなければエラー。
			var request = BuildDataRequest(cmd, args);
			if (DataGroups.Contains(cmd) || cmd == "search")
			{
				PreprocessArgs(request); // stdin 読み込み・ファイルパス絶対化（サービスは別プロセス/別 cwd）
				try
				{
					var response = await SendAsync(request, ConnectTimeoutMs, CupperPipe.ReceiveServicePipeName);
					PrintResponse(response);
					return response.Ok ? 0 : 1;
				}
				catch (TimeoutException)
				{
					Console.Error.WriteLine("CupperService が起動していません（`cupper service start` で起動してください）。");
					return 3;
				}
				catch (Exception ex)
				{
					Console.Error.WriteLine($"エラー: {ex.Message}");
					return 4;
				}
			}

			// それ以外（ping 等）は CupperStorm へ取り次ぐ（後方互換）
			try
			{
				var response = await SendAsync(request, ConnectTimeoutMs);
				PrintResponse(response);
				return response.Ok ? 0 : 1;
			}
			catch (TimeoutException)
			{
				Console.Error.WriteLine($"`{cmd}` を処理できませんでした（cupper help を参照）。");
				return 3;
			}
			catch (Exception ex)
			{
				Console.Error.WriteLine($"エラー: {ex.Message}");
				return 4;
			}
		}

		/// <summary>
		/// 稼働状況を表示する。ping の往復時間（ミリ秒）を計測して付与する。
		/// 停止中（接続不可）は status=Stopped を表示し、ping 項目は付けない。
		/// </summary>
		private static async Task<int> StatusCommandAsync()
		{
			long pingMs;
			var sw = Stopwatch.StartNew();
			PipeResponse statusRes;
			try
			{
				// ping で稼働確認＆往復時間を計測
				var ping = await SendAsync(new PipeRequest { Cmd = "ping" }, ConnectTimeoutMs);
				sw.Stop();
				pingMs = sw.ElapsedMilliseconds;

				if (!ping.Ok)
				{
					PrintStopped();
					return 0;
				}

				statusRes = await SendAsync(new PipeRequest { Cmd = "status" }, ConnectTimeoutMs);
			}
			catch (TimeoutException)
			{
				// 接続不可 ＝ 停止中
				PrintStopped();
				return 0;
			}
			catch (Exception ex)
			{
				Console.Error.WriteLine($"エラー: {ex.Message}");
				return 4;
			}

			if (!statusRes.Ok)
			{
				Console.Error.WriteLine($"NG: {statusRes.Error}");
				return 1;
			}

			// サーバの status 応答に ping（実測ミリ秒）を付与して出力
			var node = JsonSerializer.SerializeToNode(statusRes.Data)?.AsObject() ?? new JsonObject();
			node["ping"] = $"{pingMs} ms";
			Console.WriteLine(node.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
			return 0;
		}

		/// <summary>
		/// CupperStorm を強制停止する（docker kill 相当）。status で pid を取得し Process.Kill する。
		/// 停止中なら何もしない。
		/// </summary>
		private static async Task<int> KillCommandAsync()
		{
			PipeResponse statusRes;
			try
			{
				statusRes = await SendAsync(new PipeRequest { Cmd = "status" }, ConnectTimeoutMs);
			}
			catch (TimeoutException)
			{
				PrintStopped();
				return 0;
			}
			catch (Exception ex)
			{
				Console.Error.WriteLine($"エラー: {ex.Message}");
				return 4;
			}

			if (!statusRes.Ok)
			{
				Console.Error.WriteLine($"NG: {statusRes.Error}");
				return 1;
			}

			var node = JsonSerializer.SerializeToNode(statusRes.Data)?.AsObject();
			var pid = node?["pid"]?.GetValue<int>() ?? 0;
			if (pid <= 0)
			{
				Console.Error.WriteLine("プロセス ID を取得できませんでした。");
				return 1;
			}

			try
			{
				var p = Process.GetProcessById(pid);
				p.Kill();
				p.WaitForExit(5000);
			}
			catch (ArgumentException)
			{
				// 既に終了している
			}
			catch (Exception ex)
			{
				Console.Error.WriteLine($"強制停止に失敗しました: {ex.Message}");
				return 6;
			}

			var result = new JsonObject { ["app"] = "CupperStorm", ["status"] = "Killed", ["pid"] = pid };
			Console.WriteLine(result.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
			return 0;
		}

		/// <summary>停止中の表示（ping 項目なし）。</summary>
		private static void PrintStopped()
		{
			var node = new JsonObject { ["app"] = "CupperStorm", ["status"] = "Stopped" };
			Console.WriteLine(node.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
		}

		/// <summary>CupperStorm を起動する（既に稼働中なら何もしない）。</summary>
		private static async Task<int> StartBackendAsync()
		{
			// 既に稼働中か（pingで判定）
			if (await IsRunningAsync())
			{
				Console.WriteLine("CupperStorm は既に稼働中です。");
				return 0;
			}

			var exe = ResolveStormExe();
			if (exe == null)
			{
				Console.Error.WriteLine(
					"CupperStorm の実行ファイルが見つかりません。" +
					"$CUPPERSTORM_HOME\\bin に配置するか、開発出力をビルドしてください。");
				return 5;
			}

			if (!TryLaunch(exe)) return 6;

			// 起動完了（パイプ応答）を待つ（初回起動は DB 復旧等で時間がかかる場合がある）
			for (var i = 0; i < 30; i++)
			{
				if (await IsRunningAsync())
				{
					Console.WriteLine("CupperStorm を起動しました。");
					return 0;
				}
				await Task.Delay(500);
			}

			Console.WriteLine("CupperStorm を起動しました（応答待機はタイムアウト）。");
			return 0;
		}

		/// <summary>実行ファイルを起動する（失敗時は false）。</summary>
		private static bool TryLaunch(string exe)
		{
			try
			{
				Process.Start(new ProcessStartInfo
				{
					FileName = exe,
					WorkingDirectory = Path.GetDirectoryName(exe) ?? Environment.CurrentDirectory,
					UseShellExecute = true
				});
				return true;
			}
			catch (Exception ex)
			{
				Console.Error.WriteLine($"起動に失敗しました: {ex.Message}");
				return false;
			}
		}

		/// <summary>ping でサーバ稼働を確認する。</summary>
		private static async Task<bool> IsRunningAsync()
		{
			try
			{
				var res = await SendAsync(new PipeRequest { Cmd = "ping" }, PingTimeoutMs);
				return res.Ok;
			}
			catch
			{
				return false;
			}
		}

		/// <summary>
		/// CupperStorm 実行ファイルのパスを解決する。
		/// 自分（cupper.exe）と同居する CupperStorm を最優先する。これにより
		/// 開発版 cupper は開発版 CupperStorm を、安定版 cupper は安定版 CupperStorm を起動する。
		/// 見つからない場合は $CUPPERSTORM_HOME\bin → 開発用相対の順でフォールバックする。
		/// </summary>
		private static string? ResolveStormExe()
		{
			var exeName = OperatingSystem.IsWindows() ? "CupperStorm.exe" : "CupperStorm";

			// 1. 同居（cupper.exe と同じフォルダ）の CupperStorm を最優先
			var sibling = Path.Combine(AppContext.BaseDirectory, exeName);
			if (File.Exists(sibling)) return sibling;

			// 2. 安定版: $ROOT\bin\storm 配下
			var p2 = Path.Combine(Cupper.Core.CupperHome.Root, "bin", "storm", exeName);
			if (File.Exists(p2)) return p2;

			// 3. 開発用フォールバック: ソリューション内の相対位置
			var dev = Path.GetFullPath(Path.Combine(
				AppContext.BaseDirectory, "..", "..", "..", "..", "CupperStorm", "bin", "Debug", "net8.0", exeName));
			if (File.Exists(dev)) return dev;

			return null;
		}

		/// <summary>CupperStorm をグレースフル停止する（パイプ stop）。</summary>
		private static async Task<int> StopBackendAsync()
		{
			try
			{
				var response = await SendAsync(new PipeRequest { Cmd = "stop" }, ConnectTimeoutMs);
				PrintResponse(response);
				return response.Ok ? 0 : 1;
			}
			catch (TimeoutException)
			{
				Console.Error.WriteLine("CupperStorm に接続できませんでした（停止対象がありません）。");
				return 3;
			}
			catch (Exception ex)
			{
				Console.Error.WriteLine($"エラー: {ex.Message}");
				return 4;
			}
		}

		/// <summary>応答待ちの上限。receive / send など実処理を伴うコマンドがあるため長め（ハング防止の底）。</summary>
		private const int ResponseTimeoutMs = 300_000;

		private static async Task<PipeResponse> SendAsync(PipeRequest request, int connectTimeoutMs, string? pipeName = null)
		{
			// 既定は CupperStorm のコマンドパイプ。CUPPER_PIPE_SUFFIX（隔離実行用）を反映するため実行時に解決する。
			pipeName ??= CupperPipe.StormCommandPipeName;

			// CurrentUserOnly: 別ユーザーが同名パイプを立てた場合（なりすまし）に接続を拒否する。
			var scm = OperatingSystem.IsWindows() && WindowsService.InstalledLayout && pipeName == CupperPipe.ReceiveServicePipe;
			using var client = new NamedPipeClientStream(
				".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous | (scm ? PipeOptions.None : PipeOptions.CurrentUserOnly), System.Security.Principal.TokenImpersonationLevel.Identification);

			await client.ConnectAsync(connectTimeoutMs);
			if (OperatingSystem.IsWindows() && scm)
				ServicePipeSecurity.VerifyServiceOwner(client);

			using var writer = new StreamWriter(client, leaveOpen: true) { AutoFlush = true };
			using var reader = new StreamReader(client, leaveOpen: true);

			await writer.WriteLineAsync(JsonSerializer.Serialize(request));

			// 応答を返さないサーバ（ハング・応答前クラッシュ）で CLI が永久に固まらないようにする。
			string? line;
			using (var cts = new CancellationTokenSource(ResponseTimeoutMs))
			{
				try
				{
					line = await reader.ReadLineAsync(cts.Token);
				}
				catch (OperationCanceledException)
				{
					return PipeResponse.Failure("サーバからの応答がタイムアウトしました。");
				}
			}
			if (string.IsNullOrWhiteSpace(line))
				return PipeResponse.Failure("サーバから空の応答が返りました。");

			return JsonSerializer.Deserialize<PipeResponse>(line)
				?? PipeResponse.Failure("応答の解釈に失敗しました。");
		}

		// ───────── CupperService（OSS バックエンド） ─────────

		/// <summary>CupperService を起動する（稼働中なら何もしない）。別ウィンドウ（ユーザランド）で起動。</summary>
		private static async Task<int> ServiceStartAsync()
		{
			if (await IsServiceRunningAsync())
			{
				Console.WriteLine("受信サービスは既に起動しています。");
				return 0;
			}

			var exe = ResolveServiceExe();
			if (exe == null)
			{
				Console.Error.WriteLine("CupperService の実行ファイルが見つかりません（$ROOT\\bin\\service に配置、または開発出力をビルドしてください）。");
				return 5;
			}

			try
			{
				Process.Start(new ProcessStartInfo
				{
					FileName = exe,
					WorkingDirectory = Path.GetDirectoryName(exe) ?? Environment.CurrentDirectory,
					UseShellExecute = true,   // 別ウィンドウ（ユーザランド・待受表示）で起動
				});
			}
			catch (Exception ex)
			{
				Console.Error.WriteLine($"起動に失敗しました: {ex.Message}");
				return 6;
			}

			for (int i = 0; i < 30; i++)
			{
				if (await IsServiceRunningAsync())
				{
					Console.WriteLine("受信サービスを起動しました。");
					return 0;
				}
				await Task.Delay(300);
			}
			Console.WriteLine("受信サービスを起動しました（応答待機はタイムアウト）。");
			return 0;
		}

		/// <summary>受信サービスへコマンドを送り、応答を表示する（未起動はメッセージ）。</summary>
		private static async Task<int> ServiceSendAsync(string cmd, string notRunningMsg)
		{
			try
			{
				var res = await SendAsync(new PipeRequest { Cmd = cmd }, ConnectTimeoutMs, CupperPipe.ReceiveServicePipeName);
				PrintResponse(res);
				return res.Ok ? 0 : 1;
			}
			catch (TimeoutException)
			{
				Console.Error.WriteLine(notRunningMsg);
				return 3;
			}
		}

		/// <summary>受信サービスの状況を表示（未起動は Stopped）。</summary>
		private static async Task<int> ServiceStatusAsync()
		{
			try
			{
				var res = await SendAsync(new PipeRequest { Cmd = "status" }, ConnectTimeoutMs, CupperPipe.ReceiveServicePipeName);
				PrintResponse(res);
				return res.Ok ? 0 : 1;
			}
			catch (TimeoutException)
			{
				var node = new JsonObject { ["app"] = "CupperService", ["status"] = "Stopped" };
				Console.WriteLine(node.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
				return 0;
			}
		}

		private static async Task<bool> IsServiceRunningAsync()
		{
			try
			{
				var res = await SendAsync(new PipeRequest { Cmd = "ping" }, PingTimeoutMs, CupperPipe.ReceiveServicePipeName);
				return res.Ok;
			}
			catch { return false; }
		}

		/// <summary>CupperService 実行ファイルを解決（同居 → $ROOT\bin\service → 開発相対）。</summary>
		private static string? ResolveServiceExe()
		{
			var exeName = OperatingSystem.IsWindows() ? "CupperService.exe" : "CupperService";

			var sibling = Path.Combine(AppContext.BaseDirectory, exeName);
			if (File.Exists(sibling)) return sibling;

			var home = Path.Combine(Cupper.Core.CupperHome.Root, "bin", "service", exeName);
			if (File.Exists(home)) return home;

			var dev = Path.GetFullPath(Path.Combine(
				AppContext.BaseDirectory, "..", "..", "..", "..", "CupperService", "bin", "Debug", "net8.0", exeName));
			if (File.Exists(dev)) return dev;

			return null;
		}

		/// <summary>
		/// サービスへ転送する前に、CLI 側でしか解決できない引数を解決する。
		/// ・stdin: `newmail body --text`（標準入力・先頭 `..` 行で終了）／`send --body -` を読み込んで値へ展開。
		/// ・ファイルパス: `--file`/`--out`/`--eml`・`--rule @path`・`newmail attach` の位置引数を絶対パス化
		///   （サービスは別プロセス/別 cwd のため相対パスを解決できない）。
		/// </summary>
		private static void PreprocessArgs(PipeRequest req)
		{
			var a = req.Args;
			if (a == null) return;

			// stdin（サービスへは渡らないので CLI で読み込んで値に展開）
			if (req.Cmd == "newmail.body" && AsStr(a, "text") == "true")
				a["text"] = ReadStdinUntilDotDot();
			if (req.Cmd == "send" && AsStr(a, "body") == "-")
				a["body"] = Console.In.ReadToEnd();

			// ファイルパス → 絶対パス
			AbsolutizePath(a, "file");
			AbsolutizePath(a, "body-file");
			AbsolutizePath(a, "out");
			AbsolutizePath(a, "eml");
			if (AsStr(a, "rule") is { } rule && rule.StartsWith("@"))
				a["rule"] = "@" + Path.GetFullPath(rule.Substring(1));
			if (req.Cmd == "newmail.attach")
				for (int i = 1; a.ContainsKey($"_{i}"); i++)
					a[$"_{i}"] = Path.GetFullPath(a[$"_{i}"]?.ToString() ?? string.Empty);
		}

		private static string? AsStr(Dictionary<string, object> a, string key)
			=> a.TryGetValue(key, out var v) ? v?.ToString() : null;

		private static void AbsolutizePath(Dictionary<string, object> a, string key)
		{
			var s = AsStr(a, key);
			if (!string.IsNullOrEmpty(s) && s != "true" && s != "-")
				a[key] = Path.GetFullPath(s);
		}

		private static string ReadStdinUntilDotDot()
		{
			var sb = new System.Text.StringBuilder();
			string? line;
			bool first = true;
			while ((line = Console.In.ReadLine()) != null)
			{
				if (line.StartsWith("..")) break;
				if (!first) sb.Append('\n');
				sb.Append(line);
				first = false;
			}
			return sb.ToString();
		}

		private static void PrintResponse(PipeResponse response)
		{
			var opts = new JsonSerializerOptions { WriteIndented = true };
			if (response.Ok)
				Console.WriteLine(JsonSerializer.Serialize(response.Data, opts));
			else
				Console.Error.WriteLine($"NG: {response.Error}");
		}

		// データコマンドの群（"群 動作" 形式）。search のみ動作なし。
		// db（vacuum/stats 等の DB メンテ）も backend へ委譲する（DB 単独所有者が実行）。
		private static readonly HashSet<string> DataGroups = new(StringComparer.OrdinalIgnoreCase)
			{ "account", "mail", "folder", "view", "attr", "sync-log", "newmail", "send", "receive", "tasks", "db", "reputation" };

		/// <summary>
		/// データコマンドをパイプ要求へ変換する。
		///   cupper &lt;群&gt; &lt;動作&gt; [--flag value] [位置引数]  → Cmd="群.動作"
		///   cupper search "&lt;語&gt;"                              → Cmd="search"（位置引数 _1）
		/// 旗（--key value）は Args[key]、位置引数は Args["_1"],["_2"]… に入る（値は文字列）。
		/// </summary>
		private static PipeRequest BuildDataRequest(string group, string[] args)
		{
			if (group == "search")
				return new PipeRequest { Cmd = "search", Args = ParseArgs(args.Skip(1)) };

			if (DataGroups.Contains(group) && args.Length >= 2 && !args[1].StartsWith("-"))
			{
				var verb = args[1].Trim().ToLowerInvariant();
				return new PipeRequest { Cmd = $"{group}.{verb}", Args = ParseArgs(args.Skip(2)) };
			}

			// フォールバック（未知の群・動作なし）
			return new PipeRequest { Cmd = group, Args = ParseArgs(args.Skip(1)) };
		}

		/// <summary>トークン列を Args 辞書へ。--key value は名前付き、それ以外は _1,_2… の位置引数。</summary>
		private static Dictionary<string, object>? ParseArgs(IEnumerable<string> tokens)
		{
			var list = tokens.ToList();
			var dict = new Dictionary<string, object>();
			int pos = 0;
			for (int i = 0; i < list.Count; i++)
			{
				var t = list[i];
				if (t.StartsWith("--"))
				{
					var key = t.Substring(2);
					if (i + 1 < list.Count && !list[i + 1].StartsWith("--"))
						dict[key] = list[++i];
					else
						dict[key] = "true";
				}
				else if (t == "-y")
				{
					dict["yes"] = "true";
				}
				else
				{
					dict[$"_{++pos}"] = t;
				}
			}
			return dict.Count == 0 ? null : dict;
		}

		/// <summary>
		/// 暗号鍵（key.dat）の状態表示・エクスポート・インポート。PC 間移行用。
		/// バックエンドを介さずローカルで鍵ストア（<c>$ROOT\Storm\dat\key.dat[.dpapi]</c>）を直接操作する。
		/// 鍵パスは CupperStorm/CupperAgent/CupperService と共有（$ROOT\Storm\dat・storm_proc.dat と同じフォルダ）。
		/// </summary>
		private static int KeyCommand(string[] args)
		{
			// CupperStorm/CupperAgent/CupperService と共有の鍵ストア（$ROOT\Storm\dat\key.dat[.dpapi]）。
			// Init には常に "key.dat"（.dpapi なし）を渡すこと。.dpapi 付きのパスを渡すと
			// CryptoUtil が key.dat.dpapi.dpapi を探して鍵を新規生成し、既存鍵を壊す。
			var keyDatPath = Path.Combine(Cupper.Core.CupperHome.For(Cupper.Core.CupperHome.Storm), "dat", "key.dat");
			var dpapiPath = keyDatPath + ".dpapi";
			var envKey = Environment.GetEnvironmentVariable("CUPPERMAIL_ENCRYPTION_KEY");

			var sub = (args.Length >= 2 ? args[1] : "status").Trim().ToLowerInvariant();
			switch (sub)
			{
				case "status":
				{
					Console.WriteLine("=== cupper key status ===");
					bool any = false;
					if (!string.IsNullOrEmpty(envKey)) { Console.WriteLine("ソース: 環境変数 CUPPERMAIL_ENCRYPTION_KEY（最優先）"); any = true; }
					if (OperatingSystem.IsWindows() && File.Exists(dpapiPath)) { Console.WriteLine($"ソース: {dpapiPath}（DPAPI 保護）"); any = true; }
					if (File.Exists(keyDatPath)) { Console.WriteLine($"ソース: {keyDatPath}（平文・未保護）"); any = true; }
					if (!any) Console.WriteLine("ソース: 見つかりません（次回 CupperStorm/CupperService 起動時に新規生成されます）");
					return 0;
				}

				case "export":
				{
					var outPath = GetOption(args, "--out");
					if (string.IsNullOrEmpty(outPath))
					{
						Console.Error.WriteLine("使い方: cupper key export --out <出力ファイル>");
						return 1;
					}
					// 鍵が実在しないのに Init すると新規鍵を生成してしまい、既存 DB を復号できなくなる。事前に存在確認する。
					bool hasKey = !string.IsNullOrEmpty(envKey)
						|| (OperatingSystem.IsWindows() && File.Exists(dpapiPath))
						|| File.Exists(keyDatPath);
					if (!hasKey)
					{
						Console.Error.WriteLine(@"エクスポートする鍵が見つかりません（$ROOT\Storm\dat）。先に CupperStorm または CupperService を起動して鍵を生成してください。");
						return 1;
					}
					try
					{
						Cupper.Core.CryptoUtil.Init(keyDatPath);
						Cupper.Core.CryptoUtil.ExportPlainKey(outPath);
						Console.WriteLine($"鍵を書き出しました: {outPath}");
						Console.WriteLine("重要: このファイルを新 PC へ移送し、`cupper key import <file>` を実行してください。移送後は速やかに削除してください（平文の鍵です）。");
						return 0;
					}
					catch (Exception ex)
					{
						Console.Error.WriteLine($"エクスポートに失敗しました: {ex.Message}");
						return 1;
					}
				}

				case "import":
				{
					var srcPath = args.Length >= 3 ? args[2] : null;
					if (string.IsNullOrEmpty(srcPath))
					{
						Console.Error.WriteLine("使い方: cupper key import <鍵ファイル>");
						return 1;
					}
					if (!File.Exists(srcPath))
					{
						Console.Error.WriteLine($"ファイルが見つかりません: {srcPath}");
						return 1;
					}
					// 既存の DPAPI 鍵があると、鍵解決順（env→dpapi→plain）により取り込んだ平文が無視される。
					// 既存鍵の破壊も避けるため、上書き・削除はせず退避をユーザーに促す（確認が必要な破壊的操作は行わない）。
					if (OperatingSystem.IsWindows() && File.Exists(dpapiPath))
					{
						Console.Error.WriteLine($"既存の鍵があります: {dpapiPath}");
						Console.Error.WriteLine("取り込む鍵を有効にするには、この既存鍵を退避（リネーム/削除）してから再実行してください（DPAPI 鍵が平文より優先されます）。");
						return 1;
					}
					if (!string.IsNullOrEmpty(envKey))
						Console.Error.WriteLine("注意: 環境変数 CUPPERMAIL_ENCRYPTION_KEY が設定されています。これが最優先されるため、取り込んだ鍵は使われません。");
					try
					{
						var stormDir = Path.GetDirectoryName(keyDatPath)!;
						Directory.CreateDirectory(stormDir);
						File.Copy(srcPath, keyDatPath, overwrite: true);
						Console.WriteLine($"鍵を取り込みました: {keyDatPath}");
						Console.WriteLine("この PC で CupperStorm または CupperService を一度起動すると、DPAPI 保護（key.dat.dpapi）へ自動移行されます。");
						return 0;
					}
					catch (Exception ex)
					{
						Console.Error.WriteLine($"インポートに失敗しました: {ex.Message}");
						return 1;
					}
				}

				default:
					Console.Error.WriteLine($"未知のサブコマンド: {sub}");
					Console.Error.WriteLine("使い方: cupper key status|export|import");
					return 1;
			}
		}

		/// <summary>
		/// メールDB のスキーマ初期化/マイグレーションをバックエンド無しで実行する。
		/// 通常は CupperService の起動時に自動で走るが、サービスを起動せずに DB を用意したい場合や、
		/// <c>CUPPER_MAILDB</c> で切り替えた先の DB を先に整えたい場合に単体で実行する。冪等。
		///
		/// 単一ライタの不変条件を守るため、メールDB 単位の Mutex
		/// （<see cref="CupperSingleInstance.ForMailDb"/>。CupperService も同じ名前で取る）を
		/// 取得できたときだけ実行する。取得できない＝その DB を握っているプロセスがいる状態であり、
		/// 多重ライタは DB をサイレントに破壊して復旧手段が無いため、何もせず終了する。
		///
		/// 標準出力は他のコマンドと同じく JSON のみに保つ（<c>CpLog</c> は初期化しない）。
		/// 詳細なマイグレーションログが要る場合は CupperService 経由で実行すること。
		/// </summary>
		private static int DbMigrateCommand()
		{
			var dbPath = Cupper.Data.MailDbConnection.MailDbFilePath;
			var existedBefore = File.Exists(dbPath);

			using var dbLock = new Mutex(false, CupperSingleInstance.ForMailDb(dbPath), out bool acquired);
			if (!acquired)
			{
				Console.Error.WriteLine($"このメールDB を使用中のプロセスがあります: {dbPath}");
				Console.Error.WriteLine("CupperService / CupperStorm を停止してから実行してください（`cupper service stop`）。");
				return 7;
			}

			try
			{
				var sw = Stopwatch.StartNew();
				Cupper.Data.MailDbSchema.Initialize();
				sw.Stop();

				var node = new JsonObject
				{
					["path"] = dbPath,
					["created"] = !existedBefore,
					["elapsedMs"] = sw.ElapsedMilliseconds,
				};
				Console.WriteLine(node.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
				return 0;
			}
			catch (Exception ex)
			{
				Console.Error.WriteLine($"スキーマの初期化に失敗しました: {ex.Message}");
				return 1;
			}
		}

		/// <summary>args から "--name value" の value を取り出す（無ければ null）。</summary>
		private static string? GetOption(string[] args, string name)
		{
			var idx = Array.IndexOf(args, name);
			return (idx >= 0 && idx + 1 < args.Length) ? args[idx + 1] : null;
		}

		/// <summary>CLI のバージョン情報を表示する。</summary>
		private static void PrintVersion()
		{
			var asm = Assembly.GetExecutingAssembly();
			var ver = asm.GetName().Version?.ToString() ?? "0.0.0";
			Console.WriteLine($"cupper {ver}");
			Console.WriteLine("Cupper ローカルコマンド CLI");
		}

		private static void PrintUsage()
		{
			Console.WriteLine("cupper - Cupper ローカルコマンド CLI");
			Console.WriteLine();
			Console.WriteLine("  cupper service start|stop|status （停止はプロセス終了）");
			Console.WriteLine("  MSI 版: cupper service register|unregister|pause|resume （一時停止は定期受信のみ）");
			Console.WriteLine("使い方:");
			Console.WriteLine("  cupper <command> [json-args]");
			Console.WriteLine();
			Console.WriteLine("コマンド（対象は CupperStorm。/api も統合済み）:");
			Console.WriteLine("  start     起動する（稼働中なら何もしない）");
			Console.WriteLine("  stop      グレースフルに停止する");
			Console.WriteLine("  kill      強制停止する（即時）");
			Console.WriteLine("  status    稼働情報（status/version/port/webRoot/pid/ping）");
			Console.WriteLine("  ping      疎通確認（pong + version）");
			Console.WriteLine("  version   バージョン情報を表示する（-v, --version）");
			Console.WriteLine("  help      このヘルプを表示する（-h, --help）");
			Console.WriteLine();
			Console.WriteLine("データコマンド（読み取り。要バックエンド起動）:");
			Console.WriteLine("  account list | account show <id>");
			Console.WriteLine("  mail list --account <id> [--folder <type>] [--limit n] [--offset n] | mail show <id>");
			Console.WriteLine("  folder list --account <id>");
			Console.WriteLine("  view list --account <id> | view show --account <id> --folder <id> | view count --account <id> --folder <id>");
			Console.WriteLine("  attr list | attr get <mailId>");
			Console.WriteLine("  search \"<語>\" [--account <id>] [--limit n]");
			Console.WriteLine("  sync-log list [--limit n]");
			Console.WriteLine();
			Console.WriteLine("DB メンテナンス:");
			Console.WriteLine("  db migrate                    スキーマ初期化/マイグレーション（バックエンド不要・冪等）");
			Console.WriteLine("  db vacuum                     DB を最適化して実ディスクを回収（要バックエンド起動）");
			Console.WriteLine("  db stats                      DB サイズ/空きページ/本文圧縮済み件数を表示（要バックエンド起動）");
			Console.WriteLine();
			Console.WriteLine("評判スキャン（Pro スキャナ必須。OSS 単体は案内/Unknown 応答）:");
			Console.WriteLine("  reputation update             評判DB（reputation.db）を配布元から更新");
			Console.WriteLine("  reputation check <domain|url> ドメイン/URL の評判を照会");
			Console.WriteLine();
			Console.WriteLine("暗号鍵（PC 間移行。ローカル完結・バックエンド不要）:");
			Console.WriteLine("  key status                    鍵ソース（環境変数/DPAPI/平文）を表示");
			Console.WriteLine("  key export --out <file>       現在の鍵を平文で書き出す（移送後は削除）");
			Console.WriteLine("  key import <file>             書き出した鍵をこの PC に取り込む");
			Console.WriteLine();
			Console.WriteLine("例:");
			Console.WriteLine("  cupper start");
			Console.WriteLine("  cupper status");
			Console.WriteLine("  cupper stop");
		}
	}
}
