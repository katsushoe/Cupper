using Cupper.Data;
using Cupper.Mail.Models;
using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Threading;
using System.Threading.Tasks;

namespace Cupper.Mail.Services
{
	public class DbAccountOptionsService : DbServiceBase, IDbAccountOptionsService
	{
		public DbAccountOptionsService(ConnectionProvider provider) : base(provider)
		{
		}

		public async Task<long> InsertAsync(
			OpenedConnection conn,
			AccountOptionsDTO dto,
			CancellationToken cancellationToken = default)
		{
			const string sql = @"
INSERT INTO account_options
(
    account_id,
    saving_option,
    mail_saving_days,
    mail_saving_mails,
    mail_format,
    signature,
    view_format,
    detail_header_fields,
    list_columns,
    junk_retention_days
)
VALUES
(
    @account_id,
    @saving_option,
    @mail_saving_days,
    @mail_saving_mails,
    @mail_format,
    @signature,
    @view_format,
    @detail_header_fields,
    @list_columns,
    @junk_retention_days
);
SELECT last_insert_rowid();";

			await using var cmd = conn.CreateCommand();
			cmd.CommandText = sql;

			AddCommonParameters(cmd, dto);

			var result = await cmd.ExecuteScalarAsync(cancellationToken);
			return Convert.ToInt64(result);
		}

		public async Task<AccountOptionsDTO?> GetByIdAsync(
			OpenedConnection conn,
			long id,
			CancellationToken cancellationToken = default)
		{
			const string sql = @"
SELECT
    ID,
    account_id,
    saving_option,
    mail_saving_days,
    mail_saving_mails,
    mail_format,
    signature,
    view_format,
    detail_header_fields,
    list_columns,
    junk_retention_days
FROM account_options
WHERE ID = @id;";

			await using var cmd = conn.CreateCommand();
			cmd.CommandText = sql;

			AddParameter(cmd, "@id", id);

			await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);

			if (!await reader.ReadAsync(cancellationToken))
			{
				return null;
			}

			return Map(reader);
		}

		public async Task<AccountOptionsDTO?> GetByAccountIdAsync(
			OpenedConnection conn,
			long accountId,
			CancellationToken cancellationToken = default)
		{
			const string sql = @"
SELECT
    ID,
    account_id,
    saving_option,
    mail_saving_days,
    mail_saving_mails,
    mail_format,
    signature,
    view_format,
    detail_header_fields,
    list_columns,
    junk_retention_days
FROM account_options
WHERE account_id = @account_id;";

			await using var cmd = conn.CreateCommand();
			cmd.CommandText = sql;

			AddParameter(cmd, "@account_id", accountId);

			await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);

			if (!await reader.ReadAsync(cancellationToken))
			{
				return null;
			}

