using Cupper.Data;
using Cupper.Mail.Models;
using System.Data.Common;

namespace Cupper.Mail.Services
{
	public class DbAttachmentService : DbServiceBase, IDbAttachmentService
	{
		public DbAttachmentService(ConnectionProvider provider) : base(provider)
		{
		}

		public async Task<long> SaveAttachmentAsync(OpenedConnection conn, AttachmentDto dto, CancellationToken cancellationToken = default)
		{
			// IDが指定されている、またはmail_idとファイル名で既存レコードが存在するか確認
			var existing = await FindByMailIdAndFileName(conn, dto.MailId, dto.FileName, cancellationToken);

			if (dto.ID > 0 || existing != null)
			{
				if (existing != null)
				{
					dto.ID = existing.ID;
				}

				var updated = await UpdateAsync(conn, dto, cancellationToken);
				if (updated)
				{
					return dto.ID;
				}
			}

			return await InsertAsync(conn, dto, cancellationToken);
		}

		public async Task<AttachmentDto?> FindByMailIdAndFileName(OpenedConnection conn, long mailId, string fileName, CancellationToken cancellationToken = default)
		{
			const string sql = @"
SELECT
    ""ID"",
    ""mail_id"",
    ""base64_content"",
    ""content_type"",
    ""file_name"",
    ""file_size"",
    ""created_date_text"",
    ""created_date_tick"",
    ""scan_status""
FROM attachments
WHERE ""mail_id"" = @mail_id AND ""file_name"" = @file_name;";

			await using var cmd = conn.CreateCommand();
			cmd.CommandText = sql;

			AddParameter(cmd, "@mail_id", mailId);
			AddParameter(cmd, "@file_name", fileName);

			await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);

			if (!await reader.ReadAsync(cancellationToken))
				return null;

			return Map(reader);
		}

		public async Task<long> InsertAsync(OpenedConnection conn, AttachmentDto dto, CancellationToken cancellationToken = default)
		{
			const string sql = @"
INSERT INTO attachments
(
    ""mail_id"",
    ""base64_content"",
    ""content_type"",
    ""file_name"",
    ""file_size"",
    ""created_date_text"",
    ""created_date_tick""
)
VALUES
(
    @mail_id,
    @base64_content,
    @content_type,
    @file_name,
    @file_size,
    @created_date_text,
    @created_date_tick
);
SELECT last_insert_rowid();";

			await using var cmd = conn.CreateCommand();
			cmd.CommandText = sql;

			AddParameter(cmd, "@mail_id", dto.MailId);
			// base64_content は at-rest 圧縮（AttachmentCodec）。テキスト系のみ deflate、他は de-base64 の生 BLOB。
			AddParameter(cmd, "@base64_content", Cupper.Core.AttachmentCodec.Encode(dto.Base64Content, dto.ContentType));
			AddParameter(cmd, "@content_type", dto.ContentType);
			AddParameter(cmd, "@file_name", dto.FileName);
			AddParameter(cmd, "@file_size", dto.FileSize);
			AddParameter(cmd, "@created_date_text", dto.CreatedDateText);
			AddParameter(cmd, "@created_date_tick", dto.CreatedDateTick);

			var result = await cmd.ExecuteScalarAsync(cancellationToken);
			return Convert.ToInt64(result);
		}

		public async Task<bool> UpdateAsync(OpenedConnection conn, AttachmentDto dto, CancellationToken cancellationToken = default)
		{
			const string sql = @"
UPDATE attachments
SET
    ""mail_id"" = @mail_id,
    ""base64_content"" = @base64_content,
    ""content_type"" = @content_type,
    ""file_name"" = @file_name,
    ""file_size"" = @file_size,
    ""created_date_text"" = @created_date_text,
    ""created_date_tick"" = @created_date_tick
WHERE ""ID"" = @id;";

			await using var cmd = conn.CreateCommand();
			cmd.CommandText = sql;

			AddParameter(cmd, "@id", dto.ID);
			AddParameter(cmd, "@mail_id", dto.MailId);
			// base64_content は at-rest 圧縮（AttachmentCodec）。
			AddParameter(cmd, "@base64_content", Cupper.Core.AttachmentCodec.Encode(dto.Base64Content, dto.ContentType));
			AddParameter(cmd, "@content_type", dto.ContentType);
			AddParameter(cmd, "@file_name", dto.FileName);
			AddParameter(cmd, "@file_size", dto.FileSize);
			AddParameter(cmd, "@created_date_text", dto.CreatedDateText);
			AddParameter(cmd, "@created_date_tick", dto.CreatedDateTick);

			var affected = await cmd.ExecuteNonQueryAsync(cancellationToken);
			return affected > 0;
		}

		public async Task<AttachmentDto?> GetByIdAsync(OpenedConnection conn, int id, CancellationToken cancellationToken = default)
		{
			const string sql = @"
SELECT
    ""ID"",
    ""mail_id"",
    ""base64_content"",
    ""content_type"",
    ""file_name"",
    ""file_size"",
    ""created_date_text"",
    ""created_date_tick"",
    ""scan_status""
FROM attachments
WHERE ""ID"" = @id;";

			await using var cmd = conn.CreateCommand();
			cmd.CommandText = sql;

			AddParameter(cmd, "@id", id);

			await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);

