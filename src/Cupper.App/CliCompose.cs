using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Cupper.App;          // CupperFacade
using Cupper.Core;         // CupperHome
using Cupper.Core.Ipc;     // PipeResponse
using Cupper.Mail.Models;  // SendMessageDTO / SendAttachmentDTO

namespace Cupper.App
{
	/// <summary>
	/// `cupper newmail`（ステートフルな新規メール作成）と `cupper send`（送信）を担当する。
	/// 「作成中メール」は <c>$ROOT\cupper_compose.json</c> に保持する（CupperStorm が単一所有）。
	/// `newmail save` は DB 下書き（mails.is_draft=1）へ保存し、採番 ID を状態に保持して以後の save で同じ行を更新する。
	/// 送信成功・cancel/clear・init --yes の破棄時は DB 下書きも削除する。
	/// CupperStorm 内で実行され、CLI からパイプ越しに呼ばれる。
	/// </summary>
	internal static class CliCompose
	{
		private static CupperFacade App => CliData.App;

		/// <summary>作成中メール（差出アカウント＋送信内容）。状態ファイルに JSON で保持。</summary>
		private sealed class Draft
		{
			public int? AccountId { get; set; }
			/// <summary>DB 下書き（mails.is_draft=1）の ID。0=未保存。save で採番され、以後の save は同じ行を更新する。</summary>
			public long DraftId { get; set; }
			public SendMessageDTO Message { get; set; } = new();
		}

		private static string DraftPath =>
			Path.Combine(CupperHome.Root ?? AppContext.BaseDirectory, "cupper_compose.json");

		public static async Task<PipeResponse> HandleAsync(string cmd, Dictionary<string, object>? args)
		{
			switch (cmd)
			{
				case "newmail.init":    return await InitAsync(args);
				case "newmail.from":    return Mutate(args, d => { var id = I(args, "_1", "account"); if (id == null) throw new FormatException("差出人アカウントIDが必要です（例: cupper newmail from 1）。"); d.AccountId = id; });
				case "newmail.to":      return Mutate(args, d => SetAddrs(args, d.Message.To, l => d.Message.To = l));
				case "newmail.cc":      return Mutate(args, d => SetAddrs(args, d.Message.Cc, l => d.Message.Cc = l));
				case "newmail.bcc":     return Mutate(args, d => SetAddrs(args, d.Message.Bcc, l => d.Message.Bcc = l));
				case "newmail.subject": return Mutate(args, d => d.Message.Subject = JoinPositionals(args));
				case "newmail.body":    return Mutate(args, d => SetBody(args, d));
				case "newmail.attach":  return Attach(args);
				case "newmail.show":    return Show();
				case "newmail.save":    return await SaveAsync();
				case "newmail.clear":
				case "newmail.cancel":  return await ClearAsync();

				case "send.newmail":    return await SendNewmailAsync(args);
				case "send":            return await SendOneShotAsync(args);

				default:
					return PipeResponse.Failure($"未知のコマンド: '{cmd}'");
			}
		}

		// ───────── newmail ─────────

		private static async Task<PipeResponse> InitAsync(Dictionary<string, object>? args)
		{
			if (File.Exists(DraftPath))
			{
				if (!Flag(args, "yes"))
					return PipeResponse.Failure("作成中のメールがあります。破棄して新規作成するには --yes（-y）を付けてください。");

				// 破棄する作成中メールが DB 下書きとして保存済みなら、DB 側も削除して孤児化を防ぐ。
				var old = LoadDraft();
				if (old is { DraftId: > 0 })
				{
					try { await App.DeleteDraftAsync(old.DraftId); }
					catch (Exception ex) { return PipeResponse.Failure($"既存の DB 下書き（ID={old.DraftId}）の削除に失敗しました: {ex.Message}"); }
				}
			}

			int? accId = I(args, "account");
			if (accId == null)
			{
				await CliData.EnsureAccountsAsync();
				var first = App.AccountManager.Accounts.FirstOrDefault();
				if (first == null) return PipeResponse.Failure("アカウントがありません。先にアカウントを追加してください。");
				accId = (int)first.ID;
			}
			var d = new Draft { AccountId = accId, Message = new SendMessageDTO() };
			SaveDraft(d);
			return PipeResponse.Success(Summarize(d));
		}

