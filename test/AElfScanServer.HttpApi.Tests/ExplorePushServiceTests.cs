using AElfScanServer.Common.Options;
using AElfScanServer.HttpApi.Hubs;
using AElfScanServer.HttpApi.Hubs.Push;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;
using System.Diagnostics.Metrics;

namespace AElfScanServer.HttpApi.Tests;

public class ExplorePushServiceTests
{
    [Fact]
    public async Task Failed_scope_disposal_cannot_leave_a_registered_subscription()
    {
        await using var fixture = new Fixture(configure: services =>
            services.AddTransient<IExplorePushPublisher, FailingDisposePublisher>());
        fixture.Service.Connect("one");
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            fixture.Service.SubscribeAsync("one", ExplorePushTopic.Overview, "", default));
        Assert.Equal(0, fixture.Service.SubscriptionCount);
        Assert.Equal(0, fixture.Service.ActiveTaskCount);
        fixture.Groups.Verify(x => x.AddToGroupAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    private sealed class FailingDisposePublisher : IExplorePushPublisher, IAsyncDisposable
    {
        public Task<object> ReadAsync(ExplorePushKey key, CancellationToken token) => Task.FromResult(new object());
        public Task<AElfScanServer.HttpApi.Dtos.BlocksResponseDto> ReadLatestBlocksAsync(CancellationToken token) => throw new NotSupportedException();
        public Task PublishAsync(ExplorePushKey key, CancellationToken token) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.FromException(new InvalidOperationException("scope disposal failed"));
    }

    [Fact]
    public async Task Replacement_keeps_only_subscribers_remaining_during_cancellation()
    {
        await using var fixture = new Fixture(intervalSeconds: 0.01);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var restarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        fixture.Publisher.Setup(x => x.PublishAsync(It.IsAny<ExplorePushKey>(), It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                if (Interlocked.Increment(ref calls) == 1) { entered.SetResult(); await release.Task; }
                else restarted.TrySetResult();
            });
        fixture.Service.Connect("one");
        fixture.Service.Connect("two");
        await fixture.Service.SubscribeAsync("one", ExplorePushTopic.Overview, "", default);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await fixture.Service.UnsubscribeAsync("one", ExplorePushTopic.Overview, "", default);
        await fixture.Service.SubscribeAsync("two", ExplorePushTopic.Overview, "", default);
        await fixture.Service.SubscribeAsync("one", ExplorePushTopic.Overview, "", default);
        fixture.Service.Disconnect("two");
        release.SetResult();
        await restarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, fixture.Service.SubscriptionCount);
        Assert.Equal(1, fixture.Service.ActiveTaskCount);
    }

    [Fact]
    public async Task Replacement_waits_for_async_cancellation_callbacks()
    {
        await using var fixture = new Fixture(intervalSeconds: 0.01);
        using var releaseCallback = new ManualResetEventSlim();
        var publishing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelling = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releasePublish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var restarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var callbackFinished = false;
        fixture.Publisher.Setup(x => x.PublishAsync(It.IsAny<ExplorePushKey>(), It.IsAny<CancellationToken>()))
            .Returns<ExplorePushKey, CancellationToken>(async (_, token) =>
            {
                if (Interlocked.Increment(ref calls) == 1)
                {
                    token.Register(() =>
                    {
                        cancelling.SetResult();
                        releaseCallback.Wait(TimeSpan.FromSeconds(5));
                        Volatile.Write(ref callbackFinished, true);
                    });
                    publishing.SetResult();
                    await releasePublish.Task;
                }
                else restarted.TrySetResult(Volatile.Read(ref callbackFinished));
            });
        fixture.Service.Connect("one");
        await fixture.Service.SubscribeAsync("one", ExplorePushTopic.Overview, "", default);
        await publishing.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            await fixture.Service.UnsubscribeAsync("one", ExplorePushTopic.Overview, "", default);
            await cancelling.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await fixture.Service.SubscribeAsync("one", ExplorePushTopic.Overview, "", default);
            releasePublish.SetResult();
            Assert.Equal(1, fixture.Service.ActiveTaskCount);
        }
        finally { releasePublish.TrySetResult(); releaseCallback.Set(); }
        Assert.True(await restarted.Task.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task Metrics_report_zero_after_the_last_subscriber_leaves()
    {
        await using var fixture = new Fixture();
        using var listener = new MeterListener();
        var last = new Dictionary<string, int>();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Meter.Name == "AElfScanServer.ExplorePush") meterListener.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<int>((instrument, value, tags, _) =>
        {
            if (tags.ToArray().Any(x => x.Key == "topic" && Equals(x.Value, "Overview")) &&
                tags.ToArray().Any(x => x.Key == "chain" && Equals(x.Value, "merged")))
                last[instrument.Name] = value;
        });
        listener.Start();
        fixture.Service.Connect("one");
        await fixture.Service.SubscribeAsync("one", ExplorePushTopic.Overview, "", default);
        listener.RecordObservableInstruments();
        Assert.Equal(1, last["explore.push.active_tasks"]);
        Assert.Equal(1, last["explore.push.subscriptions"]);
        await fixture.Service.StopAsync(default);
        listener.RecordObservableInstruments();
        Assert.Equal(0, last["explore.push.active_tasks"]);
        Assert.Equal(0, last["explore.push.subscriptions"]);
    }