			if (!await reader.ReadAsync(cancellationToken))
				return null;

			return Map(reader);
		}

		public async Task<List<AttachmentDto>> GetByMailIdAsync(OpenedConnection conn, long mailId, CancellationToken cancellationToken = default)
		{
			const string sql = @"
SELECT
    ""ID"",
    ""mail_id"",
    ""base64_content"",
    ""content_type"",
    ""file_name"",
    ""file_size"",
    ""created_date_text"",
    ""created_date_tick"",
    ""scan_status""
FROM attachments
WHERE ""mail_id"" = @mail_id
ORDER BY ""created_date_tick"" DESC;";

			var list = new List<AttachmentDto>();

			await using var cmd = conn.CreateCommand();
			cmd.CommandText = sql;

			AddParameter(cmd, "@mail_id", mailId);

			await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);

			while (await reader.ReadAsync(cancellationToken))
			{
				list.Add(Map(reader));
			}

			return list;
		}

		public async Task<List<AttachmentDto>> GetAllAsync(OpenedConnection conn, CancellationToken cancellationToken = default)
		{
			const string sql = @"
SELECT
    ""ID"",
    ""mail_id"",
    ""base64_content"",
    ""content_type"",
    ""file_name"",
    ""file_size"",
    ""created_date_text"",
    ""created_date_tick"",
    ""scan_status""
FROM attachments
ORDER BY ""created_date_tick"" DESC;";

			var list = new List<AttachmentDto>();

			await using var cmd = conn.CreateCommand();
			cmd.CommandText = sql;

			await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);

			while (await reader.ReadAsync(cancellationToken))
			{
				list.Add(Map(reader));
			}

			return list;
		}

		public async Task<bool> DeleteAsync(OpenedConnection conn, int id, CancellationToken cancellationToken = default)
		{
			const string sql = @"
DELETE FROM attachments
WHERE ""ID"" = @id;";

			await using var cmd = conn.CreateCommand();
			cmd.CommandText = sql;

			AddParameter(cmd, "@id", id);

			var affected = await cmd.ExecuteNonQueryAsync(cancellationToken);
			return affected > 0;
		}

		public async Task<int> DeleteByMailIdAsync(OpenedConnection conn, long mailId, CancellationToken cancellationToken = default)
		{
			const string sql = @"
DELETE FROM attachments
WHERE ""mail_id"" = @mail_id;";

			await using var cmd = conn.CreateCommand();
			cmd.CommandText = sql;

			AddParameter(cmd, "@mail_id", mailId);

			var affected = await cmd.ExecuteNonQueryAsync(cancellationToken);
			return affected;
		}

		private static void AddParameter(DbCommand cmd, string name, object? value)
		{
			var p = cmd.CreateParameter();
			p.ParameterName = name;
			p.Value = value ?? DBNull.Value;
			cmd.Parameters.Add(p);
		}

		/// <summary>添付のウイルススキャン結果（0=未/1=クリーン/2=検出）を更新する。</summary>
		public async Task<bool> UpdateScanStatusAsync(OpenedConnection conn, long id, int status, CancellationToken cancellationToken = default)
		{
			const string sql = @"UPDATE attachments SET ""scan_status"" = @scan_status WHERE ""ID"" = @id;";
			await using var cmd = conn.CreateCommand();
			cmd.CommandText = sql;
			AddParameter(cmd, "@scan_status", status);
			AddParameter(cmd, "@id", id);
			return await cmd.ExecuteNonQueryAsync(cancellationToken) > 0;
		}

		private static AttachmentDto Map(DbDataReader reader)
		{
			var ordId = reader.GetOrdinal("ID");
			var ordMailId = reader.GetOrdinal("mail_id");
			var ordBase64Content = reader.GetOrdinal("base64_content");
			var ordContentType = reader.GetOrdinal("content_type");
			var ordFileName = reader.GetOrdinal("file_name");
			var ordFileSize = reader.GetOrdinal("file_size");
			var ordCreatedDateText = reader.GetOrdinal("created_date_text");
			var ordCreatedDateTick = reader.GetOrdinal("created_date_tick");
			var ordScanStatus = reader.GetOrdinal("scan_status");

			return new AttachmentDto
			{
				ID = reader.GetInt64(ordId),
				MailId = reader.GetInt64(ordMailId),
				// base64_content は圧縮 BLOB または旧・base64 TEXT。AttachmentCodec が base64 文字列へ透過復元する。
				Base64Content = Cupper.Core.AttachmentCodec.DecodeToBase64(reader.GetValue(ordBase64Content)),
				ContentType = reader.GetString(ordContentType),
				FileName = reader.GetString(ordFileName),
				FileSize = reader.GetInt64(ordFileSize),
				CreatedDateText = reader.GetString(ordCreatedDateText),
				CreatedDateTick = reader.GetInt64(ordCreatedDateTick),
				ScanStatus = reader.IsDBNull(ordScanStatus) ? 0 : Convert.ToInt32(reader.GetValue(ordScanStatus))
			};
		}
	}
}