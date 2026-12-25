using System.Collections.Generic;
using System.Linq;
using Cupper.Mail.Services;
using FluentAssertions;
using MailKit.Net.Imap;
using MailKit.Net.Pop3;
using MailKit.Security;
using Xunit;

namespace Cupper.Data.Tests
{
	/// <summary>
	/// <see cref="SaslMechanismPolicy"/> の検証（CupperPro `CR-2026-08-10-imap-sasl-mechanisms.md`）。
	///
	/// 受け入れ条件：
	/// ・既定動作では従来と同じく LOGIN（機構なし→LOGIN へフォールバック）で認証できる＝パスワード用の機構が自動選択に残らない
	/// ・SASL を一律に捨てない（XOAUTH2 を渡せる余地がある）
	///
	/// 実サーバーへ接続せず、方針の適用結果と MailKit の自動選択（<see cref="SaslMechanism.Rank"/>）で確認する。
	/// </summary>
	public sealed class SaslMechanismPolicyTests
	{
		private static readonly string[] ServerAdvertised =
			{ "SCRAM-SHA-256", "NTLM", "DIGEST-MD5", "CRAM-MD5", "PLAIN", "LOGIN", "GSSAPI", "XOAUTH2", "OAUTHBEARER" };

		/// <summary>
		/// MailKit が <c>AuthenticateAsync(user, password)</c> で自動選択に使う機構（<c>SaslMechanism.Rank</c>）。
		/// 公開 API ではないためリフレクションで呼ぶ。見つからなければ（MailKit 更新で形が変わった）テストを失敗させ、
		/// 前提の再確認を促す。
		/// </summary>
		private static List<string> Rank(ISet<string> mechanisms)
		{
			var method = typeof(SaslMechanism).GetMethod(
				"Rank",
				System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic,
				binder: null,
				types: new[] { typeof(HashSet<string>) },
				modifiers: null);
			method.Should().NotBeNull("MailKit の Rank(HashSet<string>) が前提。MailKit 更新で変わった場合は方針を再確認する");

			var hash = new HashSet<string>(mechanisms);
			return ((IEnumerable<string>)method!.Invoke(null, new object[] { hash })!).ToList();
		}

		[Fact]
		public void RestrictToOAuthFamily_KeepsOnlyXOAuth2AndOAuthBearer()
		{
			var set = new HashSet<string>(ServerAdvertised);

			SaslMechanismPolicy.RestrictToOAuthFamily(set);

			set.Should().BeEquivalentTo(new[] { "XOAUTH2", "OAUTHBEARER" });
		}

		[Fact]
		public void RestrictToOAuthFamily_IsCaseInsensitiveForOAuthNames_AndIdempotent()
		{
			var set = new HashSet<string> { "xoauth2", "plain" };

			SaslMechanismPolicy.RestrictToOAuthFamily(set);
			SaslMechanismPolicy.RestrictToOAuthFamily(set);

			set.Should().BeEquivalentTo(new[] { "xoauth2" });
		}

		[Fact]
		public void RestrictToOAuthFamily_OnEmptySet_StaysEmpty()
		{
			var set = new HashSet<string>();

			SaslMechanismPolicy.RestrictToOAuthFamily(set);

			set.Should().BeEmpty();
		}

		[Fact]
		public void AfterRestriction_PasswordAuthenticationHasNoMechanismToAutoSelect()
		{
			// MailKit は AuthenticateAsync(user, password) で Rank() の結果を順に試し、機構が無ければ LOGIN へ落ちる。
			// OAuth2 系が自動選択に入らない（＝従来の「機構なし」と同じ挙動になる）ことを MailKit 自身の判定で固定する。
			// MailKit 更新で OAuth2 系が自動選択に加わった場合、ここで検知できる。
			var set = new HashSet<string>(ServerAdvertised);
			SaslMechanismPolicy.RestrictToOAuthFamily(set);

			Rank(set).Should().BeEmpty();
		}

		[Fact]
		public void ImapClient_AfterRestriction_KeepsXOAuth2ButNoPasswordMechanisms()
		{
			using var client = new ImapClient();
			foreach (var m in ServerAdvertised) client.AuthenticationMechanisms.Add(m);

			SaslMechanismPolicy.RestrictToOAuthFamily(client.AuthenticationMechanisms);

			client.AuthenticationMechanisms.Should().Contain("XOAUTH2");
			client.AuthenticationMechanisms.Should().NotContain(new[] { "PLAIN", "LOGIN", "NTLM", "GSSAPI", "CRAM-MD5", "SCRAM-SHA-256", "DIGEST-MD5" });
			Rank(client.AuthenticationMechanisms).Should().BeEmpty();
		}

		[Fact]
		public void Pop3Client_AfterRestriction_KeepsXOAuth2ButNoPasswordMechanisms()
		{
			using var client = new Pop3Client();
			foreach (var m in ServerAdvertised) client.AuthenticationMechanisms.Add(m);

			SaslMechanismPolicy.RestrictToOAuthFamily(client.AuthenticationMechanisms);

			client.AuthenticationMechanisms.Should().Contain("XOAUTH2");
			Rank(client.AuthenticationMechanisms).Should().BeEmpty();
		}
	}
}
