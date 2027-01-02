using Cupper.Mail.Constants;

namespace Cupper.Mail.Models
{
	/// <summary>
	/// 評判データの更新（<see cref="Services.IDomainReputationService.UpdateAsync"/>）の結果。
	/// </summary>
	public sealed record ReputationUpdateResult
	{
		/// <summary>結果種別。</summary>
		public EnumReputationUpdateStatus Status { get; init; }

		/// <summary>ユーザー向けメッセージ（成功理由・失敗理由・案内）。</summary>
		public string Message { get; init; } = string.Empty;

		/// <summary>適用後の評判データのバージョン（実装が保持しない場合は null）。</summary>
		public long? DbVersion { get; init; }
	}
}
