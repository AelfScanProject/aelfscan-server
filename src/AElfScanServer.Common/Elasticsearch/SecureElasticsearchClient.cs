using System;
using System.Threading;
using AElf.EntityMapping.Elasticsearch;
using AElf.Indexing.Elasticsearch.Provider;
using Elasticsearch.Net;
using Microsoft.Extensions.Options;
using Nest;

namespace AElfScanServer.Common.Elasticsearch;

public sealed class SecureElasticsearchClient : IEsClientProvider, IElasticsearchClientProvider, IDisposable
{
    private readonly ConnectionSettings _settings;
    private readonly ElasticClient _client;
    private int _disposed;

    public SecureElasticsearchClient(IOptions<ScanElasticsearchOptions> options) : this(options, null) { }

    internal SecureElasticsearchClient(IOptions<ScanElasticsearchOptions> options, IConnection connection)
    {
        ArgumentNullException.ThrowIfNull(options);
        var settings = options.Value;
        _settings = new ConnectionSettings(new StaticConnectionPool(settings.Validate()), connection)
            .BasicAuthentication(settings.Username, settings.Password)
            .EnableApiVersioningHeader()
            .RequestTimeout(TimeSpan.FromSeconds(settings.RequestTimeoutSeconds))
            .MaxRetryTimeout(TimeSpan.FromSeconds(settings.MaxRetryTimeoutSeconds));
        // Use default NEST serialization and OS CA/hostname validation. Never bypass TLS validation.
        _client = new ElasticClient(_settings);
    }

    public ElasticClient GetClient() => _client;
    IElasticClient IElasticsearchClientProvider.GetClient() => _client;

    public void Dispose()
    {
        // DI aliases can dispose the same owner more than once.
        if (Interlocked.Exchange(ref _disposed, 1) == 0) ((IDisposable)_settings).Dispose();
    }
}
