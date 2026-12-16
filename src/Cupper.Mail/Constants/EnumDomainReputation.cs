namespace Cupper.Mail.Constants
{
	/// <summary>
	/// ドメインの評判（reputation.db に基づく）。
	/// </summary>
	public enum EnumDomainReputation
	{
		/// <summary>不明（domains.db に登録なし、またはDB未取得）。</summary>
		Unknown = 0,

		/// <summary>安全。</summary>
		Safe = 1,

		/// <summary>要注意。</summary>
		Suspicious = 2,

		/// <summary>危険。</summary>
		Malicious = 3,
	}
}
