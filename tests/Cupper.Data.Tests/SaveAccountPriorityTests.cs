using Cupper.Core.Tasks;
using Cupper.Mail.Models;
using Cupper.Mail.Services.Commands.Db;
using FluentAssertions;
using Xunit;

namespace Cupper.Data.Tests
{
	/// <summary>
	/// 設定画面の「保存」（アカウント保存）は、受信メールの大量保存より先に DB writer で処理されること。
	/// 通常優先だと受信の後ろに数十分並び、保存ボタンが無反応に見える不具合になる。
	/// </summary>
	public class SaveAccountPriorityTests
	{
		[Fact]
		public void SaveAccountUnit_IsHighPriority()
		{
			var cmd = new SaveAccountUnitCommand(new AccountDTO(), null, null!, null!, null!);

			cmd.Priority.Should().Be(CommandPriority.High);
		}
	}
}
