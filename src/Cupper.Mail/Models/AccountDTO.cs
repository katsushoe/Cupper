using Cupper.Mail.Constants;
using Cupper.Mail.Protocols;
using System;
using System.ComponentModel;
using System.Text;
using System.Text.Json.Serialization;

namespace Cupper.Mail.Models
{
	[TypeConverter(typeof(ExpandableObjectConverter))]
	public record BaseAccountDTO
	{
		[JsonConverter(typeof(JsonStringEnumConverter))]
		[JsonPropertyName("account_type")]
		public EnumAccountType AccountType { get; set; }

		[JsonPropertyName("account_name")]
		public string AccountName { get; set; } = string.Empty;

		// Emailは実際のメールアドレスを格納するフィールドで、AccountNameとは別に管理される
		[JsonPropertyName("mail_address")]
		public string MailAddress { get; set; } = string.Empty;

		// パスワード	
		[JsonIgnore]
		public string Password { get; set; } = string.Empty;

		public BaseAccountDTO()
		{
			AccountType = EnumAccountType.None;
			AccountName = "";
			MailAddress = "";
			Password = "";
		}

		// パスワード（平文）を ToString/ログへ出力しないよう、出力メンバーを限定する。
		protected virtual bool PrintMembers(StringBuilder builder)
		{
			builder.Append($"AccountType = {AccountType}, AccountName = {AccountName}, MailAddress = {MailAddress}");
			return true;
		}
	}

	[TypeConverter(typeof(ExpandableObjectConverter))]
	public record Pop3AccountDTO
	{
		// POP3サーバーのホスト名
		[JsonPropertyName("pop3_host")]
		public string Pop3Host { get; set; } = string.Empty;

		// POP3サーバーのポート番号
		[JsonPropertyName("pop3_port")]
		public int Pop3Port { get; set; }

		// POP3サーバーのSSLオプション
		[JsonPropertyName("pop3_ssl")]
		public EnumSslOption Pop3Ssl { get; set; }

		public Pop3AccountDTO()
		{
			// 既定は安全側（SSL + 995）。現代の主要プロバイダは TLS 必須のため。
			Pop3Host = "";
			Pop3Port = POP3.DEFAULT_SSL_PORT;
			Pop3Ssl = EnumSslOption.SslOnConnect;
		}
	}

	[TypeConverter(typeof(ExpandableObjectConverter))]
	public record ImapAccountDTO
	{
		// IMAPサーバーのホスト名
		[JsonPropertyName("imap_host")]
		public string ImapHost { get; set; } = string.Empty;

		// IMAPサーバーのポート番号
		[JsonPropertyName("imap_port")]
		public int ImapPort { get; set; }

		// IMAPサーバーのSSLオプション
		[JsonPropertyName("imap_ssl")]
		public EnumSslOption ImapSsl { get; set; }

		public ImapAccountDTO()
		{
			// 既定は安全側（SSL + 993）
			ImapHost = "";
			ImapPort = IMAP.DEFAULT_SSL_PORT;
			ImapSsl = EnumSslOption.SslOnConnect;
		}
	}

	[TypeConverter(typeof(ExpandableObjectConverter))]
	public record SmtpAccountDTO
	{
		// SMTPサーバーのホスト名
		[JsonPropertyName("smtp_host")]
		public string SmtpHost { get; set; } = string.Empty;

		// SMTPサーバーのポート番号
		[JsonPropertyName("smtp_port")]
		public int SmtpPort { get; set; }

		// SMTPサーバーのSSLオプション
		[JsonPropertyName("smtp_ssl")]
		public EnumSslOption SmtpSsl { get; set; }

		public SmtpAccountDTO()
		{
			// 既定は安全側（サブミッション 587 + StartTLS）
			SmtpHost = "";
			SmtpPort = SMTP.DEFAULT_SUBMISSION_PORT;
			SmtpSsl = EnumSslOption.StartTls;
		}
	}

	public record AccountDTO
	{
		[JsonIgnore]
		public Mailbox RootMailbox { get; init; } = new Mailbox();

