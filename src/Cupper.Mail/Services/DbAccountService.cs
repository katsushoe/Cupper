using Cupper.Mail.Constants;
using Cupper.Data;
using Cupper.Mail.Models;
using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Threading;
using System.Threading.Tasks;

namespace Cupper.Mail.Services
{
	public class DbAccountService : DbServiceBase, IDbAccountService
	{
		public DbAccountService(ConnectionProvider provider) : base(provider)
		{
		}

		public async Task<long> InsertAsync(
			OpenedConnection conn,
			AccountDTO dto,
			CancellationToken cancellationToken = default)
		{
			const string sql = @"
INSERT INTO accounts
(
    account_type,
    account_name,
    mail_address,
    password,

    pop3_host,
    pop3_port,
    pop3_ssl,

    imap_host,
    imap_port,
    imap_ssl,

    smtp_host,
    smtp_port,
    smtp_ssl,

    sort_order
)
VALUES
(
    @account_type,
    @account_name,
    @mail_address,
    @password,

    @pop3_host,
    @pop3_port,
    @pop3_ssl,

    @imap_host,
    @imap_port,
    @imap_ssl,

    @smtp_host,
    @smtp_port,
    @smtp_ssl,

    -- 新規アカウントは常に末尾へ追加する（dto.SortOrder は使わない）。0 件からの最初の追加は 0。
    (SELECT COALESCE(MAX(sort_order), -1) + 1 FROM accounts)
);
SELECT last_insert_rowid();";

			await using var cmd = conn.CreateCommand();
			cmd.CommandText = sql;

			AddCommonParameters(cmd, dto);

			var result = await cmd.ExecuteScalarAsync(cancellationToken);
			return Convert.ToInt64(result);
		}

		public async Task<AccountDTO?> GetByIdAsync(
			OpenedConnection conn,
			long id,
			CancellationToken cancellationToken = default)
		{
			const string sql = @"
SELECT
    ID,
    account_type,
    account_name,
    mail_address,
    password,

    pop3_host,
    pop3_port,
    pop3_ssl,

    imap_host,
    imap_port,
    imap_ssl,

    smtp_host,
    smtp_port,
    smtp_ssl,

    sort_order
FROM accounts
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

		public async Task<List<AccountDTO>> GetAllAsync(
			OpenedConnection conn,
			CancellationToken cancellationToken = default)
		{
			const string sql = @"
SELECT
    ID,
    account_type,
    account_name,
    mail_address,
    password,

    pop3_host,
    pop3_port,
    pop3_ssl,

    imap_host,
    imap_port,
    imap_ssl,

    smtp_host,
    smtp_port,
    smtp_ssl,

    sort_order
FROM accounts
ORDER BY sort_order, ID;";

			var list = new List<AccountDTO>();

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
			AccountDTO dto,
			CancellationToken cancellationToken = default)
		{
			return await UpdateByIdAsync(conn, dto.ID, dto, cancellationToken);
		}

		public async Task<bool> UpdateByIdAsync(
			OpenedConnection conn,
			long id,
			AccountDTO dto,
			CancellationToken cancellationToken = default)
		{
			const string sql = @"
UPDATE accounts
SET
    account_type = @account_type,
    account_name = @account_name,
    mail_address = @mail_address,
    password = @password,

    pop3_host = @pop3_host,
    pop3_port = @pop3_port,
    pop3_ssl = @pop3_ssl,

    imap_host = @imap_host,
    imap_port = @imap_port,
    imap_ssl = @imap_ssl,

    smtp_host = @smtp_host,
    smtp_port = @smtp_port,
    smtp_ssl = @smtp_ssl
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
DELETE FROM accounts
WHERE ID = @id;";

			await using var cmd = conn.CreateCommand();
			cmd.CommandText = sql;

			AddParameter(cmd, "@id", id);

			var affected = await cmd.ExecuteNonQueryAsync(cancellationToken);
			return affected > 0;
		}

		public async Task<AccountDTO?> GetByMailAddressAsync(
			OpenedConnection conn,
			string mailAddress,
			CancellationToken cancellationToken = default)
		{
			const string sql = @"
SELECT
    ID,
    account_type,
    account_name,
    mail_address,
    password,

    pop3_host,
    pop3_port,
    pop3_ssl,

    imap_host,
    imap_port,
    imap_ssl,

    smtp_host,
    smtp_port,
    smtp_ssl,

    sort_order
FROM accounts
WHERE mail_address = @mail_address;";

			await using var cmd = conn.CreateCommand();
			cmd.CommandText = sql;

			AddParameter(cmd, "@mail_address", mailAddress);

			await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);

			if (!await reader.ReadAsync(cancellationToken))
			{
				return null;
			}

			return Map(reader);
		}

