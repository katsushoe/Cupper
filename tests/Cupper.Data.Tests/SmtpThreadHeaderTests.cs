using System.Linq;
using Cupper.Mail.Models;
using Cupper.Mail.Services;
using FluentAssertions;
using Xunit;

namespace Cupper.Data.Tests
{
	/// <summary>
	/// 返信送信時のスレッドヘッダ付与（CR-2026-07-10）の検証。
	/// <see cref="SmtpService.BuildMime"/>（internal）で MimeMessage の組み立てだけを検証する（送信はしない）。
	/// </summary>
	public sealed class SmtpThreadHeaderTests
	{
		private static BaseAccountDTO Account() => new BaseAccountDTO
		{
			AccountName = "送信者",
			MailAddress = "sender@example.com",
		};

		private static SendMessageDTO Message() => new SendMessageDTO
		{
			To = new() { "to@example.com" },
			Subject = "Re: test",
			Body = "reply body",
			IsHtml = false,
		};

		[Fact]
		public void BuildMime_WithInReplyToAndReferences_SetsHeaders()
		{
			var msg = Message();
			msg.InReplyTo = "<orig-1@example.com>";
			msg.References = "<root@example.com> <orig-1@example.com>";

			var mime = SmtpService.BuildMime(Account(), msg);

			mime.InReplyTo.Should().Be("orig-1@example.com");
			mime.References.Should().Equal("root@example.com", "orig-1@example.com");

			// 実際のヘッダ表現にも <> 付きで出力される（RFC 5322）。
			mime.Headers["In-Reply-To"].Should().Contain("<orig-1@example.com>");
			mime.Headers["References"].Should().Contain("<root@example.com>").And.Contain("<orig-1@example.com>");
		}

		[Fact]
		public void BuildMime_BareIdWithoutBrackets_IsAccepted()
		{
			var msg = Message();
			msg.InReplyTo = "orig-2@example.com"; // <> 無しでも受け付ける

			var mime = SmtpService.BuildMime(Account(), msg);

			mime.InReplyTo.Should().Be("orig-2@example.com");
		}

		[Fact]
		public void BuildMime_EmptyThreadFields_ProducesNoThreadHeaders()
		{
			// 後方互換：未設定なら従来どおりヘッダを付けない。
			var mime = SmtpService.BuildMime(Account(), Message());

			mime.InReplyTo.Should().BeNull();
			mime.References.Should().BeEmpty();
			mime.Headers.Select(h => h.Field).Should().NotContain(new[] { "In-Reply-To", "References" });
		}

		[Fact]
		public void BuildMime_GeneratesMessageId_WithoutBrackets()
		{
			// 送信控えの message_id 保存に使う実 Message-ID（MimeKit 生成・<> 無し）。
			var mime = SmtpService.BuildMime(Account(), Message());

			mime.MessageId.Should().NotBeNullOrEmpty();
			mime.MessageId.Should().NotStartWith("<").And.NotEndWith(">");
			mime.MessageId.Should().Contain("@");
		}
	}
}