		private static PipeResponse Mutate(Dictionary<string, object>? args, Action<Draft> apply)
		{
			var d = LoadDraft();
			if (d == null) return NoDraft();
			try { apply(d); }
			catch (Exception ex) { return PipeResponse.Failure(ex.Message); }
			SaveDraft(d);
			return PipeResponse.Success(Summarize(d));
		}

		private static void SetAddrs(Dictionary<string, object>? args, List<string> current, Action<List<string>> replace)
		{
			var list = SplitAddrs(JoinPositionals(args));
			if (Flag(args, "add")) current.AddRange(list);
			else replace(list);
		}

		private static void SetBody(Dictionary<string, object>? args, Draft d)
		{
			d.Message.IsHtml = Flag(args, "html");
			var file = S(args, "file");
			if (file != null) { d.Message.Body = File.ReadAllText(file); return; }
			var text = S(args, "text");
			if (text != null && text != "true") { d.Message.Body = text; return; } // --text "<一行>"

			// stdin の展開は CLI 側（PreprocessArgs）の責務。サービスプロセスが自分の stdin を
			// 読むと待受ごと永久ブロックするため、未展開の要求はエラーとして返す。
			throw new FormatException("本文が指定されていません（--text \"<本文>\" / --file <path>。標準入力は cupper CLI 経由でのみ使用できます）。");
		}

		private static PipeResponse Attach(Dictionary<string, object>? args)
		{
			var d = LoadDraft();
			if (d == null) return NoDraft();

			if (Flag(args, "list"))
				return PipeResponse.Success(d.Message.Attachments.Select(a => new { a.FileName, a.MimeType, size = SafeLen(a.Data) }).ToList());

			var remove = S(args, "remove");
			if (remove != null)
			{
				d.Message.Attachments.RemoveAll(a => string.Equals(a.FileName, remove, StringComparison.OrdinalIgnoreCase));
				SaveDraft(d);
				return PipeResponse.Success(Summarize(d));
			}

			var paths = Positionals(args);
			if (paths.Count == 0) return PipeResponse.Failure("添付ファイルのパスが必要です（例: cupper newmail attach a.png）。");
			foreach (var p in paths)
			{
				if (!File.Exists(p)) return PipeResponse.Failure($"ファイルが見つかりません: {p}");
				var name = Path.GetFileName(p);
				d.Message.Attachments.Add(new SendAttachmentDTO
				{
					FileName = name,
					MimeType = GuessMime(name),
					ContentId = name,
					Data = Convert.ToBase64String(File.ReadAllBytes(p)),
				});
			}
			SaveDraft(d);
			return PipeResponse.Success(Summarize(d));
		}

		private static PipeResponse Show()
		{
			var d = LoadDraft();
			if (d == null) return NoDraft();
			return PipeResponse.Success(Summarize(d, full: true));
		}

		private static async Task<PipeResponse> SaveAsync()
		{
			var d = LoadDraft();
			if (d == null) return NoDraft();
			if (d.AccountId == null) return PipeResponse.Failure("差出人アカウントが未設定です（cupper newmail from <id>）。");

			await CliData.EnsureAccountsAsync();
			long id;
			try { id = await App.SaveDraftAsync(d.AccountId.Value, d.Message, d.DraftId); }
			catch (Exception ex) { return PipeResponse.Failure($"下書きの保存に失敗しました: {ex.Message}"); }

			// 採番された（または更新した）DB 下書き ID を状態に保持し、次回 save で同じ行を更新する。
			d.DraftId = id;
			SaveDraft(d);
			return PipeResponse.Success(new { saved = true, draftId = id });
		}

		private static async Task<PipeResponse> ClearAsync()
		{
			var d = LoadDraft();
			if (d is { DraftId: > 0 })
			{
				try { await App.DeleteDraftAsync(d.DraftId); }
				catch (Exception ex) { return PipeResponse.Failure($"DB 下書き（ID={d.DraftId}）の削除に失敗しました: {ex.Message}"); }
			}
			if (File.Exists(DraftPath)) File.Delete(DraftPath);
			return PipeResponse.Success(new { cleared = true, deletedDraftId = d is { DraftId: > 0 } ? d.DraftId : (long?)null });
		}

		// ───────── send ─────────