			return Map(reader);
		}

		public async Task<List<AccountOptionsDTO>> GetAllAsync(
			OpenedConnection conn,
			CancellationToken cancellationToken = default)
		{
			const string sql = @"
SELECT
    ID,
    account_id,
    saving_option,
    mail_saving_days,
    mail_saving_mails,
    mail_format,
    signature,
    view_format,
    detail_header_fields,
    list_columns,
    junk_retention_days
FROM account_options
ORDER BY ID;";

			var list = new List<AccountOptionsDTO>();

			await using var cmd = conn.CreateCommand();
			cmd.CommandText = sql;

			await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);

			while (await reader.ReadAsync(cancellationToken))
			{
				list.Add(Map(reader));
			}

			return list;
		}

		public async Task<bool> UpdateAsync(
			OpenedConnection conn,
			AccountOptionsDTO dto,
			CancellationToken cancellationToken = default)
		{
			return await UpdateByIdAsync(conn, dto.ID, dto, cancellationToken);
		}

		public async Task<bool> UpdateByIdAsync(
			OpenedConnection conn,
			long id,
			AccountOptionsDTO dto,
			CancellationToken cancellationToken = default)
		{
			const string sql = @"
UPDATE account_options
SET
    account_id = @account_id,
    saving_option = @saving_option,
    mail_saving_days = @mail_saving_days,
    mail_saving_mails = @mail_saving_mails,
    mail_format = @mail_format,
    signature = @signature,
    view_format = @view_format,
    detail_header_fields = @detail_header_fields,
    list_columns = @list_columns,
    junk_retention_days = @junk_retention_days
WHERE ID = @id;";

			await using var cmd = conn.CreateCommand();
			cmd.CommandText = sql;

			AddParameter(cmd, "@id", id);
			AddCommonParameters(cmd, dto);

			var affected = await cmd.ExecuteNonQueryAsync(cancellationToken);
			return affected > 0;
		}

		public async Task<bool> DeleteAsync(
			OpenedConnection conn,
			long id,
			CancellationToken cancellationToken = default)
		{
			const string sql = @"
DELETE FROM account_options
WHERE ID = @id;";

			await using var cmd = conn.CreateCommand();
			cmd.CommandText = sql;

			AddParameter(cmd, "@id", id);

			var affected = await cmd.ExecuteNonQueryAsync(cancellationToken);
			return affected > 0;
		}

		public async Task<bool> DeleteByAccountIdAsync(
			OpenedConnection conn,
			long accountId,
			CancellationToken cancellationToken = default)
		{
			const string sql = @"
DELETE FROM account_options
WHERE account_id = @account_id;";

			await using var cmd = conn.CreateCommand();
			cmd.CommandText = sql;

			AddParameter(cmd, "@account_id", accountId);

			var affected = await cmd.ExecuteNonQueryAsync(cancellationToken);
			return affected > 0;
		}

		public async Task<long> SaveAsync(
			OpenedConnection conn,
			AccountOptionsDTO dto,
			CancellationToken cancellationToken = default)
		{
			// IDが指定されている場合はIDで既存確認
			if (dto.ID > 0)
			{
				var existing = await GetByIdAsync(conn, dto.ID, cancellationToken);

				if (existing != null)
				{
					await UpdateByIdAsync(conn, dto.ID, dto, cancellationToken);
					return dto.ID;
				}
			}

			// account_idで既存確認（ID=0の新規 or 指定IDが存在しない場合）
			if (dto.AccountId > 0)
			{
				var existingByAccount = await GetByAccountIdAsync(conn, dto.AccountId, cancellationToken);

				if (existingByAccount != null)
				{
					await UpdateByIdAsync(conn, existingByAccount.ID, dto, cancellationToken);
					return existingByAccount.ID;
				}
			}

			return await InsertAsync(conn, dto, cancellationToken);
		}

		// ===== 共通処理 =====

		private static void AddCommonParameters(DbCommand cmd, AccountOptionsDTO dto)
		{
			AddParameter(cmd, "@account_id", dto.AccountId);
			AddParameter(cmd, "@saving_option", dto.SavingOption);
			AddParameter(cmd, "@mail_saving_days", dto.MailSavingDays);
			AddParameter(cmd, "@mail_saving_mails", dto.MailSavingMails);
			AddParameter(cmd, "@mail_format", dto.MailFormat);
			AddParameter(cmd, "@signature", dto.Signature);
			AddParameter(cmd, "@view_format", dto.ViewFormat);
			AddParameter(cmd, "@detail_header_fields", dto.DetailHeaderFields);
			AddParameter(cmd, "@list_columns", dto.ListColumns);
			AddParameter(cmd, "@junk_retention_days", dto.JunkRetentionDays);
		}

		private static void AddParameter(DbCommand cmd, string name, object? value)
		{
			var p = cmd.CreateParameter();
			p.ParameterName = name;
			p.Value = value ?? DBNull.Value;
			cmd.Parameters.Add(p);
		}

		private static AccountOptionsDTO Map(DbDataReader reader)
		{
			return new AccountOptionsDTO
			{
				ID = GetInt64(reader, "ID"),
				AccountId = GetInt64(reader, "account_id"),
				SavingOption = GetInt32(reader, "saving_option"),
				MailSavingDays = GetInt32(reader, "mail_saving_days"),
				MailSavingMails = GetInt32(reader, "mail_saving_mails"),
				MailFormat = GetString(reader, "mail_format"),
				Signature = GetString(reader, "signature"),
				ViewFormat = GetViewFormat(reader),
				DetailHeaderFields = GetDetailHeaderFields(reader),
				ListColumns = GetListColumns(reader),
				JunkRetentionDays = GetInt32(reader, "junk_retention_days"),
			};
		}

		// view_format は空文字なら既定値 "text" として扱う
		private static string GetViewFormat(DbDataReader reader)
		{
			var v = GetString(reader, "view_format");
			return string.IsNullOrEmpty(v) ? "text" : v;
		}

		// detail_header_fields は空文字なら既定値（全項目）として扱う
		private static string GetDetailHeaderFields(DbDataReader reader)
		{
			var v = GetString(reader, "detail_header_fields");
			return string.IsNullOrEmpty(v) ? "subject,from,to,date" : v;
		}

		// list_columns は空文字なら既定値として扱う（ID 列は既定で非表示）
		private static string GetListColumns(DbDataReader reader)
		{
			var v = GetString(reader, "list_columns");
			return string.IsNullOrEmpty(v) ? "starred,subject,from,to,date" : v;
		}

		private static string GetString(DbDataReader reader, string name)
		{
			var ordinal = reader.GetOrdinal(name);

			if (reader.IsDBNull(ordinal))
			{
				return string.Empty;
			}

			return Convert.ToString(reader.GetValue(ordinal)) ?? string.Empty;
		}

		private static int GetInt32(DbDataReader reader, string name)
		{
			var ordinal = reader.GetOrdinal(name);

			if (reader.IsDBNull(ordinal))
			{
				return 0;
			}

			return Convert.ToInt32(reader.GetValue(ordinal));
		}

		private static long GetInt64(DbDataReader reader, string name)
		{
			var ordinal = reader.GetOrdinal(name);

			if (reader.IsDBNull(ordinal))
			{
				return 0;
			}

			return Convert.ToInt64(reader.GetValue(ordinal));
		}
	}
}