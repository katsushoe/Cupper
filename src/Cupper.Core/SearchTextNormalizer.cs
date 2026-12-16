using System.Globalization;
using System.Text;

namespace Cupper.Core
{
	/// <summary>
	/// 検索用のテキスト正規化。表記ゆれを吸収してヒット率を上げる。
	/// - NFKC 正規化（全角英数記号→半角、半角カナ→全角カナ、濁点合成 など）
	/// - ひらがな → カタカナ（かな種別の差を吸収）
	/// - 小文字化（英字の大小差を吸収）
	/// クエリ側・FTS インデックス側・LIKE 比較側のすべてに同じ正規化を適用する。
	/// </summary>
	public static class SearchTextNormalizer
	{
		/// <summary>検索用に正規化した文字列を返す。null は空文字として扱う。</summary>
		public static string Normalize(string? value)
		{
			if (string.IsNullOrEmpty(value)) return string.Empty;

			// 全角半角・互換文字を統一（半角カナ→全角カナ、全角英数→半角 等）
			var nfkc = value.Normalize(NormalizationForm.FormKC);

			var sb = new StringBuilder(nfkc.Length);
			foreach (var ch in nfkc)
			{
				// ひらがな（U+3041..U+3096）→ カタカナ（+0x60）
				if (ch >= 'ぁ' && ch <= 'ゖ')
				{
					sb.Append((char)(ch + 0x60));
				}
				else
				{
					sb.Append(ch);
				}
			}

			// 英字の大小差を吸収
			return sb.ToString().ToLower(CultureInfo.InvariantCulture);
		}

		/// <summary>
		/// FTS インデックス用の検索テキストを生成する。
		/// 件名・差出人・宛先・本文を改行で連結し、まとめて正規化する。
		/// </summary>
		public static string BuildSearchText(string? subject, string? from, string? to, string? body)
		{
			return Normalize(
				(subject ?? string.Empty) + "\n" +
				(from ?? string.Empty) + "\n" +
				(to ?? string.Empty) + "\n" +
				(body ?? string.Empty));
		}
	}
}