		private static async Task<PipeResponse> SendNewmailAsync(Dictionary<string, object>? args)
		{
			var d = LoadDraft();
			if (d == null) return PipeResponse.Failure("作成中のメールがありません。先に `cupper newmail init` を実行してください。");

			var err = Validate(d.AccountId, d.Message);
			if (err != null) return PipeResponse.Failure(err);

			if (Flag(args, "dry-run"))
				return PipeResponse.Success(new { dryRun = true, ok = true, accountId = d.AccountId, to = d.Message.To, subject = d.Message.Subject });

			try { await App.SendAndSaveSentAsync(d.AccountId!.Value, d.Message); }
			catch (Exception ex) { return PipeResponse.Failure($"送信に失敗しました: {ex.Message}"); }

			// 送信済みなので DB 下書きは掃除する。失敗しても送信自体は成功しているため警告に留める。
			string? warn = null;
			if (d.DraftId > 0)
			{
				try { await App.DeleteDraftAsync(d.DraftId); }
				catch (Exception ex) { warn = $"送信は成功しましたが DB 下書き（ID={d.DraftId}）の削除に失敗しました: {ex.Message}"; }
			}

			if (File.Exists(DraftPath)) File.Delete(DraftPath);
			return PipeResponse.Success(new { sent = true, accountId = d.AccountId, to = d.Message.To, subject = d.Message.Subject, warning = warn });
		}

		private static async Task<PipeResponse> SendOneShotAsync(Dictionary<string, object>? args)
		{
			var accId = I(args, "account");
			if (accId == null) return PipeResponse.Failure("--account が必要です。");
			if (S(args, "eml") != null) return await SendEmlAsync(accId.Value, args!);

			var msg = new SendMessageDTO
			{
				To = SplitAddrs(S(args, "to") ?? string.Empty),
				Cc = SplitAddrs(S(args, "cc") ?? string.Empty),
				Bcc = SplitAddrs(S(args, "bcc") ?? string.Empty),
				Subject = S(args, "subject") ?? string.Empty,
				IsHtml = Flag(args, "html"),
				Body = ResolveBody(args),
			};
			var err = Validate(accId, msg);
			if (err != null) return PipeResponse.Failure(err);
			if (Flag(args, "dry-run"))
				return PipeResponse.Success(new { dryRun = true, ok = true, accountId = accId, to = msg.To, subject = msg.Subject });

			try { await App.SendAndSaveSentAsync(accId.Value, msg); }
			catch (Exception ex) { return PipeResponse.Failure($"送信に失敗しました: {ex.Message}"); }
			return PipeResponse.Success(new { sent = true, accountId = accId, to = msg.To, subject = msg.Subject });
		}

		/// <summary>.eml ファイルをそのまま送信する。宛先・件名・本文は .eml の内容だけを使う。</summary>
		private static async Task<PipeResponse> SendEmlAsync(int accountId, Dictionary<string, object> args)
		{
			// 併用された --to などを黙って無視すると、意図と違う宛先へ送ることになるため拒否する。
			var extra = args.Keys.FirstOrDefault(k => k is not ("account" or "eml" or "dry-run" or "yes"));
			if (extra != null)
				return PipeResponse.Failure(extra.StartsWith('_')
					? $"余分な引数があります: {S(args, extra)}"
					: $"--{extra} は --eml と一緒に指定できません（宛先・件名・本文は .eml の内容を使います）。");
			var path = S(args, "eml");
			if (string.IsNullOrWhiteSpace(path) || path == "true") return PipeResponse.Failure("--eml に .eml ファイルのパスを指定してください。");

			await CliData.EnsureAccountsAsync();
			var account = App.AccountManager.GetAccountById(accountId);
			if (account == null) return PipeResponse.Failure($"アカウントが見つかりません (ID={accountId})。");

			var dryRun = Flag(args, "dry-run");
			try
			{
				var (eml, copy) = await App.SendEmlAndSaveSentAsync(account, path, dryRun);
				return PipeResponse.Success(new
				{
					sent = !dryRun,
					dryRun,
					accountId,
					to = eml.To,
					cc = eml.Cc,
					bcc = eml.Bcc,
					subject = eml.Subject,
					attachments = copy.Attachments.Select(a => a.FileName).ToList(),
				});
			}
			catch (Exception ex) { return PipeResponse.Failure($"送信に失敗しました: {ex.Message}"); }
		}

		private static string? Validate(int? accountId, SendMessageDTO msg)
		{
			if (accountId == null) return "差出人アカウントが未設定です（cupper newmail from <id> / --account）。";
			if (msg.To.Count == 0) return "宛先(To)が未設定です（cupper newmail to <addr> / --to）。";
			if (string.IsNullOrWhiteSpace(msg.Subject)) return "件名が未設定です（cupper newmail subject <text> / --subject）。";
			return null;
		}

