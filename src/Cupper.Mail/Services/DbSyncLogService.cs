using Cupper.Data;
using Cupper.Mail.Models;
using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Threading;
using System.Threading.Tasks;

namespace Cupper.Mail.Services
{
	/// <summary>受信サイクルの記録（sync_logs）を扱うサービス。</summary>
	public class DbSyncLogService : DbServiceBase, IDbSyncLogService
	{
		public DbSyncLogService(ConnectionProvider provider) : base(provider)
		{
		}

		/// <inheritdoc/>
		public async Task InsertAsync(OpenedConnection conn, SyncLogDTO dto, CancellationToken cancellationToken = default)
		{
			const string sql = @"
INSERT INTO sync_logs
    (""account_id"", ""account_type"", ""account_name"", ""started_at_tick"", ""finished_at_tick"", ""saved_count"", ""status"", ""message"")
VALUES
    (@account_id, @account_type, @account_name, @started_at_tick, @finished_at_tick, @saved_count, @status, @message);";

			await using var cmd = conn.CreateCommand();
			cmd.CommandText = sql;
			AddParameter(cmd, "@account_id", dto.AccountId);
			AddParameter(cmd, "@account_type", dto.AccountType ?? string.Empty);
			AddParameter(cmd, "@account_name", dto.AccountName ?? string.Empty);
			AddParameter(cmd, "@started_at_tick", dto.StartedAtTick);
			AddParameter(cmd, "@finished_at_tick", dto.FinishedAtTick);
			AddParameter(cmd, "@saved_count", dto.SavedCount);
			AddParameter(cmd, "@status", dto.Status ?? string.Empty);
			AddParameter(cmd, "@message", dto.Message ?? string.Empty);

			await cmd.ExecuteNonQueryAsync(cancellationToken);
		}

		/// <inheritdoc/>
		public async Task<List<SyncLogDTO>> GetRecentAsync(OpenedConnection conn, int limit = 100, CancellationToken cancellationToken = default)
		{
			const string sql = @"
SELECT ""ID"", ""account_id"", ""account_type"", ""account_name"",
       ""started_at_tick"", ""finished_at_tick"", ""saved_count"", ""status"", ""message""
FROM sync_logs
ORDER BY ""started_at_tick"" DESC
LIMIT @limit;";

			var list = new List<SyncLogDTO>();
			await using var cmd = conn.CreateCommand();
			cmd.CommandText = sql;
			AddParameter(cmd, "@limit", limit);

			await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
			while (await reader.ReadAsync(cancellationToken))
			{
				list.Add(new SyncLogDTO
				{
					ID             = reader.GetInt64(0),
					AccountId      = reader.GetInt64(1),
					AccountType    = reader.IsDBNull(2) ? string.Empty : reader.GetString(2),
					AccountName    = reader.IsDBNull(3) ? string.Empty : reader.GetString(3),
					StartedAtTick  = reader.GetInt64(4),
					FinishedAtTick = reader.GetInt64(5),
					SavedCount     = reader.GetInt32(6),
					Status         = reader.IsDBNull(7) ? string.Empty : reader.GetString(7),
					Message        = reader.IsDBNull(8) ? string.Empty : reader.GetString(8),
				});
			}
			return list;
		}

		private static void AddParameter(DbCommand cmd, string name, object? value)
		{
			var p = cmd.CreateParameter();
			p.ParameterName = name;
			p.Value = value ?? DBNull.Value;
			cmd.Parameters.Add(p);
		}
	}
}
