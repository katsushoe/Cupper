using Cupper.Mail.Constants;

namespace Cupper.Mail.Models
{
	/// <summary>
	/// 1ドメインに対する外部コンテンツ読み込みポリシー。
	/// HTMLメール表示時に WebView へ渡し、ブロックバーの表示制御に使う。
	/// </summary>
	public record DomainPolicyDTO
	{
		/// <summary>対象ドメイン（ホスト名）。</summary>
		public string Domain { get; set; } = string.Empty;

		/// <summary>ユーザーが許可済みか（allowed_domains に登録あり）。</summary>
		public bool Allowed { get; set; }

		/// <summary>評判（reputation.db 由来）。</summary>
		public EnumDomainReputation Reputation { get; set; } = EnumDomainReputation.Unknown;

		/// <summary>評判スコア（reputation.db 由来。未登録時は 0）。</summary>
		public int Score { get; set; }
	}
}
