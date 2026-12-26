using Cupper.Core.Tasks;
using Cupper.Mail.Services.Pop3;
using Cupper.Mail.Events;
using Cupper.Mail.Models;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Cupper.Mail.Services
{
	/// <summary>
	/// POP3 アクセスの窓口。アカウントごとに <see cref="Pop3Processor"/>（単一コンシューマ＝
	/// ベルトコンベア）を保持し、全コマンドをアカウント単位で逐次実行する。
	/// これにより複数スレッドからの同時アクセスによるサーバ側セッション競合・状態破壊を防ぐ。
	/// 公開 API は従来どおりで、内部だけをプロセッサ経由に置き換えている。
	/// </summary>
	public class Pop3Service : Service, IPop3Service
	{
		public event EventHandler<MailLoadingProgressEventArg> MailLoadingProgress = delegate { };

		// アカウントIDキーで排他（1アカウント=1プロセッサ＝1 POP3 セッション）
		private readonly ExclusiveProcessorMap<long, Pop3Processor> _processors = new();

		public Pop3Service()
		{
		}

		/// <summary>アカウント用プロセッサを取得（無ければ生成）し、認証情報を最新化する。</summary>
		private Pop3Processor GetProcessor(long accountId, BaseAccountDTO baseacc, Pop3AccountDTO pop3acc)
		{
			var processor = _processors.GetOrAdd(accountId, id =>
			{
				var proc = new Pop3Processor(id, baseacc, pop3acc);
				proc.Progress += (account, current, total) =>
					MailLoadingProgress(this, new MailLoadingProgressEventArg
					{
						Account = account,
						Current = current,
						Total = total
					});
				return proc;
			});

			processor.UpdateCredentials(baseacc, pop3acc);
			return processor;
		}

		/// <summary>
		/// POP3 サーバーからメールのヘッダーを受信する（1件ごとに onReceived で逐次保存）。
		/// 戻り値は新規受信件数。低優先で逐次実行される。
		/// </summary>
		public Task<int> ReceiveMailListAsync(long accountId, BaseAccountDTO baseacc, Pop3AccountDTO pop3acc, ISet<string> existingUids, ISet<string> existingMessageIds, Func<EmailDTO, Task> onReceived)
			=> GetProcessor(accountId, baseacc, pop3acc).ReceiveHeadersAsync(existingUids, existingMessageIds, onReceived, baseacc.AccountName);

		/// <summary>
		/// 指定 UID のメール本文・添付を取得する（オンデマンド）。見つからなければ null。
		/// 高優先で実行され、受信・先読み中でも割り込んで処理される。
		/// </summary>
		public Task<EmailDTO?> FetchMailBodyAsync(long accountId, BaseAccountDTO baseacc, Pop3AccountDTO pop3acc, string uid, CancellationToken cancellationToken = default)
			=> GetProcessor(accountId, baseacc, pop3acc).FetchBodyAsync(uid, cancellationToken);

		/// <summary>
		/// 指定した複数 UID の本文・添付をまとめて先読み取得する（低優先）。
		/// 1件取得するごとに onFetched を呼ぶ。戻り値は取得できた件数。
		/// </summary>
		public Task<int> PrefetchMailBodiesAsync(long accountId, BaseAccountDTO baseacc, Pop3AccountDTO pop3acc, IReadOnlyList<(long Id, string Uid)> targets, Func<long, EmailDTO, Task> onFetched, CancellationToken cancellationToken = default)
			=> GetProcessor(accountId, baseacc, pop3acc).PrefetchBodiesAsync(targets, onFetched, cancellationToken);

		/// <inheritdoc/>
		public Task TestConnectionAsync(long accountId, BaseAccountDTO baseacc, Pop3AccountDTO pop3acc, CancellationToken cancellationToken = default)
			=> GetProcessor(accountId, baseacc, pop3acc).TestConnectionAsync(cancellationToken);

		/// <summary>
		/// 保存期限切れのメールをサーバから削除する（低優先）。
		/// 削除前に本文・添付をフル取得して saveFullBeforeDelete で保存させてから DELE する。
		/// </summary>
		public Task<int> ApplyRetentionAsync(BaseAccountDTO baseacc, Pop3AccountDTO pop3acc, long accountId, Func<string, bool> shouldDelete, Func<EmailDTO, Task> saveFullBeforeDelete, CancellationToken cancellationToken = default)
			=> GetProcessor(accountId, baseacc, pop3acc).ApplyRetentionAsync(shouldDelete, saveFullBeforeDelete, cancellationToken);

		/// <summary>生成済みのアカウント別プロセッサ一覧（`cupper tasks list` 用）。</summary>
		public IReadOnlyCollection<CupperTask> GetProcessors() => _processors.All;

		public async ValueTask DisposeAsync()
		{
			await _processors.DisposeAsync().ConfigureAwait(false);
		}
	}
}
