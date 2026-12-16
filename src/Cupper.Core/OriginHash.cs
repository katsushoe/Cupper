using System;
using System.IO;
using System.Security.Cryptography;

namespace Cupper.Core
{
	/// <summary>
	/// メールの同一性判定に使う正準ハッシュ（ノード間同期の origin_hash。SYNC_DESIGN D11/D14）。
	/// <code>origin_hash = SHA-256( 生RFC822メッセージ全体（ヘッダ＋本文）を CRLF→LF 正規化したバイト列 ) の小文字hex</code>
	/// 正規化は CRLF→LF のみ（受信ライブラリ間の改行差を吸収）。他の変換は一切しない。
	/// パース結果はアプリ/ライブラリ版で揺れるため使わず、受信の瞬間の生バイトから計算する。
	/// スマホアプリ等の他実装ともこの規則を共有する（変更禁止）。
	/// </summary>
	public static class OriginHash
	{
		private static readonly byte[] Lf = { 0x0A };

		/// <summary>生 RFC822 バイト列から origin_hash（64桁小文字hex）を計算する。</summary>
		public static string Compute(ReadOnlySpan<byte> raw)
		{
			using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

			// CRLF の CR を落として LF に正規化しながら逐次ハッシュする（コピーを作らない）。
			// 単独の CR / 単独の LF はそのまま（正規化は CRLF ペアのみ）。
			int runStart = 0;
			for (int i = 0; i + 1 < raw.Length; i++)
			{
				if (raw[i] == 0x0D && raw[i + 1] == 0x0A)
				{
					hash.AppendData(raw.Slice(runStart, i - runStart));
					hash.AppendData(Lf);
					i++;              // LF の位置へ（for の i++ で LF の次へ進む）
					runStart = i + 1;
				}
			}
			if (runStart < raw.Length)
				hash.AppendData(raw.Slice(runStart));

			return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
		}

		/// <summary>MemoryStream の全内容（先頭〜Length）から origin_hash を計算する（位置は変更しない）。</summary>
		public static string Compute(MemoryStream raw)
		{
			if (!raw.TryGetBuffer(out var seg))
				return Compute((ReadOnlySpan<byte>)raw.ToArray());
			return Compute(seg.AsSpan(0, (int)raw.Length));
		}
	}
}
