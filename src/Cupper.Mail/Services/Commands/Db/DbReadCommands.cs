using Cupper.Core.Tasks;
using Cupper.Data;
using Cupper.Mail.Models;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Cupper.Mail.Services.Commands.Db
{
	/// <summary>指定アカウントの既保存 UID 集合を取得する（重複受信回避用）。</summary>
	public sealed class GetExistingUidsCommand : CommandBase<OpenedConnection, HashSet<string>>
	{
		private readonly long _accountId;
		private readonly IDbMailService _dbMail;

		public GetExistingUidsCommand(long accountId, IDbMailService dbMail)
		{
			_accountId = accountId;
			_dbMail = dbMail;
		}

		public override string Name => "GetExistingUids";

		protected override Task<HashSet<string>> RunAsync(OpenedConnection conn, CancellationToken ct)
			=> _dbMail.GetExistingUidsAsync(conn, _accountId, ct);
	}

	/// <summary>指定アカウントの既保存 message_id 集合を取得する（空UIDL の再受信回避・第2キー）。</summary>
	public sealed class GetExistingMessageIdsCommand : CommandBase<OpenedConnection, HashSet<string>>
	{
		private readonly long _accountId;
		private readonly IDbMailService _dbMail;

		public GetExistingMessageIdsCommand(long accountId, IDbMailService dbMail)
		{
			_accountId = accountId;
			_dbMail = dbMail;
		}

		public override string Name => "GetExistingMessageIds";

		protected override Task<HashSet<string>> RunAsync(OpenedConnection conn, CancellationToken ct)
			=> _dbMail.GetExistingMessageIdsAsync(conn, _accountId, ct);
	}

	/// <summary>受信サイクルの記録（sync_logs）を新しい順に取得する。</summary>
	public sealed class GetRecentSyncLogsCommand : CommandBase<OpenedConnection, List<SyncLogDTO>>
	{
		private readonly int _limit;
		private readonly IDbSyncLogService _dbSyncLog;

		public GetRecentSyncLogsCommand(int limit, IDbSyncLogService dbSyncLog)
		{
			_limit = limit;
			_dbSyncLog = dbSyncLog;
		}

		public override string Name => "GetRecentSyncLogs";

		protected override Task<List<SyncLogDTO>> RunAsync(OpenedConnection conn, CancellationToken ct)
			=> _dbSyncLog.GetRecentAsync(conn, _limit, ct);
	}

	/// <summary>指定アカウントのオプションを取得する（無ければ null）。</summary>
	public sealed class GetAccountOptionsCommand : CommandBase<OpenedConnection, AccountOptionsDTO?>
	{
		private readonly long _accountId;
		private readonly IDbAccountOptionsService _dbOptions;

		public GetAccountOptionsCommand(long accountId, IDbAccountOptionsService dbOptions)
		{
			_accountId = accountId;
			_dbOptions = dbOptions;
		}

		public override string Name => "GetAccountOptions";

		protected override Task<AccountOptionsDTO?> RunAsync(OpenedConnection conn, CancellationToken ct)
			=> _dbOptions.GetByAccountIdAsync(conn, _accountId, ct);
	}

	/// <summary>保存期限処理に必要なメタ情報（UID・送信日時・スター）を取得する。</summary>
	public sealed class GetRetentionInfoCommand : CommandBase<OpenedConnection, List<(long Id, string Uid, long SentTick, bool IsStarred)>>
	{
		private readonly long _accountId;
		private readonly IDbMailService _dbMail;

		public GetRetentionInfoCommand(long accountId, IDbMailService dbMail)
		{
			_accountId = accountId;
			_dbMail = dbMail;
		}

		public override string Name => "GetRetentionInfo";

		protected override Task<List<(long Id, string Uid, long SentTick, bool IsStarred)>> RunAsync(OpenedConnection conn, CancellationToken ct)
			=> _dbMail.GetRetentionInfoAsync(conn, _accountId, ct);
	}

	/// <summary>IMAP フラグ同期（pull）に必要な現在のローカル状態（UID・既読・スター）を取得する。</summary>
	public sealed class GetFlagSyncInfoCommand : CommandBase<OpenedConnection, List<(long Id, string Uid, bool IsRead, bool IsStarred)>>
	{
		private readonly long _accountId;
		private readonly IDbMailService _dbMail;

		public GetFlagSyncInfoCommand(long accountId, IDbMailService dbMail)
		{
			_accountId = accountId;
			_dbMail = dbMail;
		}

		public override string Name => "GetFlagSyncInfo";

		protected override Task<List<(long Id, string Uid, bool IsRead, bool IsStarred)>> RunAsync(OpenedConnection conn, CancellationToken ct)
			=> _dbMail.GetFlagSyncInfoAsync(conn, _accountId, ct);
	}
}
