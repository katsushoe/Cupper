namespace Cupper.Mail.Constants
{
	/// <summary>
	/// 評判データの更新（<see cref="Services.IDomainReputationService.UpdateAsync"/>）の結果種別。
	/// </summary>
	public enum EnumReputationUpdateStatus
	{
		/// <summary>更新を適用した（新しい評判データへ置き換えた）。</summary>
		Updated = 0,

		/// <summary>リモートに新しいバージョンが無く、更新不要だった。</summary>
		NoUpdate = 1,

		/// <summary>スキャナ未登録（OSS 単体構成）、または更新するデータを持たないスキャナのため、更新機能自体が利用できない。</summary>
		Unavailable = 2,

		/// <summary>更新に失敗した（通信・検証・展開など。既存のデータは維持される）。</summary>
		Failed = 3,
	}
}
