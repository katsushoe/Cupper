using Cupper.Data;

namespace Cupper.Mail.Services
{
	/// <summary>allowed_domains テーブルのデータアクセス。</summary>
	public interface IDbAllowedDomainService
	{
		Task<bool> IsAllowedAsync(OpenedConnection conn, string domain, CancellationToken cancellationToken = default);
		Task AddAsync(OpenedConnection conn, string domain, CancellationToken cancellationToken = default);
		Task<HashSet<string>> GetAllAsync(OpenedConnection conn, CancellationToken cancellationToken = default);
	}
}
