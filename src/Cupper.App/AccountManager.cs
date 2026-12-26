using Cupper.Core.Tasks;
using Cupper.Data;
using Cupper.Mail.Services;
using Cupper.Mail.Services.Commands.Db;
using Cupper.Mail.Events;
using Cupper.Mail.Models;
using System;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace Cupper.App
{
	public class AccountManager
	{
		private const string DbKey = "cupper_mail";

		private readonly IDbAccountService _db_pop3_acc;
		private readonly IDbAccountOptionsService _db_options;
		private readonly IDbFolderService _db_folder;
		private readonly DbWriterProcessor _dbWriter;

		// 受信タスク生成に必要な依存（接続は持たず、各プロセッサにコマンドを投げる）
		private readonly IPop3Service _pop3;
		private readonly IImapService _imap;
		private readonly IDbMailService _dbMail;
		private readonly IDbAttachmentService _dbAttachment;
		private readonly IDbMailFieldService _dbField;
		private readonly IDbSyncLogService _dbSyncLog;
		private readonly PooledProcessorMap<string, DbReaderProcessor> _dbReaderPool;

		private readonly SemaphoreSlim _lock = new(1, 1);

		private Dictionary<long, AccountDTO> _accounts = new();

		// アカウント別の受信タスクと、現在の受信エラー（アカウント名→理由）
		// _mailReaders は StartReceiving（サービス起動）と DeleteAccountAsync（UI/IPC 起因）等から
		// 並行アクセスされるため、必ず _readersLock で保護する。Dispose はロック外で行う。
		private readonly object _readersLock = new();
		private readonly Dictionary<long, MailReader> _mailReaders = new();
		private readonly object _errLock = new();
		private readonly Dictionary<string, string> _receiveErrors = new();

		// アカウント名 → 受信タスクID（ログのタグ用。MailReader=CupperTask の Id を短縮）
		private readonly Dictionary<string, string> _taskIdByName = new();

		// アカウント名 → 直近の受信状況（受信状況ダイアログを開いた時の初期表示へ反映する）。
		private sealed class LastStatus { public int Current; public int Total; public bool Done; public bool Failed; }
		private readonly object _statusLock = new();
		private readonly Dictionary<string, LastStatus> _lastStatus = new(StringComparer.Ordinal);

		public event EventHandler<AccountAddedEventArg> AccountAdded = delegate { };
		public event EventHandler<AccountUpdatedEventArg> AccountUpdated = delegate { };

		/// <summary>
		/// 表示順の並べ替えが確定したとき（<see cref="ReorderAccountsAsync"/> 成功後に1回）。
		/// 購読側は <see cref="Accounts"/> を読み直して一覧を描き直す。ロック外で発火する。
		/// </summary>
		public event EventHandler AccountsReordered = delegate { };

		/// <summary>受信進捗（アカウント別 POP3 プロセッサ由来を集約）。</summary>
		public event EventHandler<MailLoadingProgressEventArg> MailLoadingProgress = delegate { };

		/// <summary>1アカウントの受信が完了したとき（新規件数つき）。</summary>
		public event EventHandler<MailLoadingFinishedEventArg> MailLoadingFinised = delegate { };

		/// <summary>受信エラー集合が変化したときに、最新スナップショット（失敗アカウント一覧）を通知する。</summary>
		public event EventHandler<MailReceiveCompletedEventArg> Errors = delegate { };

		/// <summary>
		/// 1アカウントの受信サイクルが終わったとき（成功・失敗・スキップを問わず1回）。
		/// 対象は <see cref="StartReceiving"/> / <see cref="ReceiveNow"/> で起動した受信タスクのサイクルで、
		/// CLI 単発の <see cref="ReceiveOnceAsync"/> は対象外。
		/// </summary>
		public event EventHandler<MailReceiveOutcomeEventArg> ReceiveOutcome = delegate { };

		/// <summary>常駐プロセスから届いた受信結果を画面の購読者へ通知する。受信タスクは作らない。</summary>
		public void ApplyRemoteOutcome(MailReceiveOutcomeEventArg outcome)
		{
			lock (_errLock) { _taskIdByName[outcome.Account] = outcome.TaskId; }
			if (outcome.Result == Constants.EnumReceiveResult.Success)
			{
				RecordStatus(outcome.Account, st => { st.Current = st.Total = outcome.SavedCount; st.Done = true; st.Failed = false; });
				MailLoadingFinised(this, new MailLoadingFinishedEventArg(outcome.Account, outcome.SavedCount) { TaskId = outcome.TaskId });
			}
			OnReceiveOutcome(this, outcome);
		}

		public bool IsLoaded { get; private set; } = false;

		public IReadOnlyList<AccountDTO> Accounts
		{
			get
			{
				_lock.Wait();
				try
				{
					return _accounts.Values
						.OrderBy(x => x.SortOrder)
						.ThenBy(x => x.ID)
						.Select(x => x.Clone())
						.ToList()
						.AsReadOnly();
				}
				finally
				{
					_lock.Release();
				}
			}
		}

		public AccountManager(
			IDbAccountService db_pop3_acc,
			IDbAccountOptionsService db_options,
			IDbFolderService db_folder,
			DbWriterProcessor dbWriter,
			IPop3Service pop3,
			IImapService imap,
			IDbMailService dbMail,
			IDbAttachmentService dbAttachment,
			IDbMailFieldService dbField,
			IDbSyncLogService dbSyncLog,
			PooledProcessorMap<string, DbReaderProcessor> dbReaderPool)
		{
			_db_pop3_acc = db_pop3_acc;
			_db_options = db_options;
			_db_folder = db_folder;
			_dbWriter = dbWriter;
			_pop3 = pop3;
			_imap = imap;
			_dbMail = dbMail;
			_dbAttachment = dbAttachment;
			_dbField = dbField;
			_dbSyncLog = dbSyncLog;
			_dbReaderPool = dbReaderPool;

			// アカウント別 POP3/IMAP プロセッサ由来の進捗を集約して再公開する（タスクIDを付与＋直近状況を記録）
			_pop3.MailLoadingProgress += (s, e) => { e.TaskId = LookupTaskId(e.Account); RecordStatus(e.Account, st => { st.Current = e.Current; st.Total = e.Total; st.Done = false; st.Failed = false; }); MailLoadingProgress(this, e); };
			_imap.MailLoadingProgress += (s, e) => { e.TaskId = LookupTaskId(e.Account); RecordStatus(e.Account, st => { st.Current = e.Current; st.Total = e.Total; st.Done = false; st.Failed = false; }); MailLoadingProgress(this, e); };
		}

		/// <summary>
		/// 保持中の全アカウントについて受信タスク（MailReader=CupperTask）を起動する。
		/// 各タスクは独立・並列に動作し、DB 接続は持たない（read/write はプロセッサが所有）。
		/// </summary>
		public void StartReceiving()
		{
			List<AccountDTO> accounts;
			_lock.Wait();
			try { accounts = _accounts.Values.ToList(); }
			finally { _lock.Release(); }

			foreach (var account in accounts)
			{
				MailReader mr;
				lock (_readersLock)
				{
					if (_mailReaders.ContainsKey(account.ID)) continue;
					mr = RegisterReaderLocked(account);
				}
				StartReader(account, mr);
			}
		}

		/// <summary>
		/// アカウントの受信タスクを生成して <see cref="_mailReaders"/> へ登録する（既存の登録は置き換える）。
		/// 必ず <see cref="_readersLock"/> を保持したまま呼ぶ。起動は <see cref="StartReader"/> でロック外に行う。
		/// </summary>
		private MailReader RegisterReaderLocked(AccountDTO account)
		{
			var reader = _dbReaderPool.Acquire(DbKey);
			var mr = new MailReader(account, _pop3, _imap, _dbMail, _dbAttachment, _db_options, _dbField, _dbSyncLog, _dbWriter, reader);

			// このアカウントの受信タスクID（ログのタグ用）を採番・登録する
			var taskId = ShortTaskId(mr.Id);
			lock (_errLock) { _taskIdByName[account.BaseAccount.AccountName] = taskId; }

			mr.MailLoadingFinised += (s, e) => { e.TaskId = taskId; RecordStatus(e.Account, st => { st.Current = e.Total; st.Total = e.Total; st.Done = true; st.Failed = false; }); MailLoadingFinised(this, e); };
			mr.ReceiveOutcome += OnReceiveOutcome;

			_mailReaders[account.ID] = mr;
			return mr;
		}

		/// <summary>登録済みの受信タスクを起動し、IMAP なら IDLE 監視も開始する。</summary>
		private void StartReader(AccountDTO account, MailReader mr)
		{
			mr.Start();

			// IMAP のみ IDLE 監視を開始する（新着・フラグ変更のプッシュ通知でポーリング間隔を待たず
			// TriggerNow() させる。IDLE 非対応サーバでも受信自体はポーリングのみで成立するため
			// 監視を開始できなくても致命化しない）。
			if (account.BaseAccount.AccountType == Constants.EnumAccountType.IMAP)
				_imap.StartIdleWatch(account.ID, account.BaseAccount, account.ImapAccount, mr.TriggerNow);
		}

		/// <summary>
		/// 全アカウントを「今すぐ受信」する。未起動なら受信タスクを起動（初回受信が走る）、
		/// 起動済みならポーリング待機を中断して即時受信させる。
		/// 認証エラーのバックオフ中のアカウントは接続せずに見送る（定期的な受信の起動契機用）。
		/// </summary>
		public void ReceiveNow() => ReceiveNow(ignoreBackoff: false);

		/// <summary>
		/// 全アカウントを「今すぐ受信」する。
		/// </summary>
		/// <param name="ignoreBackoff">
		/// true なら、認証エラーのバックオフ中のアカウントも1回だけサーバーへ接続する
		/// （利用者が明示的に操作した手動受信用）。
		/// </param>
		public void ReceiveNow(bool ignoreBackoff)
		{
			StartReceiving();
			List<MailReader> readers;
			lock (_readersLock) { readers = _mailReaders.Values.ToList(); }
			foreach (var mr in readers)
				mr.TriggerNow(ignoreBackoff);
		}

		/// <summary>
		/// 指定アカウントを1サイクルだけ受信し、保存件数を返す（CLI 単発用）。
		/// 定期ポーリングの受信タスク（CupperTask）は起動せず、その場で1回だけ実行する。
		/// </summary>
		public async Task<int> ReceiveOnceAsync(long accountId, CancellationToken cancellationToken = default)
			=> (await ReceiveOnceWithOutcomeAsync(accountId, cancellationToken)).SavedCount;

		/// <summary>
		/// <see cref="ReceiveOnceAsync"/> と同じ受信を行い、成否と理由を含む結末を返す。
		/// 接続や認証の失敗は例外にならないため、件数だけでは「新着なし」と区別できない場合に使う。
		/// </summary>
		public async Task<MailReceiveOutcomeEventArg> ReceiveOnceWithOutcomeAsync(long accountId, CancellationToken cancellationToken = default)
		{
			AccountDTO? account;
			await _lock.WaitAsync(cancellationToken);
			try { _accounts.TryGetValue(accountId, out account); }
			finally { _lock.Release(); }

			if (account == null)
				throw new InvalidOperationException($"アカウントが見つかりません (ID={accountId})。");

			var reader = _dbReaderPool.Acquire(DbKey);
			// 単発実行用の一時タスク。Start はしないが、内部リソース（CTS 等）解放のため破棄する。
			await using var mr = new MailReader(account, _pop3, _imap, _dbMail, _dbAttachment, _db_options, _dbField, _dbSyncLog, _dbWriter, reader);
			MailReceiveOutcomeEventArg? outcome = null;
			mr.ReceiveOutcome += (_, e) => outcome = e; // 1サイクルに必ず1回通知される
			await mr.ReceiveOnceAsync(cancellationToken);
			return outcome ?? throw new InvalidOperationException($"受信の結果を確認できませんでした (ID={accountId})。");
		}

		/// <summary>保持中の全アカウントを1サイクルずつ受信し、合計保存件数を返す。</summary>
		public async Task<int> ReceiveAllOnceAsync(CancellationToken cancellationToken = default)
		{
			List<AccountDTO> accounts;
			await _lock.WaitAsync(cancellationToken);
			try { accounts = _accounts.Values.ToList(); }
			finally { _lock.Release(); }

			int total = 0;
			foreach (var a in accounts)
				total += await ReceiveOnceAsync(a.ID, cancellationToken);
			return total;
		}

		/// <summary>バックグラウンド受信タスクが起動中か。</summary>
		public bool IsReceiving
		{
			get { lock (_readersLock) { return _mailReaders.Count > 0; } }
		}

		/// <summary>全アカウントの受信タスク（定期ポーリング）を停止・破棄する。</summary>
		public async Task StopReceiving()
		{
			List<KeyValuePair<long, MailReader>> readers;
			lock (_readersLock)
			{
				readers = _mailReaders.ToList();
				_mailReaders.Clear();
			}
			foreach (var (id, mr) in readers)
			{
				// IMAP かどうかを問わず呼んでよい（未開始のアカウントには no-op）。
				try { await _imap.StopIdleWatchAsync(id).ConfigureAwait(false); }
				catch (Exception ex) { CpLog.Err($"IDLE 監視の停止に失敗しました (account={id}): {ex.Message}", ex); }

				try { await mr.DisposeAsync(); }
				catch (Exception ex) { CpLog.Err($"受信タスクの停止に失敗しました: {ex.Message}", ex); }
			}
		}

		/// <summary>DB reader プロセッサ（プール）の一覧（キュー残件モニタ用）。</summary>
		public IReadOnlyCollection<CupperTask> SnapshotReaders() => _dbReaderPool.All;

		/// <summary>DB writer プロセッサ（キュー残件モニタ用）。</summary>
		public CupperTask WriterProcessor => _dbWriter;

		/// <summary>現在の受信エラー（アカウント名→理由）のスナップショット（status 用）。</summary>
		public IReadOnlyList<(string Account, string Error)> ErrorsSnapshot()
		{
			lock (_errLock) { return _receiveErrors.Select(kv => (kv.Key, kv.Value)).ToList(); }
		}

		/// <summary>
		/// アカウントを削除する。受信タスクを停止し、DB から削除し、メモリ・受信エラー集合からも除く。
		/// 受信済みメールは残す（アカウント本体のみ削除）。
		/// </summary>
		public async Task DeleteAccountAsync(long id)
		{
			// IDLE 監視を停止する（IMAP かどうかを問わず呼んでよい。未開始なら no-op）。
			try { await _imap.StopIdleWatchAsync(id).ConfigureAwait(false); }
			catch (Exception ex) { CpLog.Err($"IDLE 監視の停止に失敗しました (account={id}): {ex.Message}", ex); }

			// 受信タスク（MailReader=CupperTask）を停止する
			MailReader? reader;
			lock (_readersLock)
			{
				if (_mailReaders.TryGetValue(id, out reader))
					_mailReaders.Remove(id);
			}
			if (reader != null)
			{
				try { await reader.DisposeAsync(); }
				catch (Exception ex) { CpLog.Err($"受信タスクの停止に失敗しました (account={id}): {ex.Message}", ex); }
			}

			// 受信エラー集合から該当アカウントを除く（キーはアカウント名）
			string? name = null;
			await _lock.WaitAsync();
			try
			{
				if (_accounts.TryGetValue(id, out var acc))
					name = acc.BaseAccount.AccountName;
				_accounts.Remove(id);
			}
			finally { _lock.Release(); }

			if (name != null)
			{
				lock (_errLock) { _receiveErrors.Remove(name); }
				Errors(this, new MailReceiveCompletedEventArg(SnapshotErrors()));
			}

			// DB から削除（writer 経由で直列化）
			await _dbWriter.Enqueue(new DeleteAccountUnitCommand(id, _db_pop3_acc));
		}

		// 受信タスクからの結果通知。エラー集合を更新して Errors で通知し、
		// アカウント単位の結果を ReceiveOutcome で再公開する。
		// スキップ（オフライン）は受信を試みていないため、従来どおりエラー集合・受信状況を変更しない。
		private void OnReceiveOutcome(object? sender, MailReceiveOutcomeEventArg e)
		{
			if (e.Result != Constants.EnumReceiveResult.Skipped)
			{
				lock (_errLock)
				{
					if (e.Error == null) _receiveErrors.Remove(e.Account);
					else _receiveErrors[e.Account] = e.Error;
				}
				RecordStatus(e.Account, st => st.Failed = e.Error != null);
				Errors(this, new MailReceiveCompletedEventArg(SnapshotErrors()));
			}

			e.TaskId = LookupTaskId(e.Account);
			ReceiveOutcome(this, e);
		}

		/// <summary>直近の受信状況を記録する（ダイアログ初期表示用）。</summary>
		private void RecordStatus(string account, Action<LastStatus> mutate)
		{
			lock (_statusLock)
			{
				if (!_lastStatus.TryGetValue(account, out var st))
				{
					st = new LastStatus();
					_lastStatus[account] = st;
				}
				mutate(st);
			}
		}

		/// <summary>各アカウントの直近の受信状況スナップショット（受信状況ダイアログの初期表示用）。</summary>
		public IReadOnlyList<(string Account, int Current, int Total, bool Done, bool Failed)> SnapshotStatuses()
		{
			lock (_statusLock)
			{
				var list = new List<(string, int, int, bool, bool)>(_lastStatus.Count);
				foreach (var kv in _lastStatus)
					list.Add((kv.Key, kv.Value.Current, kv.Value.Total, kv.Value.Done, kv.Value.Failed));
				return list;
			}
		}

		private IReadOnlyList<MailLoadingFailedEventArg> SnapshotErrors()
		{
			lock (_errLock)
			{
				return _receiveErrors
					.Select(kv => new MailLoadingFailedEventArg(kv.Key, kv.Value)
					{
						TaskId = _taskIdByName.TryGetValue(kv.Key, out var id) ? id : string.Empty
					})
					.ToList();
			}
		}

		/// <summary>CupperTask の Id を短縮してログ用のタスクIDにする。</summary>
		private static string ShortTaskId(Guid id) => id.ToString("N").Substring(0, 8);

		/// <summary>アカウント名から受信タスクIDを引く（未登録なら空文字）。</summary>
		private string LookupTaskId(string account)
		{
			lock (_errLock) { return _taskIdByName.TryGetValue(account, out var id) ? id : string.Empty; }
		}

		/// <summary>
		/// idに対応するアカウント情報のコピーを返す。見つからない場合はnullを返す。
		/// </summary>
		/// <param name="id"></param>
		/// <returns></returns>
		public AccountDTO? GetAccountById(int id)
		{
			_lock.Wait();
			try
			{
				if (_accounts.TryGetValue(id, out var account))
				{
					return account.Clone();
				}
				else
				{
					return null;
				}
			}
			finally
			{
				_lock.Release();
			}
		}

		/// <summary>
		/// メールアドレスに一致するアカウントのコピーを返す（大文字小文字無視）。無ければ null。
		/// </summary>
		public AccountDTO? FindByMailAddress(string mail)
		{
			if (string.IsNullOrEmpty(mail)) return null;
			_lock.Wait();
			try
			{
				foreach (var a in _accounts.Values)
				{
					if (string.Equals(a.BaseAccount.MailAddress, mail, StringComparison.OrdinalIgnoreCase))
						return a.Clone();
				}
				return null;
			}
			finally
			{
				_lock.Release();
			}
		}

		/// <summary>
		/// idに対応するアカウント情報をaccountの内容で更新する。accountのIDはidと同じでなければならない。accountの内容はコピーされる。
		/// </summary>
		/// <param name="id"></param>
		/// <param name="account"></param>
		public void SetAccountById(int id, AccountDTO acc)
		{
			_lock.Wait();
			try
			{
				// 表示順は ReorderAccountsAsync だけが変える。呼び出し側の DTO が古い値でも並びを巻き戻さない。
				if (_accounts.TryGetValue(id, out var existing))
					acc.SortOrder = existing.SortOrder;
				_accounts[id] = acc;
			}
			finally
			{
				_lock.Release();
			}

			// _lock（非再入 SemaphoreSlim）保持中にイベントを発火すると、ハンドラが
			// Accounts / GetAccountById 等を呼び返した場合にデッドロックするため、ロック外で発火する。
			AccountUpdated(this, new AccountUpdatedEventArg(acc));

			_ = RestartReceiverAsync(acc);
		}

		/// <summary>
		/// 受信中のアカウントの設定が更新されたら、その受信タスク（と IMAP の IDLE 監視）を新しい設定で起動し直す。
		/// 受信タスクは起動時のアカウント情報を保持するため、作り直さないとパスワードの修正が反映されない。
		/// 新しい受信タスクは起動直後に1サイクル受信し、認証エラーのバックオフも持ち越さない
		/// （「パスワードを直したら待たずに受信が再開する」。CupperPro CR-2026-08-10-auth-error-backoff）。
		/// 受信していないアカウントには何もしない。呼び出し元（保存操作）を待たせないため完了を待たずに呼ぶ前提で、
		/// 例外は外へ出さずログに残す。
		///
		/// 旧タスクの停止を待つ間も旧タスクを <see cref="_mailReaders"/> に残す（その間に <see cref="StartReceiving"/> が
		/// 呼ばれても同じアカウントの受信タスクを2本作らないため）。停止後、ロック内で「まだ旧タスクが登録されていて、
		/// アカウントも存在する」ときだけ新タスクへ置き換える。待つ間に <see cref="StopReceiving"/> や
		/// <see cref="DeleteAccountAsync"/> が走った場合は、その結果を上書きしない。
		/// </summary>
		internal async Task RestartReceiverAsync(AccountDTO account)
		{
			try
			{
				MailReader? old;
				lock (_readersLock)
				{
					if (!_mailReaders.TryGetValue(account.ID, out old)) return;
				}

				try { await _imap.StopIdleWatchAsync(account.ID).ConfigureAwait(false); }
				catch (Exception ex) { CpLog.Err($"IDLE 監視の停止に失敗しました (account={account.ID}): {ex.Message}", ex); }

				// StopReceiving / DeleteAccountAsync と同時に破棄しても安全（停止要求は1回だけ実行される）
				try { await old.DisposeAsync().ConfigureAwait(false); }
				catch (Exception ex) { CpLog.Err($"受信タスクの停止に失敗しました (account={account.ID}): {ex.Message}", ex); }

				// アカウント名が変わった場合、旧名義のエラーとタスクIDを残さない（キーはアカウント名）
				if (!string.Equals(old.AccountName, account.BaseAccount.AccountName, StringComparison.Ordinal))
				{
					lock (_errLock)
					{
						_receiveErrors.Remove(old.AccountName);
						_taskIdByName.Remove(old.AccountName);
					}
					Errors(this, new MailReceiveCompletedEventArg(SnapshotErrors()));
				}

				// 最新の設定で起動する（停止を待つ間にさらに保存された場合も、その時点の最新値を使う）
				AccountDTO? latest;
				await _lock.WaitAsync().ConfigureAwait(false);
				try { _accounts.TryGetValue(account.ID, out latest); }
				finally { _lock.Release(); }

				MailReader? mr = null;
				lock (_readersLock)
				{
					if (latest != null
						&& _mailReaders.TryGetValue(account.ID, out var current)
						&& ReferenceEquals(current, old))
					{
						mr = RegisterReaderLocked(latest);
					}
				}
				if (mr != null && latest != null)
					StartReader(latest, mr);
			}
			catch (Exception ex)
			{
				CpLog.Err($"アカウント更新後の受信タスクの再起動に失敗しました (account={account.ID}): {ex.Message}", ex);
			}
		}

		/// <summary>
		/// DBから全アカウントを再読み込みして内部保持を更新する
		/// </summary>
		public async Task ReloadAsync(OpenedConnection conn, CancellationToken cancellationToken = default)
		{
			var list = await _db_pop3_acc.GetAllAsync(conn, cancellationToken);

			var dict = new Dictionary<long, AccountDTO>();
			foreach (var acc in list)
			{
				dict[acc.ID] = acc;

				CpLog.Debug($"Loaded account: ID={acc.ID}, BaseAccount={acc.BaseAccount}, Pop3Account={acc.Pop3Account}, ImapAccount={acc.ImapAccount} SmtpAccount={acc.SmtpAccount}");

				AccountAdded(this, new AccountAddedEventArg(acc));
			}

			await _lock.WaitAsync(cancellationToken);
			try
			{
				_accounts = dict;
				IsLoaded = true;
			}
			finally
			{
				_lock.Release();
			}

			// 既存アカウントにシステムフォルダ（受信トレイ/送信済み/ごみ箱）が無ければ用意する（冪等・バックフィル）。
			foreach (var accId in dict.Keys)
				_dbWriter.Post(new EnsureSystemFoldersCommand(accId, _db_folder));

			CpLog.Debug($"Loaded {dict.Count} accounts.");
		}

		/// <summary>
		/// アカウント本体（と任意でオプション）を、DB writer プロセッサ上の
		/// 単一トランザクションで原子的に保存する。コミット後に内部保持を更新して通知する。戻り値＝アカウントID（新規は採番した値）。
		/// </summary>
		public async Task<long> SaveAccountWithOptionsAsync(AccountDTO dto, AccountOptionsDTO? options, CancellationToken cancellationToken = default)
		{
			var newId = await _dbWriter.Enqueue(
				new SaveAccountUnitCommand(dto, options, _db_pop3_acc, _db_options, _db_folder));

			var saved = dto.Clone();
			saved.ID = newId;
			await _lock.WaitAsync(cancellationToken);
			try
			{
				// 表示順は DB 側の値が正（更新では書き換えない・新規は末尾へ採番）。内部保持も同じ結果にそろえる。
				saved.SortOrder = _accounts.TryGetValue(saved.ID, out var existing)
					? existing.SortOrder
					: (_accounts.Count == 0 ? 0 : _accounts.Values.Max(x => x.SortOrder) + 1);
				_accounts[saved.ID] = saved;
			}
			finally
			{
				_lock.Release();
			}

			// デッドロック防止のため、イベントはロック外で発火する（SetAccountById と同様）
			AccountUpdated(this, new AccountUpdatedEventArg(saved));

			// 受信中なら新しい設定で受信タスクを起動し直す。停止中の受信サイクルの終了を保存操作に待たせないよう、
			// 完了は待たない（b0f1006 と同じく、保存ボタンが受信の都合で固まらないようにする）。
			_ = RestartReceiverAsync(saved);
			return newId;
		}

		/// <summary>
		/// アカウントの表示順をまとめて確定する。渡された順序どおりに 0 始まりの連番を振る
		/// （DB writer 上の単一トランザクション。存在しない ID／重複 ID があれば何も変えず <c>false</c>）。
		/// 成功時は内部保持の <see cref="AccountDTO.SortOrder"/> を同じ値へ更新し（DB を読み直さずに済ませる）、
		/// <see cref="AccountsReordered"/> を発火する。空または null は何もせず <c>true</c>（イベントも発火しない）。
		/// 呼び出し側は常に全アカウントの ID を渡す前提。一覧に含まれないアカウントは
		/// 既存の <c>SortOrder</c> のまま残り、並び順は <see cref="Accounts"/> が（SortOrder, ID）で決める。
		/// </summary>
		public async Task<bool> ReorderAccountsAsync(IReadOnlyList<long> orderedAccountIds, CancellationToken cancellationToken = default)
		{
			if (orderedAccountIds == null || orderedAccountIds.Count == 0) return true;

			var ok = await _dbWriter.Enqueue(new ReorderAccountsCommand(orderedAccountIds));
			if (!ok) return false;

			await _lock.WaitAsync(cancellationToken);
			try
			{
				for (var i = 0; i < orderedAccountIds.Count; i++)
				{
					if (_accounts.TryGetValue(orderedAccountIds[i], out var acc))
						acc.SortOrder = i;
				}
			}
			finally
			{
				_lock.Release();
			}

			// デッドロック防止のため、イベントはロック外で発火する（SetAccountById と同様）
			AccountsReordered(this, EventArgs.Empty);
			return true;
		}

	}
}
