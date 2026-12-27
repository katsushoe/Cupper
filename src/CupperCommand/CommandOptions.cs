using Cupper.Core.Ipc;

namespace CupperCommand
{
	/// <summary>
	/// コマンドごとに受け付けるオプションの一覧と、その検査。
	/// 打ち間違えたオプションを無視すると、<c>send newmail --dryrun</c> が実際に送信されるなど、
	/// 意図と違う操作になる。値の書き忘れも同じ。CupperStorm へ送る前（標準入力を読む前）に拒否する。
	/// </summary>
	internal static class CommandOptions
	{
		/// <summary>位置引数の数に上限を設けない。</summary>
		private const int Unlimited = int.MaxValue;

		/// <summary>コマンドが受け付ける引数。</summary>
		/// <param name="MaxPositional">位置引数の上限。</param>
		/// <param name="Values">値を取るオプション。</param>
		/// <param name="Flags">値を取らないオプション。</param>
		private sealed record Spec(int MaxPositional, string[] Values, string[] Flags);

		/// <summary>
		/// ここにないコマンドは検査せずに渡す。account add / edit / remove / test / options、attachment、db backup は
		/// CupperStorm 側が、config、log、db restore は各コマンドが、未対応の引数を拒否する。
		/// </summary>
		private static readonly Dictionary<string, Spec> Specs = new()
		{
			["start"] = Of(0),
			["stop"] = Of(0),
			["status"] = Of(0),
			["kill"] = Of(0),
			["ping"] = Of(0),
			["service"] = Of(1),
			["key"] = Of(2, "out"),
			["tasks"] = Of(0),
			["tasks.list"] = Of(0),
			["account.list"] = Of(0),
			["account.show"] = Of(1, "id"),
			["mail.list"] = Of(1, "account", "folder", "limit", "offset"),
			["mail.show"] = Of(1, "id"),
			["mail.read"] = Of(1, "id"),
			["mail.unread"] = Of(1, "id"),
			["mail.star"] = Of(1, "id"),
			["mail.unstar"] = Of(1, "id"),
			["mail.delete"] = Of(1, "id").With("hard"),
			["mail.restore"] = Of(1, "id"),
			["folder.list"] = Of(1, "account"),
			["view.list"] = Of(1, "account"),
			["view.show"] = Of(1, "account", "folder"),
			["view.count"] = Of(1, "account", "folder"),
			["view.create"] = Of(0, "account", "name", "parent", "rule"),
			["view.edit"] = Of(1, "id", "rule"),
			["view.remove"] = Of(1, "id"),
			["attr.list"] = Of(0),
			["attr.get"] = Of(1, "mail"),
			["attr.add"] = Of(0, "name", "type", "options"),
			["attr.edit"] = Of(1, "id", "name", "type", "options"),
			["attr.set"] = Of(1, "mail", "attr", "value"),
			["attr.remove"] = Of(1, "id"),
			["search"] = Of(1, "query", "account", "limit"),
			["sync-log.list"] = Of(0, "limit"),
			["receive"] = Of(0, "account").With("all", "full"),
			["newmail.init"] = Of(0, "account"),
			["newmail.from"] = Of(1, "account"),
			["newmail.to"] = Of(Unlimited).With("add"),
			["newmail.cc"] = Of(Unlimited).With("add"),
			["newmail.bcc"] = Of(Unlimited).With("add"),
			["newmail.subject"] = Of(Unlimited),
			["newmail.body"] = Of(0, "text", "file").With("html"),
			["newmail.attach"] = Of(Unlimited, "remove").With("list"),
			["newmail.show"] = Of(0),
			["newmail.save"] = Of(0),
			["newmail.clear"] = Of(0),
			["newmail.cancel"] = Of(0),
			["send.newmail"] = Of(0).With("dry-run"),
			["send"] = Of(0, "account", "to", "cc", "bcc", "subject", "body", "body-file", "eml").With("html", "dry-run"),
			["db.migrate"] = Of(0),
			["db.vacuum"] = Of(0),
			["db.stats"] = Of(0),
			["reputation.update"] = Of(0),
			["reputation.check"] = Of(1, "target"),
		};

		/// <summary>受け付けられない引数があれば、その理由を返す。問題がなければ null。</summary>
		/// <param name="request">引数を変換した要求。</param>
		/// <param name="withoutValue">値を付けずに指定されたオプションの名前。</param>
		public static string? Check(PipeRequest request, IReadOnlyCollection<string> withoutValue)
		{
			if (request.Args == null || !Specs.TryGetValue(request.Cmd, out var spec)) return null;

			foreach (var (key, raw) in request.Args)
			{
				var value = raw?.ToString();
				if (key.StartsWith('_') && int.TryParse(key.AsSpan(1), out var position))
				{
					if (position > spec.MaxPositional) return $"余分な引数があります: {value}（{Usage(request.Cmd, spec)}）";
				}
				else if (key == "yes" || spec.Flags.Contains(key))
				{
					// 直後の語を値と解釈すると、--dry-run などのフラグが効かなくなる。
					if (value != "true") return $"--{key} は値を取りません: {value}（位置引数はオプションより前に書いてください）";
				}
				else if (!spec.Values.Contains(key))
				{
					return $"未対応のオプションです: --{key}（{Usage(request.Cmd, spec)}）";
				}
				else if (withoutValue.Contains(key) && !(request.Cmd == "newmail.body" && key == "text"))
				{
					// そのまま送ると "true" が値になる（件名が「true」のメールなど）。
					// newmail body --text だけは、値を省くと本文を標準入力から読む。
					return $"--{key} の値を指定してください。";
				}
			}
			return null;
		}

		/// <summary>使えるオプションの案内。-y はどのコマンドでも受け付けるため、案内には含めない。</summary>
		private static string Usage(string cmd, Spec spec)
		{
			var names = spec.Values.Concat(spec.Flags).Select(n => $"--{n}").ToArray();
			var command = cmd.Replace('.', ' ');
			return names.Length == 0
				? $"{command} で使えるオプションはありません"
				: $"{command} で使えるオプション: {string.Join(" ", names)}";
		}

		private static Spec Of(int maxPositional, params string[] values) => new(maxPositional, values, []);

		private static Spec With(this Spec spec, params string[] flags) => spec with { Flags = flags };
	}
}
