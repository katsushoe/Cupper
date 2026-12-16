using System.Data.Common;
using Cupper.Data;
using Cupper.Mail.Constants;
using Cupper.Mail.Models;

namespace Cupper.Mail.Services
{
	/// <summary>folder_rules テーブル（ビューフォルダの絞り込み条件）を扱うサービス。手書きSQL。</summary>
	public class DbFolderRuleService : DbServiceBase, IDbFolderRuleService
	{
		public DbFolderRuleService(ConnectionProvider provider) : base(provider)
		{
		}

		/// <inheritdoc/>
		public async Task<List<FolderRuleDTO>> GetByFolderAsync(OpenedConnection conn, long folderId, CancellationToken cancellationToken = default)
		{
			const string sql = @"
SELECT ""ID"", ""folder_id"", ""field"", ""operator"", ""value"", ""conj"", ""sort_order""
FROM ""folder_rules""
WHERE ""folder_id"" = @folder_id
ORDER BY ""sort_order"" ASC, ""ID"" ASC;";

			var list = new List<FolderRuleDTO>();
			await using var cmd = conn.CreateCommand();
			cmd.CommandText = sql;
			AddParameter(cmd, "@folder_id", folderId);

			await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
			while (await reader.ReadAsync(cancellationToken))
			{
				list.Add(new FolderRuleDTO
				{
					ID        = reader.GetInt64(0),
					FolderId  = reader.GetInt64(1),
					Field     = reader.IsDBNull(2) ? string.Empty : reader.GetString(2),
					Operator  = reader.IsDBNull(3) ? RuleOperatorNames.Equal : reader.GetString(3),
					Value     = reader.IsDBNull(4) ? string.Empty : reader.GetString(4),
					Conj      = reader.IsDBNull(5) ? RuleConjNames.And : reader.GetString(5),
					SortOrder = reader.GetInt32(6),
				});
			}
			return list;
		}

		/// <inheritdoc/>
		public async Task<long> InsertAsync(OpenedConnection conn, FolderRuleDTO dto, CancellationToken cancellationToken = default)
		{
			const string sql = @"
INSERT INTO ""folder_rules""
    (""folder_id"", ""field"", ""operator"", ""value"", ""conj"", ""sort_order"")
VALUES
    (@folder_id, @field, @operator, @value, @conj, @sort_order);
SELECT last_insert_rowid();";

			await using var cmd = conn.CreateCommand();
			cmd.CommandText = sql;
			AddParameter(cmd, "@folder_id", dto.FolderId);
			AddParameter(cmd, "@field", dto.Field);
			AddParameter(cmd, "@operator", dto.Operator);
			AddParameter(cmd, "@value", dto.Value);
			AddParameter(cmd, "@conj", RuleConjNames.Normalize(dto.Conj));
			AddParameter(cmd, "@sort_order", dto.SortOrder);

			var result = await cmd.ExecuteScalarAsync(cancellationToken);
			return Convert.ToInt64(result);
		}

		/// <inheritdoc/>
		public async Task ReplaceForFolderAsync(OpenedConnection conn, long folderId, IReadOnlyList<FolderRuleDTO> rules, CancellationToken cancellationToken = default)
		{
			await DeleteByFolderAsync(conn, folderId, cancellationToken);

			for (int i = 0; i < rules.Count; i++)
			{
				// 先頭ルールの conj は「直前ルールとの結合」を持たない。ここへ OR が保存されると、
				// 祖先ビューの条件と連結したときに (祖先) OR (自身) となり、
				// 「祖先条件を AND 合成」（COMMANDS.md）に反する式になるため AND へ落とす。
				var conj = i == 0 ? RuleConjNames.And : RuleConjNames.Normalize(rules[i].Conj);
				var r = rules[i] with { FolderId = folderId, SortOrder = i, Conj = conj };
				await InsertAsync(conn, r, cancellationToken);
			}
		}

		/// <inheritdoc/>
		public async Task DeleteByFolderAsync(OpenedConnection conn, long folderId, CancellationToken cancellationToken = default)
		{
			const string sql = @"DELETE FROM ""folder_rules"" WHERE ""folder_id"" = @folder_id;";
			await using var cmd = conn.CreateCommand();
			cmd.CommandText = sql;
			AddParameter(cmd, "@folder_id", folderId);
			await cmd.ExecuteNonQueryAsync(cancellationToken);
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
