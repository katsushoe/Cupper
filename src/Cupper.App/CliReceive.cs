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
	/// <summary><c>cupper receive</c>（1回だけの受信。<c>--full</c> なら本文と添付まで取得）の実行。</summary>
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

		/// <summary>1アカウントを受信する。失敗した場合は、理由を含む失敗応答を返す。</summary>
		public static async Task<(int Received, PipeResponse? Failure)> ReceiveOneAsync(int accountId)
		{
			var account = App.AccountManager.GetAccountById(accountId);
			if (account == null) return (0, PipeResponse.Failure($"アカウントが見つかりません (ID={accountId})。"));
			var r = await ReceiveHeadersAsync(account);
			return (r.Received, r.Error == null ? null : OneFailed(r));
		}

		/// <summary>全アカウントを受信する。失敗したアカウントがあっても残りを続け、最後にまとめて失敗応答を返す。</summary>
		public static async Task<(int Received, PipeResponse? Failure)> ReceiveAllAsync()
		{
			var results = new List<Result>();
			foreach (var account in App.AccountManager.Accounts.ToList())
				results.Add(await ReceiveHeadersAsync(account));
			var total = results.Sum(r => r.Received);
			return (total, AnyFailed(results, $"全体の新着 {total} 件は保存済み"));
		}

		private static PipeResponse OneFailed(Result r)
			=> PipeResponse.Failure($"受信に失敗しました (ID={r.Account.ID})。{r.Error}"
				+ (r.Received > 0 ? $"（失敗までの新着 {r.Received} 件は保存済み）" : string.Empty));

		private static PipeResponse? AnyFailed(List<Result> results, string saved)
		{
			var failed = results.Where(r => r.Error != null).ToList();
			return failed.Count == 0 ? null : PipeResponse.Failure(
				$"{results.Count} アカウント中 {failed.Count} アカウントの受信に失敗しました。"
				+ string.Join(" / ", failed.Select(r => $"ID={r.Account.ID}: {r.Error}")) + $"（{saved}）");
		}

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
				return r.Error != null ? OneFailed(r) : PipeResponse.Success(Row(r));
			}

			var results = new List<Result>();
			foreach (var account in App.AccountManager.Accounts.ToList())
				results.Add(await ReceiveAsync(account, cts.Token));

			return AnyFailed(results, $"全体の新着 {results.Sum(r => r.Received)} 件、本文の取得 {results.Sum(r => r.Bodies)} 件は保存済み")
				?? PipeResponse.Success(results.Select(Row).ToList());
		}

		private static async Task<Result> ReceiveAsync(AccountDTO account, CancellationToken ct)
		{
			// 時間切れの後は、新しい接続を始めない。
			if (ct.IsCancellationRequested)
				return new Result(account, 0, 0, 0, null, TimedOut: true);

			var r = await ReceiveHeadersAsync(account);
			// 受信に失敗したら本文の取得へ進まない（認証エラーで再びログインを試みないため）。
			if (r.Error != null) return r;

			var (bodies, remaining) = await App.FetchUnfetchedBodiesAsync(account, ct);
			return r with { Bodies = bodies, Remaining = remaining, TimedOut = remaining > 0 && ct.IsCancellationRequested };
		}

		/// <summary>1サイクル受信する。接続や認証の失敗は例外にならないため、結末から失敗の理由を取り出す。</summary>
		private static async Task<Result> ReceiveHeadersAsync(AccountDTO account)
		{
			var outcome = await App.ReceiveOnceWithOutcomeAsync(account.ID, CancellationToken.None);
			var error = outcome.Result == EnumReceiveResult.Success ? null : outcome.Error ?? "オフラインのため受信できません。";
			return new Result(account, outcome.SavedCount, 0, 0, error, TimedOut: false);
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
