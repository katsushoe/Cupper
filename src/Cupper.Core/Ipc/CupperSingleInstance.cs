using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace Cupper.Core.Ipc
{
	/// <summary>
	/// 多重起動防止に使う Mutex 名の生成。
	/// 守るべき不変条件は 2 つあり、鍵が独立して決まるため別々の名前で排他する。
	/// <list type="number">
	/// <item>同一パイプ名で待受を二重化しない（パイプ名は <see cref="CupperPipe.PipeSuffixEnvVar"/> で変わる）</item>
	/// <item>同一メールDB へ 2 プロセスが書き込まない（DB パスは <c>CUPPER_MAILDB</c> で独立に変わる）</item>
	/// </list>
	/// パイプ名だけで排他すると、サフィックスを変えるだけで同一 DB に二重ライタを作れてしまう。
	/// 多重ライタは DB をサイレントに破壊し、復旧手段がない。
	/// </summary>
	/// <remarks>
	/// スコープは <c>Local\</c>（Windows セッション単位）である。
	/// したがって別セッション間（LocalSystem のサービスと対話セッションのプロセス等）では排他しない。
	/// <c>Global\</c> は <c>SeCreateGlobalPrivilege</c> を要求し、非管理者の対話セッションでは
	/// 作成に失敗して起動不能になり得るため採用していない。この制約は既知。
	/// </remarks>
	public static class CupperSingleInstance
	{
		/// <summary>Mutex 名のスコープ接頭辞（セッションローカル）。</summary>
		private const string Scope = "Local\\";

		/// <summary>パイプ名単位の排他名。同一パイプ名での待受二重化を防ぐ。</summary>
		public static string ForPipe(string pipeName)
			=> $"{Scope}{(pipeName ?? string.Empty).Trim()}.single";

		/// <summary>
		/// メールDB ファイル単位の排他名。パイプ名とは独立に決まるため、
		/// パイプ名を変えた隔離環境でも同一 DB なら排他される。
		/// </summary>
		public static string ForMailDb(string mailDbFilePath)
			=> $"{Scope}cupper.maildb.{HashPath(mailDbFilePath)}.single";

		/// <summary>
		/// パスを正規化して SHA-256 の先頭 16 バイト（16進 32 文字）へ落とす。
		/// Mutex 名には <c>\</c> を含められず（スコープ接頭辞を除く）、パスは <c>:</c> も含むため、
		/// パス文字列をそのまま名前に使えない。
		/// </summary>
		private static string HashPath(string path)
		{
			var normalized = (path ?? string.Empty).Trim();

			// 相対パス・`..`・区切り文字の差を吸収し、同じ実ファイルを同じ名前へ寄せる。
			// 不正なパスでも起動を止めてはならないため、失敗時は生の文字列を識別子に使う。
			try
			{
				if (normalized.Length > 0) normalized = Path.GetFullPath(normalized);
			}
			catch (Exception)
			{
				// ArgumentException / PathTooLongException / NotSupportedException / SecurityException 等。
				// ここでの失敗は「正規化できなかった」だけであり、排他自体は生の文字列で成立する。
			}

			// Windows のパスは大文字小文字を区別しない。
			normalized = normalized.ToLowerInvariant();

			var hash = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
			return Convert.ToHexString(hash, 0, 16).ToLowerInvariant();
		}
	}
}
