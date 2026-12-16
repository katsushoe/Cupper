using System;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace Cupper.Core
{
	/// <summary>
	/// メール本文の at-rest 圧縮コーデック。<c>html_body</c> の容量削減に使う。
	/// 保存形式は「先頭 1 バイトのマーカー ＋ ペイロード」の BLOB：
	/// <list type="bullet">
	///   <item><description><c>0x01</c> = raw deflate 圧縮（UTF-8）</description></item>
	/// </list>
	/// 読み出しは後方互換で、DB 値が
	/// <list type="bullet">
	///   <item><description><see cref="string"/>（旧・平文 TEXT） … そのまま返す</description></item>
	///   <item><description><see cref="byte"/>[]（本コーデックの BLOB） … マーカーを見て復元</description></item>
	/// </list>
	/// を透過的に扱う。<c>html_body</c> / <c>text_body</c> の両方の at-rest 圧縮に使う（Phase 1＋1.5）。
	/// 検索は正規化済みの <c>search_text</c>（FTS／LIKE フォールバックの索引対象）を参照するため、
	/// 本文カラム自体を圧縮しても検索へは影響しない。
	/// </summary>
	public static class BodyCodec
	{
		/// <summary>deflate 圧縮ペイロードを示す先頭マーカー。</summary>
		private const byte MarkerDeflate = 0x01;

		/// <summary>圧縮のオーバーヘッド（マーカー分）が見合わない極小本文は圧縮せず平文のままにする閾値。</summary>
		private const int MinCompressLength = 64;

		/// <summary>
		/// 保存用に符号化する。null/空文字、または閾値未満の極小本文は平文（<see cref="string"/>）のまま返す。
		/// それ以外は deflate 圧縮した BLOB（<see cref="byte"/>[]＝マーカー＋圧縮データ）を返す。
		/// 返り値は SQLite パラメータ値としてそのまま渡せる（string か byte[]）。
		/// </summary>
		public static object Encode(string? text)
		{
			if (string.IsNullOrEmpty(text) || text.Length < MinCompressLength)
				return text ?? string.Empty;

			var raw = Encoding.UTF8.GetBytes(text);
			using var ms = new MemoryStream(raw.Length / 2 + 8);
			ms.WriteByte(MarkerDeflate);
			using (var ds = new DeflateStream(ms, CompressionLevel.SmallestSize, leaveOpen: true))
				ds.Write(raw, 0, raw.Length);
			return ms.ToArray();
		}

		/// <summary>
		/// DB から読み出した本文値を文字列へ復元する。
		/// 旧・平文（string）はそのまま、符号化済み BLOB（byte[]）は復元する。
		/// </summary>
		public static string Decode(object? dbValue)
		{
			switch (dbValue)
			{
				case null:
				case DBNull:
					return string.Empty;

				case string s:
					return s; // 旧・平文 TEXT

				case byte[] b when b.Length >= 1 && b[0] == MarkerDeflate:
				{
					using var input = new MemoryStream(b, 1, b.Length - 1);
					using var ds = new DeflateStream(input, CompressionMode.Decompress);
					using var outMs = new MemoryStream();
					ds.CopyTo(outMs);
					return Encoding.UTF8.GetString(outMs.ToArray());
				}

				case byte[] b:
					// マーカー不明の BLOB は UTF-8 平文とみなす（保険）。
					return Encoding.UTF8.GetString(b);

				default:
					return dbValue.ToString() ?? string.Empty;
			}
		}
	}
}