		[JsonPropertyName("ID")]
		public long ID { get; set; }

		/// <summary>
		/// 表示順（昇順。同値は ID 昇順）。新規追加時は DB が末尾の値を採番するため、呼び出し側が設定した値は
		/// 保存に使われない。変更は <c>ReorderAccountsAsync</c> だけが行う（通常の保存では更新しない）。
		/// </summary>
		[JsonPropertyName("sort_order")]
		public int SortOrder { get; set; }

		// 基本情報を格納するフィールド
		public BaseAccountDTO BaseAccount { get; set; } = new BaseAccountDTO();

		// POP3アカウントの情報を格納するフィールド
		public Pop3AccountDTO Pop3Account { get; set; } = new Pop3AccountDTO();

		// IMAPアカウントの情報を格納するフィールド
		public ImapAccountDTO ImapAccount { get; set; } = new ImapAccountDTO();

		// SMTPアカウントの情報を格納するフィールド
		public SmtpAccountDTO SmtpAccount { get; set; } = new SmtpAccountDTO();

		public AccountDTO()
		{
			ID = 0;

			BaseAccount = new BaseAccountDTO();
			Pop3Account = new Pop3AccountDTO();
			ImapAccount = new ImapAccountDTO();
			SmtpAccount = new SmtpAccountDTO();	
		}

		protected AccountDTO(AccountDTO src)
		{
			RootMailbox = src.RootMailbox?.Clone() ?? new Mailbox();

			ID = src.ID;
			SortOrder = src.SortOrder;

			BaseAccount = src.BaseAccount.Clone();
			Pop3Account = src.Pop3Account.Clone();
			ImapAccount = src.ImapAccount.Clone();
			SmtpAccount = src.SmtpAccount.Clone();
		}
	}

	public static class BaseAccountDTOExtensions
	{
		public static BaseAccountDTO Clone(this BaseAccountDTO src)
		{
			if (src == null)
			{
				throw new ArgumentNullException(nameof(src));
			}

			return new BaseAccountDTO
			{
				AccountType = src.AccountType,
				AccountName = src.AccountName,
				MailAddress = src.MailAddress,
				Password = src.Password,
			};
		}
	}

	public static class Pop3AccountDTOExtensions
	{
		public static Pop3AccountDTO Clone(this Pop3AccountDTO src)
		{
			if (src == null)
			{
				throw new ArgumentNullException(nameof(src));
			}

			return new Pop3AccountDTO
			{
				Pop3Host = src.Pop3Host,
				Pop3Port = src.Pop3Port,
				Pop3Ssl = src.Pop3Ssl,
			};
		}
	}

	public static class ImapAccountDTOExtensions
	{
		public static ImapAccountDTO Clone(this ImapAccountDTO src)
		{
			if (src == null)
			{
				throw new ArgumentNullException(nameof(src));
			}

			return new ImapAccountDTO
			{
				ImapHost = src.ImapHost,
				ImapPort = src.ImapPort,
				ImapSsl = src.ImapSsl,
			};
		}
	}

	public static class SmtpAccountDTOExtensions
	{
		public static SmtpAccountDTO Clone(this SmtpAccountDTO src)
		{
			if (src == null)
			{
				throw new ArgumentNullException(nameof(src));
			}

			return new SmtpAccountDTO
			{
				SmtpHost = src.SmtpHost,
				SmtpPort = src.SmtpPort,
				SmtpSsl = src.SmtpSsl,
			};
		}
	}

	public static class AccountDtoExtensions
	{
		public static AccountDTO Clone(this AccountDTO src)
		{
			if (src == null)
			{
				throw new ArgumentNullException(nameof(src));
			}

			return new AccountDTO
			{
				RootMailbox = src.RootMailbox?.Clone() ?? new Mailbox(),

				ID = src.ID,
				SortOrder = src.SortOrder,

				BaseAccount = src.BaseAccount.Clone(),
				Pop3Account = src.Pop3Account.Clone(),
				ImapAccount = src.ImapAccount.Clone(),
				SmtpAccount = src.SmtpAccount.Clone(),
			};
		}
	}
}
