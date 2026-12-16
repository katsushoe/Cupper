using Cupper.Mail.Constants;
using Cupper.Mail.Models;
using MailKit.Security;
using MimeKit;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace Cupper.Mail.Services.Pop3
{
	/// <summary>
	/// POP3 プロトコルの純粋な変換・組み立て処理（接続を持たないステートレスなヘルパ）。
	/// 接続管理・逐次化は Pop3Processor が担当する。
	/// </summary>
	public static class Pop3Protocol
	{
		public static SecureSocketOptions ToSecureSocketOptions(EnumSslOption ssl) => ssl switch
		{
			EnumSslOption.SslOnConnect          => SecureSocketOptions.SslOnConnect,
			EnumSslOption.StartTls              => SecureSocketOptions.StartTls,
			EnumSslOption.StartTlsWhenAvailable => SecureSocketOptions.StartTlsWhenAvailable,
			EnumSslOption.Auto                  => SecureSocketOptions.Auto,
			_                                   => SecureSocketOptions.None,
		};

		/// <summary>
		/// ヘッダーのみから軽量な EmailDTO を作る（本文・添付は取得しない＝高速）。BodyFetched=false。
		/// </summary>
		public static EmailDTO BuildHeaderEmail(HeaderList headers, long accountId, string uid)
		{
			string H(string field) => headers[field] ?? string.Empty;

			List<string> ParseAddrs(string field)
				=> InternetAddressList.TryParse(H(field), out var list)
					? list.Mailboxes.Select(a => a.ToString()).ToList()
					: new List<string>();

			var sentDate = MimeKit.Utils.DateUtils.TryParse(H("Date"), out var d)
				? d.UtcDateTime
				: DateTime.UtcNow;

			// ヘッダ由来の“長い尻尾”プロパティを mail_fields 用に抽出（存在するものだけ）
			var fields = new Dictionary<string, string>();
			void AddField(string key, string headerName)
			{
				var v = H(headerName);
				if (!string.IsNullOrEmpty(v)) fields[key] = v;
			}
			AddField("in_reply_to", "In-Reply-To");
			AddField("references", "References");
			AddField("reply_to", "Reply-To");
			AddField("return_path", "Return-Path");
			AddField("list_id", "List-Id");
			AddField("x_priority", "X-Priority");
			AddField("importance", "Importance");

			return new EmailDTO
			{
				AccountType = EnumAccountType.POP3,
				AccountID = accountId,
				MessageId = H("Message-Id"),
				Pop3Uid = uid,
				BodyFetched = false,
				Fields = fields,
				Headers = headers.Select(h => $"{h.Field}: {h.Value}").ToList(),
				From = ParseAddrs("From"),
				To = ParseAddrs("To"),
				Cc = ParseAddrs("Cc"),
				Subject = H("Subject"),
				TextBody = "",
				HtmlBody = "",
				SentDate = sentDate,
				ReceivedDate = DateTime.UtcNow
			};
		}

		/// <summary>
		/// MimeMessage から本文・添付込みの EmailDTO を組み立てる（BodyFetched=true）。
		/// <paramref name="originHash"/> は生 RFC822 から計算した同期用ハッシュ（<see cref="RawMessageLoader"/>）。
		/// </summary>
		public static async Task<EmailDTO> BuildFullEmailAsync(MimeMessage message, long accountId, string uid, string originHash = "")
		{
			var email = new EmailDTO
			{
				AccountType = EnumAccountType.POP3,
				AccountID = accountId,
				MessageId = message.MessageId ?? "",
				Pop3Uid = uid,
				BodyFetched = true,
				OriginHash = originHash,
				Headers = message.Headers.Select(h => $"{h.Field}: {h.Value}").ToList(),
				From = message.From.OfType<MailboxAddress>().Select(a => a.ToString()).ToList(),
				To = message.To.OfType<MailboxAddress>().Select(a => a.ToString()).ToList(),
				Cc = message.Cc.OfType<MailboxAddress>().Select(a => a.ToString()).ToList(),
				Subject = message.Subject ?? "",
				TextBody = message.GetTextBody(MimeKit.Text.TextFormat.Plain) ?? "",
				HtmlBody = message.GetTextBody(MimeKit.Text.TextFormat.Html) ?? "",
				SentDate = message.Date.UtcDateTime,
				ReceivedDate = DateTime.UtcNow
			};

			foreach (var attachment in message.Attachments)
			{
				var rawFileName =
					attachment.ContentDisposition?.FileName ??
					attachment.ContentType.Name ??
					"unknown";

				var fileName = ConvertFileName(rawFileName);
				var contentType = attachment.ContentType.MimeType;

				byte[] contentBytes;
				using (var memoryStream = new MemoryStream())
				{
					if (attachment is MessagePart rfc822)
					{
						await rfc822.Message!.WriteToAsync(memoryStream);
					}
					else if (attachment is MimePart mimePart)
					{
						await mimePart.Content!.DecodeToAsync(memoryStream);
					}
					contentBytes = memoryStream.ToArray();
				}

				email.Attachments.Add(new AttachmentDto
				{
					Base64Content = Convert.ToBase64String(contentBytes),
					ContentType = contentType,
					FileName = fileName,
					FileSize = contentBytes.Length,
					CreatedDateText = attachment.ContentDisposition?.CreationDate?.ToString("o") ?? DateTime.UtcNow.ToString("o"),
					CreatedDateTick = attachment.ContentDisposition?.CreationDate?.Ticks ?? DateTime.UtcNow.Ticks
				});
			}

			return email;
		}

		private static string ConvertFileName(string? raw)
		{
			if (string.IsNullOrWhiteSpace(raw))
				return "unknown";

			string fileName = raw;

			// 1) RFC 2047 encoded-word のときだけデコード（例: =?ISO-2022-JP?B?....?=）
			if (fileName.Contains("=?") && fileName.Contains("?="))
			{
				try
				{
					fileName = MimeKit.Utils.Rfc2047.DecodeText(Encoding.ASCII.GetBytes(fileName));
				}
				catch { /* 失敗しても raw を維持 */ }
			}
			// 2) ISO-2022-JP の ESC シーケンスが見えているとき
			else if (fileName.Contains(''))
			{
				try
				{
					fileName = Encoding.GetEncoding("iso-2022-jp").GetString(Encoding.ASCII.GetBytes(fileName));
				}
				catch { /* 失敗しても raw を維持 */ }
			}

			// 3) Windows ファイル名として危険な文字を除去
			foreach (var c in Path.GetInvalidFileNameChars())
			{
				fileName = fileName.Replace(c, '_');
			}

			return fileName;
		}
	}
}
