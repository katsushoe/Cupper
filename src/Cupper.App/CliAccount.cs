using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Mail;
using System.Threading;
using System.Threading.Tasks;
using Cupper.Core.Ipc;
using Cupper.Data;
using Cupper.Mail.Constants;
using Cupper.Mail.Models;
using Cupper.Mail.Protocols;

namespace Cupper.App
{
	/// <summary>
	/// アカウントの追加・編集・削除・接続テスト（<c>account.add</c> / <c>edit</c> / <c>remove</c> / <c>test</c>）。
	/// <see cref="CliData"/> から呼ばれ、CupperStorm 内で動作する。
	/// パスワードは応答・ログ・エラーメッセージに含めない。
	/// </summary>
	internal static class CliAccount
	{
		/// <summary>接続テストの上限（受信・送信それぞれ）。POP3 は実行中の受信が終わるのを待つ時間を含む。</summary>
		private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(60);

		private static readonly string[] EditOptions =
		{
			"name", "email", "password", "user", "smtp-user",
			"recv-host", "recv-port", "recv-ssl", "smtp-host", "smtp-port", "smtp-ssl",
		};

		private static CupperFacade App => CliData.App;

		/// <summary>アカウントを追加する。受信は次の定期受信から始まる。</summary>
		public static async Task<PipeResponse> AddAsync(Dictionary<string, object>? args)
		{
			var error = CheckOptions(args, EditOptions.Append("recv"), maxPositional: 0);
			if (error != null) return PipeResponse.Failure(error);

			var missing = new[] { "name", "email", "recv", "recv-host", "password", "smtp-host" }
				.Where(k => string.IsNullOrWhiteSpace(CliData.S(args, k))).Select(k => "--" + k).ToList();
			if (missing.Count > 0) return PipeResponse.Failure($"次の指定が必要です: {string.Join(", ", missing)}");

			var type = CliData.S(args, "recv")!.Trim().ToLowerInvariant() switch
			{
				"pop3" => EnumAccountType.POP3,
				"imap" => EnumAccountType.IMAP,
				_ => EnumAccountType.None,
			};
			if (type == EnumAccountType.None) return PipeResponse.Failure("--recv は pop3 か imap を指定してください。");

			var account = new AccountDTO();
			account.BaseAccount.AccountType = type;
			error = Apply(account, args);
			if (error != null) return PipeResponse.Failure(error);

			await CliData.EnsureAccountsAsync();
			var id = await App.AccountManager.SaveAccountWithOptionsAsync(account, null);
			return PipeResponse.Success(Detail(App.AccountManager.GetAccountById((int)id)!));
		}

		/// <summary>指定した項目だけを変更する。受信中のアカウントは新しい設定で受信し直す。</summary>
		public static async Task<PipeResponse> EditAsync(Dictionary<string, object>? args)
		{
			if (args?.ContainsKey("recv") == true)
				return PipeResponse.Failure("受信方式（--recv）は変更できません。新しいアカウントとして追加してください。");
			var error = CheckOptions(args, EditOptions, maxPositional: 1);
			if (error != null) return PipeResponse.Failure(error);
			if (args == null || !args.Keys.Any(EditOptions.Contains))
				return PipeResponse.Failure("変更する項目がありません（例: cupper account edit 1 --name 新しい名前）。");

			var (account, notFound) = await LoadAsync(args, "edit");
			if (account == null) return notFound!;

			// 復号できなかったパスワードは空で読み込まれる。そのまま保存すると元の暗号文を失うため、上書きしない。
			if (string.IsNullOrEmpty(account.BaseAccount.Password) && !args.ContainsKey("password"))
				return PipeResponse.Failure("保存済みのパスワードを読み取れません。--password を付けて再設定してください。");

			error = Apply(account, args);
			if (error != null) return PipeResponse.Failure(error);

			await App.AccountManager.SaveAccountWithOptionsAsync(account, null);
			return PipeResponse.Success(Detail(account));
		}

		/// <summary>アカウントを削除する（受信済みメールは残す）。</summary>
		public static async Task<PipeResponse> RemoveAsync(Dictionary<string, object>? args)
		{
			var error = CheckOptions(args, new[] { "yes" }, maxPositional: 1);
			if (error != null) return PipeResponse.Failure(error);

			var (account, notFound) = await LoadAsync(args, "remove");
			if (account == null) return notFound!;
			if (!CliData.Flag(args, "yes"))
				return PipeResponse.Failure($"アカウント「{account.BaseAccount.AccountName}」(ID={account.ID}) を削除します（受信済みメールは残ります）。確認のため --yes（-y）を付けてください。");

			await App.AccountManager.DeleteAccountAsync(account.ID);
			return PipeResponse.Success(new { id = account.ID, removed = true, hint = "受信済みメールは残っています" });
		}

