using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Cupper.Data;
using Cupper.Mail.Constants;
using Cupper.Mail.Models;

namespace Cupper.Mail.Services
{
	/// <summary>
	/// ビューフォルダの条件を「階層（祖先ビューからの継承）」の観点で扱うサービス。
	/// 継承条件の収集と、保存前の検証（値未入力・矛盾）を提供する。
	///
	/// 接続は引数で受け取り、自前では開かない（呼び出し側の接続方針・トランザクションに従う）。
	/// <see cref="Cupper.App"/> のファサードはこれを薄く包むだけにして、
	/// 同じ継承解決が GUI（Pro）・CLI・件数試算で食い違わないようにする。
	/// </summary>
	public sealed class ViewFolderRuleService
	{
		private readonly IDbFolderService _dbFolder;
		private readonly IDbFolderRuleService _dbFolderRule;
		private readonly IDbMailAttributeService _dbMailAttribute;

		public ViewFolderRuleService(IDbFolderService dbFolder, IDbFolderRuleService dbFolderRule, IDbMailAttributeService dbMailAttribute)
		{
			_dbFolder = dbFolder;
			_dbFolderRule = dbFolderRule;
			_dbMailAttribute = dbMailAttribute;
		}

		/// <summary>フォルダ一覧を ID 引きの辞書にする。</summary>
		public static Dictionary<long, FolderDTO> BuildFolderMap(IEnumerable<FolderDTO> folders)
		{
			var map = new Dictionary<long, FolderDTO>();
			if (folders != null)
				foreach (var f in folders) map[f.ID] = f;
			return map;
		}

		/// <summary>
		/// 指定フォルダの祖先ビューフォルダ（<paramref name="includeSelf"/> で自身を含むか指定）の条件を
		/// 上位→下位の順に連結して返す。システムフォルダ／ルートに到達したら打ち切る。
		/// 連結は <see cref="ViewFolderQueryBuilder.ConcatBlocks"/> を通し、各フォルダのブロック先頭を
		/// AND へ正規化する（祖先条件は必ず AND 合成するため）。
		/// </summary>
		public async Task<List<FolderRuleDTO>> CollectAncestorRulesAsync(
			OpenedConnection conn, IReadOnlyDictionary<long, FolderDTO> byId, long fromId, bool includeSelf,
			CancellationToken cancellationToken = default)
		{
			var chain = new List<long>();
			long cur = includeSelf
				? fromId
				: (byId.TryGetValue(fromId, out var start) ? start.ParentId : 0);
			while (byId.TryGetValue(cur, out var f) && f.FolderType == FolderTypeNames.View)
			{
				chain.Add(cur);
				cur = f.ParentId;
			}
			chain.Reverse(); // 上位→自分の順

			var blocks = new List<IReadOnlyList<FolderRuleDTO>>();
			foreach (var fid in chain)
				blocks.Add(await _dbFolderRule.GetByFolderAsync(conn, fid, cancellationToken));
			return ViewFolderQueryBuilder.ConcatBlocks(blocks);
		}

		/// <summary>
		/// ビューフォルダを<b>新規作成</b>する前に条件を検証する。
		/// 親がビューならその継承条件と突き合わせ、システムフォルダなら継承は空として扱う。
		/// 値未入力 → 継承条件との矛盾の順に見て最初のエラーを返す。問題が無ければ null。
		/// </summary>
		public async Task<ViewFolderValidator.RuleError?> ValidateForNewAsync(
			OpenedConnection conn, long accountId, long parentId, IReadOnlyList<FolderRuleDTO> own,
			CancellationToken cancellationToken = default)
		{
			var attrTypes = await _dbMailAttribute.GetTypeMapAsync(conn, cancellationToken);
			var byId = BuildFolderMap(await _dbFolder.GetByAccountAsync(conn, accountId, cancellationToken));
			var inherited = byId.TryGetValue(parentId, out var parent) && parent.FolderType == FolderTypeNames.View
				? await CollectAncestorRulesAsync(conn, byId, parentId, includeSelf: true, cancellationToken)
				: new List<FolderRuleDTO>();
			return ViewFolderValidator.Validate(inherited, own, attrTypes);
		}

		/// <summary>
		/// <b>既存</b>ビューフォルダの条件を保存する前に検証する。
		/// アカウントと継承条件は <paramref name="folderId"/> から解決する。
		/// 値未入力 → 継承条件との矛盾の順に見て最初のエラーを返す。問題が無ければ null。
		/// 存在しないフォルダ ID は検証せず null を返す（実在チェックは保存側の責務）。
		/// </summary>
		public async Task<ViewFolderValidator.RuleError?> ValidateForExistingAsync(
			OpenedConnection conn, long folderId, IReadOnlyList<FolderRuleDTO> own,
			CancellationToken cancellationToken = default)
		{
			var accountId = await _dbFolder.GetAccountIdAsync(conn, folderId, cancellationToken);
			if (accountId == null) return null;

			var attrTypes = await _dbMailAttribute.GetTypeMapAsync(conn, cancellationToken);
			var byId = BuildFolderMap(await _dbFolder.GetByAccountAsync(conn, accountId.Value, cancellationToken));
			var inherited = await CollectAncestorRulesAsync(conn, byId, folderId, includeSelf: false, cancellationToken);
			return ViewFolderValidator.Validate(inherited, own, attrTypes);
		}
	}
}
