using AElfScanServer.Common.Options;
using AElfScanServer.DataStrategy;
using AElfScanServer.HttpApi.Dtos;
using AElfScanServer.HttpApi.Hubs;
using AElfScanServer.HttpApi.Hubs.Push;
using AElfScanServer.HttpApi.Service;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Options;
using Moq;
using Volo.Abp.Caching;
using Xunit;

namespace AElfScanServer.HttpApi.Tests;

public class ExplorePushPublisherTests
{
    [Theory]
    [InlineData(ExplorePushTopic.Overview, "", "_block_overview", "ReceiveBlockchainOverview")]
    [InlineData(ExplorePushTopic.BpProduce, "AELF", "AELF_BpProduce", "ReceiveBpProduce")]
    [InlineData(ExplorePushTopic.MergeBlocks, "", "_merge_blockInfo", "ReceiveMergeBlockInfo")]
    [InlineData(ExplorePushTopic.TransactionChart, "", "_transactions_count_per_minute", "ReceiveTransactionDataChart")]
    public async Task Publisher_preserves_events_and_broadcasts_to_the_subscription_group(
        ExplorePushTopic topic, string chain, string group, string eventName)
    {
        var fixture = new PublisherFixture();
        await fixture.Publisher.PublishAsync(new ExplorePushKey(topic, chain), default);
        fixture.Clients.Verify(x => x.Group(group), Times.Once);
        fixture.Client.Verify(x => x.SendCoreAsync(eventName, It.IsAny<object?[]>(), It.IsAny<CancellationToken>()), Times.Once);
        fixture.Clients.Verify(x => x.Client(It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task Merged_chart_keeps_the_expected_fields_without_mutating_cached_data()
    {
        var fixture = new PublisherFixture();
        var result = Assert.IsType<TransactionPerMinuteResponseDto>(
            await fixture.Publisher.ReadAsync(new ExplorePushKey(ExplorePushTopic.TransactionChart, ""), default));
        Assert.Equal(2, result.All.Count);
        Assert.Equal(2, result.MainChain.Count);
        Assert.Equal(2, result.SideChain.Count);
        Assert.Equal(5, result.Owner.Count);
        Assert.Equal(5, fixture.Main.All.Count);
        Assert.Equal(5, fixture.Main.Owner.Count);
        var single = Assert.IsType<TransactionPerMinuteResponseDto>(
            await fixture.Publisher.ReadAsync(new ExplorePushKey(ExplorePushTopic.TransactionChart, "AELF"), default));
        Assert.Equal(2, single.All.Count);
        Assert.Equal(2, single.Owner.Count);
    }

    [Fact]
    public async Task Merge_payload_preserves_blocks_and_transactions()
    {
        var fixture = new PublisherFixture();
        var result = Assert.IsType<WebSocketMergeBlockInfoDto>(
            await fixture.Publisher.ReadAsync(new ExplorePushKey(ExplorePushTopic.MergeBlocks, ""), default));
        Assert.Same(fixture.Blocks, result.LatestBlocks);
        Assert.Same(fixture.Transactions, result.LatestTransactions);
    }

    [Fact]
    public async Task Cancelled_read_is_awaited_but_never_sent_to_clients()
    {
        var fixture = new PublisherFixture();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<HomeOverviewResponseDto>(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Overview.Setup(x => x.DisplayData(It.IsAny<string>())).Returns(() =>
        {
            entered.SetResult();
            return release.Task;
        });
        using var cancellation = new CancellationTokenSource();
        var publishing = fixture.Publisher.PublishAsync(new ExplorePushKey(ExplorePushTopic.Overview, ""), cancellation.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancellation.Cancel();
        Assert.False(publishing.IsCompleted);
        release.SetResult(new HomeOverviewResponseDto());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => publishing);
        fixture.Client.Verify(x => x.SendCoreAsync(It.IsAny<string>(), It.IsAny<object?[]>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    private sealed class PublisherFixture
    {
        public Mock<IDataStrategy<string, HomeOverviewResponseDto>> Overview { get; } = new();
        public Mock<IHubClients> Clients { get; } = new();
        public Mock<IClientProxy> Client { get; } = new();
        public TransactionPerMinuteResponseDto Main { get; } = new()
        {
            All = Enumerable.Range(0, 5).Select(i => new TransactionCountPerMinuteDto { Count = i }).ToList(),
            Owner = Enumerable.Range(0, 5).Select(i => new TransactionCountPerMinuteDto { Count = i }).ToList()
        };
        public BlocksResponseDto Blocks { get; } = new() { Blocks = new() { new BlockRespDto { BlockHeight = 123 } } };
        public TransactionsResponseDto Transactions { get; } = new() { Transactions = new() };
        public ExplorePushPublisher Publisher { get; }

        public PublisherFixture()
        {
            Overview.Setup(x => x.DisplayData(It.IsAny<string>())).ReturnsAsync(new HomeOverviewResponseDto());
            var bp = new Mock<IDataStrategy<string, BlockProduceInfoDto>>();
            bp.Setup(x => x.DisplayData(It.IsAny<string>())).ReturnsAsync(new BlockProduceInfoDto());
            var transactions = new Mock<IDataStrategy<string, TransactionsResponseDto>>();
            transactions.Setup(x => x.DisplayData("")).ReturnsAsync(Transactions);
            var home = new Mock<IHomePageService>();
            home.Setup(x => x.GetTransactionPerMinuteAsync(It.IsAny<string>())).ReturnsAsync(Main);
            var global = new Mock<IOptionsMonitor<GlobalOptions>>();
            global.SetupGet(x => x.CurrentValue).Returns(new GlobalOptions { SideChainId = "tDVV" });
            var cache = new Mock<IDistributedCache<BlocksResponseDto>>();
            cache.Setup(x => x.GetAsync("mergeBlocks", It.IsAny<bool?>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(Blocks);
            Client.Setup(x => x.SendCoreAsync(It.IsAny<string>(), It.IsAny<object?[]>(), It.IsAny<CancellationToken>()))
                .Returns(Task.CompletedTask);
            Clients.Setup(x => x.Group(It.IsAny<string>())).Returns(Client.Object);
            var hub = new Mock<IHubContext<ExploreHub>>();
            hub.SetupGet(x => x.Clients).Returns(Clients.Object);
            Publisher = new ExplorePushPublisher(Overview.Object, bp.Object, transactions.Object, home.Object, global.Object, cache.Object, hub.Object);
        }
    }
}
