using AElfScanServer.DataStrategy;
using AElfScanServer.HttpApi.DataStrategy;
using AElfScanServer.HttpApi.Dtos;
using Microsoft.Extensions.DependencyInjection;
using OpenTelemetry.Metrics;

namespace AElfScanServer.HttpApi.Hubs.Push;

public static class ExplorePushRegistration
{
    public static IServiceCollection AddExplorePush(this IServiceCollection services)
    {
        services.AddTransient<IExplorePushPublisher, ExplorePushPublisher>();
        services.AddSingleton<IDataStrategy<string, HomeOverviewResponseDto>>(provider => provider.GetRequiredService<OverviewDataStrategy>());
        services.AddSingleton<IDataStrategy<string, BlockProduceInfoDto>>(provider => provider.GetRequiredService<CurrentBpProduceDataStrategy>());
        services.AddSingleton<IDataStrategy<string, TransactionsResponseDto>>(provider => provider.GetRequiredService<LatestTransactionDataStrategy>());
        services.AddSingleton<ExplorePushService>();
        services.AddHostedService(provider => provider.GetRequiredService<ExplorePushService>());
        services.AddOpenTelemetry().WithMetrics(metrics => metrics.AddMeter(ExplorePushService.MeterName));
        return services;
    }
}
