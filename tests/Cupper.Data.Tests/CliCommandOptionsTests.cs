using CupperCommand;
using FluentAssertions;

namespace Cupper.Data.Tests;

/// <summary>
/// 打ち間違えたオプションを CupperStorm へ送る前に拒否することの検証。
/// 無視すると、<c>send newmail --dryrun</c> が実際に送信されてしまう。
/// </summary>
public class CliCommandOptionsTests
{
	[Theory]
	[InlineData("send newmail --dryrun", "--dryrun")]
	[InlineData("send newmail --dry-run=true", "--dry-run=true")]
	[InlineData("send newmail --Dry-Run", "--Dry-Run")]
	[InlineData("send newmail -dry-run", "-dry-run")]
	[InlineData("send newmail dry-run", "dry-run")]
	[InlineData("send newmail --dry-run 1st", "--dry-run")]
	[InlineData("send newmail --dry-run false", "--dry-run")]
	[InlineData("send --account 1 --to a@example.com --subject s --body b --dryrun", "--dryrun")]
	[InlineData("send --account 1 --to a@example.com --subject s t --body b", "t")]
	[InlineData("send --account 1 --eml a.eml --dryrun", "--dryrun")]
	[InlineData("mail delete 5 --hrad", "--hrad")]
	[InlineData("mail delete --hard 5", "--hard")]
	[InlineData("mail delete 5 6", "6")]
	[InlineData("mail list --account 1 --unread", "--unread")]
	[InlineData("newmail to --add a@example.com", "--add")]
	[InlineData("newmail clear --help", "--help")]
	[InlineData("view create --account 1 --name n --rules is_read=false", "--rules")]
	[InlineData("attr edit 1 --nmae n", "--nmae")]
	[InlineData("search a b", "b")]
	[InlineData("receive --account 1 --ful", "--ful")]
	[InlineData("sync-log list --account 1", "--account")]
	[InlineData("db vacuum --dry-run", "--dry-run")]
	[InlineData("db migrate --dry-run", "--dry-run")]
	[InlineData("key export --out k.txt --force", "--force")]
	[InlineData("stop --dry-run", "--dry-run")]
	[InlineData("kill -n", "-n")]
	[InlineData("service stop --help", "--help")]
	public void Check_WhenArgumentIsNotSupported_ReturnsReason(string commandLine, string rejected)
	{
		Check(commandLine).Should().NotBeNull().And.Contain(rejected);
	}

	[Theory]
	[InlineData("account list")]
	[InlineData("account show 1")]
	[InlineData("mail list --account 1 --folder sent --limit 10 --offset 20")]
	[InlineData("mail list 1")]
	[InlineData("mail show 5")]
	[InlineData("mail read 5")]
	[InlineData("mail unread 5")]
	[InlineData("mail star 5")]
	[InlineData("mail unstar 5")]
	[InlineData("mail delete 5")]
	[InlineData("mail delete 5 -y")]
	[InlineData("mail delete 5 --hard -y")]
	[InlineData("mail delete 5 -y --hard")]
	[InlineData("mail delete 5 --hard --yes")]
	[InlineData("mail restore 5")]
	[InlineData("folder list --account 1")]
	[InlineData("view list --account 1")]
	[InlineData("view show 5 --account 1")]
	[InlineData("view show --account 1 --folder 5")]
	[InlineData("view count 5 --account 1")]
	[InlineData("view create --account 1 --name n --parent 2 --rule is_read=false")]
	[InlineData("view edit 5 --rule @rules.json")]
	[InlineData("view remove 5 -y")]
	[InlineData("attr list")]
	[InlineData("attr get 5")]
	[InlineData("attr add --name n --type enum --options a,b")]
	[InlineData("attr edit 1 --name n --type text --options a")]
	[InlineData("attr set 5 --attr 1 --value v")]
	[InlineData("attr set 5 --attr 1")]
	[InlineData("attr remove 1 -y")]
	[InlineData("search a --account 1 --limit 5")]
	[InlineData("sync-log list --limit 5")]
	[InlineData("tasks list")]
	[InlineData("tasks")]
	[InlineData("newmail init --account 1 -y")]
	[InlineData("newmail from 1")]
	[InlineData("newmail to a@example.com, b@example.com --add")]
	[InlineData("newmail cc a@example.com --add")]
	[InlineData("newmail bcc a@example.com")]
	[InlineData("newmail subject a -5% c")]
	[InlineData("newmail body --text --html")]
	[InlineData("newmail body --text a")]
	[InlineData("newmail body --file a.txt")]
	[InlineData("newmail attach a.png b.png")]
	[InlineData("newmail attach --list")]
	[InlineData("newmail attach --remove a.png")]
	[InlineData("newmail show")]
	[InlineData("newmail save")]
	[InlineData("newmail clear")]
	[InlineData("newmail cancel")]
	[InlineData("send newmail")]
	[InlineData("send newmail --dry-run -y")]
	[InlineData("send --account 1 --to a@example.com --cc b@example.com --bcc c@example.com --subject s --body - --html --dry-run")]
	[InlineData("send --account 1 --to a@example.com --subject s --body-file a.txt")]
	[InlineData("send --account 1 --eml a.eml --dry-run -y")]
	[InlineData("receive --account 1 --full")]
	[InlineData("receive --all")]
	[InlineData("account options 1 --set saving=none --set signature=x -y")]
	[InlineData("account edit 1 --password")]
	[InlineData("attachment save 5 --all --out d")]
	[InlineData("db vacuum")]
	[InlineData("db stats")]
	[InlineData("db migrate")]
	[InlineData("db backup --out a.db")]
	[InlineData("db restore a.db -y")]
	[InlineData("reputation update")]
	[InlineData("reputation check example.com")]
	[InlineData("key status")]
	[InlineData("key export --out k.txt")]
	[InlineData("key import k.txt")]
	[InlineData("config set LogDirectory --default")]
	[InlineData("log tail --type imap --lines 5 --follow")]
	[InlineData("start")]
	[InlineData("stop")]
	[InlineData("status")]
	[InlineData("kill")]
	[InlineData("ping")]
	[InlineData("service status")]
	public void Check_WhenDocumentedForm_ReturnsNull(string commandLine)
	{
		Check(commandLine).Should().BeNull();
	}

