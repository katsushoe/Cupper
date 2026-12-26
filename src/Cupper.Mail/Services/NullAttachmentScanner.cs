using Cupper.Mail.Constants;
using System.Threading;
using System.Threading.Tasks;

namespace Cupper.Mail.Services
{
	/// <summary>スキャナ未搭載時（OSS 単体構成）の実装。何も判定せず、常に未スキャンを返す。</summary>
	public sealed class NullAttachmentScanner : IAttachmentScanner
	{
		/// <summary>スキャナ未登録のため常に false。</summary>
		public bool IsAvailable => false;

		/// <summary>判定しない（常に未スキャン）。</summary>
		public Task<EnumAttachmentScanStatus> ScanAsync(string fileName, byte[] content, CancellationToken cancellationToken = default)
			=> Task.FromResult(EnumAttachmentScanStatus.NotScanned);
	}
}
