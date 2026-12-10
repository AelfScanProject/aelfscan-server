using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AElfScanServer.Common.Constant;
using AElfScanServer.Common.Options;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AElfScanServer.HttpApi.Hubs.Push;

/// <summary>Owns local subscriptions and at most one running or stopping publisher per key.</summary>
public sealed class ExplorePushService : IHostedService, IDisposable
{
    public const string MeterName = "AElfScanServer.ExplorePush";
    private readonly object _sync = new();
    private readonly Dictionary<string, Connection> _connections = new(StringComparer.Ordinal);
    private readonly Dictionary<ExplorePushKey, PushTask> _tasks = new();
    private readonly HashSet<string> _chains;
    private readonly ExplorePushKey[] _metricKeys;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IHubContext<ExploreHub> _hub;
    private readonly ILogger<ExplorePushService> _logger;
    private readonly double _intervalSeconds;
    private readonly double _chartIntervalSeconds;
    private readonly double _maxRetryDelaySeconds;
    private readonly Meter _meter = new(MeterName);
    private readonly Counter<long> _failures;
    private readonly Histogram<double> _duration;
    private bool _stopping;
    private int _disposed;

    public ExplorePushService(IServiceScopeFactory scopeFactory, IHubContext<ExploreHub> hub,
        IOptionsMonitor<GlobalOptions> globalOptions, IOptions<ExplorePushOptions> options,
        ILogger<ExplorePushService> logger)
    {
        options.Value.Validate();
        _scopeFactory = scopeFactory;
        _hub = hub;
        _logger = logger;
        _intervalSeconds = options.Value.IntervalSeconds;
        _chartIntervalSeconds = options.Value.ChartIntervalSeconds;
        _maxRetryDelaySeconds = options.Value.MaxRetryDelaySeconds;
        _chains = new HashSet<string>(globalOptions.CurrentValue.ChainIds ?? new List<string>(), StringComparer.Ordinal)
        {
            CommonConstant.MainChainId
        };
        if (!string.IsNullOrWhiteSpace(globalOptions.CurrentValue.SideChainId))
            _chains.Add(globalOptions.CurrentValue.SideChainId);
        _chains.RemoveWhere(string.IsNullOrWhiteSpace);
        _metricKeys = _chains.SelectMany(chain => new[]
        {
            new ExplorePushKey(ExplorePushTopic.Overview, chain),
            new ExplorePushKey(ExplorePushTopic.BpProduce, chain),
            new ExplorePushKey(ExplorePushTopic.TransactionChart, chain)
        }).Concat(new[]
        {
            new ExplorePushKey(ExplorePushTopic.Overview, ""),
            new ExplorePushKey(ExplorePushTopic.MergeBlocks, ""),
            new ExplorePushKey(ExplorePushTopic.TransactionChart, "")
        }).ToArray();
        _meter.CreateObservableGauge("explore.push.active_tasks", () => Observe(false));
        _meter.CreateObservableGauge("explore.push.subscriptions", () => Observe(true));
        _failures = _meter.CreateCounter<long>("explore.push.failures");
        _duration = _meter.CreateHistogram<double>("explore.push.duration", "s");
    }

    public int ActiveTaskCount { get { lock (_sync) return _tasks.Count; } }
    public int SubscriptionCount { get { lock (_sync) return _tasks.Values.Sum(x => x.Subscribers.Count); } }

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public void Connect(string connectionId)
    {
        ValidateConnectionId(connectionId);
        lock (_sync)
        {
            if (_stopping) throw new OperationCanceledException("Push service is stopping.");
            if (!_connections.ContainsKey(connectionId)) _connections.Add(connectionId, new Connection(connectionId));
        }
    }

    public void Disconnect(string connectionId)
    {
        ValidateConnectionId(connectionId);
        lock (_sync)
        {
            if (_connections.TryGetValue(connectionId, out var connection)) CloseConnection(connection);
        }
    }

