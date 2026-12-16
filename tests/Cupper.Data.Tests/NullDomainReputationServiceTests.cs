using Cupper.Mail.Constants;
using Cupper.Mail.Services;
using FluentAssertions;

namespace Cupper.Data.Tests
{
	/// <summary>
	/// NullDomainReputationService（OSS 単体構成のフェイルセーフ実装）のテスト。
	/// スキャナ未登録時は全ドメイン Unknown・更新は Unavailable を返すことを確認する。
	/// </summary>
	public class NullDomainReputationServiceTests
	{
		[Fact]
		public void IsAvailable_Always_ReturnsFalse()
		{
			var sut = new NullDomainReputationService();

			sut.IsAvailable.Should().BeFalse();
		}

		[Fact]
		public async Task EvaluateAsync_WithDomains_ReturnsAllUnknownWithZeroScore()
		{
			var sut = new NullDomainReputationService();

			var result = await sut.EvaluateAsync(new[] { "Example.com", "sub.test.jp" }, urls: null);

			result.Should().HaveCount(2);
			result.Keys.Should().BeEquivalentTo("example.com", "sub.test.jp");
			foreach (var policy in result.Values)
			{
				policy.Reputation.Should().Be(EnumDomainReputation.Unknown);
				policy.Score.Should().Be(0);
				policy.Allowed.Should().BeFalse();
			}
		}

		[Fact]
		public async Task EvaluateAsync_WithDuplicateAndEmptyDomains_DeduplicatesAndSkipsEmpty()
		{
			var sut = new NullDomainReputationService();

			var result = await sut.EvaluateAsync(new[] { "a.com", "A.COM", "", "  " }, urls: null);

			result.Should().HaveCount(1);
			result.Should().ContainKey("a.com");
		}

		[Fact]
		public async Task EvaluateAsync_WithUrls_IgnoresUrlsAndDoesNotThrow()
		{
			var sut = new NullDomainReputationService();

			var result = await sut.EvaluateAsync(
				new[] { "a.com" }, new[] { "https://a.com/mal.exe" });

			result.Should().HaveCount(1);
			result["a.com"].Reputation.Should().Be(EnumDomainReputation.Unknown);
		}

		[Fact]
		public async Task UpdateAsync_Always_ReturnsUnavailableWithGuidanceMessage()
		{
			var sut = new NullDomainReputationService();

			var result = await sut.UpdateAsync();

			result.Status.Should().Be(EnumReputationUpdateStatus.Unavailable);
			result.Message.Should().NotBeNullOrEmpty();
			result.DbVersion.Should().BeNull();
		}
	}
}
