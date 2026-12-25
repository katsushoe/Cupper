using System;
using System.Collections.Generic;

namespace Cupper.Mail.Services
{
	/// <summary>
	/// IMAP／POP3 の認証前に、MailKit の SASL 機構の候補（<c>AuthenticationMechanisms</c>）を絞り込む方針。
	///
	/// 従来は <c>Clear()</c> で全機構を捨てていた。これは「一部サーバーが SASL AUTHENTICATE で予期せず切断する」
	/// 問題へ、パスワード認証を基本の LOGIN（IMAP の LOGIN コマンド／POP3 の USER/PASS）へ固定して対処するもので、
	/// 判断自体は妥当。ただし <c>Clear()</c> は XOAUTH2／OAUTHBEARER も一緒に捨て、OAuth2 を使う余地を塞いでいた。
	///
	/// 方針：<b>パスワード認証に使われ得る機構（SCRAM／NTLM／DIGEST-MD5／CRAM-MD5／PLAIN／LOGIN／GSSAPI 等）はすべて除き、
	/// OAuth2 系（XOAUTH2／OAUTHBEARER）だけを残す</b>。
	/// MailKit の自動選択（<c>SaslMechanism.Rank</c>）の対象にはパスワード用の機構しか含まれず、OAuth2 系は含まれない。
	/// したがって、パスワード認証は従来どおり「機構なし → LOGIN へフォールバック」になり、既存アカウントの挙動は変わらない。
	/// PLAIN／LOGIN を残すと AUTHENTICATE PLAIN 等が使われて通信が変わるため、残さない。
	/// OAuth2 自体（トークン取得・保管・認証の実行）は本クラスの対象外。
	/// </summary>
	internal static class SaslMechanismPolicy
	{
		private static readonly string[] OAuthFamily = { "XOAUTH2", "OAUTHBEARER" };

		/// <summary>候補からパスワード系の機構を除き、OAuth2 系だけを残す。</summary>
		public static void RestrictToOAuthFamily(ISet<string> mechanisms)
		{
			if (mechanisms == null) throw new ArgumentNullException(nameof(mechanisms));

			var remove = new List<string>();
			foreach (var m in mechanisms)
			{
				if (Array.IndexOf(OAuthFamily, m.ToUpperInvariant()) < 0)
					remove.Add(m);
			}
			foreach (var m in remove)
				mechanisms.Remove(m);
		}
	}
}
