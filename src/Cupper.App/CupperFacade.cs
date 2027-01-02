using Cupper.Core.Tasks;
using Cupper.Mail.Constants;
using Cupper.Data;
using Cupper.Mail.Services;
using Cupper.Mail.Services.Commands.Db;
using Cupper.Mail.Services.Smtp;
using Cupper.Mail.Models;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Cupper.App
{
	/// <summary>
	/// アプリのデータ層ファサード。依存はコンストラクタ注入で受け取る
	/// （生成・配線は各実行アプリ（CupperStorm 等）のコンポジションルートが行う。
	/// 　ライブラリ側には組み立てコードを置かない）。
	/// 書き込みは DB writer プロセッサ（<see cref="DbWriterProcessor"/>）へ直列化し、
	/// 読み取りは短命の接続で直接行う（WAL の並行読みを活かす）。
	/// </summary>
	public partial class CupperFacade
	{
		private readonly AccountManager _accountManager;
		private readonly IDbMailService _dbMail;
		private readonly IDbAttachmentService _dbAttachment;
		private readonly IDbMailFieldService _dbField;
		private readonly IDbAccountOptionsService _dbAccountOptions;
		private readonly IDbAllowedDomainService _dbAllowedDomain;
		private readonly IDomainReputationService _domainReputation;
		private readonly IPop3Service _pop3;
		private readonly IImapService _imap;
		private readonly IDbFolderService _dbFolder;
		private readonly IDbFolderRuleService _dbFolderRule;
		private readonly IDbMailAttributeService _dbMailAttribute;
		private readonly DbWriterProcessor _dbWriter;
		private readonly IDbSyncLogService _dbSyncLog;
		private readonly ISmtpService _smtp;
		private readonly SmtpSendProcessor _smtpSender;
		private readonly IAttachmentScanner _attachmentScanner;
		/// <summary>ビュー条件の継承解決・保存前検証（接続注入。Cupper.Mail 側に置いて GUI/CLI で共通化する）。</summary>
		private readonly ViewFolderRuleService _viewRules;

		public AccountManager AccountManager => _accountManager;

		/// <summary>SMTP 送信プロセッサ（進捗購読・ジョブ投入用）。</summary>
		public SmtpSendProcessor SmtpSender => _smtpSender;

		public CupperFacade(
			AccountManager accountManager,
			IDbMailService dbMail,
			IDbAttachmentService dbAttachment,
			IDbMailFieldService dbField,
			IDbAccountOptionsService dbAccountOptions,
			IDbAllowedDomainService dbAllowedDomain,
			IDomainReputationService domainReputation,
			IPop3Service pop3,
			IImapService imap,
			IDbFolderService dbFolder,
			IDbFolderRuleService dbFolderRule,
			IDbMailAttributeService dbMailAttribute,
			DbWriterProcessor dbWriter,
			IDbSyncLogService dbSyncLog,
			ISmtpService smtp,
			SmtpSendProcessor smtpSender,
			IAttachmentScanner? attachmentScanner = null)
		{
			_accountManager = accountManager;
			_dbMail = dbMail;
			_dbAttachment = dbAttachment;
			_dbField = dbField;
			_dbAccountOptions = dbAccountOptions;
			_dbAllowedDomain = dbAllowedDomain;
			_domainReputation = domainReputation;
			_pop3 = pop3;
			_imap = imap;
			_dbFolder = dbFolder;
			_dbFolderRule = dbFolderRule;
			_dbMailAttribute = dbMailAttribute;
			_dbWriter = dbWriter;
			_dbSyncLog = dbSyncLog;
			_smtp = smtp;
			_smtpSender = smtpSender;
			_attachmentScanner = attachmentScanner ?? new NullAttachmentScanner();
			_viewRules = new ViewFolderRuleService(dbFolder, dbFolderRule, dbMailAttribute);
		}

		/// <summary>
		/// 指定アカウントの SMTP 設定でメール送信ジョブをキュー投入する（非同期・進捗は SmtpSender のイベントで通知）。
		/// </summary>
		public SmtpSendJob EnqueueSend(int accountId, SendMessageDTO message, string clientToken)
		{
			var account = _accountManager.GetAccountById(accountId)
				?? throw new InvalidOperationException($"アカウントが見つかりません (ID={accountId})。");
			var toText = (message.To != null && message.To.Count > 0) ? string.Join(", ", message.To) : string.Empty;
			return _smtpSender.EnqueueSend(account.BaseAccount, account.SmtpAccount, message, toText, clientToken);
		}

		/// <summary>
		/// 送信成功したメールを「送信済み」フォルダ用に DB 保存する（is_sent=1・本文取得済み・既読）。
		/// 差出人アドレスからアカウントを解決し、writer へ投げっぱなしで保存する。
		/// </summary>
		public void SaveSentCopy(SmtpSendJob job)
		{
			var account = _accountManager.FindByMailAddress(job.Base?.MailAddress ?? string.Empty);
			if (account == null || job.Message == null) return;
			PostSentCopy(account, job.Message, job.OriginHash, job.MessageId);
		}

		/// <summary>
		/// 指定アカウントの SMTP 設定で直接送信し、成功したら送信済みコピーを保存する（CLI/同期用）。
		/// 送信失敗時は例外を投げる（保存は行わない）。
		/// </summary>
		public async Task SendAndSaveSentAsync(int accountId, SendMessageDTO message, CancellationToken cancellationToken = default)
		{
			var account = _accountManager.GetAccountById(accountId)
				?? throw new InvalidOperationException($"アカウントが見つかりません (ID={accountId})。");
			var result = await _smtp.SendAsync(account.BaseAccount, account.SmtpAccount, message, null, cancellationToken);
			PostSentCopy(account, message, result.OriginHash, result.MessageId);
		}

		/// <summary>
		/// .eml ファイルを指定アカウントから送信し、成功したら送信済みコピーを保存する。
		/// 送信できない内容なら <see cref="FormatException"/>、送信失敗時は例外（いずれも保存は行わない）。
		/// <paramref name="dryRun"/> が true なら検査だけを行い、サーバーへ接続しない。戻り値は .eml の内容と送信済みコピー。
		/// </summary>
		public async Task<(OutgoingEml Eml, EmailDTO SentCopy)> SendEmlAndSaveSentAsync(AccountDTO account, string path, bool dryRun = false, CancellationToken cancellationToken = default)
		{
			var eml = await OutgoingEml.LoadAsync(path, account.BaseAccount, cancellationToken);
			// 控えは送信前に作る。送信後に作ると、読み取れない添付などで失敗したときに、送信済みなのにエラーになる。
			var copy = await eml.ToSentCopyAsync(account);
			if (dryRun) return (eml, copy);

			var result = await _smtp.SendEmlAsync(account.BaseAccount, account.SmtpAccount, eml, cancellationToken);
			copy = copy with { OriginHash = result.OriginHash };
			_dbWriter.Post(new SaveMailUnitCommand(copy, account.BaseAccount.AccountName, _dbMail, _dbField, _dbAttachment));
			return (eml, copy);
		}

		/// <summary>送信メッセージを「送信済み」フォルダ用 EmailDTO にして writer へ投げる（投げっぱなし）。</summary>
		private void PostSentCopy(AccountDTO account, SendMessageDTO msg, string originHash, string messageId)
		{
			var attachments = new List<AttachmentDto>();
			foreach (var a in msg.Attachments)
			{
				int size = 0;
				try { size = Convert.FromBase64String(a.Data).Length; } catch { size = 0; }
				attachments.Add(new AttachmentDto
				{
					Base64Content   = a.Data,
					ContentType     = string.IsNullOrEmpty(a.MimeType) ? "application/octet-stream" : a.MimeType,
					FileName        = a.FileName,
					FileSize        = size,
					CreatedDateText = DateTime.UtcNow.ToString("o"),
					CreatedDateTick = DateTime.UtcNow.Ticks,
				});
			}

			// 送信控え自身もスレッド連鎖に参加できるよう、送ったスレッドヘッダを mail_fields に残す。
			var fields = new Dictionary<string, string>();
			if (!string.IsNullOrWhiteSpace(msg.InReplyTo)) fields["in_reply_to"] = msg.InReplyTo;
			if (!string.IsNullOrWhiteSpace(msg.References)) fields["references"] = msg.References;

			var now = DateTime.Now;
			var email = new EmailDTO
			{
				AccountType  = account.BaseAccount.AccountType,
				AccountID    = account.ID,
				Headers      = new List<string>(),
				// 実際に送信されたメッセージの Message-ID（<> 無し＝受信フル取得パスの保存形式と同じ）。
				// 相手からの返信（In-Reply-To=この ID）が DB 内の送信控えと連鎖できるようになる。
				MessageId    = messageId ?? string.Empty,
				Pop3Uid      = string.Empty,
				BodyFetched  = true,
				OriginHash   = originHash ?? string.Empty,
				Fields       = fields,
				IsRead       = true,
				IsSent       = true,
				From         = new List<string> { account.BaseAccount.MailAddress },
				To           = msg.To ?? new List<string>(),
				Cc           = msg.Cc ?? new List<string>(),
				Subject      = msg.Subject,
				TextBody     = msg.IsHtml ? string.Empty : msg.Body,
				HtmlBody     = msg.IsHtml ? msg.Body : string.Empty,
				SentDate     = now,
				ReceivedDate = now,
				Attachments  = attachments,
			};

			_dbWriter.Post(new SaveMailUnitCommand(email, account.BaseAccount.AccountName, _dbMail, _dbField, _dbAttachment));
		}

		/// <summary>
		/// 作成中のメールを下書き（is_draft=1）として保存し、下書きの mail ID を返す（新規は採番 ID、
		/// 更新は <paramref name="existingDraftId"/> と同じ ID）。<paramref name="existingDraftId"/> が 0 なら新規、
		/// &gt;0 なら既存下書き行を更新する。Pro が返り ID を作成タブに紐付け、次回保存で更新に使うため、
		/// 送信控え（<see cref="PostSentCopy"/>）の「投げっぱなし」とは異なり、writer の完了を待って ID を返す
		/// （<see cref="DbWriterProcessor"/>.Enqueue の完了 Task を await＝コマンドの Completion TCS が ID を返す）。
		/// EmailDTO に持たない Bcc とスレッドヘッダ（in_reply_to/references）は mail_fields(EAV) に保持し、
		/// 再開時に Pro が復元する（in_reply_to/references と同じ方式）。
		/// </summary>
		public Task<long> SaveDraftAsync(int accountId, SendMessageDTO message, long existingDraftId = 0)
		{
			var account = _accountManager.GetAccountById(accountId)
				?? throw new InvalidOperationException($"アカウントが見つかりません (ID={accountId})。");

			var attachments = new List<AttachmentDto>();
			foreach (var a in message.Attachments)
			{
				int size = 0;
				try { size = Convert.FromBase64String(a.Data).Length; } catch { size = 0; }
				attachments.Add(new AttachmentDto
				{
					Base64Content   = a.Data,
					ContentType     = string.IsNullOrEmpty(a.MimeType) ? "application/octet-stream" : a.MimeType,
					FileName        = a.FileName,
					FileSize        = size,
					CreatedDateText = DateTime.UtcNow.ToString("o"),
					CreatedDateTick = DateTime.UtcNow.Ticks,
				});
			}

			// EmailDTO に列を持たない項目は mail_fields に格納し、再開時に Pro が読み出して復元する。
			var fields = new Dictionary<string, string>();
			if (message.Bcc != null && message.Bcc.Count > 0) fields["bcc"] = string.Join(",", message.Bcc);
			if (!string.IsNullOrWhiteSpace(message.InReplyTo)) fields["in_reply_to"] = message.InReplyTo;
			if (!string.IsNullOrWhiteSpace(message.References)) fields["references"] = message.References;

			var now = DateTime.Now;
			var draft = new EmailDTO
			{
				ID           = existingDraftId,
				AccountType  = account.BaseAccount.AccountType,
				AccountID    = account.ID,
				Headers      = new List<string>(),
				MessageId    = string.Empty,
				Pop3Uid      = string.Empty,
				BodyFetched  = true,
				Fields       = fields,
				IsRead       = true,
				IsSent       = false,
				IsDraft      = true,
				From         = new List<string> { account.BaseAccount.MailAddress },
				To           = message.To ?? new List<string>(),
				Cc           = message.Cc ?? new List<string>(),
				Subject      = message.Subject,
				TextBody     = message.IsHtml ? string.Empty : message.Body,
				HtmlBody     = message.IsHtml ? message.Body : string.Empty,
				SentDate     = now,
				ReceivedDate = now,
				Attachments  = attachments,
			};

			return _dbWriter.Enqueue(new UpsertDraftCommand(draft, _dbMail, _dbField, _dbAttachment));
		}

		/// <summary>
		/// 下書き1件を物理削除する（本体＋添付＋mail_fields・復元不可・writer 経由）。
		/// 送信成功後・破棄時に Pro が呼ぶ。
		/// </summary>
		public Task DeleteDraftAsync(long draftId)
			=> _dbWriter.Enqueue(new DeleteDraftCommand(draftId, _dbMail, _dbField, _dbAttachment));

		/// <summary>指定アカウントの SMTP 設定でメールを直接送信する（同期待ち。互換用）。</summary>
		public async Task SendMailAsync(int accountId, SendMessageDTO message, CancellationToken cancellationToken = default)
		{
			var account = _accountManager.GetAccountById(accountId)
				?? throw new InvalidOperationException($"アカウントが見つかりません (ID={accountId})。");
			await _smtp.SendAsync(account.BaseAccount, account.SmtpAccount, message, null, cancellationToken);
		}

		/// <summary>指定アカウントを1サイクル受信し保存件数を返す（CLI 単発・受信タスクは起動しない）。</summary>
		public Task<int> ReceiveOnceAsync(int accountId, CancellationToken cancellationToken = default)
			=> _accountManager.ReceiveOnceAsync(accountId, cancellationToken);

		/// <summary>全アカウントを1サイクル受信し合計保存件数を返す。</summary>
		public Task<int> ReceiveAllOnceAsync(CancellationToken cancellationToken = default)
			=> _accountManager.ReceiveAllOnceAsync(cancellationToken);

		/// <summary>アカウントを読み込み、全アカウントの定期受信タスクを起動する（CupperStorm 常駐用）。</summary>
		public async Task StartBackgroundReceiveAsync()
		{
			using (var conn = MailDbConnection.OpenConnection())
				await _accountManager.ReloadAsync(conn);
			_accountManager.StartReceiving();
		}

		/// <summary>定期受信タスクを停止する。</summary>
		public Task StopBackgroundReceiveAsync() => _accountManager.StopReceiving();

		/// <summary>
		/// 受信サーバー（POP3/IMAP）へ接続して認証できるか確かめる（失敗時は例外）。メールは取得も削除もしない。
		/// </summary>
		public Task TestReceiveConnectionAsync(AccountDTO account, CancellationToken cancellationToken = default)
			=> account.BaseAccount.AccountType == EnumAccountType.IMAP
				? _imap.TestConnectionAsync(account.ID, account.BaseAccount, account.ImapAccount, cancellationToken)
				: _pop3.TestConnectionAsync(account.ID, account.BaseAccount, account.Pop3Account, cancellationToken);

		/// <summary>送信サーバー（SMTP）へ接続して認証できるか確かめる（失敗時は例外）。メールは送信しない。</summary>
		public Task TestSendConnectionAsync(AccountDTO account, CancellationToken cancellationToken = default)
			=> _smtp.TestConnectionAsync(account.BaseAccount, account.SmtpAccount, cancellationToken);

		/// <summary>バックグラウンド受信タスクが起動中か。</summary>
		public bool IsReceiving => _accountManager.IsReceiving;

		/// <summary>受信状況のスナップショット（status 用：アカウント別進捗＋エラー）。</summary>
		public (IReadOnlyList<(string Account, int Current, int Total, bool Done, bool Failed)> Statuses,
				IReadOnlyList<(string Account, string Error)> Errors) GetReceiveStatus()
			=> (_accountManager.SnapshotStatuses(), _accountManager.ErrorsSnapshot());

		/// <summary>全プロセッサのキュー残件スナップショット（tasks list 用）。</summary>
		public IReadOnlyList<(string Name, string State, int Pending)> SnapshotTasks()
		{
			var list = new List<(string Name, string State, int Pending)>();
			void Add(CupperTask t) => list.Add((t.Name, t.State.ToString(), t.PendingCount));
			Add(_dbWriter);
			Add(_smtpSender);
			foreach (var r in _accountManager.SnapshotReaders()) Add(r);
			foreach (var p in _pop3.GetProcessors()) Add(p);
			foreach (var p in _imap.GetProcessors()) Add(p);
			return list;
		}

		/// <summary>添付のウイルススキャン結果（0=未/1=クリーン/2=検出）を保存する（writer 経由）。</summary>
		public Task<bool> UpdateAttachmentScanStatusAsync(long attachmentId, int status)
			=> _dbWriter.Enqueue("UpdateAttachmentScanStatus",
				(conn, ct) => _dbAttachment.UpdateScanStatusAsync(conn, attachmentId, status, ct));

		/// <summary>添付のウイルススキャンが利用可能か（スキャナが注入され、実行できる状態か）。</summary>
		public bool IsAttachmentScanAvailable => _attachmentScanner.IsAvailable;

		/// <summary>添付1件をスキャンし、判定できた場合だけ結果を保存する。</summary>
		public async Task<EnumAttachmentScanStatus> ScanAttachmentAsync(
			AttachmentDto attachment, byte[] content, CancellationToken cancellationToken = default)
		{
			var status = await _attachmentScanner.ScanAsync(attachment.FileName, content, cancellationToken).WaitAsync(cancellationToken);
			if (status != EnumAttachmentScanStatus.NotScanned)
				await UpdateAttachmentScanStatusAsync(attachment.ID, (int)status);
			return status;
		}

		/// <summary>
		/// メールの添付を保存順（ID 順）で返す。メールが無ければ null。
		/// 本文が未取得なら、サーバーから取得して保存し終えてから読む。
		/// </summary>
		/// <exception cref="InvalidOperationException">本文が未取得で、サーバーからも取得できない。</exception>
		public async Task<List<AttachmentDto>?> GetMailAttachmentsAsync(int mailId, CancellationToken cancellationToken = default)
		{
			EmailDTO? mail;
			using (var conn = MailDbConnection.OpenConnection())
				mail = await _dbMail.GetByIdAsync(conn, mailId, cancellationToken);
			if (mail == null) return null;

			if (!mail.BodyFetched)
			{
				var full = await FetchBodyFromServerAsync(mail, cancellationToken);
				if (full == null)
				{
					cancellationToken.ThrowIfCancellationRequested();
					throw new InvalidOperationException($"本文が未取得のメールで、サーバーからも取得できないため、添付を確認できません (ID={mailId})。");
				}
				await _dbWriter.Enqueue(NewSaveBodyOnDemand(mail.ID, full)).WaitAsync(cancellationToken);
			}

			using (var conn = MailDbConnection.OpenConnection())
			{
				var stored = await _dbAttachment.GetByMailIdAsync(conn, mailId, cancellationToken);
				stored.Sort((a, b) => a.ID.CompareTo(b.ID));
				return stored;
			}
		}

		/// <summary>迷惑メール判定結果（0=未判定/1=正常（判定済み）/2=スパム）を保存する（writer 経由）。</summary>
		public Task<bool> SetMailSpamStatusAsync(long mailId, int status)
			=> _dbWriter.Enqueue(new SetSpamStatusCommand(mailId, status, _dbMail));

		/// <summary>
		/// 迷惑メール判定が未実施（spam_status=0）の受信メールを取得する（判定バッチ用・読み取り）。
		/// <paramref name="bodyFetchedOnly"/> が true なら、本文を取得済みのメールだけを対象に
		/// <paramref name="limit"/> 件まで返す（本文のないメールは件数に数えない）。
		/// </summary>
		public Task<List<EmailDTO>> GetSpamCheckPendingMailsAsync(
			OpenedConnection conn, int limit = 200, CancellationToken cancellationToken = default,
			bool bodyFetchedOnly = false)
			=> _dbMail.GetSpamCheckPendingAsync(conn, limit, cancellationToken, bodyFetchedOnly);

		/// <summary>
		/// 期限切れの迷惑メールを添付ごと一括物理削除する（迷惑メールの自動削除・writer 経由）。
		/// <paramref name="cutoffTick"/> より古い（received_date_tick 優先・0 なら sent_date_tick）
		/// spam_status=2 のメールが対象。戻り値＝削除件数。
		/// </summary>
		public Task<long> PurgeJunkMailsAsync(EnumAccountType accountType, long accountId, long cutoffTick)
			=> _dbWriter.Enqueue(new PurgeJunkMailsCommand(accountType.ToString(), accountId, cutoffTick));

		/// <summary>受信サイクルの記録（sync_logs）を新しい順に取得する（読み取り）。</summary>
		public async Task<List<SyncLogDTO>> GetRecentSyncLogsAsync(
			OpenedConnection conn, int limit = 100, CancellationToken cancellationToken = default)
		{
			return await _dbSyncLog.GetRecentAsync(conn, limit, cancellationToken);
		}

		/// <summary>
		/// アカウントを DB から読み込み、受信タスクを起動する。
		/// 例外は内部でログ処理するため呼び出し側へは伝播しない。
		/// </summary>
		public async Task LoadAsync()
		{
			try
			{
				using var conn = MailDbConnection.OpenConnection();

				// load accounts
				await _accountManager.ReloadAsync(conn);

				// 各アカウントの受信タスク（CupperTask）を並列起動する（定期ポーリング）
				_accountManager.StartReceiving();
			}
			catch (Exception ex)
			{
				CpLog.Err($"Failed to load data: {ex.Message}", ex);
			}
		}

		[Obsolete("LoadAsync() を使用してください（async void は完了・例外を呼び出し側で観測できません）。")]
		public async void Load() => await LoadAsync().ConfigureAwait(false); // LoadAsync は例外を内部処理するため async void でも安全

		/// <summary>
		/// 指定アカウントのメール一覧をページ単位で取得する（読み取り）。
		/// </summary>
		public async Task<List<EmailDTO>> GetMailsAsync(
			OpenedConnection conn,
			EnumAccountType accountType,
			long accountId,
			long offset = 0,
			int pageSize = 100,
			string folderType = Cupper.Mail.Constants.FolderTypeNames.Inbox,
			CancellationToken cancellationToken = default)
		{
			return await _dbMail.FindByPage(conn, accountType, accountId, offset, pageSize, folderType, cancellationToken);
		}

		/// <summary>
		/// 全文検索（FTS5）。subject/from/to/body を対象に関連度順で返す（読み取り）。
		/// </summary>
		public async Task<List<EmailDTO>> SearchMailsAsync(
			OpenedConnection conn,
			string query,
			int limit = 200,
			long? accountId = null,
			bool? isDeleted = false,
			CancellationToken cancellationToken = default)
		{
			return await _dbMail.SearchAsync(conn, query, limit, accountId, isDeleted, cancellationToken);
		}

		/// <summary>
		/// アカウント単位のメール集計（総数・未読・スター・ゴミ箱）を取得する（ダッシュボード用・読み取り）。
		/// </summary>
		public async Task<MailCounts> GetMailCountsAsync(
			OpenedConnection conn,
			EnumAccountType accountType,
			long accountId,
			CancellationToken cancellationToken = default)
		{
			return await _dbMail.GetCountsAsync(conn, accountType, accountId, cancellationToken);
		}

		/// <summary>
		/// ビューフォルダ（保存検索）のメール一覧を取得する（読み取り）。
		/// フォルダのルール（<c>folder_rules</c>）と拡張属性の型を読み込んで条件 SQL を組み立て、
		/// 親システムフォルダの範囲に AND して動的に絞り込む。
		/// </summary>
		public async Task<List<EmailDTO>> GetViewFolderMailsAsync(
			EnumAccountType accountType,
			long accountId,
			long folderId,
			string parentFolderType,
			long offset = 0,
			int pageSize = 100,
			CancellationToken cancellationToken = default)
		{
			using var conn = MailDbConnection.OpenConnection();
			var query = await BuildViewFolderQueryAsync(conn, accountId, folderId, cancellationToken);
			return await _dbMail.FindByViewFolderAsync(conn, accountType, accountId, parentFolderType, query, offset, pageSize, cancellationToken);
		}

		/// <summary>ビューフォルダの合致件数（バッジ用・読み取り）。</summary>
		public async Task<long> CountViewFolderAsync(
			EnumAccountType accountType,
			long accountId,
			long folderId,
			string parentFolderType,
			CancellationToken cancellationToken = default)
		{
			using var conn = MailDbConnection.OpenConnection();
			var query = await BuildViewFolderQueryAsync(conn, accountId, folderId, cancellationToken);
			return await _dbMail.CountByViewFolderAsync(conn, accountType, accountId, parentFolderType, query, cancellationToken);
		}

		/// <summary>
		/// フォルダ＋その祖先ビューフォルダ全ての条件を合成して条件クエリを組み立てる。
		/// ネストしたビューは親（祖先）の条件を継承して AND する（保存検索の絞り込みを段階的に強める）。
		/// </summary>
		private async Task<ViewFolderQuery> BuildViewFolderQueryAsync(OpenedConnection conn, long accountId, long folderId, CancellationToken cancellationToken)
		{
			var folders = await _dbFolder.GetByAccountAsync(conn, accountId, cancellationToken);
			var byId = BuildFolderMap(folders);
			var rules = await CollectAncestorRulesAsync(conn, byId, folderId, includeSelf: true, cancellationToken);
			var attrTypes = await _dbMailAttribute.GetTypeMapAsync(conn, cancellationToken);
			return ViewFolderQueryBuilder.Build(rules, attrTypes);
		}

		private static Dictionary<long, FolderDTO> BuildFolderMap(List<FolderDTO> folders)
			=> ViewFolderRuleService.BuildFolderMap(folders);

		private Task<List<FolderRuleDTO>> CollectAncestorRulesAsync(
			OpenedConnection conn, Dictionary<long, FolderDTO> byId, long fromId, bool includeSelf, CancellationToken cancellationToken)
			=> _viewRules.CollectAncestorRulesAsync(conn, byId, fromId, includeSelf, cancellationToken);

		/// <summary>
		/// ルール集合（継承＋自身）が論理的に充足不能（矛盾）かを検査する。矛盾なら日本語メッセージ、無ければ null。
		/// 拡張属性の型を解決して日付/数値の範囲矛盾も判定する。
		/// </summary>
		public async Task<ViewFolderValidator.RuleError?> DetectRuleContradictionAsync(IReadOnlyList<FolderRuleDTO> inherited, IReadOnlyList<FolderRuleDTO> own, CancellationToken cancellationToken = default)
		{
			using var conn = MailDbConnection.OpenConnection();
			var attrTypes = await _dbMailAttribute.GetTypeMapAsync(conn, cancellationToken);
			return ViewFolderValidator.DetectContradiction(inherited, own, attrTypes);
		}

		/// <summary>
		/// ビューフォルダを<b>新規作成</b>する前に条件を検証する（読み取り）。
		/// 親がビューならその継承条件と突き合わせ、システムフォルダなら継承は空として扱う。
		/// 値未入力 → 継承条件との矛盾の順に見て最初のエラーを返す。問題が無ければ null。
		/// </summary>
		public async Task<ViewFolderValidator.RuleError?> ValidateNewViewFolderRulesAsync(
			long accountId, long parentId, IReadOnlyList<FolderRuleDTO> own, CancellationToken cancellationToken = default)
		{
			using var conn = MailDbConnection.OpenConnection();
			return await _viewRules.ValidateForNewAsync(conn, accountId, parentId, own, cancellationToken);
		}

		/// <summary>
		/// <b>既存</b>ビューフォルダの条件を保存する前に検証する（読み取り）。
		/// アカウントと継承条件は <paramref name="folderId"/> から解決する。
		/// 値未入力 → 継承条件との矛盾の順に見て最初のエラーを返す。問題が無ければ null。
		/// 存在しないフォルダ ID は検証せず null を返す（実在チェックは保存側の責務）。
		/// </summary>
		public async Task<ViewFolderValidator.RuleError?> ValidateViewFolderRulesAsync(
			long folderId, IReadOnlyList<FolderRuleDTO> own, CancellationToken cancellationToken = default)
		{
			using var conn = MailDbConnection.OpenConnection();
			return await _viewRules.ValidateForExistingAsync(conn, folderId, own, cancellationToken);
		}

		/// <summary>
		/// 任意のルール集合（継承＋自身）で親システムフォルダ範囲を絞り込んだ現在の合致件数を返す（読み取り）。
		/// 保存前の「0件警告」判定に使う（未保存のルールで件数を試算する）。
		/// 呼び出し側が継承条件と自身の条件を連結して渡す場合は、
		/// <see cref="ViewFolderQueryBuilder.ConcatBlocks"/> で連結すること
		/// （自身の先頭ルールの conj が OR のままだと <c>(継承) OR (自身)</c> になり、保存後の件数と食い違う）。
		/// </summary>
		public async Task<long> CountByRulesAsync(EnumAccountType accountType, long accountId, string parentFolderType,
			IReadOnlyList<FolderRuleDTO> rules, CancellationToken cancellationToken = default)
		{
			using var conn = MailDbConnection.OpenConnection();
			var attrTypes = await _dbMailAttribute.GetTypeMapAsync(conn, cancellationToken);
			var query = ViewFolderQueryBuilder.Build(rules, attrTypes);
			return await _dbMail.CountByViewFolderAsync(conn, accountType, accountId, parentFolderType, query, cancellationToken);
		}

		/// <summary>
		/// 指定フォルダの祖先ビューフォルダ（<paramref name="includeSelf"/> で自身を含むか指定）の
		/// 継承条件を上位→下位の順で返す（矛盾検査・継承表示用）。
		/// </summary>
		public async Task<List<FolderRuleDTO>> GetAncestorRulesAsync(long accountId, long folderId, bool includeSelf, CancellationToken cancellationToken = default)
		{
			using var conn = MailDbConnection.OpenConnection();
			var folders = await _dbFolder.GetByAccountAsync(conn, accountId, cancellationToken);
			var byId = BuildFolderMap(folders);
			return await CollectAncestorRulesAsync(conn, byId, folderId, includeSelf, cancellationToken);
		}

		/// <summary>ビューフォルダの条件（ルール）一覧を取得する（読み取り）。</summary>
		public async Task<List<FolderRuleDTO>> GetFolderRulesAsync(long folderId, CancellationToken cancellationToken = default)
		{
			using var conn = MailDbConnection.OpenConnection();
			return await _dbFolderRule.GetByFolderAsync(conn, folderId, cancellationToken);
		}

		/// <summary>
		/// ビュー条件編集ダイアログ用：対象ビューの名前・自身の条件（編集可）・
		/// 祖先ビューから継承した条件（変更不可・グレー表示用）を返す（読み取り）。
		/// </summary>
		public async Task<(string Name, List<FolderRuleDTO> Own, List<FolderRuleDTO> Inherited)> GetViewFolderEditDataAsync(
			long accountId, long folderId, CancellationToken cancellationToken = default)
		{
			using var conn = MailDbConnection.OpenConnection();
			var folders = await _dbFolder.GetByAccountAsync(conn, accountId, cancellationToken);
			var byId = BuildFolderMap(folders);
			var name = byId.TryGetValue(folderId, out var self) ? self.Name : string.Empty;
			var own = await _dbFolderRule.GetByFolderAsync(conn, folderId, cancellationToken);
			var inherited = await CollectAncestorRulesAsync(conn, byId, folderId, includeSelf: false, cancellationToken);
			return (name, own, inherited);
		}

		/// <summary>
		/// ビューフォルダ作成ダイアログ用：親が継承させる条件（親がビューなら親自身＋その祖先、
		/// システムフォルダなら空）を返す（読み取り・グレー表示用）。
		/// </summary>
		public async Task<List<FolderRuleDTO>> GetInheritedRulesAsync(long accountId, long parentId, CancellationToken cancellationToken = default)
		{
			using var conn = MailDbConnection.OpenConnection();
			var folders = await _dbFolder.GetByAccountAsync(conn, accountId, cancellationToken);
			var byId = BuildFolderMap(folders);
			if (byId.TryGetValue(parentId, out var p) && p.FolderType == FolderTypeNames.View)
				return await CollectAncestorRulesAsync(conn, byId, parentId, includeSelf: true, cancellationToken);
			return new List<FolderRuleDTO>();
		}

		/// <summary>拡張属性の定義一覧を取得する（読み取り）。</summary>
		public async Task<List<MailAttributeDTO>> GetMailAttributesAsync(CancellationToken cancellationToken = default)
		{
			using var conn = MailDbConnection.OpenConnection();
			return await _dbMailAttribute.GetAllAsync(conn, cancellationToken);
		}

		/// <summary>指定メールに付与された拡張属性の値一覧を取得する（読み取り）。</summary>
		public async Task<List<MailAttributeValueDTO>> GetMailAttributeValuesAsync(long mailId, CancellationToken cancellationToken = default)
		{
			using var conn = MailDbConnection.OpenConnection();
			return await _dbMailAttribute.GetValuesByMailAsync(conn, mailId, cancellationToken);
		}

		/// <summary>
		/// 指定アカウントのフォルダ一覧（受信トレイ/送信済み/ごみ箱ほか）を取得する。
		/// 取得前にテンプレートのシステムフォルダを用意（冪等）して、既存アカウントでも欠落しないようにする。
		/// </summary>
		public async Task<List<FolderDTO>> GetAccountFoldersAsync(long accountId, CancellationToken cancellationToken = default)
		{
			await _dbWriter.Enqueue(new EnsureSystemFoldersCommand(accountId, _dbFolder));
			using var conn = MailDbConnection.OpenConnection();
			return await _dbFolder.GetByAccountAsync(conn, accountId, cancellationToken);
		}

		/// <summary>
		/// ビューフォルダ（保存検索）を作成する（書き込み・writer 経由）。
		/// 親システムフォルダ（<paramref name="parentId"/>）配下に <c>folder_type='view'</c>・<c>is_system=0</c> で作成し、
		/// 条件（<paramref name="rules"/>）を併せて保存する。戻り値＝新規フォルダID。
		/// </summary>
		public Task<long> CreateViewFolderAsync(long accountId, long parentId, string name, IReadOnlyList<FolderRuleDTO>? rules, CancellationToken cancellationToken = default)
		{
			var folder = new FolderDTO
			{
				AccountId     = accountId,
				ParentId      = parentId,
				FolderType    = FolderTypeNames.View,
				Name          = name ?? string.Empty,
				SortOrder     = 0,
				IsSystem      = false,
				CreatedAtTick = DateTime.UtcNow.Ticks,
			};
			return _dbWriter.Enqueue(new CreateViewFolderCommand(folder, rules ?? new List<FolderRuleDTO>(), _dbFolder, _dbFolderRule));
		}

		/// <summary>ビューフォルダの条件（ルール）を丸ごと保存する（書き込み・writer 経由）。システムフォルダは編集不可。</summary>
		public Task<bool> SaveViewFolderRulesAsync(long folderId, IReadOnlyList<FolderRuleDTO> rules, CancellationToken cancellationToken = default)
			=> _dbWriter.Enqueue(new ReplaceFolderRulesCommand(folderId, rules ?? new List<FolderRuleDTO>(), _dbFolderRule, _dbFolder));

		/// <summary>
		/// ビューフォルダ（保存検索）を削除する（条件 folder_rules も併せて削除・writer 経由）。
		/// 子を持つビューは削除不可（InvalidOperationException）。システムフォルダ・ビュー以外は false。
		/// </summary>
		public Task<bool> DeleteViewFolderAsync(long folderId, CancellationToken cancellationToken = default)
			=> _dbWriter.Enqueue(new DeleteViewFolderCommand(folderId, _dbFolder, _dbFolderRule));

		/// <summary>メールに拡張属性の値を設定する（UPSERT・空なら未設定に戻す・writer 経由）。</summary>
		public Task<bool> SetMailAttributeValueAsync(long mailId, long attributeId, string value, CancellationToken cancellationToken = default)
			=> _dbWriter.Enqueue(new SetMailAttributeValueCommand(mailId, attributeId, value, _dbMailAttribute));

		/// <summary>拡張属性の定義を追加する（writer 経由）。戻り値＝新規属性ID。</summary>
		public Task<long> AddMailAttributeAsync(MailAttributeDTO dto, CancellationToken cancellationToken = default)
			=> _dbWriter.Enqueue(new InsertMailAttributeCommand(dto, _dbMailAttribute));

		/// <summary>拡張属性の定義を更新する（writer 経由）。</summary>
		public Task<bool> UpdateMailAttributeAsync(MailAttributeDTO dto, CancellationToken cancellationToken = default)
			=> _dbWriter.Enqueue(new UpdateMailAttributeCommand(dto, _dbMailAttribute));

		/// <summary>
		/// 拡張属性の定義を削除する（その属性の全メール値も連動削除・writer 経由）。
		/// ビューの条件から参照されている場合は <see cref="InvalidOperationException"/>。
		/// </summary>
		/// <remarks>
		/// 新しい呼び出し元は <see cref="TryDeleteMailAttributeAsync"/> を使うこと。
		/// こちらは参照ありの拒否を writer コマンド内の例外で表現するため、想定内の拒否のたびに
		/// 失敗カウント加算とスタックトレース付き <c>CpLog.Err</c> が出る。既存の呼び出し元
		/// （CupperPro の拡張属性パネル）のために残している。
		/// </remarks>
		public Task<bool> DeleteMailAttributeAsync(long attributeId, CancellationToken cancellationToken = default)
			=> _dbWriter.Enqueue(new DeleteMailAttributeCommand(attributeId, _dbMailAttribute));

		/// <summary>
		/// 拡張属性の定義を削除する（その属性の全メール値も連動削除・writer 経由）。
		/// ビューの条件から参照されている場合は<b>例外ではなく</b> <see cref="MailAttributeDeleteResult"/> で拒否を返す。
		/// 参照チェックは writer へ投入する前に読み取り接続で行うため、想定内の拒否では writer が動かず、
		/// 失敗カウントもエラーログも増えない。
		/// </summary>
		public async Task<MailAttributeDeleteResult> TryDeleteMailAttributeAsync(long attributeId, CancellationToken cancellationToken = default)
		{
			using (var conn = MailDbConnection.OpenConnection())
			{
				var referencing = await _dbMailAttribute.GetReferencingViewNamesAsync(conn, attributeId, cancellationToken);
				if (referencing.Count > 0)
					return MailAttributeDeleteResult.Rejected(referencing);
			}

			// ここから先の失敗は想定外（事前チェックとの競合・DB エラー）なので、例外のまま呼び出し元へ返す。
			var deleted = await _dbWriter.Enqueue(new DeleteMailAttributeCommand(attributeId, _dbMailAttribute));
			return deleted ? MailAttributeDeleteResult.Success() : MailAttributeDeleteResult.NotDeleted(attributeId);
		}

		/// <summary>
		/// 拡張属性の定義編集（削除・更新・追加）をまとめて反映する（1トランザクション・writer 経由）。
		/// <b>全件成功か、何も変えないかのどちらか</b>で、部分適用は起こらない。
		/// </summary>
		/// <remarks>
		/// 1件ずつ <see cref="AddMailAttributeAsync"/> / <see cref="UpdateMailAttributeAsync"/> /
		/// <see cref="TryDeleteMailAttributeAsync"/> を呼ぶと 1件＝1トランザクションになり、
		/// 途中の拒否や失敗で「一部だけ反映された」状態が残る。定義削除は付与値も道連れにするため、
		/// その部分適用はデータ損失を含み得る。編集ダイアログの OK のように、まとまりで確定させたい
		/// 呼び出し元はこちらを使うこと。1件だけ操作する呼び出し元は従来の API のままでよい。
		///
		/// 削除の参照チェックは書き込みを始める前に全件行い、1件でも参照されていれば
		/// <c>Applied=false</c> ＋ <c>RejectedDeleteIds</c> を返す（DB は無変更）。
		/// </remarks>
		public Task<MailAttributeBatchResult> ApplyMailAttributeBatchAsync(MailAttributeBatch batch, CancellationToken cancellationToken = default)
			=> _dbWriter.Enqueue(new ApplyMailAttributeBatchCommand(batch, _dbMailAttribute));

		/// <summary>
		/// メールのスターフラグを設定する（書き込み・writer 経由）。IMAP アカウントのメールなら、
		/// DB 書き込み成功後にサーバへの \Flagged 反映を writer へ投げっぱなしで積む（失敗しても
		/// 本メソッドの結果には影響しない。次回受信サイクルの pull で最終的に整合する）。
		/// </summary>
		public async Task<bool> SetMailStarredAsync(int mailId, bool starred, CancellationToken cancellationToken = default)
		{
			var ok = await _dbWriter.Enqueue(new SetStarredCommand(mailId, starred, _dbMail)).ConfigureAwait(false);
			if (ok) _dbWriter.Post(new PushImapFlagCommand(mailId, seen: null, starred: starred, _dbMail, _accountManager, _imap));
			return ok;
		}

		/// <summary>
		/// メールの既読フラグを設定する（書き込み・writer 経由）。IMAP アカウントのメールなら、
		/// DB 書き込み成功後にサーバへの \Seen 反映を writer へ投げっぱなしで積む（失敗しても
		/// 本メソッドの結果には影響しない。次回受信サイクルの pull で最終的に整合する）。
		/// </summary>
		public async Task<bool> SetMailReadAsync(int mailId, bool read, CancellationToken cancellationToken = default)
		{
			var ok = await _dbWriter.Enqueue(new SetReadCommand(mailId, read, _dbMail)).ConfigureAwait(false);
			if (ok) _dbWriter.Post(new PushImapFlagCommand(mailId, seen: read, starred: null, _dbMail, _accountManager, _imap));
			return ok;
		}

		/// <summary>
		/// メール1件をローカルDBから削除する（添付込み・writer 経由）。
		/// </summary>
		public Task<bool> DeleteMailAsync(int mailId, CancellationToken cancellationToken = default)
			=> _dbWriter.Enqueue(new DeleteMailUnitCommand(mailId, _dbMail));

		/// <summary>
		/// ソフト削除されたメールを復元する（ゴミ箱→受信トレイ・writer 経由）。
		/// </summary>
		public Task<bool> RestoreMailAsync(int mailId, CancellationToken cancellationToken = default)
			=> _dbWriter.Enqueue(new RestoreMailUnitCommand(mailId, _dbMail));

		/// <summary>
		/// メール1件を物理削除する（本体＋添付・復元不可・writer 経由）。
		/// </summary>
		public Task<bool> PurgeMailAsync(int mailId, CancellationToken cancellationToken = default)
			=> _dbWriter.Enqueue(new PurgeMailUnitCommand(mailId, _dbMail, _dbAttachment));

		/// <summary>
		/// IDでメール1件を取得する（読み取り）。
		/// </summary>
		public async Task<EmailDTO?> GetMailByIdAsync(
			OpenedConnection conn,
			int mailId,
			CancellationToken cancellationToken = default)
		{
			return await _dbMail.GetByIdAsync(conn, mailId, cancellationToken);
		}

		/// <summary>
		/// メール1件を、本文・添付込みで取得する。
		/// ヘッダーのみ保存済み（body_fetched=0）の場合は、サーバーから本文を取得し、
		/// 表示用に即返しつつ DB への保存は writer へ投げっぱなしで行う（オンデマンド）。
		/// </summary>
		public async Task<EmailDTO?> LoadMailWithBodyAsync(
			int mailId,
			CancellationToken cancellationToken = default)
		{
			EmailDTO? mail;
			using (var conn = MailDbConnection.OpenConnection())
			{
				mail = await _dbMail.GetByIdAsync(conn, mailId, cancellationToken);
				if (mail == null) return null;

				// 保存済みの添付を読み込んで載せる（GetByIdAsync は添付を含まないため）
				var stored = await _dbAttachment.GetByMailIdAsync(conn, mail.ID, cancellationToken);
				if (stored != null && stored.Count > 0)
					mail = mail with { Attachments = stored };
			}

			// 既に本文取得済みならそのまま返す（添付込み）
			if (mail.BodyFetched) return mail;

			var full = await FetchBodyFromServerAsync(mail, cancellationToken);
			if (full == null) return mail; // 取得できない場合はヘッダーのみで表示

			// DB へ本文・添付を保存（表示は full を即返すため、保存は writer へ投げっぱなし）
			_dbWriter.Post(NewSaveBodyOnDemand(mail.ID, full));

			// 本文込みで返す（表示用）
			return full;
		}

		private SaveBodyUnitCommand NewSaveBodyOnDemand(long mailId, EmailDTO full)
			=> new("SaveBodyOnDemand", mailId, full.TextBody, full.HtmlBody, full.OriginHash, full.Attachments, _dbMail, _dbAttachment);

		/// <summary>
		/// サーバーから本文・添付を取得する（保存はしない）。
		/// 取得に失敗（通信エラー・UID消失等）してもヘッダーで開けるよう、例外はログして null を返す。
		/// </summary>
		private async Task<EmailDTO?> FetchBodyFromServerAsync(EmailDTO mail, CancellationToken cancellationToken)
		{
			var account = _accountManager.GetAccountById((int)mail.AccountID);
			if (account == null || string.IsNullOrEmpty(mail.Pop3Uid)) return null;

			try
			{
				return account.BaseAccount.AccountType == EnumAccountType.IMAP
					? await _imap.FetchMailBodyAsync(
						mail.AccountID, account.BaseAccount, account.ImapAccount, mail.Pop3Uid, cancellationToken)
					: await _pop3.FetchMailBodyAsync(
						mail.AccountID, account.BaseAccount, account.Pop3Account, mail.Pop3Uid, cancellationToken);
			}
			catch (Exception ex)
			{
				CpLog.Err($"本文オンデマンド取得に失敗しました (mailId={mail.ID}): {ex.Message}", ex);
				return null;
			}
		}

		/// <summary>
		/// 指定したドメイン群・URL群について、外部コンテンツ読み込みポリシーを返す（読み取り）。
		/// </summary>
		public async Task<List<DomainPolicyDTO>> GetDomainPoliciesAsync(
			IEnumerable<string> domains,
			IEnumerable<string>? urls = null,
			CancellationToken cancellationToken = default)
		{
			var result = new List<DomainPolicyDTO>();
			if (domains == null) return result;

			var domainList = new List<string>(domains);
			var urlList = urls != null ? new List<string>(urls) : new List<string>();

			// スキャナでまとめて評価（Pro が照合するのは urls だけ）
			var policies = await _domainReputation.EvaluateAsync(domainList, urlList, cancellationToken);

			using var conn = MailDbConnection.OpenConnection();
			var allowed = await _dbAllowedDomain.GetAllAsync(conn, cancellationToken);

			foreach (var policy in policies.Values)
			{
				policy.Allowed = allowed.Contains(policy.Domain);
				result.Add(policy);
			}

			return result;
		}

		/// <summary>評判スキャンが利用可能か（Pro スキャナ登録済みで、リンク先の確認が有効）。</summary>
		public bool IsReputationAvailable => _domainReputation.IsAvailable;

		/// <summary>
		/// 評判データの更新をスキャナへ依頼する（`cupper reputation update` の実体）。
		/// OSS 単体（スキャナ未登録）では Unavailable を返す。
		/// </summary>
		public Task<ReputationUpdateResult> UpdateReputationAsync(CancellationToken cancellationToken = default)
			=> _domainReputation.UpdateAsync(cancellationToken);

		/// <summary>
		/// ドメインを許可リストに追加する（書き込み・writer 経由）。
		/// </summary>
		public Task AllowDomainAsync(string domain, CancellationToken cancellationToken = default)
		{
			if (string.IsNullOrWhiteSpace(domain)) return Task.CompletedTask;

			return _dbWriter.Enqueue(new AllowDomainCommand(domain, _dbAllowedDomain));
		}

		/// <summary>
		/// 一覧の表示範囲（先頭 limit 件）のうち本文未取得のメールを、
		/// 1本の接続でまとめてバックグラウンド先読みし、writer 経由で保存する。
		/// 取得できた本文の保存がすべて終わってから完了する（完了直後に DB を読めば本文がある）。
		/// cancellationToken でフォルダ切替時などに中断できるが、その場合も取得済みの本文は保存し終える。
		/// 保存に失敗したメールは body_fetched=0 のまま残り、例外にはしない（失敗は writer がログする）。
		/// </summary>
		public async Task PrefetchListBodiesAsync(
			EnumAccountType accountType,
			long accountId,
			int limit = 30,
			CancellationToken cancellationToken = default)
		{
			IReadOnlyList<(long Id, string Uid)> targets;
			using (var conn = MailDbConnection.OpenConnection())
			{
				targets = await _dbMail.GetUnfetchedTargetsAsync(conn, accountType, accountId, limit, cancellationToken);
			}
			if (targets.Count == 0) return;

			var account = _accountManager.GetAccountById((int)accountId);
			if (account == null) return;

			// 保存は1件ごとには待たず（次の取得を止めない）、最後にまとめて待つ。
			var saves = new List<Task>();
			Func<long, EmailDTO, Task> onFetched = (id, full) =>
			{
				saves.Add(_dbWriter.Enqueue(new SaveBodyUnitCommand(
					"SavePrefetchBody", id, full.TextBody, full.HtmlBody, full.OriginHash, full.Attachments, _dbMail, _dbAttachment)));
				return Task.CompletedTask;
			};

			try
			{
				if (account.BaseAccount.AccountType == EnumAccountType.IMAP)
				{
					await _imap.PrefetchMailBodiesAsync(
						accountId, account.BaseAccount, account.ImapAccount, targets, onFetched, cancellationToken);
				}
				else
				{
					await _pop3.PrefetchMailBodiesAsync(
						accountId, account.BaseAccount, account.Pop3Account, targets, onFetched, cancellationToken);
				}
			}
			finally
			{
				// 中断・失敗時も取得済みの保存は待つ。保存の失敗は writer 側でログ済みのため、ここでは投げない。
				try { await Task.WhenAll(saves); }
				catch (Exception ex) { CpLog.Debug($"先読みした本文の一部を保存できませんでした(acct={accountId}): {ex.Message}"); }
			}
		}

		/// <summary>
		/// 指定アカウントのオプションをDBから取得する（読み取り）。
		/// 存在しない場合はデフォルト値の新規DTOを返す。
		/// </summary>
		public async Task<AccountOptionsDTO> LoadAccountOptionsAsync(
			long accountId,
			CancellationToken cancellationToken = default)
		{
			using var conn = MailDbConnection.OpenConnection();
			return await _dbAccountOptions.GetByAccountIdAsync(conn, accountId, cancellationToken)
				?? new AccountOptionsDTO { AccountId = accountId };
		}

		/// <summary>
		/// アカウントオプションをDBに保存する（書き込み・writer 経由。INSERT / UPDATE を自動判定）。
		/// </summary>
		public Task<long> SaveAccountOptionsAsync(
			AccountOptionsDTO dto,
			CancellationToken cancellationToken = default)
			=> _dbWriter.Enqueue(new SaveAccountOptionsCommand(dto, _dbAccountOptions));

		/// <summary>
		/// アカウントの表示順をまとめて確定する（渡した順に 0 始まりの連番）。存在しない／重複する ID が
		/// あれば何も変えず <c>false</c>。成功時は <see cref="AccountManager.AccountsReordered"/> が発火する。
		/// </summary>
		public Task<bool> ReorderAccountsAsync(
			IReadOnlyList<long> orderedAccountIds,
			CancellationToken cancellationToken = default)
			=> _accountManager.ReorderAccountsAsync(orderedAccountIds, cancellationToken);
	}

	/// <summary>
	/// メール1件の \Seen/\Flagged を IMAP サーバへ反映する（DB writer の単一コンシューマ FIFO へ
	/// 投げっぱなしで積む push コマンド）。DB 書き込みコマンドと同じキューに乗せることで、
	/// 「投げっぱなし」のまま既存のバリア同期パターン（writer へ空コマンドを Enqueue して待つ）で
	/// テストから完了を待てるようにしている（独立した Task をそのまま投げると、テスト側で
	/// 完了を観測する手段がなく、テストプロセスが次のテストの初期化に進んでしまってから
	/// 実行されて競合し得る）。<paramref name="seen"/>/<paramref name="starred"/> は null なら現状維持。
	/// POP3 アカウント・UID 未設定（ローカルのみの行）のメールは何もしない（false を返す）。
	/// </summary>
	internal sealed class PushImapFlagCommand : CommandBase<OpenedConnection, bool>
	{
		private readonly long _mailId;
		private readonly bool? _seen;
		private readonly bool? _starred;
		private readonly IDbMailService _dbMail;
		private readonly AccountManager _accountManager;
		private readonly IImapService _imap;

		public PushImapFlagCommand(long mailId, bool? seen, bool? starred,
			IDbMailService dbMail, AccountManager accountManager, IImapService imap)
		{
			_mailId = mailId;
			_seen = seen;
			_starred = starred;
			_dbMail = dbMail;
			_accountManager = accountManager;
			_imap = imap;
		}

		public override string Name => "PushImapFlag";

		protected override async Task<bool> RunAsync(OpenedConnection conn, CancellationToken ct)
		{
			try
			{
				var mail = await _dbMail.GetByIdAsync(conn, (int)_mailId, ct).ConfigureAwait(false);
				if (mail == null || string.IsNullOrEmpty(mail.Pop3Uid)) return false;

				var account = _accountManager.GetAccountById((int)mail.AccountID);
				if (account == null || account.BaseAccount.AccountType != EnumAccountType.IMAP) return false;

				await _imap.PushFlagsAsync(account.ID, account.BaseAccount, account.ImapAccount, mail.Pop3Uid,
					_seen, _starred, ct).ConfigureAwait(false);
				return true;
			}
			catch (Exception ex)
			{
				CpLog.Warn($"IMAP フラグの反映に失敗しました(mailId={_mailId}): {ex.Message}");
				return false;
			}
		}
	}
}
