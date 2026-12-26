using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Cupper.Core.Ipc;
using Cupper.Mail.Constants;
using Cupper.Mail.Models;

namespace Cupper.App
{
	/// <summary>
	/// アカウントごとの設定（サーバーに残すメール・迷惑メールの保持日数・表示・署名）の表示と変更
	/// （<c>account.options</c>）。変更は <c>--set 項目=値</c> で、指定した項目だけを書き換える。
	/// </summary>
	internal static class CliAccountOptions
	{
		/// <summary>
		/// 保持日数・通数の上限。CupperAgent の設定画面の上限と同じにする。
		/// これを超える値は、画面で保存し直したときに上限まで縮み、意図より多くのメールが消えるため受け付けない。
		/// </summary>
		private const int MaxSaving = 100;

		/// <summary>迷惑メールの保持日数の上限（CupperAgent の設定画面と同じ）。</summary>
		private const int MaxJunkDays = 365;

		/// <summary>1回に受け付ける位置引数の上限（ID と <c>項目=値</c> の合計）。</summary>
		private const int MaxPositional = 32;

		private static readonly (string Name, EnumSavingOption Value)[] SavingModes =
		{
			("by-date", EnumSavingOption.SaveAndDeleteByDate),
			("by-count", EnumSavingOption.SaveAndDeleteByCount),
			("starred", EnumSavingOption.SaveAndKeepStarred),
			("none", EnumSavingOption.NoSave),
		};

		private static readonly string[] HeaderFields =
		{
			"subject", "from", "to", "cc", "date", "message_id", "reply_to", "return_path",
			"list_id", "references", "in_reply_to", "x_priority", "importance",
		};

		private static readonly string[] ListColumns = { "starred", "id", "subject", "from", "to", "date" };

		private static CupperFacade App => CliData.App;

		/// <summary><c>--set</c> がなければ現在の設定を返し、あれば指定した項目だけを変更する。</summary>
		public static async Task<PipeResponse> HandleAsync(Dictionary<string, object>? args)
		{
			var error = CliAccount.CheckOptions(args, new[] { "set", "yes" }, MaxPositional);
			if (error != null) return PipeResponse.Failure(error);

			error = Split(args, out var idText, out var changes);
			if (error != null) return PipeResponse.Failure(error);

			var idArgs = idText == null ? null : new Dictionary<string, object> { ["_1"] = idText };
			var (account, notFound) = await CliAccount.LoadAsync(idArgs, "options");
			if (account == null) return notFound!;

			var current = await App.LoadAccountOptionsAsync(account.ID);
			if (changes.Count == 0) return PipeResponse.Success(Detail(account, current));

			var updated = current with { };
			foreach (var (key, value) in changes)
			{
				error = await ApplyAsync(updated, key, value);
				if (error != null) return PipeResponse.Failure(error);
			}

			var warnings = DeletionWarnings(current, updated);
			if (warnings.Count > 0 && !CliData.Flag(args, "yes"))
				return PipeResponse.Failure($"{string.Join(" ", warnings)} 変更するには --yes（-y）を付けてください。");

			await App.SaveAccountOptionsAsync(updated);
			return PipeResponse.Success(Detail(account, await App.LoadAccountOptionsAsync(account.ID)));
		}

		/// <summary>
		/// 引数をアカウント ID と変更内容に分ける。<c>--set a=1 b=2</c> の2つ目以降と、
		/// 2回目以降の <c>--set</c> の値は、CLI から位置引数として届く。
		/// </summary>
		private static string? Split(Dictionary<string, object>? args, out string? id, out Dictionary<string, string> changes)
		{
			id = null;
			changes = new Dictionary<string, string>();
			var pairs = new List<string>();
			var set = CliData.S(args, "set");
			if (set != null) pairs.Add(set);

			for (int i = 1; i <= MaxPositional && CliData.S(args, $"_{i}") is { } text; i++)
			{
				if (text.Contains('=')) pairs.Add(text);
				else if (id == null) id = text;
				else return $"余分な引数があります: {text}";
			}
			if (set == null && pairs.Count > 0)
				return $"変更するには --set を付けてください（例: --set {pairs[0]}）。";

			foreach (var pair in pairs)
			{
				var at = pair.IndexOf('=');
				if (at <= 0) return $"--set は 項目=値 の形で指定してください: {pair}";
				var key = pair[..at].Trim().ToLowerInvariant();
				if (!changes.TryAdd(key, pair[(at + 1)..])) return $"同じ項目が2回指定されています: {key}";
			}
			return null;
		}

