using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Cupper.Mail.Models;
using Cupper.Mail.Services.Pop3;
using MimeKit;
using MimeKit.Utils;

namespace Cupper.Mail.Services.Smtp
{
	/// <summary>
	/// 送信する .eml ファイル1通。宛先・件名・本文・添付はファイルの内容をそのまま使い、
	/// 送信に必要なヘッダー（From / Date / Message-ID）がない場合だけ補う。
	/// </summary>
	public sealed class OutgoingEml
	{
		/// <summary>読み込むファイルの上限（バイト）。誤って巨大なファイルを指定したときに、常駐プロセスのメモリを使い切らないため。</summary>
		public const long MaxFileSize = 50L * 1024 * 1024;

		internal MimeMessage Message { get; }

		/// <summary>宛先（To）のアドレス。</summary>
		public IReadOnlyList<string> To { get; }

		/// <summary>Cc のアドレス。</summary>
		public IReadOnlyList<string> Cc { get; }

		/// <summary>Bcc のアドレス。送信するメールのヘッダーには残らない。</summary>
		public IReadOnlyList<string> Bcc { get; }

		/// <summary>件名。</summary>
		public string Subject => Message.Subject ?? string.Empty;

		private OutgoingEml(MimeMessage message)
		{
			Message = message;
			To = Addresses(message.To);
			Cc = Addresses(message.Cc);
			Bcc = Addresses(message.Bcc);
		}

		/// <summary>
		/// ファイルを読み込み、<paramref name="account"/> から送信できる内容か検査する。
		/// 送信できない場合は <see cref="FormatException"/>。
		/// </summary>
		public static async Task<OutgoingEml> LoadAsync(string path, BaseAccountDTO account, CancellationToken cancellationToken = default)
		{
			var file = new FileInfo(path);
			if (!file.Exists) throw new FormatException($".eml ファイルが見つかりません: {path}");
			if (file.Length > MaxFileSize) throw new FormatException($".eml ファイルが大きすぎます（上限 {MaxFileSize / 1024 / 1024} MB）: {path}");

			// 送信中にファイルが変わっても影響を受けないよう、先に全体をメモリへ読み込む。
			var raw = new MemoryStream(await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false));
			MimeMessage message;
			try { message = await MimeMessage.LoadAsync(raw, cancellationToken).ConfigureAwait(false); }
			catch (FormatException ex) { throw new FormatException($"メールとして読み取れないファイルです: {path}", ex); }

			var from = message.From.Mailboxes.ToList();
			if (from.Count == 0)
				message.From.Add(new MailboxAddress(account.AccountName ?? string.Empty, account.MailAddress));
			else if (from.Count > 1 || !string.Equals(from[0].Address, account.MailAddress, StringComparison.OrdinalIgnoreCase))
				throw new FormatException($".eml の差出人（{string.Join(", ", from.Select(x => x.Address))}）が、送信に使うアカウントのアドレス（{account.MailAddress}）と一致しません。");

			var eml = new OutgoingEml(message);
			var recipients = eml.To.Concat(eml.Cc).Concat(eml.Bcc).ToList();
			if (recipients.Count == 0) throw new FormatException(".eml に宛先（To / Cc / Bcc）がありません。");
			var invalid = recipients.FirstOrDefault(x => !x.Contains('@'));
			if (invalid != null) throw new FormatException($".eml の宛先の形式が正しくありません: {invalid}");
			if (string.IsNullOrWhiteSpace(eml.Subject)) throw new FormatException(".eml に件名がありません。");

			if (!message.Headers.Contains(HeaderId.Date)) message.Date = DateTimeOffset.Now;
			if (string.IsNullOrEmpty(message.MessageId)) message.MessageId = MimeUtils.GenerateMessageId();
			return eml;
		}

		/// <summary>送信済みフォルダに保存する控えを作る。</summary>
		public async Task<EmailDTO> ToSentCopyAsync(AccountDTO account)
		{
			var email = await Pop3Protocol.BuildFullEmailAsync(Message, account.ID, string.Empty).ConfigureAwait(false);
			var fields = new Dictionary<string, string>();
			if (Message.Headers[HeaderId.InReplyTo] is { Length: > 0 } inReplyTo) fields["in_reply_to"] = inReplyTo;
			if (Message.Headers[HeaderId.References] is { Length: > 0 } references) fields["references"] = references;

			// 日時は .eml の Date ではなく送信した時刻にし、ほかの送信済みメールと同じ順序で並べる。
			var now = DateTime.Now;
			return email with
			{
				AccountType = account.BaseAccount.AccountType,
				Headers = new List<string>(),
				From = new List<string> { account.BaseAccount.MailAddress },
				To = To.ToList(),
				Cc = Cc.ToList(),
				Fields = fields,
				IsRead = true,
				IsSent = true,
				SentDate = now,
				ReceivedDate = now,
			};
		}

		/// <summary>グループ宛先の中も含めて、アドレスだけを取り出す。</summary>
		private static List<string> Addresses(InternetAddressList list)
			=> list.Mailboxes.Select(x => x.Address).ToList();
	}
}
