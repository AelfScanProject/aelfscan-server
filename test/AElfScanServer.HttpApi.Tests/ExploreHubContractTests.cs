using AElfScanServer.HttpApi.Dtos;
using AElfScanServer.HttpApi.Hubs;
using Microsoft.AspNetCore.SignalR;
using Moq;
using Xunit;

namespace AElfScanServer.HttpApi.Tests;

public class ExploreHubContractTests
{
    [Fact]
    public async Task Legacy_cleanup_only_removes_the_callers_subscription()
    {
        await using var fixture = new ExplorePushServiceTests.Fixture();
        using var first = await ConnectAsync(fixture, "one");
        using var second = await ConnectAsync(fixture, "two");
#pragma warning disable CS0618 // Exercise backwards-compatible public entry points.
        await first.PushBlockOverViewAsync("");
        await second.PushBlockOverViewAsync("");
        await first.FinallyPushBlockOverViewAsync("");
#pragma warning restore CS0618
        Assert.Equal(1, fixture.Service.SubscriptionCount);
        Assert.Equal(1, fixture.Service.ActiveTaskCount);
        await second.OnDisconnectedAsync(null);
        await fixture.Service.StopAsync(default);
        Assert.Equal(0, fixture.Service.ActiveTaskCount);
    }

    [Fact]
    public async Task Merge_subscribe_and_unsubscribe_use_the_same_group_even_with_a_chain()
    {
        await using var fixture = new ExplorePushServiceTests.Fixture();
        using var hub = await ConnectAsync(fixture, "one");
        await hub.RequestMergeBlockInfo(new MergeBlockInfoReq { ChainId = "AELF" });
        await hub.UnsubscribeMergeBlockInfo(new CommonRequest { ChainId = "AELF" });
        fixture.Groups.Verify(x => x.AddToGroupAsync("one", "_merge_blockInfo", It.IsAny<CancellationToken>()), Times.Once);
        fixture.Groups.Verify(x => x.RemoveFromGroupAsync("one", "_merge_blockInfo", It.IsAny<CancellationToken>()), Times.Once);
        Assert.Equal(0, fixture.Service.SubscriptionCount);
    }

    [Fact]
    public async Task Null_requests_are_rejected_before_data_access()
    {
        await using var fixture = new ExplorePushServiceTests.Fixture();
        using var hub = await ConnectAsync(fixture, "one");
        await Assert.ThrowsAsync<HubException>(() => hub.RequestBlockchainOverview(null!));
        Assert.Equal(0, fixture.Service.ActiveTaskCount);
    }

    private static async Task<ExploreHub> ConnectAsync(ExplorePushServiceTests.Fixture fixture, string id)
    {
        var context = new Mock<HubCallerContext>();
        context.SetupGet(x => x.ConnectionId).Returns(id);
        var hub = new ExploreHub(fixture.Service, fixture.Publisher.Object) { Context = context.Object };
        await hub.OnConnectedAsync();
        return hub;
    }
}
