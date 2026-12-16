using Cupper.Mail.Models;

namespace Cupper.Mail.Services
{
	/// <summary>
	/// ドメイン/URL 評判スキャンの契約（プラグイン IF）。
	/// OSS はこの IF と Null 実装（<see cref="NullDomainReputationService"/>）のみを持ち、
	/// 実スキャナ（評判DBの配布・展開・参照）は Pro（CupperStorm）が実装して
	/// 自プロセスのコンポジションルートで注入する。
	///
	/// 実装者への契約条件:
	/// ・<see cref="EvaluateAsync"/> はキャンセルを除き例外を投げないこと。
	/// 　評判DBが無い/読めない/置換中でも、全ドメイン Unknown へフォールバックして返す（フェイルセーフ）。
	/// ・<see cref="UpdateAsync"/> は失敗時に既存の評判DBを破損・削除しないこと（結果は戻り値で返す）。
	/// ・複数スレッドから同時に呼ばれても安全であること。
	/// </summary>
	public interface IDomainReputationService
	{
		/// <summary>評判スキャンが利用可能か（スキャナ登録済みかつ評判DBが参照可能）。</summary>
		bool IsAvailable { get; }

		/// <summary>
		/// 指定したドメイン群・URL群をまとめて評価し、ドメイン(小文字)→ポリシーを返す。
		/// Allowed（ユーザー許可）は呼び出し側で設定する。
		/// </summary>
		Task<Dictionary<string, DomainPolicyDTO>> EvaluateAsync(
			IReadOnlyCollection<string> domains,
			IReadOnlyCollection<string>? urls,
			CancellationToken cancellationToken = default);

		/// <summary>
		/// 評判DBを配布元から更新する（`cupper reputation update` の実体）。
		/// リモートが新しい場合のみ適用し、失敗時は既存DBを維持する。
		/// </summary>
		Task<ReputationUpdateResult> UpdateAsync(CancellationToken cancellationToken = default);
	}
}
