using Cupper.Mail.Constants;
using Cupper.Mail.Models;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Cupper.Mail.Services
{
	/// <summary>
	/// 評判スキャナ未搭載時（OSS 単体構成）のフェイルセーフ実装。
	/// 全ドメインを Unknown として返し、更新は「Pro 版で利用できます」を返す。
	/// 実スキャナは Pro（CupperStorm）がコンポジションルートで注入する。
	/// </summary>
	public sealed class NullDomainReputationService : Service, IDomainReputationService
	{
		/// <summary>スキャナ未登録のため常に false。</summary>
		public bool IsAvailable => false;

		/// <summary>全ドメインを Unknown（スコア 0）で返す。</summary>
		public Task<Dictionary<string, DomainPolicyDTO>> EvaluateAsync(
			IReadOnlyCollection<string> domains,
			IReadOnlyCollection<string>? urls,
			CancellationToken cancellationToken = default)
		{
			var result = new Dictionary<string, DomainPolicyDTO>(StringComparer.OrdinalIgnoreCase);
			if (domains == null) return Task.FromResult(result);

			foreach (var raw in domains)
			{
				var d = (raw ?? string.Empty).Trim().ToLowerInvariant();
				if (string.IsNullOrEmpty(d) || result.ContainsKey(d)) continue;
				result[d] = new DomainPolicyDTO { Domain = d, Reputation = EnumDomainReputation.Unknown, Score = 0 };
			}
			return Task.FromResult(result);
		}

		/// <summary>更新機能は未搭載である旨を返す（失敗にはしない・例外も投げない）。</summary>
		public Task<ReputationUpdateResult> UpdateAsync(CancellationToken cancellationToken = default)
		{
			return Task.FromResult(new ReputationUpdateResult
			{
				Status = EnumReputationUpdateStatus.Unavailable,
				Message = "評判スキャン機能は Pro 版（CupperStorm）で利用できます（スキャナ未登録）。",
			});
		}
	}
}
