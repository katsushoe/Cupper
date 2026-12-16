using Cupper.Data;
using Cupper.Mail.Models;

namespace Cupper.Mail.Services
{
	/// <summary>
	/// 拡張属性の定義（<c>mail_attributes</c>）と、メールごとの値（<c>mail_attribute_values</c>）を扱うサービス。
	/// </summary>
	public interface IDbMailAttributeService
	{
		// --- 定義（mail_attributes） ---

		/// <summary>全属性定義を <c>sort_order</c> 順で返す。</summary>
		Task<List<MailAttributeDTO>> GetAllAsync(OpenedConnection conn, CancellationToken cancellationToken = default);

		/// <summary>属性定義1件を挿入する。戻り値＝新規ID。</summary>
		Task<long> InsertAsync(OpenedConnection conn, MailAttributeDTO dto, CancellationToken cancellationToken = default);

		/// <summary>属性定義1件を更新する（name/type/options/sort_order）。</summary>
		Task<bool> UpdateAsync(OpenedConnection conn, MailAttributeDTO dto, CancellationToken cancellationToken = default);

		/// <summary>
		/// 属性定義を削除する（その属性の全メール値も連動削除）。
		/// ビューの条件（<c>folder_rules.field = 'attr:&lt;id&gt;'</c>）から参照されている場合は削除せず
		/// <see cref="InvalidOperationException"/> を投げる（参照整合性。残存条件によるビューの破損を防ぐ）。
		/// </summary>
		/// <exception cref="InvalidOperationException">参照しているビューが存在する場合。</exception>
		Task<bool> DeleteAsync(OpenedConnection conn, long attributeId, CancellationToken cancellationToken = default);

		/// <summary>attribute_id → 型名 のマップ（ビューフォルダ条件クエリ生成で型判定に使う）。</summary>
		Task<Dictionary<long, string>> GetTypeMapAsync(OpenedConnection conn, CancellationToken cancellationToken = default);

		// --- 値（mail_attribute_values） ---

		/// <summary>指定メールに付与された属性値の一覧を返す。</summary>
		Task<List<MailAttributeValueDTO>> GetValuesByMailAsync(OpenedConnection conn, long mailId, CancellationToken cancellationToken = default);

		/// <summary>
		/// メールの属性値を設定する（UPSERT）。<paramref name="value"/> が空なら値を削除する
		/// （＝「未設定」に戻す。is_empty 条件に合致するようにするため）。
		/// </summary>
		Task SetValueAsync(OpenedConnection conn, long mailId, long attributeId, string value, CancellationToken cancellationToken = default);

		/// <summary>
		/// 指定属性を条件（<c>folder_rules.field</c> が <c>attr:&lt;id&gt;</c>）で参照しているフォルダ名を返す。
		/// 参照が無ければ空リスト。読み取りのみ。
		/// 削除の可否を writer へ投入する前に判定するために使う
		/// （想定内の拒否を例外で表現しないため。<see cref="Models.MailAttributeDeleteResult"/>）。
		/// </summary>
		Task<List<string>> GetReferencingViewNamesAsync(OpenedConnection conn, long attributeId, CancellationToken cancellationToken = default);

		/// <summary>指定メールの全属性値を削除する（メール完全削除時など）。</summary>
		Task DeleteByMailAsync(OpenedConnection conn, long mailId, CancellationToken cancellationToken = default);
	}
}
