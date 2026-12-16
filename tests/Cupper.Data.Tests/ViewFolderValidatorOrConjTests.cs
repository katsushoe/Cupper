using System.Collections.Generic;
using Cupper.Mail.Constants;
using Cupper.Mail.Models;
using Cupper.Mail.Services;
using FluentAssertions;
using Xunit;

namespace Cupper.Data.Tests
{
	/// <summary>
	/// ビューフォルダ条件の矛盾判定における conj（AND/OR）の扱いの検証。
	/// COMMANDS.md は条件を AND/OR で連結できると規定しているため、OR で結合された条件を
	/// 「充足不能」として拒否してはならない。AND のみで結合された条件の判定は従来どおり維持する。
	/// 完全オフライン（純関数）で確認する。
	/// </summary>
	public sealed class ViewFolderValidatorOrConjTests
	{
		private static readonly IReadOnlyList<FolderRuleDTO> None = new List<FolderRuleDTO>();

		private static FolderRuleDTO Rule(string field, string op, string value, string conj = RuleConjNames.And)
			=> new FolderRuleDTO { Field = field, Operator = op, Value = value, Conj = conj };

		[Fact]
		public void SameField_TwoEquals_JoinedByAnd_IsContradiction()
		{
			var own = new List<FolderRuleDTO>
			{
				Rule(RuleFieldNames.Subject, RuleOperatorNames.Equal, "a"),
				Rule(RuleFieldNames.Subject, RuleOperatorNames.Equal, "b", RuleConjNames.And),
			};

			var error = ViewFolderValidator.DetectContradiction(None, own);

			error.Should().NotBeNull("AND で結合された同一フィールドの異なる完全一致は同時に成立しない");
		}

		[Fact]
		public void SameField_TwoEquals_JoinedByOr_IsNotContradiction()
		{
			var own = new List<FolderRuleDTO>
			{
				Rule(RuleFieldNames.Subject, RuleOperatorNames.Equal, "a"),
				Rule(RuleFieldNames.Subject, RuleOperatorNames.Equal, "b", RuleConjNames.Or),
			};

			var error = ViewFolderValidator.DetectContradiction(None, own);

			error.Should().BeNull("OR で結合された条件は両方の成立を要求しないため矛盾ではない");
		}

		[Fact]
		public void SameField_SeparatedByOrOnAnotherField_IsNotContradiction()
		{
			// subject="a" OR from contains "x" AND subject="b"
			// subject の 2 条件は AND で結合されているが、その範囲内に OR があるため両方の成立は必須ではない。
			var own = new List<FolderRuleDTO>
			{
				Rule(RuleFieldNames.Subject, RuleOperatorNames.Equal, "a"),
				Rule(RuleFieldNames.From, RuleOperatorNames.Contains, "x", RuleConjNames.Or),
				Rule(RuleFieldNames.Subject, RuleOperatorNames.Equal, "b", RuleConjNames.And),
			};

			var error = ViewFolderValidator.DetectContradiction(None, own);

			error.Should().BeNull("同一フィールドの条件群の範囲内に OR があれば判定しない");
		}

		[Fact]
		public void RangeField_JoinedByOr_IsNotContradiction()
		{
			var andRules = new List<FolderRuleDTO>
			{
				Rule(RuleFieldNames.Date, RuleOperatorNames.GreaterEqual, "2026-02-01"),
				Rule(RuleFieldNames.Date, RuleOperatorNames.LessThan, "2026-01-01", RuleConjNames.And),
			};
			var orRules = new List<FolderRuleDTO>
			{
				Rule(RuleFieldNames.Date, RuleOperatorNames.GreaterEqual, "2026-02-01"),
				Rule(RuleFieldNames.Date, RuleOperatorNames.LessThan, "2026-01-01", RuleConjNames.Or),
			};

			ViewFolderValidator.DetectContradiction(None, andRules)
				.Should().NotBeNull("AND では下限と上限が交差しており成立し得ない");
			ViewFolderValidator.DetectContradiction(None, orRules)
				.Should().BeNull("OR ではどちらか一方の成立で足りるため矛盾ではない");
		}

		[Fact]
		public void InheritedAndOwn_AreAlwaysConjoinedByAnd()
		{
			// 親から継承した条件は常に子の条件と AND で結合する。
			// 子の先頭ルールの conj が OR であっても、その境目を OR として扱ってはならない。
			var inherited = new List<FolderRuleDTO>
			{
				Rule(RuleFieldNames.Subject, RuleOperatorNames.Equal, "A"),
			};
			var own = new List<FolderRuleDTO>
			{
				Rule(RuleFieldNames.Subject, RuleOperatorNames.NotEqual, "A", RuleConjNames.Or),
			};

			var error = ViewFolderValidator.DetectContradiction(inherited, own);

			error.Should().NotBeNull("親子の境目は AND のため「A と一致」かつ「A と不一致」で矛盾");
			error!.OwnIndex.Should().Be(0, "ハイライト対象は子で追加した条件の行番号");
		}

		[Fact]
		public void SingleBetweenRule_WithReversedBounds_IsStillContradiction()
		{
			// 条件が 1 件だけの場合は OR の有無に関わらず判定対象。範囲の逆転は単独でも成立し得ない。
			var own = new List<FolderRuleDTO>
			{
				Rule(RuleFieldNames.Date, RuleOperatorNames.Between, "2026-02-01,2026-01-01", RuleConjNames.Or),
			};

			var error = ViewFolderValidator.DetectContradiction(None, own);

			error.Should().NotBeNull("単独ルール内で下限が上限を上回るため成立し得ない");
		}

		[Fact]
		public void OrBeforeTheContradictoryFields_IsNotContradiction()
		{
			// is_read=false OR (subject="a" AND subject="b")
			// 矛盾するフィールド群より手前に OR がある。左の選択肢で成立するため式全体は充足可能。
			var own = new List<FolderRuleDTO>
			{
				Rule(RuleFieldNames.IsRead, RuleOperatorNames.Equal, "false"),
				Rule(RuleFieldNames.Subject, RuleOperatorNames.Equal, "a", RuleConjNames.Or),
				Rule(RuleFieldNames.Subject, RuleOperatorNames.Equal, "b", RuleConjNames.And),
			};

			var error = ViewFolderValidator.DetectContradiction(None, own);

			error.Should().BeNull("OR で分割したランのうち1本でも成立し得るなら矛盾ではない");
		}

		[Fact]
		public void AllRunsContradictory_IsContradiction()
		{
			// (subject="a" AND subject="b") OR (subject="c" AND subject="d")
			// どちらのランも成立し得ないため、式全体が充足不能。
			var own = new List<FolderRuleDTO>
			{
				Rule(RuleFieldNames.Subject, RuleOperatorNames.Equal, "a"),
				Rule(RuleFieldNames.Subject, RuleOperatorNames.Equal, "b", RuleConjNames.And),
				Rule(RuleFieldNames.Subject, RuleOperatorNames.Equal, "c", RuleConjNames.Or),
				Rule(RuleFieldNames.Subject, RuleOperatorNames.Equal, "d", RuleConjNames.And),
			};

			var error = ViewFolderValidator.DetectContradiction(None, own);

			error.Should().NotBeNull("すべてのランが充足不能なら矛盾として報告する");
		}
	}
}
