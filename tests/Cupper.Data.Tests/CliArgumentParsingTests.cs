using CupperCommand;
using FluentAssertions;

namespace Cupper.Data.Tests;

/// <summary>
/// CLI の引数を CupperStorm への要求へ変換する処理の検証。
/// 値を取らないオプションの直後の <c>-y</c> が値として扱われると、
/// <c>send newmail --dry-run -y</c> が実際に送信されてしまう。
/// </summary>
public class CliArgumentParsingTests
{
	[Theory]
	[InlineData("send newmail --dry-run -y", "dry-run")]
	[InlineData("send newmail -y --dry-run", "dry-run")]
	[InlineData("send --account 1 --eml a.eml --dry-run -y", "dry-run")]
	[InlineData("mail delete 5 --hard -y", "hard")]
	[InlineData("mail delete 5 -y --hard", "hard")]
	[InlineData("mail delete 5 --hard --yes", "hard")]
	public void BuildDataRequest_WhenYesIsNextToFlag_KeepsBoth(string commandLine, string flag)
	{
		var args = Parse(commandLine);

		args.Should().Contain(flag, "true").And.Contain("yes", "true");
	}

	[Fact]
	public void BuildDataRequest_WhenYesFollowsValue_KeepsValue()
	{
		var args = Parse("account options 1 --set saving=none -y");

		args.Should().Contain("_1", "1").And.Contain("set", "saving=none").And.Contain("yes", "true");
	}

	[Fact]
	public void BuildDataRequest_WhenYesFollowsRepeatedSet_IsNotTakenAsValue()
	{
		var args = Parse("account options 1 --set saving=none --set -y");

		args.Should().Contain("yes", "true");
		args.Values.Should().NotContain("-y");
	}

	[Fact]
	public void BuildDataRequest_WhenValueStartsWithSingleHyphen_KeepsValue()
	{
		var args = Parse("send --account 1 --body - --subject -5%");

		args.Should().Contain("body", "-").And.Contain("subject", "-5%");
	}

	private static Dictionary<string, object> Parse(string commandLine)
	{
		var tokens = commandLine.Split(' ');
		return Program.BuildDataRequest(tokens[0], tokens).Args!;
	}
}