		/// <summary>受信・送信サーバーへ接続して認証する（メールの取得・送信・削除はしない）。</summary>
		public static async Task<PipeResponse> TestAsync(Dictionary<string, object>? args)
		{
			var error = CheckOptions(args, Array.Empty<string>(), maxPositional: 1);
			if (error != null) return PipeResponse.Failure(error);

			var (account, notFound) = await LoadAsync(args, "test");
			if (account == null) return notFound!;

			var receive = ProbeAsync(ct => App.TestReceiveConnectionAsync(account, ct));
			var send = ProbeAsync(ct => App.TestSendConnectionAsync(account, ct));
			var receiveError = await receive;
			var sendError = await send;

			if (receiveError != null || sendError != null)
				return PipeResponse.Failure($"接続テストに失敗しました (ID={account.ID})。受信: {receiveError ?? "成功"} / 送信: {sendError ?? "成功"}");
			return PipeResponse.Success(new { id = account.ID, receive = "OK", send = "OK" });
		}

		/// <summary>アカウントの詳細（パスワードを含まない）。</summary>
		internal static object Detail(AccountDTO a)
		{
			var pop3 = a.BaseAccount.AccountType == EnumAccountType.POP3;
			return new
			{
				id = a.ID,
				name = a.BaseAccount.AccountName,
				email = a.BaseAccount.MailAddress,
				type = a.BaseAccount.AccountType.ToString(),
				recvHost = pop3 ? a.Pop3Account.Pop3Host : a.ImapAccount.ImapHost,
				recvPort = pop3 ? a.Pop3Account.Pop3Port : a.ImapAccount.ImapPort,
				recvSsl = (pop3 ? a.Pop3Account.Pop3Ssl : a.ImapAccount.ImapSsl).ToString(),
				smtpHost = a.SmtpAccount.SmtpHost,
				smtpPort = a.SmtpAccount.SmtpPort,
				smtpSsl = a.SmtpAccount.SmtpSsl.ToString(),
			};
		}

		/// <summary>成功なら null、失敗なら理由を返す。</summary>
		private static async Task<string?> ProbeAsync(Func<CancellationToken, Task> probe)
		{
			using var cts = new CancellationTokenSource(TestTimeout);
			try
			{
				await probe(cts.Token);
				return null;
			}
			catch (OperationCanceledException) when (cts.IsCancellationRequested)
			{
				return $"失敗（{TestTimeout.TotalSeconds:0}秒以内に完了しませんでした）";
			}
			catch (Exception ex)
			{
				CpLog.Warn($"接続テストに失敗しました: {ex.Message}");
				return $"失敗（{ex.Message}）";
			}
		}

		/// <summary>
		/// 対象アカウントを DB から読み直して返す。CupperAgent など別プロセスの変更を、
		/// 保持中の古い内容で上書きしないため、メモリ上の値は使わない。
		/// </summary>
		internal static async Task<(AccountDTO? Account, PipeResponse? Error)> LoadAsync(Dictionary<string, object>? args, string verb)
		{
			var id = CliData.I(args, "_1");
			if (id == null) return (null, PipeResponse.Failure($"アカウントIDが必要です（例: cupper account {verb} 1）。"));
			using (var conn = MailDbConnection.OpenConnection())
				await App.AccountManager.ReloadAsync(conn);
			var account = App.AccountManager.GetAccountById(id.Value);
			return account != null
				? (account, null)
				: (null, PipeResponse.Failure($"アカウントが見つかりません (ID={id})。"));
		}

		/// <summary>打ち間違いを黙って無視しないよう、未知のオプションと値の欠落を拒否する。</summary>
		internal static string? CheckOptions(Dictionary<string, object>? args, IEnumerable<string> allowed, int maxPositional)
		{
			if (args == null) return null;
			var known = allowed.ToHashSet();
			for (int i = 1; i <= maxPositional; i++) known.Add($"_{i}");

			foreach (var key in args.Keys)
			{
				if (!known.Contains(key))
					return key.StartsWith('_') ? $"余分な引数があります: {CliData.S(args, key)}" : $"未対応のオプションです: --{key}";
				// 値のない --key は CLI が "true" にする。値を省略できるのは SSL の指定とフラグだけ。
				if (CliData.S(args, key) == "true" && key is not ("recv-ssl" or "smtp-ssl" or "yes" or "all" or "full" or "password"))
					return $"--{key} の値を指定してください。";
			}
			return null;
		}

