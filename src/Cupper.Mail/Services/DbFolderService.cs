using Cupper.Data;
using Cupper.Mail.Models;
using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Threading;
using System.Threading.Tasks;

namespace Cupper.Mail.Services
{
	/// <summary>folders テーブル（アカウントのフォルダ階層）を扱うサービス。手書きSQL。</summary>
	public class DbFolderService : DbServiceBase, IDbFolderService
	{
		public DbFolderService(ConnectionProvider provider) : base(provider)
		{
		}

		/// <inheritdoc/>
		public async Task<List<FolderDTO>> GetByAccountAsync(OpenedConnection conn, long accountId, CancellationToken cancellationToken = default)
		{
			const string sql = @"
SELECT ""ID"", ""account_id"", ""parent_id"", ""folder_type"", ""name"", ""sort_order"", ""is_system"", ""created_at""
FROM ""folders""
WHERE ""account_id"" = @account_id
ORDER BY ""parent_id"" ASC, ""sort_order"" ASC, ""ID"" ASC;";

			var list = new List<FolderDTO>();
			await using var cmd = conn.CreateCommand();
			cmd.CommandText = sql;
			AddParameter(cmd, "@account_id", accountId);

			await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
			while (await reader.ReadAsync(cancellationToken))
			{
				list.Add(new FolderDTO
				{
					ID            = reader.GetInt64(0),
					AccountId     = reader.GetInt64(1),
					ParentId      = reader.GetInt64(2),
					FolderType    = reader.IsDBNull(3) ? string.Empty : reader.GetString(3),
					Name          = reader.IsDBNull(4) ? string.Empty : reader.GetString(4),
					SortOrder     = reader.GetInt32(5),
					IsSystem      = Convert.ToInt32(reader.GetValue(6)) != 0,
					CreatedAtTick = reader.GetInt64(7),
				});
			}
			return list;
		}

		/// <inheritdoc/>
		public async Task EnsureSystemFoldersAsync(OpenedConnection conn, long accountId, CancellationToken cancellationToken = default)
		{
			foreach (var entry in FolderTemplate.SystemFolders)
			{
				if (await SystemFolderExistsAsync(conn, accountId, entry.FolderType, cancellationToken))
					continue;

				await InsertAsync(conn, new FolderDTO
				{
					AccountId     = accountId,
					ParentId      = 0,
					FolderType    = entry.FolderType,
					Name          = entry.DefaultName,
					SortOrder     = entry.SortOrder,
					IsSystem      = true,
					CreatedAtTick = DateTime.UtcNow.Ticks,
				}, cancellationToken);
			}
		}

		/// <summary>アカウント直下に同種別のシステムフォルダが既に存在するか。</summary>
		private async Task<bool> SystemFolderExistsAsync(OpenedConnection conn, long accountId, string folderType, CancellationToken cancellationToken)
		{
			const string sql = @"
SELECT 1 FROM ""folders""
WHERE ""account_id"" = @account_id AND ""folder_type"" = @folder_type AND ""parent_id"" = 0 AND ""is_system"" = 1
LIMIT 1;";
			await using var cmd = conn.CreateCommand();
			cmd.CommandText = sql;
			AddParameter(cmd, "@account_id", accountId);
			AddParameter(cmd, "@folder_type", folderType);
			var r = await cmd.ExecuteScalarAsync(cancellationToken);
			return r != null && r != DBNull.Value;
		}

		/// <inheritdoc/>
		public async Task<long> InsertAsync(OpenedConnection conn, FolderDTO dto, CancellationToken cancellationToken = default)
		{
			const string sql = @"
INSERT INTO ""folders""
    (""account_id"", ""parent_id"", ""folder_type"", ""name"", ""sort_order"", ""is_system"", ""created_at"")
VALUES
    (@account_id, @parent_id, @folder_type, @name, @sort_order, @is_system, @created_at);
SELECT last_insert_rowid();";

			await using var cmd = conn.CreateCommand();
			cmd.CommandText = sql;
			AddParameter(cmd, "@account_id", dto.AccountId);
			AddParameter(cmd, "@parent_id", dto.ParentId);
			AddParameter(cmd, "@folder_type", dto.FolderType);
			AddParameter(cmd, "@name", dto.Name);
			AddParameter(cmd, "@sort_order", dto.SortOrder);
			AddParameter(cmd, "@is_system", dto.IsSystem ? 1 : 0);
			AddParameter(cmd, "@created_at", dto.CreatedAtTick == 0 ? DateTime.UtcNow.Ticks : dto.CreatedAtTick);

			var result = await cmd.ExecuteScalarAsync(cancellationToken);
			return Convert.ToInt64(result);
		}

		/// <inheritdoc/>
		public async Task<long?> GetAccountIdAsync(OpenedConnection conn, long folderId, CancellationToken cancellationToken = default)
		{
			const string sql = @"SELECT ""account_id"" FROM ""folders"" WHERE ""ID"" = @folder_id LIMIT 1;";
			await using var cmd = conn.CreateCommand();
			cmd.CommandText = sql;
			AddParameter(cmd, "@folder_id", folderId);
			var r = await cmd.ExecuteScalarAsync(cancellationToken);
			if (r == null || r is DBNull) return null;
			return Convert.ToInt64(r);
		}

		/// <inheritdoc/>
		public async Task<bool> HasChildrenAsync(OpenedConnection conn, long folderId, CancellationToken cancellationToken = default)
		{
			const string sql = @"SELECT 1 FROM ""folders"" WHERE ""parent_id"" = @folder_id LIMIT 1;";
			await using var cmd = conn.CreateCommand();
			cmd.CommandText = sql;
			AddParameter(cmd, "@folder_id", folderId);
			var r = await cmd.ExecuteScalarAsync(cancellationToken);
			return r != null && r != DBNull.Value;
		}

		/// <inheritdoc/>
		public async Task<bool> IsSystemAsync(OpenedConnection conn, long folderId, CancellationToken cancellationToken = default)
		{
			const string sql = @"SELECT ""is_system"" FROM ""folders"" WHERE ""ID"" = @folder_id LIMIT 1;";
			await using var cmd = conn.CreateCommand();
			cmd.CommandText = sql;
			AddParameter(cmd, "@folder_id", folderId);
			var r = await cmd.ExecuteScalarAsync(cancellationToken);
			return r != null && r is not DBNull && Convert.ToInt32(r) != 0;
		}

		/// <inheritdoc/>
		public async Task<bool> DeleteViewFolderAsync(OpenedConnection conn, long folderId, CancellationToken cancellationToken = default)
		{
			const string sql = @"
DELETE FROM ""folders""
WHERE ""ID"" = @folder_id AND ""folder_type"" = @folder_type AND ""is_system"" = 0;";
			await using var cmd = conn.CreateCommand();
			cmd.CommandText = sql;
			AddParameter(cmd, "@folder_id", folderId);
			AddParameter(cmd, "@folder_type", Constants.FolderTypeNames.View);
			return await cmd.ExecuteNonQueryAsync(cancellationToken) > 0;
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
