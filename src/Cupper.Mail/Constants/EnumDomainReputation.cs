namespace Cupper.Mail.Constants
{
	/// <summary>
	/// ドメインの評判（評判スキャナの判定）。
	/// </summary>
	public enum EnumDomainReputation
	{
		/// <summary>不明（報告なし、または未確認。安全という意味ではない）。</summary>
		Unknown = 0,

		/// <summary>安全。</summary>
		Safe = 1,

		/// <summary>要注意。</summary>
		Suspicious = 2,

		/// <summary>危険。</summary>
		Malicious = 3,
	}
}
