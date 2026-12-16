using Cupper.Mail.Constants;
using MimeKit;
using System;
using System.Text.Json.Serialization;

namespace Cupper.Mail.Models
{
	public record EmailDTO
	{
		public long ID { get; init; }

		[JsonConverter(typeof(JsonStringEnumConverter))]
		public EnumAccountType AccountType { get; init; }
		public long AccountID { get; init; }
		public IReadOnlyList<string> Headers { get; init; }
		public string MessageId { get; init; } = string.Empty;

		/// <summary>POP3 サーバー上の一意ID（UIDL）。重複受信の判定に使う。</summary>
		public string Pop3Uid { get; init; } = string.Empty;

		/// <summary>本文・添付を取得済みかどうか（ヘッダー先行同期用）。false ならヘッダーのみ。</summary>
		public bool BodyFetched { get; init; } = false;

		/// <summary>
		/// ノード間同期用の正準ハッシュ（<see cref="Cupper.Core.OriginHash"/>・SYNC_DESIGN D11/D14）。
		/// 受信/送信時の生 RFC822 全文からのみ計算できる。ヘッダのみ取得・レガシー行は空文字。
		/// </summary>
		public string OriginHash { get; init; } = string.Empty;

		/// <summary>既読フラグ（ユーザー状態）。</summary>
		public bool IsRead { get; init; } = false;

		/// <summary>スターフラグ（ユーザー状態）。</summary>
		public bool IsStarred { get; init; } = false;

		/// <summary>送信済みフラグ（1=送信済みフォルダ。SMTP送信コピー）。</summary>
		public bool IsSent { get; init; } = false;

		/// <summary>下書きフラグ（1=下書きフォルダ。作成途中で保存したメール）。</summary>
		public bool IsDraft { get; init; } = false;

		/// <summary>ヘッダ由来のプロパティ（mail_field）。name→value。</summary>
		public IReadOnlyDictionary<string, string> Fields { get; init; } = new Dictionary<string, string>();
		public IReadOnlyList<string> From { get; init; }
		public IReadOnlyList<string> To { get; init; }
		public IReadOnlyList<string> Cc { get; init; }
		public string Subject { get; init; }
		public string TextBody { get; init; }
		public string HtmlBody { get; init; }
		public DateTime SentDate { get; init; }
		public DateTime ReceivedDate { get; init; }

		public List<AttachmentDto> Attachments { get; init; } = new List<AttachmentDto>();

		/// <summary>添付ファイル件数（一覧で添付フラグ表示に使う。0=添付なし）。
		/// 本文未取得のメールは添付未保存のため 0 になりうる。</summary>
		public int AttachmentCount { get; init; }

		public EmailDTO()
		{
			ID = 0;
			AccountType = EnumAccountType.None;
			AccountID = 0;
			Headers = new List<string>();
			MessageId = string.Empty;
			From = new List<string>();
			To = new List<string>();
			Cc = new List<string>();
			Subject = "";
			TextBody = "";
			HtmlBody = "";
			SentDate = DateTime.Now;
			ReceivedDate = DateTime.Now;
		}

		public EmailDTO(
			long id,
			EnumAccountType accountType,
			long accountID,
			IEnumerable<string> headers,
			string messageId,
			IEnumerable<string> from, 
			IEnumerable<string> to, 
			IEnumerable<string> cc, 
			string subject,
			string textBody,
			string htmlBody,
			DateTime sentDate,
			DateTime receivedDate
			)
		{
			ID = id;
			AccountType = accountType;
			AccountID = accountID;
			Headers = headers.ToList();
			MessageId = messageId;
			From = from.ToList();
			To = to.ToList();
			Cc = cc.ToList();
			Subject = subject;
			TextBody = textBody;
			HtmlBody = htmlBody;
			SentDate = sentDate;
			ReceivedDate = receivedDate;
		}
	}

	public static class EmailDTOExtensions
	{
		public static EmailDTO Clone(this EmailDTO src)
		{
			return src.CloneWithId(src.ID);
		}

		/// <summary>
		/// 指定した ID で複製する（内容は src のもの、ID だけ差し替える）。
		/// </summary>
		public static EmailDTO CloneWithId(this EmailDTO src, long id)
		{
			return new EmailDTO
			{
				ID = id,
				AccountType = src.AccountType,
				AccountID = src.AccountID,
				Headers = src.Headers.ToList(),
				MessageId = src.MessageId,
				Pop3Uid = src.Pop3Uid,
				BodyFetched = src.BodyFetched,
				OriginHash = src.OriginHash,
				IsRead = src.IsRead,
				IsStarred = src.IsStarred,
				IsSent = src.IsSent,
				IsDraft = src.IsDraft,
				Fields = src.Fields,
				From = src.From,
				To = src.To,
				Cc = src.Cc,
				Subject = src.Subject,
				TextBody = src.TextBody,
				HtmlBody = src.HtmlBody,
				SentDate = src.SentDate,
				ReceivedDate = src.ReceivedDate,
			};
		}
	}
}
