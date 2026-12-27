using Cupper.Core.Tasks;
using Cupper.Data;
using Cupper.Mail.Constants;
using Cupper.Mail.Events;
using Cupper.Mail.Models;
using Cupper.Mail.Services;
using Cupper.Mail.Services.Commands.Db;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Cupper.App
{
	/// <summary>
	/// 1つのメールアカウントの受信を担う CupperTask（1インスタンス＝1アカウント＝1スレッド担当）。
	/// 自身は DB 接続を一切持たず（resource-free）、受信は <see cref="IPop3Service"/>（アカウント別
	/// プロセッサ）、DB 読み取りは <see cref="DbReaderProcessor"/>、書き込みは <see cref="DbWriterProcessor"/>
	/// へコマンドを投げるだけ。したがって何アカウントを並列に走らせても単一接続の同時使用は起きない。
	///
	/// ループは「受信 → 一定間隔待機」を繰り返す（定期ポーリング）。
	/// </summary>
	public sealed class MailReader : CupperTask
	{
		private static readonly TimeSpan PollInterval = TimeSpan.FromMinutes(5);

		private readonly AccountDTO _account;
		private readonly IPop3Service _pop3;
		private readonly IImapService _imap;
		private readonly IDbMailService _dbMail;
		private readonly IDbAttachmentService _dbAttachment;
		private readonly IDbAccountOptionsService _dbOptions;
		private readonly IDbMailFieldService _dbField;
		private readonly IDbSyncLogService _dbSyncLog;
		private readonly DbWriterProcessor _dbWriter;
		private readonly DbReaderProcessor _dbReader;

		/// <summary>1アカウントの受信が完了したとき（新規件数つき）。</summary>
		public event EventHandler<MailLoadingFinishedEventArg> MailLoadingFinised = delegate { };

		/// <summary>1サイクルの受信結果（成功・失敗・スキップを問わず、1サイクルにつき1回）。</summary>
		public event EventHandler<Events.MailReceiveOutcomeEventArg> ReceiveOutcome = delegate { };

		// ポーリング待機を中断して即時受信させるためのシグナル（「今すぐ受信」用）
		private readonly SemaphoreSlim _wake = new(0, int.MaxValue);

		/// <summary>
		/// 認証エラーが連続したときに自動受信を控える間隔。連続 n 回目の失敗の後は
		/// <c>AuthBackoffSteps[min(n, 長さ) - 1]</c> だけ控える（最後の値で頭打ち）。
		/// 認証エラーは設定を直すまで解決せず、毎分の再試行は事業者側のレート制限・一時ロックを招き得るため
		/// （CupperPro CR-2026-08-10-auth-error-backoff）。ネットワーク断などの一時的な失敗には適用しない。
		/// </summary>
		internal static readonly TimeSpan[] AuthBackoffSteps =
		{
			TimeSpan.FromMinutes(1),
			TimeSpan.FromMinutes(5),
			TimeSpan.FromMinutes(15),
			TimeSpan.FromMinutes(60),
		};

		private readonly object _authLock = new();
		private int _authFailures;
		private DateTimeOffset? _authRetryAt;
		private string? _lastAuthError;

		// 1 のとき、次の1サイクルは認証エラーのバックオフを無視してサーバーへ接続する（手動受信）。
		private int _ignoreBackoffOnce;

		/// <summary>バックオフ判定に使う時計（テストで差し替える）。</summary>
		internal TimeProvider Clock { get; set; } = TimeProvider.System;

		/// <summary>
		/// 次のポーリングを待たず、直ちに1サイクル受信させる。
		/// 認証エラーのバックオフ中は、サーバーへ接続せずにそのサイクルを見送る（定期受信・IDLE 通知用）。
		/// </summary>
		public void TriggerNow() => TriggerNow(ignoreBackoff: false);

		/// <summary>
		/// 次のポーリングを待たず、直ちに1サイクル受信させる。
		/// </summary>
		/// <param name="ignoreBackoff">
		/// true なら、認証エラーのバックオフ中でも次の1サイクルはサーバーへ接続する（利用者が明示的に操作した手動受信用）。
		/// </param>
		public void TriggerNow(bool ignoreBackoff)
		{
			if (ignoreBackoff)
				Interlocked.Exchange(ref _ignoreBackoffOnce, 1);
			try { _wake.Release(); }
			catch (SemaphoreFullException) { /* 既に上限。待機中なら次サイクルで受信される */ }
		}

		public MailReader(
			AccountDTO account,
			IPop3Service pop3,
			IImapService imap,
			IDbMailService dbMail,
			IDbAttachmentService dbAttachment,
			IDbAccountOptionsService dbOptions,
			IDbMailFieldService dbField,
			IDbSyncLogService dbSyncLog,
			DbWriterProcessor dbWriter,
			DbReaderProcessor dbReader)
			: base($"Receiver[{account.ID}:{account.BaseAccount.AccountName}]")
		{
			_account = account;
			_pop3 = pop3;
			_imap = imap;
			_dbMail = dbMail;
			_dbAttachment = dbAttachment;
			_dbOptions = dbOptions;
			_dbField = dbField;
			_dbSyncLog = dbSyncLog;
			_dbWriter = dbWriter;
			_dbReader = dbReader;
		}

		/// <summary>アカウント名。</summary>
		public string AccountName => _account.BaseAccount.AccountName;

		/// <summary>受信診断ログのプレフィックス（アカウント種別で振り分け先ファイルが決まる）。</summary>
		private string DiagTag => _account.BaseAccount.AccountType == Constants.EnumAccountType.IMAP ? "[IMAP4]" : "[POP3]";

		/// <summary>
		/// 失敗ログの先頭にプロトコルのプレフィックス（<see cref="DiagTag"/>）を付け、種別別の診断ログにも残るようにする
		/// （振り分けはメッセージ先頭のプレフィックスで行う契約。CupperPro CR-2026-08-10-imap-diag-log-prefix）。
		/// </summary>
		protected override void LogFailure(string commandName, Exception ex)
			=> CpLog.Err($"{DiagTag}[{Name}] コマンド '{commandName}' が失敗しました: {ex.Message}", ex);

		/// <inheritdoc/>
		protected override async Task RunLoopAsync()
		{
			while (!StopToken.IsCancellationRequested)
			{
				var ignoreBackoff = Interlocked.Exchange(ref _ignoreBackoffOnce, 0) == 1;
				await RunCycleAsync(ignoreBackoff, StopToken).ConfigureAwait(false);

				try
				{
					// PollInterval まで待つが、TriggerNow()（受信ボタン等）が来たら即座に抜けて受信する
					var signaled = await _wake.WaitAsync(PollInterval, StopToken).ConfigureAwait(false);
					if (signaled)
					{
						// 連打されても1サイクルに集約する（溜まったシグナルを捨てる）
						while (_wake.Wait(0)) { }
					}
				}
				catch (OperationCanceledException)
				{
					break;
				}
			}
		}

		/// <summary>
		/// 受信ループの1サイクル。認証エラーのバックオフ中で <paramref name="ignoreBackoff"/> が false なら、
		/// サーバーへ接続せずに見送り、直前の認証エラーを <see cref="Events.MailReceiveOutcomeEventArg.Deferred"/> 付きで通知する
		/// （結末通知は1サイクル1回の契約。見送りは受信を試みていないため sync_logs には記録しない）。
		/// </summary>
		internal async Task RunCycleAsync(bool ignoreBackoff, CancellationToken ct)
		{
			// オフラインなら従来どおり Skipped（ReceiveOnceAsync が判定）を優先し、エラー集合を変えない
			if (!ignoreBackoff && NetworkUtil.IsAvailable()
				&& TryGetAuthDeferral(out var failures, out var retryAt, out var error))
			{
				NotifyOutcome(Constants.EnumReceiveResult.Failed, error, 0, failures, retryAt, deferred: true);
				return;
			}
			await ReceiveOnceAsync(ct).ConfigureAwait(false);
		}

		/// <summary>
		/// 1サイクル分の受信を行い保存件数を返す（失敗しても致命化せず、結果を通知して継続）。
		/// 明示的な呼び出しのため、認証エラーのバックオフ中でも必ずサーバーへ接続する。
		/// </summary>
		public async Task<int> ReceiveOnceAsync(CancellationToken ct = default)
		{
			// オフライン時はこのサイクルをスキップ（エラー扱いにしない）
			if (!NetworkUtil.IsAvailable())
			{
				CpLog.Debug($"{DiagTag} オフラインのため受信をスキップ(acct={_account.ID})");
				NotifyOutcome(Constants.EnumReceiveResult.Skipped, null, 0);
				return 0;
			}

			var startedTick = DateTime.UtcNow.Ticks;
			int savedCount = 0;
			try
			{
				// 既に保存済みの UID を取得して重複ダウンロードを避ける（読み取りは reader プロセッサ経由）
				var existingUids = await _dbReader.Enqueue(
					new GetExistingUidsCommand(_account.ID, _dbMail)).ConfigureAwait(false);

				switch (_account.BaseAccount.AccountType)
				{
					case Constants.EnumAccountType.POP3:
						// POP3 は空UIDL 対策として message_id 既知集合も渡す（uid が空でも既知なら再保存しない）。
						var existingMessageIds = await _dbReader.Enqueue(
							new GetExistingMessageIdsCommand(_account.ID, _dbMail)).ConfigureAwait(false);
						await _pop3.ReceiveMailListAsync(
							_account.ID, _account.BaseAccount, _account.Pop3Account, existingUids, existingMessageIds,
							(email) =>
							{
								// 受信1件ごとに DB writer へ保存を投げる（投げっぱなし・スループット優先）
								SaveOneMail(email);
								savedCount++;
								return Task.CompletedTask;
							}).ConfigureAwait(false);
						break;

					case Constants.EnumAccountType.IMAP:
						await _imap.ReceiveMailListAsync(
							_account.ID, _account.BaseAccount, _account.ImapAccount, existingUids,
							(email) =>
							{
								SaveOneMail(email);
								savedCount++;
								return Task.CompletedTask;
							}).ConfigureAwait(false);

						// システムフォルダ限定の複数フォルダ対応(Sent/Trash/Junk)。サーバ非対応フォルダは
						// ImapService 側で 0 件として吸収されるため、ここでは3フォルダとも同じ扱いでよい。
						await _imap.ReceiveSystemFolderMailListAsync(
							_account.ID, _account.BaseAccount, _account.ImapAccount, EnumImapSystemFolder.Sent, existingUids,
							(email) =>
							{
								SaveOneMail(email with { IsSent = true });
								savedCount++;
								return Task.CompletedTask;
							}).ConfigureAwait(false);

						await _imap.ReceiveSystemFolderMailListAsync(
							_account.ID, _account.BaseAccount, _account.ImapAccount, EnumImapSystemFolder.Trash, existingUids,
							async (email) =>
							{
								await SaveThenMarkAsync(email, markDeleted: true).ConfigureAwait(false);
								savedCount++;
							}).ConfigureAwait(false);

						await _imap.ReceiveSystemFolderMailListAsync(
							_account.ID, _account.BaseAccount, _account.ImapAccount, EnumImapSystemFolder.Junk, existingUids,
							async (email) =>
							{
								await SaveThenMarkAsync(email, markDeleted: false).ConfigureAwait(false);
								savedCount++;
							}).ConfigureAwait(false);
						break;
				}

				// 保存は writer へ投げっぱなし(Post)のため、完了通知の前に writer をバリア同期して
				// 保存をコミットさせる（単一コンシューマFIFOなので await すれば直前の保存は全処理済み）。
				// これをしないと、完了直後に一覧を再取得しても新着がまだ DB に無い。
				if (savedCount > 0)
					await _dbWriter.Enqueue("ReceiveFlushBarrier",
						(res, ct) => Task.FromResult(true)).ConfigureAwait(false);

				// IMAP のフラグ同期（pull：is_read/is_starred のみ）。新規保存直後の行も対象にするため
				// バリア同期の後に呼ぶ（新規メールの \Seen 等をここで初期反映できる）。
				if (_account.BaseAccount.AccountType == Constants.EnumAccountType.IMAP)
					await SyncImapFlagsAsync(ct).ConfigureAwait(false);

				MailLoadingFinised(this, new MailLoadingFinishedEventArg(AccountName, savedCount));

				// 保存期限切れメールをサーバから削除（受信・保存の後に実行）
				await ApplyRetentionAsync(ct).ConfigureAwait(false);

				// 受信サイクルを記録（成功）
				RecordSyncLog(startedTick, savedCount, "ok", string.Empty);

				// 成功を通知（このアカウントのエラーは解消。認証エラーのバックオフも解除）
				ResetAuthBackoff();
				NotifyOutcome(Constants.EnumReceiveResult.Success, null, savedCount);
			}
			catch (Exception ex) when (IsAuthenticationFailure(ex))
			{
				// 認証エラーは設定を直すまで解決しない。自動受信を控え、同じ理由が続く間はスタックトレースを繰り返さない。
				var (failures, retryAt, repeated) = RecordAuthFailure(ex.Message);
				var next = retryAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
				if (repeated)
				{
					CpLog.Warn($"{DiagTag} 認証エラーが続いています(acct={_account.ID}, {failures}回連続): {ex.Message} 次回の自動受信は {next} 以降です。");
				}
				else
				{
					OnFailure("Receive", ex);
					CpLog.Warn($"{DiagTag} 認証エラーのため自動受信を {next} まで控えます(acct={_account.ID}, {failures}回連続)。アカウント設定の更新または手動受信で直ちに再試行します。");
				}
				RecordSyncLog(startedTick, savedCount, "error", ex.Message);
				NotifyOutcome(Constants.EnumReceiveResult.Failed, ex.Message, savedCount, failures, retryAt, deferred: false);
			}
			catch (Exception ex)
			{
				// 接続エラー等の一時的な失敗は致命化せず、失敗として通知して次サイクルへ（バックオフしない）
				OnFailure("Receive", ex);
				RecordSyncLog(startedTick, savedCount, "error", ex.Message);
				NotifyOutcome(Constants.EnumReceiveResult.Failed, ex.Message, savedCount);
			}
			return savedCount;
		}

		/// <summary>
		/// 例外が認証エラー（MailKit の <see cref="MailKit.Security.AuthenticationException"/>）か。
		/// 内部例外・<see cref="AggregateException"/> の中も辿る。
		/// </summary>
		internal static bool IsAuthenticationFailure(Exception ex)
		{
			for (Exception? e = ex; e != null; e = e.InnerException)
			{
				if (e is MailKit.Security.AuthenticationException) return true;
				if (e is AggregateException agg) return agg.InnerExceptions.Any(IsAuthenticationFailure);
			}
			return false;
		}

		/// <summary>認証エラーを1回記録し、連続回数・次回の自動受信時刻・直前と同じ理由かを返す。</summary>
		private (int Failures, DateTimeOffset RetryAt, bool Repeated) RecordAuthFailure(string message)
		{
			lock (_authLock)
			{
				var repeated = _authFailures > 0 && string.Equals(_lastAuthError, message, StringComparison.Ordinal);
				_authFailures++;
				_lastAuthError = message;
				var step = AuthBackoffSteps[Math.Min(_authFailures, AuthBackoffSteps.Length) - 1];
				var retryAt = Clock.GetUtcNow() + step;
				_authRetryAt = retryAt;
				return (_authFailures, retryAt, repeated);
			}
		}

		/// <summary>認証エラーのバックオフ中なら true と、連続回数・次回時刻・直前の理由を返す。</summary>
		private bool TryGetAuthDeferral(out int failures, out DateTimeOffset retryAt, out string? error)
		{
			lock (_authLock)
			{
				failures = _authFailures;
				retryAt = _authRetryAt ?? default;
				error = _lastAuthError;
				return _authRetryAt is { } at && Clock.GetUtcNow() < at;
			}
		}

		private void ResetAuthBackoff()
		{
			lock (_authLock)
			{
				_authFailures = 0;
				_authRetryAt = null;
				_lastAuthError = null;
			}
		}

		/// <summary>
		/// このサイクルの結末を <see cref="ReceiveOutcome"/> で通知する。
		/// 購読側の例外はここで止める。成功通知は <see cref="ReceiveOnceAsync"/> の try 内で行うため、
		/// ハンドラが投げると同じサイクルが失敗へ化けて「成功→失敗」の二重通知になり、
		/// sync_logs にも ok と error が二重に記録される（本イベントは1サイクル1回が契約）。
		/// </summary>
		private void NotifyOutcome(
			Constants.EnumReceiveResult result, string? error, int savedCount,
			int authFailures = 0, DateTimeOffset? nextAttemptAt = null, bool deferred = false)
		{
			try
			{
				ReceiveOutcome(this, new Events.MailReceiveOutcomeEventArg(AccountName, result, error, savedCount)
				{
					ConsecutiveAuthFailures = authFailures,
					NextAttemptAt = nextAttemptAt,
					Deferred = deferred,
				});
			}
			catch (Exception ex)
			{
				CpLog.Err($"{DiagTag} 受信結果の通知でハンドラが例外を投げました(acct={_account.ID}): {ex.Message}", ex);
			}
		}

		/// <summary>受信サイクル1件を sync_logs に記録する（writer へ投げっぱなし）。</summary>
		private void RecordSyncLog(long startedTick, int savedCount, string status, string message)
		{
			var dto = new SyncLogDTO
			{
				AccountId      = _account.ID,
				AccountType    = _account.BaseAccount.AccountType.ToString(),
				AccountName    = AccountName,
				StartedAtTick  = startedTick,
				FinishedAtTick = DateTime.UtcNow.Ticks,
				SavedCount     = savedCount,
				Status         = status,
				Message        = message ?? string.Empty,
			};
			_dbWriter.Post(new InsertSyncLogCommand(dto, _dbSyncLog));
		}

		/// <summary>メール1件とその添付・ヘッダフィールドを、DB writer に保存コマンドとして投げる（投げっぱなし）。</summary>
		private void SaveOneMail(EmailDTO mail)
		{
			_dbWriter.Post(new SaveMailUnitCommand(mail, AccountName, _dbMail, _dbField, _dbAttachment));
		}

		/// <summary>
		/// IMAP の Trash/Junk（システムフォルダ限定の複数フォルダ対応）専用の保存経路。
		/// <see cref="EmailDTO"/> には is_deleted/spam_status が無く INSERT 時に既定値(0)で入るため、
		/// 保存後に採番された ID を待ち受けてから、既存の <see cref="DeleteMailUnitCommand"/>／
		/// <see cref="SetSpamStatusCommand"/> をそのまま使い回してフラグを立てる（投げっぱなし）。
		/// INBOX/Sent より件数がずっと少ないため、1件ずつ ID を await する設計で性能上問題ない。
		/// </summary>
		private async Task SaveThenMarkAsync(EmailDTO mail, bool markDeleted)
		{
			var id = await _dbWriter.Enqueue(new SaveMailUnitCommand(mail, AccountName, _dbMail, _dbField, _dbAttachment)).ConfigureAwait(false);
			if (markDeleted)
				_dbWriter.Post(new DeleteMailUnitCommand(id, _dbMail));
			else
				_dbWriter.Post(new SetSpamStatusCommand(id, 2, _dbMail)); // 2 = スパム判定済み（DbMailService.FolderWhere と同じ規約）
		}

		/// <summary>
		/// IMAP フラグ同期の pull 側：ローカルの is_read/is_starred とサーバの \Seen/\Flagged が
		/// 食い違う行だけを更新する。DB コマンドを直接（<see cref="CupperFacade"/> を経由せず）呼ぶことで、
		/// pull による更新が push を再度呼ばない（ピンポンしない）ようにしている。
		/// 失敗しても受信サイクル自体は継続する（既存メールの表示・保存には影響しない）。
		/// </summary>
		private async Task SyncImapFlagsAsync(CancellationToken ct)
		{
			try
			{
				var local = await _dbReader.Enqueue(
					new GetFlagSyncInfoCommand(_account.ID, _dbMail)).ConfigureAwait(false);
				if (local.Count == 0) return;

				var uids = local.Select(m => m.Uid).ToList();
				var server = await _imap.FetchFlagsAsync(
					_account.ID, _account.BaseAccount, _account.ImapAccount, uids, ct).ConfigureAwait(false);
				if (server.Count == 0) return;

				int updated = 0;
				foreach (var m in local)
				{
					if (!server.TryGetValue(m.Uid, out var flags)) continue;
					if (flags.IsRead != m.IsRead)
					{
						_dbWriter.Post(new SetReadCommand(m.Id, flags.IsRead, _dbMail));
						updated++;
					}
					if (flags.IsStarred != m.IsStarred)
					{
						_dbWriter.Post(new SetStarredCommand(m.Id, flags.IsStarred, _dbMail));
						updated++;
					}
				}

				if (updated > 0)
					CpLog.Debug($"{DiagTag} IMAP フラグ同期(acct={_account.ID}): {updated} 件のフラグをサーバ側へ合わせました。");
			}
			catch (Exception ex)
			{
				CpLog.Warn($"{DiagTag} IMAP フラグの取り込みに失敗しました(acct={_account.ID}): {ex.Message}");
			}
		}

		/// <summary>
		/// 保存オプションに従い、保存期限切れメールをサーバから削除する（POP3/IMAP 共通）。
		/// 判定ロジック（shouldDelete の組み立て）は DB ベースでプロトコル非依存。
		/// 読み取りは reader、削除前の本文保存は writer（完了を待ってから削除）に集約する。
		/// 注意: IMAP のサーバ削除は全クライアント共通（他端末からも見えなくなる）。対象は INBOX のみ。
		/// </summary>
		private async Task ApplyRetentionAsync(CancellationToken ct)
		{
			var accountType = _account.BaseAccount.AccountType;
			if (accountType != Constants.EnumAccountType.POP3 && accountType != Constants.EnumAccountType.IMAP)
				return;

			var opt = await _dbReader.Enqueue(
				new GetAccountOptionsCommand(_account.ID, _dbOptions)).ConfigureAwait(false);
			if (opt == null) return;

			var saving = (Constants.EnumSavingOption)opt.SavingOption;

			var metas = await _dbReader.Enqueue(
				new GetRetentionInfoCommand(_account.ID, _dbMail)).ConfigureAwait(false);
			if (metas.Count == 0) return;

			var byUid = new Dictionary<string, (long Id, long Tick)>();
			foreach (var m in metas)
				byUid[m.Uid] = (m.Id, m.SentTick);

			Func<string, bool> shouldDelete;
			switch (saving)
			{
				case Constants.EnumSavingOption.NoSave:
					shouldDelete = uid => byUid.ContainsKey(uid);
					break;

				case Constants.EnumSavingOption.SaveAndDeleteByDate:
					if (opt.MailSavingDays <= 0) return;
					var cutoff = DateTime.UtcNow.AddDays(-opt.MailSavingDays).Ticks;
					shouldDelete = uid => byUid.TryGetValue(uid, out var m) && m.Tick > 0 && m.Tick < cutoff;
					break;

				case Constants.EnumSavingOption.SaveAndDeleteByCount:
					if (opt.MailSavingMails <= 0) return;
					var keep = metas.OrderByDescending(x => x.SentTick)
									 .Take(opt.MailSavingMails)
									 .Select(x => x.Uid)
									 .ToHashSet();
					shouldDelete = uid => byUid.ContainsKey(uid) && !keep.Contains(uid);
					break;

				case Constants.EnumSavingOption.SaveAndKeepStarred:
					var starredUids = metas.Where(x => x.IsStarred).Select(x => x.Uid).ToHashSet();
					if (starredUids.Count == 0)
					{
						CpLog.Warn($"{DiagTag} スター付きメールが0件のため、スター保持の削除をスキップしました（全削除防止）。");
						return;
					}
					shouldDelete = uid => byUid.ContainsKey(uid) && !starredUids.Contains(uid);
					break;

				default:
					return;
			}

			// 削除前保存コールバック（POP3/IMAP 共通。full.Pop3Uid は各プロトコルの保存形式の UID）
			Func<EmailDTO, Task> saveBeforeDelete = async (full) =>
			{
				if (!byUid.TryGetValue(full.Pop3Uid, out var m) || m.Id == 0) // ID=0 は完全削除済み（保存先の行がない）
					return;

				// サーバ削除より前に確実にコミットさせるため writer の完了を待つ（パターンA）
				await _dbWriter.Enqueue(new SaveBodyUnitCommand(
					"SaveBodyBeforeDelete", m.Id, full.TextBody, full.HtmlBody, full.OriginHash, full.Attachments, _dbMail, _dbAttachment)).ConfigureAwait(false);
			};

			if (accountType == Constants.EnumAccountType.POP3)
			{
				await _pop3.ApplyRetentionAsync(
					_account.BaseAccount, _account.Pop3Account, _account.ID,
					shouldDelete, saveBeforeDelete, ct).ConfigureAwait(false);
			}
			else
			{
				await _imap.ApplyRetentionAsync(
					_account.BaseAccount, _account.ImapAccount, _account.ID,
					shouldDelete, saveBeforeDelete, ct).ConfigureAwait(false);
			}
		}
	}
}
