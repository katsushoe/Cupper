using Cupper.Data;

namespace Cupper.Mail.Services
{
	/// <summary>mail_fields テーブルのデータアクセス。</summary>
	public interface IDbMailFieldService
	{
		Task SaveFieldsAsync(OpenedConnection conn, long mailId, IReadOnlyDictionary<string, string> fields, CancellationToken cancellationToken = default);
		Task<Dictionary<string, string>> GetFieldsAsync(OpenedConnection conn, long mailId, CancellationToken cancellationToken = default);

		/// <summary>指定メールのフィールドを全削除する（下書きの全入れ替え・物理削除で使う）。戻り値＝削除行数。</summary>
		Task<int> DeleteByMailIdAsync(OpenedConnection conn, long mailId, CancellationToken cancellationToken = default);
	}
}
