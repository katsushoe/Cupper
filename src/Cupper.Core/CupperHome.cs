using System;
using System.IO;

namespace Cupper.Core
{
	/// <summary>
	/// Cupper 各コンポーネントのホームディレクトリ解決。
	/// ルートは**実行ファイルの位置からの相対**で決める（各 entry point が起動時に設定）。
	/// 配布レイアウト：
	/// <code>
	/// $ROOT\
	///   ├─ bin\
	///   │   ├─ cupper.exe        … cupper CLI（1 つ上 = $ROOT）
	///   │   ├─ service\          … CupperService（2 つ上 = $ROOT）
	///   │   ├─ ctl\              … CupperControl 運用 GUI（別リポジトリ・2 つ上 = $ROOT）
	///   │   ├─ agent\            … CupperAgent（別リポジトリ・2 つ上 = $ROOT）
	///   │   └─ storm\            … CupperStorm（別リポジトリ・2 つ上 = $ROOT）
	///   ├─ Storm\                … データ（DB/key 等。<see cref="For"/>(Storm)）
	///   └─ Agent\                … データ（<see cref="For"/>(Agent)）
	/// </code>
	/// 例: `cupper` は <see cref="SetRootFromExecutable"/>(1)、CupperService（および別リポジトリの CupperControl/CupperStorm/CupperAgent）は (2) を起動時に呼ぶ。
	/// 解決順は <see cref="Root"/> 参照（開発時は環境変数 <c>CUPPER_HOME</c> にフルパスを設定して上書きできる）。
	/// </summary>
	public static class CupperHome
	{
		/// <summary>開発時にフルパスを上書きするための環境変数名（VS 等）。本番では未設定で相対解決する。</summary>
		public const string RootEnvVar = "CUPPER_HOME";

		// コンポーネントのデータ用サブフォルダ名（実行ファイルではなくデータの置き場）。
		public const string Storm = "Storm";
		public const string Agent = "Agent";

		/// <summary>メールDB / 評判DB の配置先サブフォルダ（<c>$ROOT\DB</c>）。CupperService が単独所有。</summary>
		public const string Db = "DB";

		/// <summary>受信サーバーと CLI のデータをユーザーごとに分離する。</summary>
		public static void SetUserRoot(int levelsUp)
		{
			SetRootFromExecutable(levelsUp);
			if (OperatingSystem.IsWindows())
				_root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
					"Akatsukisoft", "Cupper", "data");
		}

		private static string? _root;          // SetRootFromExecutable による既定（CUPPER_HOME で上書き可）
		private static string? _explicitRoot;  // SetRoot による明示指定（最優先。テストの分離を環境変数で壊さない）

		/// <summary>
		/// 実行ファイルのあるフォルダから <paramref name="levelsUp"/> 段上をルートに設定する。
		/// 例: cupper.exe（$ROOT\bin）→ 1、CupperService.exe（$ROOT\bin\service）→ 2。
		/// 各 entry point の起動直後に1回呼ぶ。
		/// </summary>
		public static void SetRootFromExecutable(int levelsUp)
		{
			var dir = AppContext.BaseDirectory;
			for (int i = 0; i < levelsUp; i++)
				dir = Path.Combine(dir, "..");
			_root = Path.GetFullPath(dir);
		}

		/// <summary>ルートを明示設定する（テスト/特殊用途）。環境変数より優先される。</summary>
		public static void SetRoot(string path) => _explicitRoot = Path.GetFullPath(path);

		/// <summary>
		/// Cupper のルート。解決順：
		/// (1) <see cref="SetRoot"/> による明示指定（テスト/特殊用途）
		/// → (2) 環境変数 <c>CUPPER_HOME</c>（開発時のフルパス上書き。VS）
		/// → (3) <see cref="SetRootFromExecutable"/> による実行ファイル相対の設定（本番）
		/// → (4) 実行ディレクトリ。
		/// </summary>
		public static string Root
		{
			get
			{
				if (!string.IsNullOrEmpty(_explicitRoot)) return _explicitRoot;
				var env = Environment.GetEnvironmentVariable(RootEnvVar);
				if (!string.IsNullOrWhiteSpace(env)) return env;
				return _root ?? AppContext.BaseDirectory;
			}
		}

		/// <summary>
		/// 指定コンポーネントのデータディレクトリ（<c>$ROOT\&lt;component&gt;</c>）を返す。
		/// </summary>
		public static string For(string component) => Path.Combine(Root, component);
	}
}
