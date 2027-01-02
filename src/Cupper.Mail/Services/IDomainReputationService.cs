using Cupper.Mail.Models;

namespace Cupper.Mail.Services
{
	/// <summary>
	/// ドメイン/URL 評判スキャンの契約（プラグイン IF）。
	/// OSS はこの IF と Null 実装（<see cref="NullDomainReputationService"/>）のみを持ち、
	/// 実スキャナ（リンク先を公式サーバーで照合する）は Pro（CupperStorm）が実装して
	/// 自プロセスのコンポジションルートで注入する。
	///
	/// 実装者への契約条件:
	/// ・<see cref="EvaluateAsync"/> はキャンセルを除き例外を投げないこと。
	/// 　通信の失敗・時間切れ・無効のときも、確認できないドメインは Unknown へフォールバックして返す（フェイルセーフ）。
	/// ・<see cref="UpdateAsync"/> は失敗時に既存の評判データを破損・削除しないこと（結果は戻り値で返す）。
	/// 　更新するデータを持たない実装は Unavailable と案内を返す。
	/// ・複数スレッドから同時に呼ばれても安全であること。
	/// </summary>
	public interface IDomainReputationService
	{
		/// <summary>評判スキャンが利用可能か（スキャナ登録済みで、有効になっている）。</summary>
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
		/// 評判データを更新する（`cupper reputation update` の実体）。
		/// リモートが新しい場合のみ適用し、失敗時は既存のデータを維持する。
		/// </summary>
		Task<ReputationUpdateResult> UpdateAsync(CancellationToken cancellationToken = default);
	}
}