		public async Task<long> SaveAccountAsync(
			OpenedConnection conn,
			AccountDTO dto,
			CancellationToken cancellationToken = default)
		{
			// ID がある場合は、ID で既存レコードを探す
			if (dto.ID > 0)
			{
				var existing = await GetByIdAsync(conn, dto.ID, cancellationToken);

				if (existing != null)
				{
					await UpdateByIdAsync(conn, dto.ID, dto, cancellationToken);
					return dto.ID;
				}
			}

			// ID が 0 または存在しないIDなら新規作成
			return await InsertAsync(conn, dto, cancellationToken);
		}

		// ===== 共通処理 =====

		private static void AddCommonParameters(DbCommand cmd, AccountDTO dto)
		{
			AddParameter(cmd, "@account_type", dto.BaseAccount.AccountType.ToString());
			AddParameter(cmd, "@account_name", dto.BaseAccount.AccountName);
			AddParameter(cmd, "@mail_address", dto.BaseAccount.MailAddress);
			AddParameter(cmd, "@password", CryptoUtil.Encrypt(dto.BaseAccount.Password));

			AddParameter(cmd, "@pop3_host", dto.Pop3Account.Pop3Host);
			AddParameter(cmd, "@pop3_port", dto.Pop3Account.Pop3Port);
			AddParameter(cmd, "@pop3_ssl", dto.Pop3Account.Pop3Ssl.ToString());

			AddParameter(cmd, "@imap_host", dto.ImapAccount.ImapHost);
			AddParameter(cmd, "@imap_port", dto.ImapAccount.ImapPort);
			AddParameter(cmd, "@imap_ssl", dto.ImapAccount.ImapSsl.ToString());

			AddParameter(cmd, "@smtp_host", dto.SmtpAccount.SmtpHost);
			AddParameter(cmd, "@smtp_port", dto.SmtpAccount.SmtpPort);
			AddParameter(cmd, "@smtp_ssl", dto.SmtpAccount.SmtpSsl.ToString());
		}

		private static void AddParameter(DbCommand cmd, string name, object? value)
		{
			var p = cmd.CreateParameter();
			p.ParameterName = name;
			p.Value = value ?? DBNull.Value;
			cmd.Parameters.Add(p);
		}

		/// <summary>
		/// 保存済みパスワードを復号する。復号・認証に失敗（鍵不一致・改ざん）した場合は
		/// 例外を握って空パスワードにフォールバックする。アカウント読込自体は継続させ、
		/// 認証はクリーンに失敗させる（暗号文をそのままパスワードとして使わない）。
		/// </summary>
		private static string DecryptPasswordSafe(string stored)
		{
			try
			{
				return CryptoUtil.Decrypt(stored);
			}
			catch (Exception ex)
			{
				CpLog.Warn($"アカウントのパスワード復号に失敗しました（再設定が必要な可能性）: {ex.Message}");
				return string.Empty;
			}
		}

		private static AccountDTO Map(DbDataReader reader)
		{
			return new AccountDTO
			{
				ID = GetInt64(reader, "ID"),
				SortOrder = GetInt32(reader, "sort_order"),

				BaseAccount = new BaseAccountDTO()
				{
					AccountType = GetEnum<EnumAccountType>(reader, "account_type"),
					AccountName = GetString(reader, "account_name"),
					MailAddress = GetString(reader, "mail_address"),
					Password = DecryptPasswordSafe(GetString(reader, "password")),
				},

				Pop3Account = new Pop3AccountDTO
				{
					Pop3Host = GetString(reader, "pop3_host"),
					Pop3Port = GetInt32(reader, "pop3_port"),
					Pop3Ssl = GetEnum<EnumSslOption>(reader, "pop3_ssl"),
				},

				ImapAccount = new ImapAccountDTO
				{
					ImapHost = GetString(reader, "imap_host"),
					ImapPort = GetInt32(reader, "imap_port"),
					ImapSsl = GetEnum<EnumSslOption>(reader, "imap_ssl"),
				},

				SmtpAccount = new SmtpAccountDTO
				{
					SmtpHost = GetString(reader, "smtp_host"),
					SmtpPort = GetInt32(reader, "smtp_port"),
					SmtpSsl = GetEnum<EnumSslOption>(reader, "smtp_ssl"),
				},
			};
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

		private static TEnum GetEnum<TEnum>(DbDataReader reader, string name)
			where TEnum : struct, Enum
		{
			var ordinal = reader.GetOrdinal(name);

			if (reader.IsDBNull(ordinal))
			{
				return default;
			}

			var value = reader.GetValue(ordinal);

			if (value is string s)
			{
				if (string.IsNullOrWhiteSpace(s))
				{
					return default;
				}

				if (Enum.TryParse<TEnum>(s, ignoreCase: true, out var parsedByName))
				{
					return parsedByName;
				}

				if (int.TryParse(s, out var parsedNumber))
				{
					return (TEnum)Enum.ToObject(typeof(TEnum), parsedNumber);
				}

				return default;
			}

			var number = Convert.ToInt32(value);
			return (TEnum)Enum.ToObject(typeof(TEnum), number);
		}
	}
}