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

			// 打ち間違えたオプションを無視して実行しないよう、何かを始める前に拒否する。
			var withoutValue = new List<string>();
			var request = BuildDataRequest(cmd, args, withoutValue);
			if (CommandOptions.Check(request, withoutValue) is { } reason)
			{
				Console.Error.WriteLine($"NG: {reason}");
				return 1;
			}

			// 操作対象の CupperStorm を決める（パイプ名は配置先ごとに異なる）
			StormInstallation.SelectRoot();

			// CupperStorm のプロセス制御
			if (cmd == "start")  return await StartBackendAsync();
			if (cmd == "stop")   return await StopBackendAsync();
			if (cmd == "status") return await StatusCommandAsync();
			if (cmd == "kill")   return await KillCommandAsync();

			// 2.x までの service コマンドとの互換（対象は同じ CupperStorm）
			if (cmd == "service")
			{
				var verb = (args.Length >= 2 ? args[1] : string.Empty).Trim().ToLowerInvariant();

				switch (verb)
				{
					case "start":  return await StartBackendAsync();
					case "stop":   return await StopBackendAsync();
					case "status": return await StatusCommandAsync();
					default:
						Console.Error.WriteLine("使い方: cupper service start|stop|status");
						return 1;
				}
			}

			// DB ファイルを直接扱う動作（バックエンドの停止中にだけ実行できる）
			var localDb = cmd == "db" && args.Length >= 2 ? args[1].Trim().ToLowerInvariant() : string.Empty;

			// 暗号鍵・設定・ログ・DB ファイルを直接扱うコマンド（バックエンド不要）は、対象の $ROOT を先に決める。
			if (cmd is "key" or "config" or "log" || localDb is "migrate" or "restore")
			{
				var storm = StormInstallation.Resolve();
				if (storm != null)
					Cupper.Core.CupperHome.SetRoot(StormInstallation.RootOf(storm));
				else if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CUPPER_HOME")))
					throw new InvalidOperationException("対象の Cupper を特定するため CUPPER_HOME を設定してください。");
			}
			if (cmd == "key") return KeyCommand(args);
			if (cmd == "config") return ConfigCommand.Run(args);
			if (cmd == "log") return await LogCommand.RunAsync(args);

			// スキーマ初期化/マイグレーションと、バックアップからの復元（バックエンド不要・ローカルの DB を直接開く）。
			// db 群の他の動作（vacuum/stats/backup）は DB 単独所有者であるバックエンドへ委譲するため、
			// この2つだけをここで横取りする。
			if (localDb == "migrate") return DbMigrateCommand();
			if (localDb == "restore") return DbRestoreCommand.Run(args);

			// データコマンドは CupperStorm（単一バックエンド＝DB所有・単一ライタ）へ取り次ぐ。
			// CupperStorm が起動していなければエラー。
			if (DataGroups.Contains(cmd) || cmd == "search")
			{
				PreprocessArgs(request); // stdin 読み込み・ファイルパス絶対化（サービスは別プロセス/別 cwd）
				try
				{
					var response = await SendAsync(request, ConnectTimeoutMs);
					PrintResponse(response);
					return response.Ok ? 0 : 1;
				}
				catch (TimeoutException)
				{
					Console.Error.WriteLine("CupperStorm が起動していません（`cupper service start` で起動してください）。");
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
		/// 接続できない場合は status=Stopped、起動処理中や高負荷で応答できない場合は status=Unresponsive を表示し、ping 項目は付けない。
		/// </summary>
		internal static async Task<int> StatusCommandAsync(TextWriter? output = null)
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
					await PrintNotConnectedAsync(output);
					return 0;
				}

				statusRes = await SendAsync(new PipeRequest { Cmd = "status" }, ConnectTimeoutMs);
			}
			catch (TimeoutException)
			{
				// 接続不可。停止中とは限らないため、プロセスも確認する。
				await PrintNotConnectedAsync(output);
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
			(output ?? Console.Out).WriteLine(node.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
			return 0;
		}

		/// <summary>
		/// CupperStorm を強制停止する（docker kill 相当）。status で pid を取得し Process.Kill する。
		/// 停止中なら何もしない。起動処理中などで応答できない場合は停止できないため、失敗（6）を返す。
		/// </summary>
		internal static async Task<int> KillCommandAsync(TextWriter? output = null)
		{
			PipeResponse statusRes;
			try
			{
				statusRes = await SendAsync(new PipeRequest { Cmd = "status" }, ConnectTimeoutMs);
			}
			catch (TimeoutException)
			{
				if (await PrintNotConnectedAsync(output) == StormState.Stopped) return 0;
				Console.Error.WriteLine("CupperStorm が応答しないため、強制停止できません。しばらく待ってから実行してください。");
				return 6;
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

		/// <summary>
		/// 接続できないときの表示（ping 項目なし）。トレイと同じ判定を使い、
		/// プロセスか待ち受けがあれば Unresponsive、どちらも無ければ Stopped とする。
		/// </summary>
		private static async Task<StormState> PrintNotConnectedAsync(TextWriter? output)
		{
			var state = await StormControl.StateAsync() == StormState.Stopped ? StormState.Stopped : StormState.Unresponsive;
			var node = new JsonObject { ["app"] = "CupperStorm", ["status"] = state.ToString() };
			(output ?? Console.Out).WriteLine(node.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
			return state;
		}

		private static async Task<int> StartBackendAsync()
		{
			await StormControl.StartAsync();
			Console.WriteLine("CupperStorm は稼働中です。");
			return 0;
		}

		private static async Task<int> StopBackendAsync()
		{
			await StormControl.StopAsync();
			Console.WriteLine("CupperStorm は停止しました。");
			return 0;
		}

		/// <summary>応答待ちの上限。receive / send など実処理を伴うコマンドがあるため長め（ハング防止の底）。</summary>
		private const int ResponseTimeoutMs = 300_000;

		/// <summary>
		/// 応答待ちの上限。DB 全体を書き直すコマンドは、DB の大きさとディスクの速さで何分もかかるため上限を設けない
		/// （途中で打ち切ると、CupperStorm では成功しているのに失敗と表示してしまう）。
		/// この間に CupperStorm が終了した場合は、接続が切れるので待ち続けない。
		/// </summary>
		internal static TimeSpan ResponseTimeout(string command) => command is "db.backup" or "db.vacuum"
			? Timeout.InfiniteTimeSpan
			: TimeSpan.FromMilliseconds(ResponseTimeoutMs);

		internal static async Task<PipeResponse> SendAsync(PipeRequest request, int connectTimeoutMs, string? pipeName = null)
		{
			// 既定は CupperStorm のコマンドパイプ。配置先と CUPPER_PIPE_SUFFIX（隔離実行用）を反映するため実行時に解決する。
			pipeName ??= CupperPipe.StormCommandPipeName;

			// CurrentUserOnly: 別ユーザーが同名パイプを立てた場合（なりすまし）に接続を拒否する。
			using var client = new NamedPipeClientStream(
				".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, System.Security.Principal.TokenImpersonationLevel.Identification);

			await client.ConnectAsync(connectTimeoutMs);


			using var reader = new StreamReader(client, leaveOpen: true);

			// StreamWriter は使わない。相手が切断した後に閉じると例外になり、下の切断の説明が失われる。
			await client.WriteAsync(System.Text.Encoding.UTF8.GetBytes(JsonSerializer.Serialize(request) + "\n"));

			// 応答を返さないサーバ（ハング・応答前クラッシュ）で CLI が永久に固まらないようにする。
			string? line;
			using (var cts = new CancellationTokenSource(ResponseTimeout(request.Cmd)))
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
			if (line == null)
				return PipeResponse.Failure("応答の前に CupperStorm との接続が切れました。処理の途中で終了した可能性があります（理由は `cupper log tail` で確認できます）。");
			if (string.IsNullOrWhiteSpace(line))
				return PipeResponse.Failure("サーバから空の応答が返りました。");

			return JsonSerializer.Deserialize<PipeResponse>(line)
				?? PipeResponse.Failure("応答の解釈に失敗しました。");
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
			// 値なしの --password（または -）は、コマンド履歴に残さないよう標準入力から受け取る
			if (req.Cmd is "account.add" or "account.edit" && AsStr(a, "password") is "true" or "-")
				a["password"] = ReadPassword();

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

		/// <summary>パスワードを受け取る。キーボードからは表示せずに、リダイレクト時は標準入力の1行を読む。</summary>
		private static string ReadPassword()
		{
			if (Console.IsInputRedirected) return Console.In.ReadLine() ?? string.Empty;

			Console.Error.Write("パスワード（表示されません）: ");
			var sb = new System.Text.StringBuilder();
			while (true)
			{
				var key = Console.ReadKey(intercept: true);
				if (key.Key == ConsoleKey.Enter) break;
				if (key.Key == ConsoleKey.Backspace)
				{
					if (sb.Length > 0) sb.Length--;
				}
				else if (!char.IsControl(key.KeyChar))
				{
					sb.Append(key.KeyChar);
				}
			}
			Console.Error.WriteLine();
			return sb.ToString();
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
			{ "account", "mail", "attachment", "folder", "view", "attr", "sync-log", "newmail", "send", "receive", "tasks", "db", "reputation" };

		/// <summary>
		/// データコマンドをパイプ要求へ変換する。
		///   cupper &lt;群&gt; &lt;動作&gt; [--flag value] [位置引数]  → Cmd="群.動作"
		///   cupper search "&lt;語&gt;"                              → Cmd="search"（位置引数 _1）
		/// 旗（--key value）は Args[key]、位置引数は Args["_1"],["_2"]… に入る（値は文字列）。
		/// </summary>
		/// <param name="group">コマンドの群（小文字）。</param>
		/// <param name="args">群を含むすべての引数。</param>
		/// <param name="withoutValue">
		/// 値を付けずに指定されたオプションの名前を受け取る。Args の値は "true" になり、値として書いた "true" と区別できないため。
		/// </param>
		internal static PipeRequest BuildDataRequest(string group, string[] args, ICollection<string>? withoutValue = null)
		{
			if (group == "search")
				return new PipeRequest { Cmd = "search", Args = ParseArgs(args.Skip(1), withoutValue) };

			if (DataGroups.Contains(group) && args.Length >= 2 && !args[1].StartsWith("-"))
			{
				var verb = args[1].Trim().ToLowerInvariant();
				return new PipeRequest { Cmd = $"{group}.{verb}", Args = ParseArgs(args.Skip(2), withoutValue) };
			}

			// フォールバック（未知の群・動作なし）
			return new PipeRequest { Cmd = group, Args = ParseArgs(args.Skip(1), withoutValue) };
		}

		/// <summary>トークン列を Args 辞書へ。--key value は名前付き、それ以外は _1,_2… の位置引数。</summary>
		private static Dictionary<string, object>? ParseArgs(IEnumerable<string> tokens, ICollection<string>? withoutValue)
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
					// 2回目以降の --set は、前の値を上書きして失わないよう位置引数として渡す。
					if (key == "set" && dict.ContainsKey(key) && HasValue(i))
						dict[$"_{++pos}"] = list[++i];
					else if (HasValue(i))
						dict[key] = list[++i];
					else
					{
						dict[key] = "true";
						withoutValue?.Add(key);
					}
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

			// 次のトークンが値かどうか。-y を値にすると、--dry-run -y で dry-run が効かず実際に送信してしまう。
			bool HasValue(int index)
				=> index + 1 < list.Count && !list[index + 1].StartsWith("--") && list[index + 1] != "-y";
		}

		/// <summary>
		/// 暗号鍵（key.dat）の状態表示・エクスポート・インポート。PC 間移行用。
		/// バックエンドを介さずローカルで鍵ストア（<c>$ROOT\Storm\dat\key.dat[.dpapi]</c>）を直接操作する。
		/// 鍵パスは CupperStorm/CupperAgent と共有（$ROOT\Storm\dat・storm_proc.dat と同じフォルダ）。
		/// </summary>
		internal static int KeyCommand(string[] args)
		{
			// CupperStorm/CupperAgent と共有の鍵ストア（$ROOT\Storm\dat\key.dat[.dpapi]）。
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
					if (!any) Console.WriteLine("ソース: 見つかりません（次回 CupperStorm 起動時に新規生成されます）");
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
						Console.Error.WriteLine(@"エクスポートする鍵が見つかりません（$ROOT\Storm\dat）。先に CupperStorm を起動して鍵を生成してください。");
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
					// 平文の鍵も、まだ DPAPI 保護へ移行していない使用中の鍵でありうるため、置き換えない。
					if (File.Exists(keyDatPath))
					{
						Console.Error.WriteLine($"既存の鍵があります: {keyDatPath}");
						Console.Error.WriteLine("鍵を取り込むには、この既存鍵を別の場所へ移してから再実行してください。");
						return 1;
					}
					if (!string.IsNullOrEmpty(envKey))
						Console.Error.WriteLine("注意: 環境変数 CUPPERMAIL_ENCRYPTION_KEY が設定されています。これが最優先されるため、取り込んだ鍵は使われません。");
					try
					{
						var length = new FileInfo(srcPath).Length;
						if (length != Cupper.Core.CryptoUtil.KeyBytes)
						{
							Console.Error.WriteLine($"鍵のファイルではありません: {srcPath}（{length} バイト。鍵は {Cupper.Core.CryptoUtil.KeyBytes} バイト）");
							return 1;
						}
						var stormDir = Path.GetDirectoryName(keyDatPath)!;
						Directory.CreateDirectory(stormDir);
						File.Copy(srcPath, keyDatPath, overwrite: false);
						Console.WriteLine($"鍵を取り込みました: {keyDatPath}");
						Console.WriteLine("この PC で CupperStorm を一度起動すると、DPAPI 保護（key.dat.dpapi）へ自動移行されます。");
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
		/// 通常は CupperStorm の起動時に自動で走るが、サービスを起動せずに DB を用意したい場合や、
		/// <c>CUPPER_MAILDB</c> で切り替えた先の DB を先に整えたい場合に単体で実行する。冪等。
		///
		/// 単一ライタの不変条件を守るため、メールDB 単位の Mutex
		/// （<see cref="CupperSingleInstance.ForMailDb"/>。CupperStorm も同じ名前で取る）を
		/// 取得できたときだけ実行する。取得できない＝その DB を握っているプロセスがいる状態であり、
		/// 多重ライタは DB をサイレントに破壊して復旧手段が無いため、何もせず終了する。
		///
		/// 標準出力は他のコマンドと同じく JSON のみに保つ（<c>CpLog</c> は初期化しない）。
		/// 詳細なマイグレーションログが要る場合は CupperStorm 経由で実行すること。
		/// </summary>
		private static int DbMigrateCommand()
		{
			var dbPath = Cupper.Data.MailDbConnection.MailDbFilePath;
			var existedBefore = File.Exists(dbPath);

			using var dbLock = new Mutex(false, CupperSingleInstance.ForMailDb(dbPath), out bool acquired);
			if (!acquired)
			{
				Console.Error.WriteLine($"このメールDB を使用中のプロセスがあります: {dbPath}");
				Console.Error.WriteLine("CupperStorm を停止してから実行してください（`cupper service stop`）。");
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
			Console.WriteLine("  cupper service start|stop|status （CupperStorm 制御の互換コマンド）");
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
			Console.WriteLine("アカウント管理（要バックエンド起動）:");
			Console.WriteLine("  account add --name <名前> --email <アドレス> --recv pop3|imap --recv-host <h> --smtp-host <h> --password");
			Console.WriteLine("              [--recv-port n] [--recv-ssl [方式]] [--smtp-port n] [--smtp-ssl [方式]]");
			Console.WriteLine("  account edit <id> [変更する項目だけ指定]   （受信方式 --recv は変更不可）");
			Console.WriteLine("  account test <id>                      受信・送信サーバーへの接続と認証を確かめる");
			Console.WriteLine("  account remove <id> -y                 アカウントを削除する（受信済みメールは残る）");
			Console.WriteLine("  account options <id> [--set 項目=値 ...]  保存期限・表示・署名の設定を表示／変更する");
			Console.WriteLine("              項目: saving / saving-days / saving-mails / junk-days / view-format / header-fields / list-columns / signature");
			Console.WriteLine("              メールの自動削除につながる変更には -y が必要");
			Console.WriteLine("  方式は ssl（値を省略した場合）/ starttls / auto / none。--password は値を省略すると入力を求める");
			Console.WriteLine();
			Console.WriteLine("受信（要バックエンド起動）:");
			Console.WriteLine("  receive --account <id> | --all         1回だけ受信する（本文と添付は開いたときに取得）");
			Console.WriteLine("  receive --account <id> | --all --full  本文が未取得のメールの本文と添付まで取得する");
			Console.WriteLine("              約4分で区切る。残った場合は、もう一度実行すると続きから取得する");
			Console.WriteLine();
			Console.WriteLine("送信（要バックエンド起動）:");
			Console.WriteLine("  send --account <id> --to <宛先,..> --subject <件名> --body <本文|-> | --body-file <ファイル>");
			Console.WriteLine("  send --account <id> --eml <ファイル.eml>   .eml の宛先・件名・本文・添付をそのまま送る");
			Console.WriteLine("  --dry-run を付けると、内容を検査するだけで送信しない");
			Console.WriteLine();
			Console.WriteLine("添付ファイル（要バックエンド起動）:");
			Console.WriteLine("  attachment list <mailId>               番号・名前・種別・サイズ・スキャン状態を表示");
			Console.WriteLine("  attachment save <mailId> --index <n>|--all --out <フォルダ>   保存する（既存ファイルは上書きしない）");
			Console.WriteLine("  attachment scan <mailId> [--index <n>] ウイルススキャン（スキャナは Pro 版の CupperStorm が必要）");
			Console.WriteLine("  本文が未取得のメールは、サーバーから本文と添付を取得して保存してから実行する");
			Console.WriteLine();
			Console.WriteLine("DB メンテナンス:");
			Console.WriteLine("  db migrate                    スキーマ初期化/マイグレーション（バックエンド不要・冪等）");
			Console.WriteLine("  db backup --out <ファイル>    メールDB を1ファイルに書き出す（要バックエンド起動・受信中も可）");
			Console.WriteLine("  db restore <ファイル> -y      バックアップの内容に戻す（CupperAgent の終了と CupperStorm の停止が必要）");
			Console.WriteLine("                                現在の DB は同じフォルダに別名で残す。暗号鍵は含まない（key export を使う）");
			Console.WriteLine("  db vacuum                     DB を最適化して実ディスクを回収（要バックエンド起動）");
			Console.WriteLine("  db stats                      DB サイズ/空きページ/本文圧縮済み件数を表示（要バックエンド起動）");
			Console.WriteLine();
			Console.WriteLine("設定とログ（ローカル完結・バックエンド不要）:");
			Console.WriteLine("  config get [項目]             CupperStorm の設定を表示");
			Console.WriteLine("  config set <項目> <値>        設定を変更（CupperStorm の再起動後に有効。--default で既定値に戻す）");
			Console.WriteLine("              項目: LogDirectory / Server.Ports.AsCommand / Server.Ports.AsService / Logging.LogLevel.Default");
			Console.WriteLine("  config path                   設定・DB・ログの実際の場所を表示");
			Console.WriteLine("  log tail [--type pop3|imap|smtp] [--lines <n>] [--follow]");
			Console.WriteLine("              CupperStorm のログの末尾を表示（既定50行）。--follow は Ctrl+C まで続きを表示");
			Console.WriteLine();
			Console.WriteLine("評判スキャン（Pro スキャナ必須。OSS 単体は案内/Unknown 応答）:");
			Console.WriteLine("  reputation update             互換用（評判DB は廃止。更新は不要）");
			Console.WriteLine("  reputation check <domain|url> リンク先の評判を照会（照合するのは URL だけ）");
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
