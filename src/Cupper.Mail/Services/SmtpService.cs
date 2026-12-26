using Cupper.Mail.Constants;
using Cupper.Mail.Models;
using Cupper.Mail.Services.Smtp;
using MailKit.Security;
using MimeKit;
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Cupper.Mail.Services
{
	/// <summary>
	/// MailKit を用いた SMTP 送信。送信は1回完結のため、都度接続・認証・送信・切断する
	/// （POP3 のようなセッション保持・逐次プロセッサは不要）。
	/// </summary>
	public class SmtpService : ISmtpService
	{
		/// <inheritdoc/>
		public async Task<SmtpSendResult> SendAsync(BaseAccountDTO baseacc, SmtpAccountDTO smtpacc, SendMessageDTO message,
			Action<SmtpSendStage>? onStage = null, CancellationToken cancellationToken = default)
		{
			ArgumentNullException.ThrowIfNull(baseacc);
			ArgumentNullException.ThrowIfNull(smtpacc);
			ArgumentNullException.ThrowIfNull(message);

			var mime = BuildMime(baseacc, message);
			return await DeliverAsync(baseacc, smtpacc, mime, onStage,
				client => client.SendAsync(mime, cancellationToken), cancellationToken).ConfigureAwait(false);
		}

		/// <inheritdoc/>
		public async Task<SmtpSendResult> SendEmlAsync(BaseAccountDTO baseacc, SmtpAccountDTO smtpacc, OutgoingEml eml,
			CancellationToken cancellationToken = default)
		{
			ArgumentNullException.ThrowIfNull(baseacc);
			ArgumentNullException.ThrowIfNull(smtpacc);
			ArgumentNullException.ThrowIfNull(eml);

			// 宛先は明示して渡す。省略すると、.eml に Resent-* ヘッダーがある場合に To ではなくそちらへ送られる。
			var sender = new MailboxAddress(string.Empty, baseacc.MailAddress);
			var recipients = eml.To.Concat(eml.Cc).Concat(eml.Bcc).Distinct(StringComparer.OrdinalIgnoreCase)
				.Select(x => new MailboxAddress(string.Empty, x)).ToList();
			return await DeliverAsync(baseacc, smtpacc, eml.Message, null,
				client => client.SendAsync(eml.Message, sender, recipients, cancellationToken), cancellationToken).ConfigureAwait(false);
		}

		/// <summary>接続・認証・送信・切断を行う。</summary>
		private static async Task<SmtpSendResult> DeliverAsync(BaseAccountDTO baseacc, SmtpAccountDTO smtpacc, MimeMessage mime,
			Action<SmtpSendStage>? onStage, Func<MailKit.Net.Smtp.SmtpClient, Task> send, CancellationToken cancellationToken)
		{
			// 送信控えの同期用 origin_hash（SYNC_DESIGN D14）。自分が生成した RFC822 全体から
			// 受信側と同一規則（CRLF→LF 正規化＋SHA-256）で計算する。
			string originHash;
			using (var ms = new System.IO.MemoryStream())
			{
				await mime.WriteToAsync(ms, cancellationToken).ConfigureAwait(false);
				originHash = Cupper.Core.OriginHash.Compute(ms);
			}

			using var client = new MailKit.Net.Smtp.SmtpClient();

			await ConnectAndAuthenticateAsync(client, baseacc, smtpacc, onStage, cancellationToken).ConfigureAwait(false);

			onStage?.Invoke(SmtpSendStage.Sending);
			await send(client).ConfigureAwait(false);
			await client.DisconnectAsync(true, cancellationToken).ConfigureAwait(false);

			// MessageId は MimeKit が生成した実 Message-ID（<> 無し）。送信控えの message_id 保存と
			// スレッド連鎖（相手からの返信 In-Reply-To との突き合わせ）に使う。
			return new SmtpSendResult(originHash, mime.MessageId ?? string.Empty);
		}

		/// <inheritdoc/>
		public async Task TestConnectionAsync(BaseAccountDTO baseacc, SmtpAccountDTO smtpacc, CancellationToken cancellationToken = default)
		{
			using var client = new MailKit.Net.Smtp.SmtpClient();
			await ConnectAndAuthenticateAsync(client, baseacc, smtpacc, null, cancellationToken).ConfigureAwait(false);
			await client.DisconnectAsync(true, cancellationToken).ConfigureAwait(false);
		}

		private static async Task ConnectAndAuthenticateAsync(MailKit.Net.Smtp.SmtpClient client, BaseAccountDTO baseacc, SmtpAccountDTO smtpacc,
			Action<SmtpSendStage>? onStage, CancellationToken cancellationToken)
		{
			onStage?.Invoke(SmtpSendStage.Connecting);
			await client.ConnectAsync(smtpacc.SmtpHost, smtpacc.SmtpPort, ToSecureSocketOptions(smtpacc.SmtpSsl), cancellationToken).ConfigureAwait(false);

			// 送信認証はパスワードがある場合のみ（無認証リレー環境を許容）。
			if (!string.IsNullOrEmpty(baseacc.Password))
			{
				onStage?.Invoke(SmtpSendStage.Authenticating);
				await client.AuthenticateAsync(baseacc.MailAddress, baseacc.Password, cancellationToken).ConfigureAwait(false);
			}
		}

		// internal: スレッドヘッダ等の組み立てをユニットテストで検証するため（送信はしない）。
		internal static MimeMessage BuildMime(BaseAccountDTO baseacc, SendMessageDTO message)
		{
			var mime = new MimeMessage();
			mime.From.Add(new MailboxAddress(baseacc.AccountName ?? string.Empty, baseacc.MailAddress));
			AddAddresses(mime.To, message.To);
			AddAddresses(mime.Cc, message.Cc);
			AddAddresses(mime.Bcc, message.Bcc);
			mime.Subject = message.Subject ?? string.Empty;

			// スレッドヘッダ（返信）。値の組み立ては呼び出し側の責務で、非空のときだけ設定する（RFC 5322）。
			ApplyThreadHeaders(mime, message);

			var builder = new BodyBuilder();
			var body = message.Body ?? string.Empty;
			if (message.IsHtml)
				builder.HtmlBody = body;
			else
				builder.TextBody = body;

			AddAttachments(builder, message, body);

			mime.Body = builder.ToMessageBody();
			return mime;
		}

		/// <summary>
		/// In-Reply-To / References ヘッダを設定する（非空のときだけ）。
		/// MimeKit のプロパティは &lt;&gt; 無しの素の ID を取るため、"&lt;id&gt;" 形式・素の id のどちらも受け付ける。
		/// </summary>
		private static void ApplyThreadHeaders(MimeMessage mime, SendMessageDTO message)
		{
			if (!string.IsNullOrWhiteSpace(message.InReplyTo))
			{
				var id = ParseFirstMessageId(message.InReplyTo);
				if (!string.IsNullOrEmpty(id))
					mime.InReplyTo = id;
			}
			if (!string.IsNullOrWhiteSpace(message.References))
			{
				foreach (var id in MimeKit.Utils.MimeUtils.EnumerateReferences(message.References))
					mime.References.Add(id);
			}
		}

		/// <summary>"&lt;id&gt;" 形式または素の id から最初の Message-ID を取り出す（&lt;&gt; 無しで返す）。</summary>
		private static string ParseFirstMessageId(string value)
		{
			foreach (var id in MimeKit.Utils.MimeUtils.EnumerateReferences(value))
				return id;
			// EnumerateReferences が解釈できない素の id はそのまま（前後の空白と <> だけ除去）
			return value.Trim().TrimStart('<').TrimEnd('>');
		}

		/// <summary>
		/// 添付を振り分けて追加する。HTML本文から <c>cid:ContentId</c> 参照されているものは
		/// インライン(LinkedResource)、それ以外は通常の添付(Attachments)とする。
		/// </summary>
		private static void AddAttachments(BodyBuilder builder, SendMessageDTO message, string body)
		{
			if (message.Attachments == null) return;
			foreach (var att in message.Attachments)
			{
				if (att == null || string.IsNullOrEmpty(att.Data)) continue;

				byte[] bytes;
				try { bytes = Convert.FromBase64String(att.Data); }
				catch (FormatException) { continue; } // 壊れたデータはスキップ

				var contentType = ParseContentType(att.MimeType);
				bool referenced = message.IsHtml
					&& !string.IsNullOrEmpty(att.ContentId)
					&& body.Contains("cid:" + att.ContentId, StringComparison.OrdinalIgnoreCase);

				var part = referenced
					? builder.LinkedResources.Add(att.FileName, bytes, contentType)
					: builder.Attachments.Add(att.FileName, bytes, contentType);

				if (!string.IsNullOrEmpty(att.ContentId))
					part.ContentId = att.ContentId;
			}
		}

		/// <summary>MIME 型文字列を ContentType に変換する（不正/空なら application/octet-stream）。</summary>
		private static MimeKit.ContentType ParseContentType(string? mimeType)
		{
			if (!string.IsNullOrWhiteSpace(mimeType) && MimeKit.ContentType.TryParse(mimeType, out var ct))
				return ct;
			return new MimeKit.ContentType("application", "octet-stream");
		}

		private static void AddAddresses(InternetAddressList list, System.Collections.Generic.List<string>? addrs)
		{
			if (addrs == null) return;
			foreach (var a in addrs)
			{
				if (string.IsNullOrWhiteSpace(a)) continue;
				// 不正アドレスは例外で呼び出し側へ通知する（送信前に気付けるように）。
				list.Add(MailboxAddress.Parse(a.Trim()));
			}
		}

		private static SecureSocketOptions ToSecureSocketOptions(EnumSslOption ssl) => ssl switch
		{
			EnumSslOption.SslOnConnect          => SecureSocketOptions.SslOnConnect,
			EnumSslOption.StartTls              => SecureSocketOptions.StartTls,
			EnumSslOption.StartTlsWhenAvailable => SecureSocketOptions.StartTlsWhenAvailable,
			EnumSslOption.Auto                  => SecureSocketOptions.Auto,
			_                                   => SecureSocketOptions.None,
		};
	}
}
