using Cupper.Data;
using Cupper.Mail.Models;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Cupper.Mail.Services
{
	/// <summary>受信サイクルの記録（sync_logs）の保存・取得。</summary>
	public interface IDbSyncLogService
	{
		/// <summary>受信サイクル1件を記録する。</summary>
		Task InsertAsync(OpenedConnection conn, SyncLogDTO dto, CancellationToken cancellationToken = default);

		/// <summary>新しい順に最大 limit 件の受信記録を返す。</summary>
		Task<List<SyncLogDTO>> GetRecentAsync(OpenedConnection conn, int limit = 100, CancellationToken cancellationToken = default);
	}
}
