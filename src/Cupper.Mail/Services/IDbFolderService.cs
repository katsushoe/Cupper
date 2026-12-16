using Cupper.Data;
using Cupper.Mail.Models;

namespace Cupper.Mail.Services
{
	/// <summary>アカウントのフォルダ階層（システムフォルダ＋将来のビューフォルダ）を扱うサービス。</summary>
	public interface IDbFolderService
	{
		/// <summary>指定アカウントのフォルダ一覧を並び順で返す。</summary>
		Task<List<FolderDTO>> GetByAccountAsync(OpenedConnection conn, long accountId, CancellationToken cancellationToken = default);

		/// <summary>
		/// アカウントにテンプレート（<see cref="FolderTemplate"/>）のシステムフォルダを用意する（冪等）。
		/// 既に同種別のシステムフォルダがあれば作らない。
		/// </summary>
		Task EnsureSystemFoldersAsync(OpenedConnection conn, long accountId, CancellationToken cancellationToken = default);

		/// <summary>フォルダ1件を挿入する（将来のビューフォルダ作成用）。戻り値＝新規ID。</summary>
		Task<long> InsertAsync(OpenedConnection conn, FolderDTO dto, CancellationToken cancellationToken = default);

		/// <summary>指定フォルダの <c>account_id</c> を返す。存在しない ID は null。</summary>
		Task<long?> GetAccountIdAsync(OpenedConnection conn, long folderId, CancellationToken cancellationToken = default);

		/// <summary>指定フォルダが子フォルダを持つか（削除可否の判定用）。</summary>
		Task<bool> HasChildrenAsync(OpenedConnection conn, long folderId, CancellationToken cancellationToken = default);

		/// <summary>指定フォルダがシステムフォルダ（is_system=1）か。存在しない ID は false。</summary>
		Task<bool> IsSystemAsync(OpenedConnection conn, long folderId, CancellationToken cancellationToken = default);

		/// <summary>
		/// ビューフォルダ1件を削除する（<c>folder_type='view'</c> かつ <c>is_system=0</c> の行のみ対象）。
		/// システムフォルダ・ビュー以外は削除せず false を返す。戻り値＝削除できたか。
		/// </summary>
		Task<bool> DeleteViewFolderAsync(OpenedConnection conn, long folderId, CancellationToken cancellationToken = default);
	}
}
