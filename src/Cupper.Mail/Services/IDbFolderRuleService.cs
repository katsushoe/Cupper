using Cupper.Data;
using Cupper.Mail.Models;

namespace Cupper.Mail.Services
{
	/// <summary>ビューフォルダの絞り込み条件（<c>folder_rules</c>）を扱うサービス。</summary>
	public interface IDbFolderRuleService
	{
		/// <summary>指定フォルダのルール一覧を <c>sort_order</c> 順で返す。</summary>
		Task<List<FolderRuleDTO>> GetByFolderAsync(OpenedConnection conn, long folderId, CancellationToken cancellationToken = default);

		/// <summary>ルール1件を挿入する。戻り値＝新規ID。</summary>
		Task<long> InsertAsync(OpenedConnection conn, FolderRuleDTO dto, CancellationToken cancellationToken = default);

		/// <summary>
		/// 指定フォルダのルールを丸ごと置き換える（既存を全削除→渡された順で再挿入）。
		/// ビューフォルダの条件編集（保存）で使う。<c>sort_order</c> は引数の並び順で 0..n を振り直す。
		/// </summary>
		Task ReplaceForFolderAsync(OpenedConnection conn, long folderId, IReadOnlyList<FolderRuleDTO> rules, CancellationToken cancellationToken = default);

		/// <summary>指定フォルダのルールを全削除する（フォルダ削除時など）。</summary>
		Task DeleteByFolderAsync(OpenedConnection conn, long folderId, CancellationToken cancellationToken = default);
	}
}
