using Cupper.Data;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Cupper.Mail.Services
{
	/// <summary>
	/// mail_fields テーブル（ヘッダ由来プロパティ name→value）のアクセス。
	/// </summary>
	public class DbMailFieldService : DbServiceBase, IDbMailFieldService
	{
		public DbMailFieldService(ConnectionProvider provider) : base(provider)
		{
		}

		/// <summary>
		/// 指定メールのフィールド群を保存する（同名は上書き）。
		/// </summary>
		public async Task SaveFieldsAsync(OpenedConnection conn, long mailId, IReadOnlyDictionary<string, string> fields, CancellationToken cancellationToken = default)
		{
			if (fields == null || fields.Count == 0) return;

			const string sql = @"
INSERT OR REPLACE INTO mail_fields (""mail_id"", ""name"", ""value"")
VALUES (@mail_id, @name, @value);";

			foreach (var kv in fields)
			{
				if (string.IsNullOrEmpty(kv.Key)) continue;

				await using var cmd = conn.CreateCommand();
				cmd.CommandText = sql;
				AddParameter(cmd, "@mail_id", mailId);
				AddParameter(cmd, "@name", kv.Key);
				AddParameter(cmd, "@value", kv.Value ?? string.Empty);
				await cmd.ExecuteNonQueryAsync(cancellationToken);
			}
		}

		/// <summary>
		/// 指定メールのフィールド群を取得する。
		/// </summary>
		public async Task<Dictionary<string, string>> GetFieldsAsync(OpenedConnection conn, long mailId, CancellationToken cancellationToken = default)
		{
			const string sql = @"SELECT ""name"", ""value"" FROM mail_fields WHERE ""mail_id"" = @mail_id;";

			var dict = new Dictionary<string, string>();

			await using var cmd = conn.CreateCommand();
			cmd.CommandText = sql;
			AddParameter(cmd, "@mail_id", mailId);

			await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
			while (await reader.ReadAsync(cancellationToken))
			{
				dict[reader.GetString(0)] = reader.IsDBNull(1) ? string.Empty : reader.GetString(1);
			}

			return dict;
		}

		/// <summary>
		/// 指定メールのフィールドを全削除する（下書きの全入れ替え・物理削除で使う）。
		/// </summary>
		public async Task<int> DeleteByMailIdAsync(OpenedConnection conn, long mailId, CancellationToken cancellationToken = default)
		{
			const string sql = @"DELETE FROM mail_fields WHERE ""mail_id"" = @mail_id;";

			await using var cmd = conn.CreateCommand();
			cmd.CommandText = sql;
			AddParameter(cmd, "@mail_id", mailId);
			return await cmd.ExecuteNonQueryAsync(cancellationToken);
		}

		private static void AddParameter(System.Data.Common.DbCommand cmd, string name, object? value)
		{
			var p = cmd.CreateParameter();
			p.ParameterName = name;
			p.Value = value ?? DBNull.Value;
			cmd.Parameters.Add(p);
		}
	}
}
