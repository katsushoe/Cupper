namespace Cupper.Mail.Constants
{
	/// <summary>
	/// 添付のウイルススキャン状態（<c>attachments.scan_status</c> の値）。
	/// </summary>
	public enum EnumAttachmentScanStatus
	{
		/// <summary>未スキャン（スキャンできなかった場合も含む）。</summary>
		NotScanned = 0,

		/// <summary>脅威なし。</summary>
		Clean = 1,

		/// <summary>脅威を検出。</summary>
		Detected = 2,
	}
}
