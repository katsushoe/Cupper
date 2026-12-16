using System;
using System.IO;
using System.IO.Compression;

namespace Cupper.Core
{
	/// <summary>
	/// 添付ファイルの at-rest 圧縮コーデック（<c>attachments.base64_content</c> の容量削減）。
	/// メール受信時は添付が base64 文字列で保持される（API も base64 で返す）。本コーデックは
	/// <b>DB 保存境界だけ</b>で base64 を生バイトへ復号し、必要なら deflate 圧縮した BLOB へ変換する。
	/// 読み出し時は元の base64 文字列へ戻すため、DTO・HTTP API・フロントは無改修で動作する。
	/// <para>保存形式（BLOB）は「先頭 1 バイトのマーカー ＋ ペイロード」：</para>
	/// <list type="bullet">
	///   <item><description><c>0x00</c> = 生バイト（base64 を解いただけ・未圧縮）＝確実に約 25% 削減</description></item>
	///   <item><description><c>0x01</c> = deflate 圧縮（テキスト系 content_type のみ）</description></item>
	/// </list>
	/// 読み出しは後方互換で、旧・base64 の <see cref="string"/>（TEXT）と本コーデックの <see cref="byte"/>[]（BLOB）
	/// の両方を透過的に base64 へ戻す。PDF/画像/ZIP/Office 等の既圧縮形式は圧縮せず生 BLOB 化のみ行う
	/// （再圧縮は縮まず CPU の無駄なため）。
	/// </summary>
	public static class AttachmentCodec
	{
		/// <summary>生バイト（de-base64 のみ・未圧縮）。</summary>
		private const byte MarkerRaw = 0x00;
		/// <summary>deflate 圧縮。</summary>
		private const byte MarkerDeflate = 0x01;

		/// <summary>
		/// 圧縮が有効なテキスト系 content_type か。媒体型（<c>;</c> より前）で判定する。
		/// 既圧縮形式（PDF/JPEG/PNG/ZIP/Office/動画/音声等）は false。
		/// </summary>
		private static bool IsCompressible(string? contentType)
		{
			if (string.IsNullOrEmpty(contentType)) return false;
			var ct = contentType;
			var semi = ct.IndexOf(';');
			if (semi >= 0) ct = ct.Substring(0, semi);
			ct = ct.Trim().ToLowerInvariant();

			if (ct.StartsWith("text/")) return true;
			switch (ct)
			{
				case "image/svg+xml":
				case "application/xml":
				case "application/json":
				case "application/javascript":
				case "application/xhtml+xml":
				case "application/rtf":
				case "application/x-yaml":
				case "application/yaml":
					return true;
				default:
					return false;
			}
		}

		/// <summary>
		/// 保存用に符号化する。base64 文字列を生バイトへ復号し、テキスト系かつ縮む場合のみ deflate した
		/// BLOB（<see cref="byte"/>[]）を返す。null/空、または base64 として不正な値は元の文字列のまま返す
		/// （破壊しない）。返り値は SQLite パラメータ値としてそのまま渡せる（string か byte[]）。
		/// </summary>
		public static object Encode(string? base64Content, string? contentType)
		{
			if (string.IsNullOrEmpty(base64Content)) return base64Content ?? string.Empty;

			byte[] raw;
			try { raw = Convert.FromBase64String(base64Content); }
			catch (FormatException) { return base64Content; } // 不正 base64 は触らない

			if (IsCompressible(contentType))
			{
				using var ms = new MemoryStream(raw.Length / 2 + 8);
				ms.WriteByte(MarkerDeflate);
				using (var ds = new DeflateStream(ms, CompressionLevel.SmallestSize, leaveOpen: true))
					ds.Write(raw, 0, raw.Length);
				var compressed = ms.ToArray();
				// マーカー込みで生バイトより小さいときだけ圧縮採用。効かなければ生 BLOB へ。
				if (compressed.Length < raw.Length + 1)
					return compressed;
			}

			// 生バイト（de-base64 のみ）。マーカー 0x00 ＋ raw。
			var rawBlob = new byte[raw.Length + 1];
			rawBlob[0] = MarkerRaw;
			Buffer.BlockCopy(raw, 0, rawBlob, 1, raw.Length);
			return rawBlob;
		}

		/// <summary>
		/// DB から読み出した値を base64 文字列へ復元する。
		/// 旧・base64（string）はそのまま、符号化済み BLOB（byte[]）は生バイトへ戻して base64 化する。
		/// </summary>
		public static string DecodeToBase64(object? dbValue)
		{
			switch (dbValue)
			{
				case null:
				case DBNull:
					return string.Empty;

				case string s:
					return s; // 旧・base64 TEXT

				case byte[] b when b.Length >= 1 && b[0] == MarkerDeflate:
				{
					using var input = new MemoryStream(b, 1, b.Length - 1);
					using var ds = new DeflateStream(input, CompressionMode.Decompress);
					using var outMs = new MemoryStream();
					ds.CopyTo(outMs);
					return Convert.ToBase64String(outMs.ToArray());
				}

				case byte[] b when b.Length >= 1 && b[0] == MarkerRaw:
					return Convert.ToBase64String(b, 1, b.Length - 1);

				case byte[] b:
					// マーカー不明の BLOB は全体を生バイトとみなす（保険）。
					return Convert.ToBase64String(b);

				default:
					return dbValue.ToString() ?? string.Empty;
			}
		}
	}
}
