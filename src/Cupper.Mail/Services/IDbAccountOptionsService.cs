using Cupper.Data;
using Cupper.Mail.Models;

namespace Cupper.Mail.Services
{
	/// <summary>account_options テーブルのデータアクセス。</summary>
	public interface IDbAccountOptionsService
	{
		Task<long> InsertAsync(OpenedConnection conn, AccountOptionsDTO dto, CancellationToken cancellationToken = default);
		Task<AccountOptionsDTO?> GetByIdAsync(OpenedConnection conn, long id, CancellationToken cancellationToken = default);
		Task<AccountOptionsDTO?> GetByAccountIdAsync(OpenedConnection conn, long accountId, CancellationToken cancellationToken = default);
		Task<List<AccountOptionsDTO>> GetAllAsync(OpenedConnection conn, CancellationToken cancellationToken = default);
		Task<bool> UpdateAsync(OpenedConnection conn, AccountOptionsDTO dto, CancellationToken cancellationToken = default);
		Task<bool> UpdateByIdAsync(OpenedConnection conn, long id, AccountOptionsDTO dto, CancellationToken cancellationToken = default);
		Task<bool> DeleteAsync(OpenedConnection conn, long id, CancellationToken cancellationToken = default);
		Task<bool> DeleteByAccountIdAsync(OpenedConnection conn, long accountId, CancellationToken cancellationToken = default);
		Task<long> SaveAsync(OpenedConnection conn, AccountOptionsDTO dto, CancellationToken cancellationToken = default);
	}
}