		private static string ResolveBody(Dictionary<string, object>? args)
		{
			// ファイル指定は明示フラグ（--body-file）でのみ受け付ける。
			var file = S(args, "body-file");
			if (file != null)
			{
				if (!File.Exists(file)) throw new FormatException($"本文ファイルが見つかりません: {file}");
				return File.ReadAllText(file);
			}

			var body = S(args, "body");
			if (string.IsNullOrEmpty(body)) return string.Empty;

			// stdin（"-"）の展開は CLI 側（PreprocessArgs）の責務。サービスが自分の stdin を読むと
			// 待受ごと永久ブロックするため、未展開の要求はエラーとして返す。
			if (body == "-") throw new FormatException("--body - （標準入力）は cupper CLI 経由でのみ使用できます。");

			// 従来は既存ファイルパスと一致すると黙って内容に置換していたが、本文文字列がたまたま
			// パスと一致した場合に意図しないファイル内容の送信（情報漏えい）になるため、明示エラーにする。
			if (File.Exists(body))
				throw new FormatException($"'{body}' は既存ファイルのパスです。ファイルを本文として送るには --body-file を使用してください。");

			return body;
		}

		// ───────── state / helpers ─────────

		private static Draft? LoadDraft()
			=> File.Exists(DraftPath) ? JsonSerializer.Deserialize<Draft>(File.ReadAllText(DraftPath)) : null;

		private static void SaveDraft(Draft d)
			=> File.WriteAllText(DraftPath, JsonSerializer.Serialize(d, new JsonSerializerOptions { WriteIndented = true }));

		private static PipeResponse NoDraft()
			=> PipeResponse.Failure("作成中のメールがありません。先に `cupper newmail init` を実行してください。");

		private static object Summarize(Draft d, bool full = false) => new
		{
			accountId = d.AccountId,
			draftId = d.DraftId > 0 ? d.DraftId : (long?)null,
			to = d.Message.To,
			cc = d.Message.Cc,
			bcc = d.Message.Bcc,
			subject = d.Message.Subject,
			isHtml = d.Message.IsHtml,
			body = full ? d.Message.Body : Preview(d.Message.Body),
			attachments = d.Message.Attachments.Select(a => a.FileName).ToList(),
		};

		private static string Preview(string body)
		{
			if (string.IsNullOrEmpty(body)) return string.Empty;
			var one = body.Replace("\r", " ").Replace("\n", " ");
			return one.Length <= 60 ? one : one.Substring(0, 60) + "…";
		}

		private static int SafeLen(string b64)
		{
			try { return Convert.FromBase64String(b64).Length; } catch { return 0; }
		}

		private static List<string> SplitAddrs(string raw)
			=> raw.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();

		private static string GuessMime(string name)
		{
			return Path.GetExtension(name).ToLowerInvariant() switch
			{
				".png" => "image/png",
				".jpg" or ".jpeg" => "image/jpeg",
				".gif" => "image/gif",
				".pdf" => "application/pdf",
				".txt" => "text/plain",
				".html" or ".htm" => "text/html",
				".csv" => "text/csv",
				".json" => "application/json",
				".zip" => "application/zip",
				_ => "application/octet-stream",
			};
		}

		private static List<string> Positionals(Dictionary<string, object>? a)
		{
			var list = new List<string>();
			if (a == null) return list;
			for (int i = 1; ; i++)
			{
				var v = S(a, "_" + i);
				if (v == null) break;
				list.Add(v);
			}
			return list;
		}

		private static string JoinPositionals(Dictionary<string, object>? a) => string.Join(" ", Positionals(a));

		private static string? S(Dictionary<string, object>? a, params string[] keys)
		{
			if (a == null) return null;
			foreach (var k in keys)
			{
				if (a.TryGetValue(k, out var v) && v != null)
				{
					if (v is JsonElement je)
						return je.ValueKind == JsonValueKind.String ? je.GetString() : je.ToString();
					return v.ToString();
				}
			}
			return null;
		}

		private static int? I(Dictionary<string, object>? a, params string[] keys)
			=> int.TryParse(S(a, keys), out var n) ? n : (int?)null;

		private static bool Flag(Dictionary<string, object>? a, string key)
		{
			var s = S(a, key);
			return s != null && (s == "true" || s == "1" || string.Equals(s, "yes", StringComparison.OrdinalIgnoreCase));
		}
	}
}
