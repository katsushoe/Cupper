using System;
using System.Collections.Generic;

namespace Cupper.Mail.Models
{
	/// <summary>
	/// 拡張属性（<c>mail_attributes</c>）の削除結果。
	///
	/// ビューの条件から参照されている属性の削除は「想定内の入力拒否」であり、例外ではなく値で返す。
	/// 例外にすると、拒否のたびに writer プロセッサ（<c>CupperTask.OnFailure</c>）が失敗カウントを加算し、
	/// スタックトレース付きの <c>CpLog.Err</c> が出て監視ノイズになる
	/// （`CODING_STANDARD.md`「例外を通常の制御フローに使わない」）。
	///
	/// 拒否の判定は writer へ投入する<b>前に</b>読み取り接続で行う。
	/// <c>DbMailAttributeService.DeleteAsync</c> 内の同じ検査は多層防御として残してあり、
	/// 事前チェックと削除実行の間に条件が追加された場合（競合）だけ例外になる。
	/// </summary>
	public sealed record MailAttributeDeleteResult
	{
		/// <summary>削除できたか。</summary>
		public bool Deleted { get; init; }

		/// <summary>削除を拒否した理由となる、条件から参照しているビュー名（拒否でなければ空）。</summary>
		public IReadOnlyList<string> ReferencingViewNames { get; init; } = Array.Empty<string>();

		/// <summary>ビューの条件から参照されているために拒否したか。</summary>
		public bool RejectedByReference => ReferencingViewNames.Count > 0;

		/// <summary>利用者へそのまま見せられる理由（成功時は null）。</summary>
		public string? Message { get; init; }

		public static MailAttributeDeleteResult Success() => new() { Deleted = true };

		/// <summary>ビュー条件からの参照による拒否。</summary>
		public static MailAttributeDeleteResult Rejected(IReadOnlyList<string> referencingViewNames)
		{
			var names = referencingViewNames ?? Array.Empty<string>();
			return new MailAttributeDeleteResult
			{
				Deleted = false,
				ReferencingViewNames = names,
				Message = BuildRejectionMessage(names),
			};
		}

		/// <summary>対象が見つからない等で削除に至らなかった場合。</summary>
		public static MailAttributeDeleteResult NotDeleted(long attributeId) => new()
		{
			Deleted = false,
			Message = $"削除に失敗しました (ID={attributeId})。",
		};

		/// <summary>
		/// 参照による拒否メッセージを組み立てる。
		/// <c>DbMailAttributeService.DeleteAsync</c> の多層防御例外も同じ文面を使い、
		/// 事前チェック経路と例外経路で利用者が見る文言がずれないようにする。
		/// </summary>
		public static string BuildRejectionMessage(IReadOnlyList<string> referencingViewNames)
			=> $"この属性はビューの条件から参照されているため削除できません（{string.Join("、", referencingViewNames ?? Array.Empty<string>())}）。"
			   + "先に該当ビューの条件を変更するか、ビューを削除してください。";
	}
}
