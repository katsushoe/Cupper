using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Cupper.Data;
using Cupper.Mail.Constants;
using Cupper.Mail.Events;
using Cupper.Mail.Models;

namespace Cupper.App
{
	// 本文・添付まで取得する受信（cupper receive --full）。
	public partial class CupperFacade
	{
		/// <summary>指定アカウントを1サイクル受信し、成否と理由を含む結末を返す（受信タスクは起動しない）。</summary>
		public Task<MailReceiveOutcomeEventArg> ReceiveOnceWithOutcomeAsync(long accountId, CancellationToken cancellationToken = default)
			=> _accountManager.ReceiveOnceWithOutcomeAsync(accountId, cancellationToken);

		/// <summary>
		/// 指定アカウントの本文未取得メール（削除済みを除く）の本文と添付を、サーバーから取得して保存する。
		/// 保存がすべて終わってから完了する。<paramref name="cancellationToken"/> で中断した場合も、
		/// 例外にせず、そこまでに保存した件数と残りの件数を返す。
		/// </summary>
		/// <returns>保存した件数と、未取得のまま残った件数。</returns>
		public async Task<(int Fetched, int Remaining)> FetchUnfetchedBodiesAsync(
			AccountDTO account, CancellationToken cancellationToken = default)
		{
			var type = account.BaseAccount.AccountType;
			var before = await UnfetchedIdsAsync(type, account.ID);
			if (before.Count == 0) return (0, 0);

			try
			{
				await PrefetchListBodiesAsync(type, account.ID, int.MaxValue, cancellationToken);
			}
			catch (System.OperationCanceledException) when (cancellationToken.IsCancellationRequested)
			{
				// 時間切れ。取得済みの保存は終わっているので、下で残りを数えて返す。
			}

			var after = await UnfetchedIdsAsync(type, account.ID);
			return (before.Except(after).Count(), after.Count);
		}

		private async Task<HashSet<long>> UnfetchedIdsAsync(EnumAccountType type, long accountId)
		{
			using var conn = MailDbConnection.OpenConnection();
			var targets = await _dbMail.GetUnfetchedTargetsAsync(conn, type, accountId, int.MaxValue);
			return targets.Select(t => t.Id).ToHashSet();
		}
	}
}
