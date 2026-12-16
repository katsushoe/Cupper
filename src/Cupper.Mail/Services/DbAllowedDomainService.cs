using Cupper.Data;
using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Threading;
using System.Threading.Tasks;

namespace Cupper.Mail.Services
{
	/// <summary>
	/// 外部コンテンツ（画像等）の読み込みをユーザーが許可したドメインを管理する。
	/// グローバル共通（全アカウント共通）の許可リスト allowed_domains を扱う。
	/// </summary>
	public class DbAllowedDomainService : DbServiceBase, IDbAllowedDomainService
	{
		public DbAllowedDomainService(ConnectionProvider provider) : base(provider)
		{
		}

		/// <summary>指定ドメインが許可済みかを返す。</summary>
		public async Task<bool> IsAllowedAsync(OpenedConnection conn, string domain, CancellationToken cancellationToken = default)
		{
			if (string.IsNullOrWhiteSpace(domain)) return false;

			const string sql = @"SELECT 1 FROM allowed_domains WHERE ""domain"" = @domain LIMIT 1;";

			await using var cmd = conn.CreateCommand();
			cmd.CommandText = sql;
			AddParameter(cmd, "@domain", domain.ToLowerInvariant());

			var result = await cmd.ExecuteScalarAsync(cancellationToken);
			return result != null && result != DBNull.Value;
		}

		/// <summary>ドメインを許可リストに追加する（既存なら無視）。</summary>
		public async Task AddAsync(OpenedConnection conn, string domain, CancellationToken cancellationToken = default)
		{
			if (string.IsNullOrWhiteSpace(domain)) return;

			const string sql = @"
INSERT INTO allowed_domains (""domain"", ""allowed_at"")
VALUES (@domain, @allowed_at)
ON CONFLICT(""domain"") DO NOTHING;";

			await using var cmd = conn.CreateCommand();
			cmd.CommandText = sql;
			AddParameter(cmd, "@domain", domain.ToLowerInvariant());
			AddParameter(cmd, "@allowed_at", DateTime.UtcNow.Ticks);

			await cmd.ExecuteNonQueryAsync(cancellationToken);
		}

		/// <summary>許可済みドメインの一覧を返す。</summary>
		public async Task<HashSet<string>> GetAllAsync(OpenedConnection conn, CancellationToken cancellationToken = default)
		{
			const string sql = @"SELECT ""domain"" FROM allowed_domains;";

			var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

			await using var cmd = conn.CreateCommand();
			cmd.CommandText = sql;

			await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
			while (await reader.ReadAsync(cancellationToken))
			{
				if (!reader.IsDBNull(0)) set.Add(reader.GetString(0));
			}

			return set;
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
