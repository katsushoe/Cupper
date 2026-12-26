using Cupper.Mail.Constants;
using System.Threading;
using System.Threading.Tasks;

namespace Cupper.Mail.Services
{
	/// <summary>
	/// 添付ファイルのウイルススキャナの契約。
	/// OSS はこの IF と Null 実装（<see cref="NullAttachmentScanner"/>）のみを持ち、
	/// 実スキャナは実行アプリのコンポジションルートが注入する。
	/// 結果の保存は呼び出し側が行うため、実装は判定だけを返す。
	/// </summary>
	public interface IAttachmentScanner
	{
		/// <summary>スキャンを実行できる状態か。</summary>
		bool IsAvailable { get; }

		/// <summary>
		/// ファイルの内容を判定する。判定できなかった場合は
		/// <see cref="EnumAttachmentScanStatus.NotScanned"/> を返す（脅威なしとして扱わない）。
		/// </summary>
		Task<EnumAttachmentScanStatus> ScanAsync(string fileName, byte[] content, CancellationToken cancellationToken = default);
	}
}
