using System;

namespace AElfScanServer.HttpApi.Hubs.Push;

public class ExplorePushOptions
{
    public double IntervalSeconds { get; set; } = 2;
    public double ChartIntervalSeconds { get; set; } = 60;
    public double MaxRetryDelaySeconds { get; set; } = 60;

    public void Validate()
    {
        if (!double.IsFinite(IntervalSeconds) || IntervalSeconds <= 0 ||
            !double.IsFinite(ChartIntervalSeconds) || ChartIntervalSeconds <= 0 ||
            !double.IsFinite(MaxRetryDelaySeconds) || MaxRetryDelaySeconds > 3600 ||
            MaxRetryDelaySeconds < Math.Max(IntervalSeconds, ChartIntervalSeconds))
        {
            throw new ArgumentException("ExplorePush intervals must be positive and bounded by MaxRetryDelaySeconds (at most 3600).");
        }
    }
}