    public Task SubscribeAsync(string connectionId, ExplorePushTopic topic, string? chainId,
        CancellationToken cancellationToken)
    {
        var key = CreateKey(topic, chainId);
        return WithConnectionAsync(connectionId, async connection =>
        {
            bool existing;
            lock (_sync) existing = connection.Keys.Contains(key);
            try
            {
                object data;
                await using (var scope = _scopeFactory.CreateAsyncScope())
                {
                    var publisher = scope.ServiceProvider.GetRequiredService<IExplorePushPublisher>();
                    data = await publisher.ReadAsync(key, cancellationToken);
                }
                CheckConnected(connection, cancellationToken);
                await _hub.Groups.AddToGroupAsync(connectionId, key.GroupName, cancellationToken);
                CheckConnected(connection, cancellationToken);
                await _hub.Clients.Client(connectionId).SendAsync(key.EventName, data, cancellationToken);
                lock (_sync)
                {
                    CheckConnected(connection, cancellationToken);
                    if (!connection.Keys.Add(key)) return;
                    if (_tasks.TryGetValue(key, out var running)) running.Subscribers.Add(connectionId);
                    else StartPush(key, new HashSet<string>(StringComparer.Ordinal) { connectionId });
                }
            }
            catch
            {
                // A failed duplicate request must not undo the connection's existing subscription.
                if (!existing)
                {
                    try { await _hub.Groups.RemoveFromGroupAsync(connectionId, key.GroupName); }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Explore push group cleanup failed. Topic={Topic} Chain={Chain} TraceId={TraceId}",
                            key.Topic, key.ChainId, Activity.Current?.TraceId.ToString() ?? Guid.NewGuid().ToString("N"));
                    }
                }
                throw;
            }
        }, cancellationToken);
    }

    public Task UnsubscribeAsync(string connectionId, ExplorePushTopic topic, string? chainId,
        CancellationToken cancellationToken)
    {
        var key = CreateKey(topic, chainId);
        return WithConnectionAsync(connectionId, async connection =>
        {
            await _hub.Groups.RemoveFromGroupAsync(connectionId, key.GroupName, cancellationToken);
            lock (_sync) RemoveSubscription(connection, key);
        }, cancellationToken);
    }

    private ExplorePushKey CreateKey(ExplorePushTopic topic, string? chainId)
    {
        if (!Enum.IsDefined(topic)) throw new HubException("Unsupported push topic.");
        chainId ??= "";
        if ((chainId.Length == 0 && topic == ExplorePushTopic.BpProduce) ||
            (chainId.Length > 0 && !_chains.Contains(chainId)))
            throw new HubException("Unsupported chain.");
        return new ExplorePushKey(topic, topic == ExplorePushTopic.MergeBlocks ? "" : chainId);
    }

    private async Task WithConnectionAsync(string id, Func<Connection, Task> action, CancellationToken cancellationToken)
    {
        ValidateConnectionId(id);
        Connection connection;
        lock (_sync)
        {
            if (!_connections.TryGetValue(id, out connection!) || !connection.Connected || _stopping)
                throw new OperationCanceledException("Connection is closed.");
            connection.Operations++;
        }
        var acquired = false;
        try
        {
            await connection.Gate.WaitAsync(cancellationToken);
            acquired = true;
            CheckConnected(connection, cancellationToken);
            await action(connection);
        }
        finally
        {
            if (acquired) connection.Gate.Release();
            lock (_sync)
            {
                connection.Operations--;
                RemoveClosedConnection(connection);
            }
        }
    }

    private void CheckConnected(Connection connection, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_sync)
        {
            if (!connection.Connected || _stopping) throw new OperationCanceledException("Connection is closed.");
        }
    }

    // All state transitions below run under _sync; no user I/O or cancellation callbacks run under it.
    private void StartPush(ExplorePushKey key, HashSet<string> subscribers)
    {
        var push = new PushTask(key, subscribers);
        _tasks.Add(key, push);
        push.Completion = Task.Run(() => RunPushAsync(push));
    }

    private void RemoveSubscription(Connection connection, ExplorePushKey key)
    {
        if (!connection.Keys.Remove(key) || !_tasks.TryGetValue(key, out var push)) return;
        push.Subscribers.Remove(connection.Id);
        if (push.Subscribers.Count == 0) push.Cancel();
    }

    private void CloseConnection(Connection connection)
    {
        connection.Connected = false;
        foreach (var key in connection.Keys.ToArray()) RemoveSubscription(connection, key);
        RemoveClosedConnection(connection);
    }

    private void RemoveClosedConnection(Connection connection)
    {
        if (connection.Connected || connection.Operations != 0) return;
        if (!_connections.Remove(connection.Id)) return;
        connection.Gate.Dispose();
        connection.Drained.TrySetResult();
    }

    private async Task RunPushAsync(PushTask push)
    {
        var interval = push.Key.Topic == ExplorePushTopic.TransactionChart ? _chartIntervalSeconds : _intervalSeconds;
        var delay = interval;
        var failures = 0;
        try
        {
            while (!push.Stop.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(delay), push.Stop.Token);
                using var activity = new Activity("ExplorePush.Publish").SetIdFormat(ActivityIdFormat.W3C).Start();
                var started = Stopwatch.GetTimestamp();
                try
                {
                    await using var scope = _scopeFactory.CreateAsyncScope();
                    // Await the actual provider operation. Abandoning it with WaitAsync would allow overlap.
                    await scope.ServiceProvider.GetRequiredService<IExplorePushPublisher>()
                        .PublishAsync(push.Key, push.Stop.Token);
                    failures = 0;
                    delay = interval;
                }
                catch (OperationCanceledException) when (push.Stop.IsCancellationRequested) { break; }
                catch (Exception ex)
                {
                    failures = Math.Min(failures + 1, 20);
                    delay = Math.Min(_maxRetryDelaySeconds, interval * Math.Pow(2, failures));
                    _failures.Add(1, Tags(push.Key));
                    _logger.LogWarning(ex, "Explore push failed; retry in {DelaySeconds}s. Topic={Topic} Chain={Chain} TraceId={TraceId}",
                        delay, push.Key.Topic, push.Key.ChainId, activity.TraceId);
                }
                finally { _duration.Record(Stopwatch.GetElapsedTime(started).TotalSeconds, Tags(push.Key)); }
            }
        }
        catch (OperationCanceledException) when (push.Stop.IsCancellationRequested) { }
        finally
        {
            Task cancellation;
            lock (_sync)
            {
                push.Cancel();
                cancellation = push.Cancellation;
            }
            try { await cancellation; }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Explore push cancellation callback failed. Topic={Topic} Chain={Chain} TraceId={TraceId}",
                    push.Key.Topic, push.Key.ChainId, Guid.NewGuid().ToString("N"));
            }
            lock (_sync)
            {
                if (_tasks.TryGetValue(push.Key, out var owner) && ReferenceEquals(owner, push))
                {
                    _tasks.Remove(push.Key);
                    // Re-subscriptions received while stopping are transferred only after the old publisher exited.
                    if (!_stopping && push.Subscribers.Count > 0) StartPush(push.Key, push.Subscribers);
                }
            }
            push.Stop.Dispose();
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        var pending = BeginStop();
        try { await Task.WhenAll(pending).WaitAsync(cancellationToken); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning("Explore push shutdown timed out waiting for existing provider calls. ActiveTasks={ActiveTasks} TraceId={TraceId}",
                ActiveTaskCount, Guid.NewGuid().ToString("N"));
            throw;
        }
    }

    private Task[] BeginStop()
    {
        lock (_sync)
        {
            _stopping = true;
            var connections = _connections.Values.ToArray();
            foreach (var connection in connections) CloseConnection(connection);
            foreach (var push in _tasks.Values) push.Cancel();
            return _tasks.Values.Select(x => x.Completion).Concat(connections.Select(x => x.Drained.Task)).ToArray();
        }
    }

    private Measurement<int>[] Observe(bool subscriptions)
    {
        lock (_sync)
            return _metricKeys.Select(key => new Measurement<int>(
                _tasks.TryGetValue(key, out var task) ? subscriptions ? task.Subscribers.Count : 1 : 0, Tags(key))).ToArray();
    }

    private static TagList Tags(ExplorePushKey key) => new()
    {
        { "topic", key.Topic.ToString() }, { "chain", key.ChainId.Length == 0 ? "merged" : key.ChainId }
    };

    private static void ValidateConnectionId(string id)
    {
        if (string.IsNullOrWhiteSpace(id) || id.Length > 128) throw new ArgumentException("Invalid connection ID.", nameof(id));
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        BeginStop();
        _meter.Dispose();
    }

    private sealed class Connection(string id)
    {
        public string Id { get; } = id;
        public bool Connected { get; set; } = true;
        public int Operations { get; set; }
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public HashSet<ExplorePushKey> Keys { get; } = new();
        public TaskCompletionSource Drained { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class PushTask(ExplorePushKey key, HashSet<string> subscribers)
    {
        public ExplorePushKey Key { get; } = key;
        public HashSet<string> Subscribers { get; } = subscribers;
        public CancellationTokenSource Stop { get; } = new();
        public Task Completion { get; set; } = Task.CompletedTask;
        public Task Cancellation { get; private set; } = Task.CompletedTask;
        public void Cancel()
        {
            if (!Stop.IsCancellationRequested) Cancellation = Stop.CancelAsync();
        }
    }
}
