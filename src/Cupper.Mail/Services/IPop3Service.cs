using Cupper.Core.Tasks;
using Cupper.Mail.Events;
using Cupper.Mail.Models;
using System.Collections.Generic;

namespace Cupper.Mail.Services
{
	/// <summary>POP3 によるメール送受信。</summary>
	public interface IPop3Service : IAsyncDisposable
	{
		/// <summary>メール読み込みの進捗通知。</summary>
		event EventHandler<MailLoadingProgressEventArg> MailLoadingProgress;

		/// <summary>生成済みのアカウント別プロセッサ一覧（キュー残件モニタ用）。</summary>
		IReadOnlyCollection<CupperTask> GetProcessors();

		Task<int> ReceiveMailListAsync(long accountId, BaseAccountDTO baseacc, Pop3AccountDTO pop3acc, ISet<string> existingUids, ISet<string> existingMessageIds, Func<EmailDTO, Task> onReceived);
		Task<EmailDTO?> FetchMailBodyAsync(long accountId, BaseAccountDTO baseacc, Pop3AccountDTO pop3acc, string uid, CancellationToken cancellationToken = default);
		Task<int> PrefetchMailBodiesAsync(long accountId, BaseAccountDTO baseacc, Pop3AccountDTO pop3acc, IReadOnlyList<(long Id, string Uid)> targets, Func<long, EmailDTO, Task> onFetched, CancellationToken cancellationToken = default);
		/// <summary>接続と認証だけを行う（失敗時は例外）。実行中の受信とぶつからないよう、同じキューで順番に実行する。</summary>
		Task TestConnectionAsync(long accountId, BaseAccountDTO baseacc, Pop3AccountDTO pop3acc, CancellationToken cancellationToken = default);
		Task<int> ApplyRetentionAsync(BaseAccountDTO baseacc, Pop3AccountDTO pop3acc, long accountId, Func<string, bool> shouldDelete, Func<EmailDTO, Task> saveFullBeforeDelete, CancellationToken cancellationToken = default);
	}
}
