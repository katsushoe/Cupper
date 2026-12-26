using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Cupper.Core.Ipc;
using Cupper.Mail.Constants;
using Cupper.Mail.Models;

namespace Cupper.App
{
	/// <summary><c>cupper receive --full</c>（受信し、本文と添付まで取得する）の実行。</summary>
	internal static class CliReceive
	{
		/// <summary>
		/// 全アカウントを通した時間の上限。CLI の応答待ち（5分）より先に終え、取得した件数を必ず返すための値。
		/// 途中で終わっても取得済みの分は保存されており、もう一度実行すれば続きから取得する。
		/// </summary>
		internal static TimeSpan TimeBudget { get; set; } = TimeSpan.FromMinutes(4);

		private static CupperFacade App => CliData.App;

		/// <summary>1アカウント分の結果。</summary>
		private sealed record Result(AccountDTO Account, int Received, int Bodies, int Remaining, string? Error, bool TimedOut);

		/// <summary>--account または --all のアカウントを受信し、本文未取得のメールをすべて取得する。</summary>
		public static async Task<PipeResponse> FullAsync(Dictionary<string, object>? args)
		{
			var error = CliAccount.CheckOptions(args, new[] { "account", "all", "full" }, maxPositional: 1);
			if (error != null) return PipeResponse.Failure(error);

			var all = CliData.Flag(args, "all");
			var accountId = CliData.I(args, "account", "_1");
			if (all == (accountId != null))
				return PipeResponse.Failure("--account <id> か --all のどちらか一方を指定してください（例: cupper receive --account 1 --full）。");

			using var cts = new CancellationTokenSource(TimeBudget);
			if (!all)
			{
				var account = App.AccountManager.GetAccountById(accountId!.Value);
				if (account == null) return PipeResponse.Failure($"アカウントが見つかりません (ID={accountId})。");
				var r = await ReceiveAsync(account, cts.Token);
				return r.Error != null
					? PipeResponse.Failure($"受信に失敗しました (ID={account.ID})。{r.Error}")
					: PipeResponse.Success(Row(r));
			}

			var results = new List<Result>();
			foreach (var account in App.AccountManager.Accounts.ToList())
				results.Add(await ReceiveAsync(account, cts.Token));

			var failed = results.Where(r => r.Error != null).ToList();
			if (failed.Count > 0)
				return PipeResponse.Failure(
					$"{results.Count} アカウント中 {failed.Count} アカウントの受信に失敗しました。"
					+ string.Join(" / ", failed.Select(r => $"ID={r.Account.ID}: {r.Error}"))
					+ $"（全体の新着 {results.Sum(r => r.Received)} 件、本文の取得 {results.Sum(r => r.Bodies)} 件は保存済み）");
			return PipeResponse.Success(results.Select(Row).ToList());
		}

		private static async Task<Result> ReceiveAsync(AccountDTO account, CancellationToken ct)
		{
			// 時間切れの後は、新しい接続を始めない。
			if (ct.IsCancellationRequested)
				return new Result(account, 0, 0, 0, null, TimedOut: true);

			var outcome = await App.ReceiveOnceWithOutcomeAsync(account.ID, CancellationToken.None);
			// 受信に失敗したら本文の取得へ進まない（認証エラーで再びログインを試みないため）。
			if (outcome.Result != EnumReceiveResult.Success)
				return new Result(account, outcome.SavedCount, 0, 0, outcome.Error ?? "オフラインのため受信できません。", TimedOut: false);

			var (bodies, remaining) = await App.FetchUnfetchedBodiesAsync(account, ct);
			return new Result(account, outcome.SavedCount, bodies, remaining, null, TimedOut: remaining > 0 && ct.IsCancellationRequested);
		}

		private static object Row(Result r) => new
		{
			accountId = r.Account.ID,
			received = r.Received,
			bodies = r.Bodies,
			remaining = r.Remaining,
			timedOut = r.TimedOut,
			note = r.TimedOut ? "時間内に終わりませんでした。もう一度実行すると続きから取得します。"
				: r.Remaining > 0 ? "取得できないメールが残りました。サーバーにない、IMAP の受信トレイ以外にある、または取得に失敗したメールです（詳細はログ）。"
				: string.Empty,
		};
	}
}
