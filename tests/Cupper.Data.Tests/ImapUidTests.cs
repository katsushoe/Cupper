using Cupper.Mail.Services.Commands.Imap;
using FluentAssertions;
using MailKit;
using Xunit;

namespace Cupper.Data.Tests
{
	/// <summary>
	/// <see cref="ImapUid"/>（IMAP UID の保存形式 "mailbox:uidvalidity:uid"）の純粋ロジック検証。
	/// MailKit 接続不要（<see cref="UniqueId"/> の組み立てのみ）。複数フォルダ対応（Sent/Trash/Junk）で
	/// メールボックス名を含む形式へ拡張した際の往復・メールボックス不一致の拒否・旧形式の後方互換を固定する。
	/// </summary>
	public sealed class ImapUidTests
	{
		[Fact]
		public void Format_ThenTryParse_ForInbox_RoundTrips()
		{
			var s = ImapUid.Format("INBOX", 100, new UniqueId(5));

			s.Should().Be("INBOX:100:5");
			ImapUid.TryParse(s, "INBOX", 100, out var uid).Should().BeTrue();
			uid.Id.Should().Be(5u);
		}

		[Fact]
		public void Format_ThenTryParse_ForSentFolder_RoundTrips()
		{
			var s = ImapUid.Format("Sent", 200, new UniqueId(7));

			s.Should().Be("Sent:200:7");
			ImapUid.TryParse(s, "Sent", 200, out var uid).Should().BeTrue();
			uid.Id.Should().Be(7u);
		}

		[Theory]
		[InlineData("Sent")]
		[InlineData("Trash")]
		[InlineData("Junk")]
		public void TryParse_WhenMailboxDiffersFromSaved_Rejects(string savedMailbox)
		{
			var s = ImapUid.Format(savedMailbox, 100, new UniqueId(5));

			ImapUid.TryParse(s, "INBOX", 100, out _).Should().BeFalse("別メールボックスの UID は別メールを指し得るため使用しない");
		}

		[Fact]
		public void TryParse_WhenInboxUidQueriedAsSent_Rejects()
		{
			var s = ImapUid.Format("INBOX", 100, new UniqueId(5));

			ImapUid.TryParse(s, "Sent", 100, out _).Should().BeFalse();
		}

		[Fact]
		public void TryParse_WhenUidValidityDiffers_Rejects()
		{
			var s = ImapUid.Format("INBOX", 100, new UniqueId(5));

			ImapUid.TryParse(s, "INBOX", 999, out _).Should().BeFalse("UIDVALIDITY 不一致は別メールを指し得るため使用しない");
		}

		[Fact]
		public void TryParse_LegacyUidValidityColonUidFormat_IsAcceptedOnlyForInbox()
		{
			// 複数フォルダ対応より前に保存された "uidvalidity:uid" 形式（メールボックス名を持たない）。
			const string legacy = "100:5";

			ImapUid.TryParse(legacy, "INBOX", 100, out var uid).Should().BeTrue("旧形式は INBOX とみなして後方互換で救済する");
			uid.Id.Should().Be(5u);

			ImapUid.TryParse(legacy, "Sent", 100, out _).Should().BeFalse("旧形式は INBOX 専用の救済であり、他フォルダでは救済しない");
		}

		[Fact]
		public void TryParse_LegacyBareUidFormat_IsAcceptedOnlyForInbox()
		{
			// さらに古い、UIDVALIDITY すら持たない "uid" のみの形式。
			const string legacy = "5";

			ImapUid.TryParse(legacy, "INBOX", 100, out var uid).Should().BeTrue();
			uid.Id.Should().Be(5u);
			// UIDVALIDITY を持たないため、現在値が何であっても救済される。
			ImapUid.TryParse(legacy, "INBOX", 999, out var uid2).Should().BeTrue();
			uid2.Id.Should().Be(5u);

			ImapUid.TryParse(legacy, "Sent", 100, out _).Should().BeFalse();
		}

		[Theory]
		[InlineData(null)]
		[InlineData("")]
		[InlineData("INBOX:100:0")]
		[InlineData("0")]
		[InlineData("abc")]
		public void TryParse_InvalidInput_Rejects(string? s)
		{
			ImapUid.TryParse(s!, "INBOX", 100, out var uid).Should().BeFalse();
			uid.Should().Be(UniqueId.Invalid);
		}
	}
}