	[Theory]
	[InlineData("send --account 1 --to a@example.com --subject --body b", "--subject")]
	[InlineData("send --account 1 --to a@example.com --subject s --body", "--body")]
	[InlineData("send --account 1 --to a@example.com --subject s --body -y", "--body")]
	[InlineData("send --account 1 --to a@example.com --cc --subject s --body b", "--cc")]
	[InlineData("send --account 1 --to a@example.com --subject s --body-file --dry-run", "--body-file")]
	[InlineData("send --account 1 --to a@example.com --subject s --subject --body b", "--subject")]
	[InlineData("send --account 1 --eml", "--eml")]
	[InlineData("mail list --account 1 --folder", "--folder")]
	[InlineData("mail list --account 1 --limit --offset 5", "--limit")]
	[InlineData("search a --account", "--account")]
	[InlineData("receive --account", "--account")]
	[InlineData("newmail init --account -y", "--account")]
	[InlineData("newmail body --file", "--file")]
	[InlineData("newmail attach --remove", "--remove")]
	[InlineData("view create --account 1 --name --rule is_read=false", "--name")]
	[InlineData("view create --account 1 --name n --parent --rule is_read=false", "--parent")]
	[InlineData("attr set 5 --attr 1 --value", "--value")]
	[InlineData("attr edit 1 --name", "--name")]
	[InlineData("key export --out", "--out")]
	public void Check_WhenValueIsMissing_ReturnsReason(string commandLine, string option)
	{
		Check(commandLine).Should().Be($"{option} の値を指定してください。");
	}

	[Theory]
	[InlineData("send --account 1 --to a@example.com --subject true --body true")]
	[InlineData("attr set 5 --attr 1 --value true")]
	[InlineData("newmail body --text")]
	[InlineData("newmail body --html --text")]
	public void Check_WhenTrueIsWritten_OrTextComesFromStandardInput_ReturnsNull(string commandLine)
	{
		Check(commandLine).Should().BeNull();
	}

	[Fact]
	public void Check_WhenValueIsEmptyString_ReturnsNull()
	{
		string[] tokens = ["attr", "set", "5", "--attr", "1", "--value", ""];
		var withoutValue = new List<string>();

		CommandOptions.Check(Program.BuildDataRequest(tokens[0], tokens, withoutValue), withoutValue).Should().BeNull();
	}

	[Fact]
	public void Check_WhenOptionIsUnknown_ListsSupportedOptions()
	{
		Check("send newmail --dryrun").Should().Contain("send newmail").And.Contain("--dry-run");
	}

	private static string? Check(string commandLine)
	{
		var tokens = commandLine.Split(' ');
		var withoutValue = new List<string>();
		return CommandOptions.Check(Program.BuildDataRequest(tokens[0], tokens, withoutValue), withoutValue);
	}
}
