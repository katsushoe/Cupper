using Cupper.Mail.Constants;
using Cupper.Mail.Models;
using Cupper.Mail.Services.Pop3;
using MimeKit;
using System.Threading.Tasks;

namespace Cupper.Mail.Services.Imap
{
	/// <summary>
	/// IMAP プロトコルの組み立てヘルパ（ステートレス）。本文・添付・ヘッダの組み立てロジックは
	/// POP3 と同一のため <see cref="Pop3Protocol"/> を再利用し、AccountType だけ IMAP に差し替える。
	/// SSL オプション変換も <see cref="Pop3Protocol.ToSecureSocketOptions"/> を共用する。
	/// </summary>
	public static class ImapProtocol
	{
		/// <summary>ヘッダーのみから軽量な EmailDTO を作る（本文・添付なし、BodyFetched=false）。</summary>
		public static EmailDTO BuildHeaderEmail(HeaderList headers, long accountId, string uid)
			=> Pop3Protocol.BuildHeaderEmail(headers, accountId, uid) with { AccountType = EnumAccountType.IMAP };

		/// <summary>
		/// MimeMessage から本文・添付込みの EmailDTO を組み立てる（BodyFetched=true）。
		/// <paramref name="originHash"/> は生 RFC822 から計算した同期用ハッシュ（<see cref="RawMessageLoader"/>）。
		/// </summary>
		public static async Task<EmailDTO> BuildFullEmailAsync(MimeMessage message, long accountId, string uid, string originHash = "")
			=> (await Pop3Protocol.BuildFullEmailAsync(message, accountId, uid, originHash).ConfigureAwait(false))
				with { AccountType = EnumAccountType.IMAP };
	}
}
