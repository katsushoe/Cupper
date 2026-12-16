using System;
using System.Collections.Generic;

namespace Cupper.Mail.Models
{
	/// <summary>
	/// 拡張属性（<c>mail_attributes</c>）の定義編集をまとめたもの。削除 → 更新 → 追加 の順に適用する。
	///
	/// 1件ずつ writer コマンドを流すと 1件＝1トランザクションになり、途中失敗で部分適用が残る。
	/// 定義削除は付与値（<c>mail_attribute_values</c>）を道連れにするため、部分適用はデータ損失を含み得る。
	/// このまとまりを 1 トランザクションで適用するのが <c>ApplyMailAttributeBatchCommand</c> の役割である。
	/// </summary>
	/// <param name="DeleteIds">削除する属性の ID。</param>
	/// <param name="Updates">更新する属性の定義（<see cref="MailAttributeDTO.ID"/> で対象を指す）。</param>
	/// <param name="Inserts">追加する属性の定義。</param>
	public sealed record MailAttributeBatch(
		IReadOnlyList<long> DeleteIds,
		IReadOnlyList<MailAttributeDTO> Updates,
		IReadOnlyList<MailAttributeDTO> Inserts)
	{
		/// <summary>何も編集しないバッチ。</summary>
		public static MailAttributeBatch Empty { get; } = new(
			Array.Empty<long>(), Array.Empty<MailAttributeDTO>(), Array.Empty<MailAttributeDTO>());

		/// <summary>3要素とも空か（＝適用しても DB は変わらない）。</summary>
		public bool IsEmpty =>
			(DeleteIds?.Count ?? 0) == 0 && (Updates?.Count ?? 0) == 0 && (Inserts?.Count ?? 0) == 0;
	}

	/// <summary>
	/// <see cref="MailAttributeBatch"/> をまとめて反映した結果。
	///
	/// <see cref="Applied"/> が false のときは DB が<b>一切変わっていない</b>（ロールバック済み）。
	/// 「一部だけ通った」状態は返らないため、呼び出し側は成功か未反映かの2値だけを扱えばよい。
	/// </summary>
	public sealed record MailAttributeBatchResult(
		bool Applied,
		IReadOnlyList<long> RejectedDeleteIds,
		string? Message,
		IReadOnlyList<long> InsertedIds)
	{
		/// <summary>ビューの条件から参照されているために拒否したか。</summary>
		public bool RejectedByReference => RejectedDeleteIds.Count > 0;

		/// <summary>全件を反映して commit した。<paramref name="insertedIds"/> は <c>Inserts</c> と同じ並び。</summary>
		public static MailAttributeBatchResult Success(IReadOnlyList<long> insertedIds) => new(
			Applied: true,
			RejectedDeleteIds: Array.Empty<long>(),
			Message: null,
			InsertedIds: insertedIds ?? Array.Empty<long>());

		/// <summary>
		/// ビュー条件からの参照による拒否（何も書かずにロールバック済み）。
		/// </summary>
		/// <param name="rejectedDeleteIds">削除できなかった属性の ID。</param>
		/// <param name="referencingViewNames">それらを参照しているビュー名（重複除去済み）。</param>
		public static MailAttributeBatchResult Rejected(
			IReadOnlyList<long> rejectedDeleteIds, IReadOnlyList<string> referencingViewNames)
		{
			var ids = rejectedDeleteIds ?? Array.Empty<long>();
			return new MailAttributeBatchResult(
				Applied: false,
				RejectedDeleteIds: ids,
				Message: BuildRejectionMessage(ids, referencingViewNames),
				InsertedIds: Array.Empty<long>());
		}

		/// <summary>
		/// 拒否メッセージを組み立てる。
		/// 拒否が1件のときは <see cref="MailAttributeDeleteResult.BuildRejectionMessage"/> と<b>同一の文面</b>にして、
		/// 1件削除の経路（<c>TryDeleteMailAttributeAsync</c>）と利用者が見る文言がずれないようにする。
		/// 複数件のときは「この属性は」が実態と合わないため、件数を出す文面へ切り替える。
		/// </summary>
		public static string BuildRejectionMessage(
			IReadOnlyList<long> rejectedDeleteIds, IReadOnlyList<string> referencingViewNames)
		{
			var ids = rejectedDeleteIds ?? Array.Empty<long>();
			var names = referencingViewNames ?? Array.Empty<string>();

			if (ids.Count <= 1)
				return MailAttributeDeleteResult.BuildRejectionMessage(names);

			return $"{ids.Count} 件の属性がビューの条件から参照されているため削除できません（{string.Join("、", names)}）。"
			       + "先に該当ビューの条件を変更するか、ビューを削除してください。";
		}
	}
}
