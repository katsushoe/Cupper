using Cupper.Core;
using MimeKit;

namespace Cupper.Mail.Services
{
	/// <summary>
	/// 受信した生 RFC822 ストリームから origin_hash（SYNC_DESIGN D11）を計算しつつ MimeMessage をパースする。
	/// 生メッセージはパース後に破棄され保存されないため、ハッシュは受信の瞬間のここでしか計算できない。
	/// POP3（RETR）／IMAP（全文 FETCH）の両方で使う。ヘッダのみ取得（TOP 等）では計算しない。
	/// </summary>
	public static class RawMessageLoader
	{
		/// <summary>
		/// 生ストリームを読み切り、(パース済みメッセージ, origin_hash) を返す。
		/// ハッシュとパースは同一バイト列から行う（ダウンロードは1回）。
		/// </summary>
		public static async Task<(MimeMessage Message, string OriginHash)> LoadWithHashAsync(Stream raw, CancellationToken ct)
		{
			using var ms = new MemoryStream();
			await raw.CopyToAsync(ms, ct).ConfigureAwait(false);

			var hash = OriginHash.Compute(ms);

			ms.Position = 0;
			var message = await MimeMessage.LoadAsync(ms, ct).ConfigureAwait(false);
			return (message, hash);
		}
	}
}
