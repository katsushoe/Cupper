using Cupper.Data;
using Cupper.Mail.Models;

namespace Cupper.Mail.Services
{
	/// <summary>attachments テーブルのデータアクセス。</summary>
	public interface IDbAttachmentService
	{
		Task<long> SaveAttachmentAsync(OpenedConnection conn, AttachmentDto dto, CancellationToken cancellationToken = default);
		Task<AttachmentDto?> FindByMailIdAndFileName(OpenedConnection conn, long mailId, string fileName, CancellationToken cancellationToken = default);
		Task<long> InsertAsync(OpenedConnection conn, AttachmentDto dto, CancellationToken cancellationToken = default);
		Task<bool> UpdateAsync(OpenedConnection conn, AttachmentDto dto, CancellationToken cancellationToken = default);
		Task<AttachmentDto?> GetByIdAsync(OpenedConnection conn, int id, CancellationToken cancellationToken = default);
		Task<List<AttachmentDto>> GetByMailIdAsync(OpenedConnection conn, long mailId, CancellationToken cancellationToken = default);
		Task<bool> UpdateScanStatusAsync(OpenedConnection conn, long id, int status, CancellationToken cancellationToken = default);
		Task<List<AttachmentDto>> GetAllAsync(OpenedConnection conn, CancellationToken cancellationToken = default);
		Task<bool> DeleteAsync(OpenedConnection conn, int id, CancellationToken cancellationToken = default);
		Task<int> DeleteByMailIdAsync(OpenedConnection conn, long mailId, CancellationToken cancellationToken = default);
	}
}
