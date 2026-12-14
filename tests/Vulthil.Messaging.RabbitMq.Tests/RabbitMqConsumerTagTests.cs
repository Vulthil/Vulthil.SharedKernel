using Vulthil.Messaging.RabbitMq.Topology;
using Vulthil.xUnit;

namespace Vulthil.Messaging.RabbitMq.Tests;

public sealed class RabbitMqConsumerTagTests : BaseUnitTestCase
{
    [Fact]
    public void CreatedTagCarriesTheFingerprint()
    {
        // Arrange
        const string fingerprint = "0123456789abcdef";

        // Act
        var tag = RabbitMqConsumerTag.Create(fingerprint);

        // Assert
        RabbitMqConsumerTag.GetFingerprint(tag).ShouldBe(fingerprint);
    }

    [Fact]
    public void CreatedTagsAreUnique()
    {
        // Act
        var tags = Enumerable.Range(0, 100).Select(_ => RabbitMqConsumerTag.Create("0123456789abcdef")).ToList();

        // Assert
        tags.Distinct(StringComparer.Ordinal).Count().ShouldBe(tags.Count);
    }

    [Theory]
    [InlineData("amq.ctag-6Hw3Xh1yYw3V0GfFDK0t1g")]
    [InlineData("vulthil")]
    [InlineData("vulthil.0123456789abcdef")]
    [InlineData("vulthil..0123456789abcdef")]
    [InlineData("vulthil.0123456789abcdef.")]
    [InlineData("vulthil.0123456789abcdef.tag.extra")]
    [InlineData("other.0123456789abcdef.tag")]
    public void TagThatTheBusDidNotCreateHasNoFingerprint(string consumerTag)
    {
        // Act
        var fingerprint = RabbitMqConsumerTag.GetFingerprint(consumerTag);

        // Assert
        fingerprint.ShouldBeNull();
    }
}
