
namespace Cupper.Mail.Models
{
	public class Mailbox
	{
		private readonly List<EmailDTO> _mails = new();

		public IReadOnlyList<EmailDTO> Mails => _mails;

		public Mailbox()
		{
		}

		public Mailbox(EmailDTO[] mails)
		{
			_mails.AddRange(mails);
		}

		public Mailbox(IReadOnlyList<EmailDTO> mails)
		{
			_mails.AddRange(mails);
		}

		public void AddMails(EmailDTO[] mails)
		{
			_mails.AddRange(mails);
		}

		public void AddMails(IReadOnlyList<EmailDTO> mails)
		{
			_mails.AddRange(mails);
		}
	}

	public static class MailContainerExtensions
	{
		public static Mailbox Clone(this Mailbox src)
		{
			return new Mailbox(src.Mails);
		}
	}
}
