using System.Linq;
using Jellyfin.Plugin.Chromecast.Session;
using Xunit;

namespace Jellyfin.Plugin.Chromecast.Tests;

public class QueueBatchesTests
{
    private static int[] Sizes(int count, int size = 10) => Enumerable.Repeat(size, count).ToArray();

    [Theory]
    [InlineData(1, 0)]
    [InlineData(10, 0)]
    [InlineData(10, 9)]
    public void AQueueThatFitsIsOneMessage(int count, int startIndex)
    {
        Assert.Equal([(0, count)], QueueBatches.Split(Sizes(count), startIndex, 100));
    }

    [Fact]
    public void ALongQueueIsSplitInOrder()
    {
        Assert.Equal([(0, 10), (10, 10), (20, 5)], QueueBatches.Split(Sizes(25), 0, 100));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(9)]
    [InlineData(10)]
    [InlineData(500)]
    [InlineData(999)]
    public void TheFirstMessageHasTheItemToStartWithAndNothingAfterItIsLost(int startIndex)
    {
        var batches = QueueBatches.Split(Sizes(1000), startIndex, 100);

        Assert.InRange(startIndex, batches[0].Start, batches[0].Start + batches[0].Count - 1);
        Assert.All(batches, b => Assert.InRange(b.Count, 1, 10));
        Assert.Equal(1000, batches[^1].Start + batches[^1].Count);
        for (var i = 1; i < batches.Count; i++)
        {
            Assert.Equal(batches[i - 1].Start + batches[i - 1].Count, batches[i].Start);
        }
    }

    [Fact]
    public void StartingFarDownTheListKeepsItemsOnBothSides()
    {
        Assert.Equal((496, 10), QueueBatches.Split(Sizes(1000), 500, 100)[0]);
    }

    [Fact]
    public void AnItemOverTheLimitStillGetsAMessage()
    {
        Assert.Equal([(0, 1), (1, 1), (2, 1)], QueueBatches.Split([10, 200, 10], 0, 100));
    }
}