		/// <summary>1項目を反映する。誤りがあれば理由を返す。</summary>
		private static async Task<string?> ApplyAsync(AccountOptionsDTO o, string key, string value)
		{
			string? error;
			switch (key)
			{
				case "saving":
					var mode = value.Trim().ToLowerInvariant();
					if (!SavingModes.Any(x => x.Name == mode))
						return $"saving は {string.Join(" / ", SavingModes.Select(x => x.Name))} のどれかを指定してください。";
					o.SavingOption = (int)SavingModes.First(x => x.Name == mode).Value;
					return null;

				case "saving-days":
					(o.MailSavingDays, error) = Number(key, value, MaxSaving);
					return error;

				case "saving-mails":
					(o.MailSavingMails, error) = Number(key, value, MaxSaving);
					return error;

				case "junk-days":
					(o.JunkRetentionDays, error) = Number(key, value, MaxJunkDays);
					return error;

				case "view-format":
					var format = value.Trim().ToLowerInvariant();
					if (format is not ("text" or "html")) return "view-format は text / html のどちらかを指定してください。";
					o.ViewFormat = format;
					return null;

				case "header-fields":
					(o.DetailHeaderFields, error) = Keys(key, value, HeaderFields);
					return error;

				case "list-columns":
					// 拡張属性の列は attr:<id>。定義のある属性だけを受け付ける。
					var attributes = await App.GetMailAttributesAsync();
					(o.ListColumns, error) = Keys(key, value, ListColumns.Concat(attributes.Select(a => $"attr:{a.ID}")).ToArray());
					return error;

				case "signature":
					// 画面側と同じく、改行は LF にそろえて保存する。
					o.Signature = value.Replace("\r\n", "\n");
					return null;

				default:
					return $"未対応の項目です: {key}（saving / saving-days / saving-mails / junk-days / view-format / header-fields / list-columns / signature）";
			}
		}

		private static (int Value, string? Error) Number(string key, string text, int max)
			=> int.TryParse(text, out var n) && n >= 0 && n <= max
				? (n, null)
				: (0, $"{key} は 0 から {max} までの数値を指定してください（0 は削除しない）。");

		/// <summary>カンマ区切りの項目名を検査し、順序を保って重複を除く。</summary>
		private static (string Value, string? Error) Keys(string key, string text, string[] allowed)
		{
			var items = text.ToLowerInvariant()
				.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct().ToList();
			// 空で保存すると既定の項目に戻り、「何も表示しない」にはならないため受け付けない。
			if (items.Count == 0) return (string.Empty, $"{key} は1つ以上指定してください。");
			var unknown = items.FirstOrDefault(x => !allowed.Contains(x));
			return unknown == null
				? (string.Join(",", items), null)
				: (string.Empty, $"{key} に使えない項目です: {unknown}（{string.Join(" / ", allowed)}）");
		}

		/// <summary>変更後の設定でメールの自動削除が起きる場合の説明。削除に関わる値が変わらなければ空。</summary>
		private static List<string> DeletionWarnings(AccountOptionsDTO before, AccountOptionsDTO after)
		{
			var warnings = new List<string>();
			if ((before.SavingOption, before.MailSavingDays, before.MailSavingMails)
				!= (after.SavingOption, after.MailSavingDays, after.MailSavingMails))
			{
				var target = (EnumSavingOption)after.SavingOption switch
				{
					EnumSavingOption.NoSave => "受信済みのメールをすべて",
					EnumSavingOption.SaveAndKeepStarred => "スターのないメールを",
					EnumSavingOption.SaveAndDeleteByDate when after.MailSavingDays > 0 => $"送信から{after.MailSavingDays}日を過ぎたメールを",
					EnumSavingOption.SaveAndDeleteByCount when after.MailSavingMails > 0 => $"新しい{after.MailSavingMails}通を除くメールを",
					_ => null,
				};
				if (target != null) warnings.Add($"次の受信から、{target}メールサーバーから削除します（他の端末からも見えなくなります）。");
			}
			if (after.JunkRetentionDays > 0 && before.JunkRetentionDays != after.JunkRetentionDays)
				warnings.Add($"受信から{after.JunkRetentionDays}日を過ぎた迷惑メールを自動で削除します。");
			return warnings;
		}

		private static object Detail(AccountDTO account, AccountOptionsDTO o) => new
		{
			id = account.ID,
			name = account.BaseAccount.AccountName,
			saving = SavingModes.Where(x => (int)x.Value == o.SavingOption).Select(x => x.Name).FirstOrDefault() ?? $"不明({o.SavingOption})",
			savingDays = o.MailSavingDays,
			savingMails = o.MailSavingMails,
			junkDays = o.JunkRetentionDays,
			viewFormat = o.ViewFormat,
			headerFields = o.DetailHeaderFields,
			listColumns = o.ListColumns,
			signature = o.Signature,
		};
	}
}
