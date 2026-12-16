using Cupper.Core.Tasks;
using Cupper.Mail.Models;
using System;
using System.Threading;

namespace Cupper.Mail.Services.Smtp
{
	/// <summary>
	/// SMTP 送信を逐次処理する CupperProcessor。送信ジョブをキュー投入し、
	/// 段階（接続/認証/送信/完了/失敗）を <see cref="JobUpdated"/> / <see cref="JobCompleted"/> で通知する。
	/// 受信(MailReader) と同じ Task/Processor の作法に揃えた送信基盤。
	/// </summary>
	public sealed class SmtpSendProcessor : CupperProcessor<ISmtpService>
	{
		private readonly ISmtpService _smtp;
		private long _seq;

		public SmtpSendProcessor(ISmtpService smtp) : base("SmtpSend")
		{
			_smtp = smtp;
		}

		/// <inheritdoc/>
		protected override ISmtpService Resource => _smtp;

		/// <summary>ジョブの段階が更新されたとき（バックグラウンドスレッド）。</summary>
		public event Action<SmtpSendJob>? JobUpdated;

		/// <summary>ジョブが完了したとき（成功/失敗）。</summary>
		public event Action<SmtpSendJob, bool, string?>? JobCompleted;

		/// <summary>送信ジョブをキューに投入する。即座に Queued ジョブを返す。</summary>
		public SmtpSendJob EnqueueSend(BaseAccountDTO baseacc, SmtpAccountDTO smtpacc, SendMessageDTO message,
			string toText, string clientToken)
		{
			var job = new SmtpSendJob
			{
				Id = Interlocked.Increment(ref _seq),
				ClientToken = clientToken ?? string.Empty,
				ToText = toText ?? string.Empty,
				Subject = message?.Subject ?? string.Empty,
				Base = baseacc,
				Smtp = smtpacc,
				Message = message!,
				Stage = SmtpSendStage.Queued,
			};

			Raise(job);

			Post(new Command<ISmtpService, bool>($"send#{job.Id}", async (smtp, ct) =>
			{
				try
				{
					var result = await smtp.SendAsync(job.Base, job.Smtp, job.Message,
						stage => { job.Stage = stage; Raise(job); }, ct).ConfigureAwait(false);
					job.OriginHash = result.OriginHash;
					job.MessageId = result.MessageId;
					job.Stage = SmtpSendStage.Done;
					Raise(job);
					JobCompleted?.Invoke(job, true, null);
				}
				catch (Exception ex)
				{
					job.Stage = SmtpSendStage.Failed;
					job.Error = ex.Message;
					Raise(job);
					JobCompleted?.Invoke(job, false, ex.Message);
				}
				return true; // 例外は内部処理済み（基底の二重ログを避ける）
			}));

			return job;
		}

		private void Raise(SmtpSendJob job)
		{
			try { JobUpdated?.Invoke(job); } catch { /* 通知購読側の例外は無視 */ }
		}
	}
}