		/// <summary>指定された項目だけを反映する。誤りがあれば理由を返す（パスワードの値は含めない）。</summary>
		private static string? Apply(AccountDTO account, Dictionary<string, object>? args)
		{
			var b = account.BaseAccount;

			if (CliData.S(args, "name") is { } name)
			{
				if (string.IsNullOrWhiteSpace(name)) return "--name を空にはできません。";
				b.AccountName = name.Trim();
			}
			if (CliData.S(args, "email") is { } email)
			{
				email = email.Trim();
				if (!MailAddress.TryCreate(email, out var parsed) || parsed.Address != email)
					return $"メールアドレスの形式が正しくありません: {email}";
				b.MailAddress = email;
			}
			foreach (var key in new[] { "user", "smtp-user" })
			{
				if (CliData.S(args, key) is { } user && user != b.MailAddress)
					return $"--{key} はメールアドレスと同じ値だけに対応しています（ログイン名にはメールアドレスを使います）。";
			}
			if (CliData.S(args, "password") is { } password)
			{
				if (password.Length == 0) return "パスワードを空にはできません。";
				b.Password = password;
			}

			string? error;
			if (b.AccountType == EnumAccountType.POP3)
			{
				var r = account.Pop3Account;
				(r.Pop3Host, r.Pop3Port, r.Pop3Ssl, error) = Server(args, "recv", r.Pop3Host, r.Pop3Port, r.Pop3Ssl,
					ssl => ssl == EnumSslOption.SslOnConnect ? POP3.DEFAULT_SSL_PORT : POP3.DEFAULT_PORT);
			}
			else
			{
				var r = account.ImapAccount;
				(r.ImapHost, r.ImapPort, r.ImapSsl, error) = Server(args, "recv", r.ImapHost, r.ImapPort, r.ImapSsl,
					ssl => ssl == EnumSslOption.SslOnConnect ? IMAP.DEFAULT_SSL_PORT : IMAP.DEFAULT_PORT);
			}
			if (error != null) return error;

			var s = account.SmtpAccount;
			(s.SmtpHost, s.SmtpPort, s.SmtpSsl, error) = Server(args, "smtp", s.SmtpHost, s.SmtpPort, s.SmtpSsl,
				ssl => ssl == EnumSslOption.SslOnConnect ? SMTP.DEFAULT_SSL_PORT : SMTP.DEFAULT_SUBMISSION_PORT);
			return error;
		}

		/// <summary>
		/// サーバー1台分（<c>--{prefix}-host/-port/-ssl</c>）を反映する。
		/// SSL の方式だけを変えた場合は、ポートもその方式の標準へ合わせる。
		/// </summary>
		private static (string Host, int Port, EnumSslOption Ssl, string? Error) Server(
			Dictionary<string, object>? args, string prefix, string host, int port, EnumSslOption ssl, Func<EnumSslOption, int> defaultPort)
		{
			if (CliData.S(args, prefix + "-host") is { } newHost)
			{
				if (string.IsNullOrWhiteSpace(newHost)) return (host, port, ssl, $"--{prefix}-host を空にはできません。");
				host = newHost.Trim();
			}
			if (CliData.S(args, prefix + "-ssl") is { } sslText)
			{
				EnumSslOption? parsed = sslText.Trim().ToLowerInvariant() switch
				{
					"true" or "ssl" => EnumSslOption.SslOnConnect,
					"starttls" => EnumSslOption.StartTls,
					"auto" => EnumSslOption.Auto,
					"none" => EnumSslOption.None,
					_ => null,
				};
				if (parsed == null) return (host, port, ssl, $"--{prefix}-ssl は ssl / starttls / auto / none のどれかを指定してください。");
				if (parsed != ssl) port = defaultPort(parsed.Value);
				ssl = parsed.Value;
			}
			if (CliData.S(args, prefix + "-port") is { } portText)
			{
				if (!int.TryParse(portText, out var newPort) || newPort is < 1 or > 65535)
					return (host, port, ssl, $"--{prefix}-port は 1 から 65535 までの数値を指定してください。");
				port = newPort;
			}
			return (host, port, ssl, null);
		}
	}
}