    [Theory]
    [InlineData(ExplorePushTopic.Overview, "invalid")]
    [InlineData(ExplorePushTopic.BpProduce, "")]
    [InlineData((ExplorePushTopic)99, "AELF")]
    public async Task Unsupported_keys_cannot_create_work(ExplorePushTopic topic, string chain)
    {
        await using var fixture = new Fixture();
        fixture.Service.Connect("one");
        await Assert.ThrowsAsync<HubException>(() => fixture.Service.SubscribeAsync("one", topic, chain, default));
        Assert.Equal(0, fixture.Service.ActiveTaskCount);
        fixture.Publisher.Verify(x => x.ReadAsync(It.IsAny<ExplorePushKey>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Disconnect_removes_multiple_keys_and_duplicate_cleanup_is_safe()
    {
        await using var fixture = new Fixture();
        fixture.Service.Connect("one");
        foreach (var topic in Enum.GetValues<ExplorePushTopic>())
            await fixture.Service.SubscribeAsync("one", topic, "AELF", default);
        Assert.Equal(4, fixture.Service.SubscriptionCount);
        fixture.Service.Disconnect("one");
        fixture.Service.Disconnect("one");
        await fixture.Service.StopAsync(default);
        Assert.Equal(0, fixture.Service.SubscriptionCount);
        Assert.Equal(0, fixture.Service.ActiveTaskCount);
    }

    [Fact]
    public async Task Join_failure_and_failed_duplicate_send_do_not_change_existing_ownership()
    {
        await using var fixture = new Fixture();
        fixture.Service.Connect("one");
        fixture.Groups.Setup(x => x.AddToGroupAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("group failed"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Service.SubscribeAsync("one", ExplorePushTopic.Overview, "", default));
        Assert.Equal(0, fixture.Service.SubscriptionCount);
        fixture.Groups.Setup(x => x.AddToGroupAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        await fixture.Service.SubscribeAsync("one", ExplorePushTopic.Overview, "", default);
        fixture.Client.Setup(x => x.SendCoreAsync(It.IsAny<string>(), It.IsAny<object?[]>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("duplicate failed"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Service.SubscribeAsync("one", ExplorePushTopic.Overview, "", default));
        Assert.Equal(1, fixture.Service.SubscriptionCount);
        Assert.Equal(1, fixture.Service.ActiveTaskCount);
    }

    [Fact]
    public async Task Publish_failure_retries_in_the_same_owner_and_cancellation_stops_backoff()
    {
        await using var fixture = new Fixture(intervalSeconds: 0.01);
        var retried = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        fixture.Publisher.Setup(x => x.PublishAsync(It.IsAny<ExplorePushKey>(), It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                if (Interlocked.Increment(ref calls) == 2) retried.TrySetResult();
                return Task.FromException(new InvalidOperationException("upstream failed"));
            });
        fixture.Service.Connect("one");
        await fixture.Service.SubscribeAsync("one", ExplorePushTopic.Overview, "", default);
        await retried.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, fixture.Service.ActiveTaskCount);
        await fixture.Service.StopAsync(default);
        Assert.Equal(0, fixture.Service.ActiveTaskCount);
    }

    [Theory]
    [InlineData(ExplorePushTopic.Overview)]
    [InlineData(ExplorePushTopic.BpProduce)]
    [InlineData(ExplorePushTopic.MergeBlocks)]
    [InlineData(ExplorePushTopic.TransactionChart)]
    public async Task Duplicate_and_shared_subscriptions_have_one_owner(ExplorePushTopic topic)
    {
        await using var fixture = new Fixture();
        fixture.Service.Connect("one");
        fixture.Service.Connect("two");
        await Task.WhenAll(
            fixture.Service.SubscribeAsync("one", topic, "AELF", default),
            fixture.Service.SubscribeAsync("one", topic, "AELF", default),
            fixture.Service.SubscribeAsync("two", topic, "AELF", default));

        Assert.Equal(1, fixture.Service.ActiveTaskCount);
        Assert.Equal(2, fixture.Service.SubscriptionCount);
        await fixture.Service.UnsubscribeAsync("one", topic, "AELF", default);
        Assert.Equal(1, fixture.Service.SubscriptionCount);
        Assert.Equal(1, fixture.Service.ActiveTaskCount);
        await fixture.Service.UnsubscribeAsync("two", topic, "AELF", default);
        await fixture.Service.StopAsync(default);
        Assert.Equal(0, fixture.Service.ActiveTaskCount);
        Assert.Equal(0, fixture.Service.SubscriptionCount);
    }

    [Fact]
    public async Task Disconnect_cleans_all_topics_and_cannot_be_undone_by_a_slow_snapshot()
    {
        await using var fixture = new Fixture();
        fixture.Service.Connect("one");
        await fixture.Service.SubscribeAsync("one", ExplorePushTopic.Overview, "", default);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Publisher.Setup(x => x.ReadAsync(It.IsAny<ExplorePushKey>(), It.IsAny<CancellationToken>()))
            .Returns(async () => { entered.SetResult(); await release.Task; return new object(); });
        var pending = fixture.Service.SubscribeAsync("one", ExplorePushTopic.TransactionChart, "", default);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        fixture.Service.Disconnect("one");
        release.SetResult();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        await fixture.Service.StopAsync(default);
        Assert.Equal(0, fixture.Service.ActiveTaskCount);
        Assert.Equal(0, fixture.Service.SubscriptionCount);
    }

    [Fact]
    public async Task Replacement_waits_for_actual_inflight_publish_to_finish()
    {
        await using var fixture = new Fixture(intervalSeconds: 0.01);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var replacement = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var concurrent = 0;
        var maximum = 0;
        fixture.Publisher.Setup(x => x.PublishAsync(It.IsAny<ExplorePushKey>(), It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                var active = Interlocked.Increment(ref concurrent);
                maximum = Math.Max(maximum, active);
                if (Interlocked.Increment(ref calls) == 1)
                {
                    entered.SetResult();
                    await release.Task; // Deliberately model an existing provider without cancellation support.
                }
                else replacement.TrySetResult();
                Interlocked.Decrement(ref concurrent);
            });
        fixture.Service.Connect("one");
        await fixture.Service.SubscribeAsync("one", ExplorePushTopic.Overview, "", default);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await fixture.Service.UnsubscribeAsync("one", ExplorePushTopic.Overview, "", default);
        await fixture.Service.SubscribeAsync("one", ExplorePushTopic.Overview, "", default);
        Assert.Equal(1, fixture.Service.ActiveTaskCount);
        Assert.Equal(1, Volatile.Read(ref calls));
        release.SetResult();
        await replacement.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await fixture.Service.StopAsync(default);
        Assert.Equal(1, maximum);
        Assert.Equal(0, concurrent);
    }

    [Fact]
    public async Task Failed_first_send_does_not_leave_a_subscription()
    {
        await using var fixture = new Fixture();
        fixture.Client.Setup(x => x.SendCoreAsync(It.IsAny<string>(), It.IsAny<object?[]>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("send failed"));
        fixture.Service.Connect("one");
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            fixture.Service.SubscribeAsync("one", ExplorePushTopic.Overview, "", default));
        Assert.Equal(0, fixture.Service.ActiveTaskCount);
        Assert.Equal(0, fixture.Service.SubscriptionCount);
        fixture.Groups.Verify(x => x.RemoveFromGroupAsync("one", "_block_overview", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Shutdown_rejects_new_work_and_waits_for_inflight_work()
    {
        await using var fixture = new Fixture(intervalSeconds: 0.01);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Publisher.Setup(x => x.PublishAsync(It.IsAny<ExplorePushKey>(), It.IsAny<CancellationToken>()))
            .Returns(async () => { entered.TrySetResult(); await release.Task; });
        fixture.Service.Connect("one");
        await fixture.Service.SubscribeAsync("one", ExplorePushTopic.Overview, "", default);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var stopping = fixture.Service.StopAsync(default);
        Assert.False(stopping.IsCompleted);
        Assert.Throws<OperationCanceledException>(() => fixture.Service.Connect("two"));
        release.SetResult();
        await stopping.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, fixture.Service.ActiveTaskCount);
    }

    internal sealed class Fixture : IAsyncDisposable
    {
        public Mock<IExplorePushPublisher> Publisher { get; } = new();
        public Mock<ISingleClientProxy> Client { get; } = new();
        public Mock<IGroupManager> Groups { get; } = new();
        public ExplorePushService Service { get; }
        private readonly ServiceProvider _provider;

        public Fixture(double intervalSeconds = 10, Action<IServiceCollection>? configure = null)
        {
            Publisher.Setup(x => x.ReadAsync(It.IsAny<ExplorePushKey>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new object());
            Publisher.Setup(x => x.PublishAsync(It.IsAny<ExplorePushKey>(), It.IsAny<CancellationToken>()))
                .Returns(Task.CompletedTask);
            Client.Setup(x => x.SendCoreAsync(It.IsAny<string>(), It.IsAny<object?[]>(), It.IsAny<CancellationToken>()))
                .Returns(Task.CompletedTask);
            Groups.Setup(x => x.AddToGroupAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .Returns(Task.CompletedTask);
            Groups.Setup(x => x.RemoveFromGroupAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .Returns(Task.CompletedTask);
            var clients = new Mock<IHubClients>();
            clients.Setup(x => x.Client(It.IsAny<string>())).Returns(Client.Object);
            var hub = new Mock<IHubContext<ExploreHub>>();
            hub.SetupGet(x => x.Clients).Returns(clients.Object);
            hub.SetupGet(x => x.Groups).Returns(Groups.Object);
            var services = new ServiceCollection().AddSingleton(Publisher.Object);
            configure?.Invoke(services);
            _provider = services.BuildServiceProvider();
            var global = new Mock<IOptionsMonitor<GlobalOptions>>();
            global.SetupGet(x => x.CurrentValue).Returns(new GlobalOptions
            {
                ChainIds = new() { "AELF", "tDVV" }, SideChainId = "tDVV"
            });
            Service = new ExplorePushService(_provider.GetRequiredService<IServiceScopeFactory>(), hub.Object,
                global.Object, Microsoft.Extensions.Options.Options.Create(new ExplorePushOptions
                {
                    IntervalSeconds = intervalSeconds, ChartIntervalSeconds = intervalSeconds,
                    MaxRetryDelaySeconds = 60
                }), NullLogger<ExplorePushService>.Instance);
        }

        public async ValueTask DisposeAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await Service.StopAsync(timeout.Token);
            Service.Dispose();
            await _provider.DisposeAsync();
        }
    }
}
