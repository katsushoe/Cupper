using Cupper.Data;
using Cupper.Mail.Models;

namespace Cupper.Mail.Services
{
	/// <summary>accounts テーブルのデータアクセス。</summary>
	public interface IDbAccountService
	{
		Task<long> InsertAsync(OpenedConnection conn, AccountDTO dto, CancellationToken cancellationToken = default);
		Task<AccountDTO?> GetByIdAsync(OpenedConnection conn, long id, CancellationToken cancellationToken = default);
		Task<List<AccountDTO>> GetAllAsync(OpenedConnection conn, CancellationToken cancellationToken = default);
		Task<bool> UpdateAsync(OpenedConnection conn, AccountDTO dto, CancellationToken cancellationToken = default);
		Task<bool> UpdateByIdAsync(OpenedConnection conn, long id, AccountDTO dto, CancellationToken cancellationToken = default);
		Task<bool> DeleteAsync(OpenedConnection conn, long id, CancellationToken cancellationToken = default);
		Task<AccountDTO?> GetByMailAddressAsync(OpenedConnection conn, string mailAddress, CancellationToken cancellationToken = default);
		Task<long> SaveAccountAsync(OpenedConnection conn, AccountDTO dto, CancellationToken cancellationToken = default);
	}
}
