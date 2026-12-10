using AElfScanServer.Common.Options;
using AElfScanServer.HttpApi.Hubs.Push;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Moq;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using Xunit;

[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace AElfScanServer.HttpApi.Tests;

public class ExplorePushRegistrationTests
{
    [Fact]
    public async Task Hosted_service_is_the_same_owner_and_existing_metrics_provider_collects_it()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSignalR();
        services.AddOptions();
        services.Configure<GlobalOptions>(options => options.SideChainId = "tDVV");
        services.Configure<ExplorePushOptions>(options => options.IntervalSeconds = 0.01);
        var exporter = new RecordingExporter();
        services.AddOpenTelemetry().WithMetrics(metrics => metrics.AddReader(new BaseExportingMetricReader(exporter)));
        services.AddExplorePush();
        var publisher = new Mock<IExplorePushPublisher>();
        publisher.Setup(x => x.ReadAsync(It.IsAny<ExplorePushKey>(), It.IsAny<CancellationToken>())).ReturnsAsync(new object());
        var failure = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        publisher.Setup(x => x.PublishAsync(It.IsAny<ExplorePushKey>(), It.IsAny<CancellationToken>()))
            .Returns(() => { failure.TrySetResult(); return Task.FromException(new InvalidOperationException("test upstream")); });
        services.AddSingleton(publisher.Object);
        await using var provider = services.BuildServiceProvider();
        var owner = provider.GetRequiredService<ExplorePushService>();
        Assert.Contains(provider.GetServices<IHostedService>(), service => ReferenceEquals(service, owner));
        var metrics = provider.GetRequiredService<MeterProvider>();
        owner.Connect("one");
        await owner.SubscribeAsync("one", ExplorePushTopic.Overview, "", default);
        await failure.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await owner.StopAsync(default);
        Assert.True(metrics.ForceFlush());
        Assert.Equal(0, exporter.Last["explore.push.active_tasks"]);
        Assert.Equal(0, exporter.Last["explore.push.subscriptions"]);
        Assert.True(exporter.Last["explore.push.failures"] >= 1);
        Assert.True(exporter.Last.ContainsKey("explore.push.duration"));
    }

    [Theory]
    [InlineData(0, 60, 60)]
    [InlineData(2, -1, 60)]
    [InlineData(2, 60, 1)]
    [InlineData(2, 60, double.NaN)]
    [InlineData(2, 60, double.PositiveInfinity)]
    public void Invalid_intervals_fail_configuration(double interval, double chart, double maximum)
    {
        Assert.Throws<ArgumentException>(() => new ExplorePushOptions
        {
            IntervalSeconds = interval, ChartIntervalSeconds = chart, MaxRetryDelaySeconds = maximum
        }.Validate());
    }

    private sealed class RecordingExporter : BaseExporter<Metric>
    {
        public Dictionary<string, double> Last { get; } = new();

        public override ExportResult Export(in Batch<Metric> batch)
        {
            foreach (var metric in batch)
            {
                foreach (ref readonly var point in metric.GetMetricPoints())
                {
                    var overview = false;
                    var merged = false;
                    foreach (var tag in point.Tags)
                    {
                        overview |= tag.Key == "topic" && Equals(tag.Value, "Overview");
                        merged |= tag.Key == "chain" && Equals(tag.Value, "merged");
                    }
                    if (!overview || !merged) continue;
                    Last[metric.Name] = metric.MetricType switch
                    {
                        MetricType.LongGauge => point.GetGaugeLastValueLong(),
                        MetricType.LongSum => point.GetSumLong(),
                        MetricType.Histogram => point.GetHistogramCount(),
                        _ => throw new InvalidOperationException("Unexpected metric type")
                    };
                }
            }
            return ExportResult.Success;
        }
    }
}
