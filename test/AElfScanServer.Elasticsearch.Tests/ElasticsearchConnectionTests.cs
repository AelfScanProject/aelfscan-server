using System.Text;
using AElf.EntityMapping.Elasticsearch;
using AElf.Indexing.Elasticsearch.Provider;
using AElfScanServer.Common.Elasticsearch;
using Elasticsearch.Net;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Nest;
using Volo.Abp;
using Volo.Abp.Autofac;
using Volo.Abp.Modularity;
using Xunit;

[assembly: CollectionBehavior(DisableTestParallelization = true)]
namespace AElfScanServer.Elasticsearch.Tests;

public class ElasticsearchConnectionTests
{
    internal static Dictionary<string, string?> Configuration(string key = "Elasticsearch:Uris") => new()
    {
        [$"{key}:0"] = "https://es.example:9200",
        ["Elasticsearch:Username"] = "test-user",
        ["Elasticsearch:Password"] = Guid.NewGuid().ToString("N")
    };

    [Theory]
    [InlineData("Elasticsearch:Uris")]
    [InlineData("Elasticsearch:Url")]
    [InlineData("ElasticUris:Uris")]
    [InlineData("ELASTICSEARCH:URIS")]
    public void All_configuration_aliases_resolve_both_providers_to_one_secure_client(string key)
    {
        using var app = CreateApplication(Configuration(key));
        var services = app.ServiceProvider;
        var client = services.GetRequiredService<IElasticClient>();
        Assert.Same(client, services.GetRequiredService<IElasticsearchClientProvider>().GetClient());
        Assert.Same(client, services.GetRequiredService<IEsClientProvider>().GetClient());
        Assert.Equal("https://es.example:9200/", Assert.Single(client.ConnectionSettings.ConnectionPool.Nodes).Uri.AbsoluteUri);
        Assert.Equal("test-user", client.ConnectionSettings.BasicAuthenticationCredentials.Username);
        Assert.True(client.ConnectionSettings.EnableApiVersioningHeader);
        Assert.Null(client.ConnectionSettings.ServerCertificateValidationCallback);
        Assert.Null(client.ConnectionSettings.CertificateFingerprint);
    }

    [Fact]
    public void Canonical_endpoints_replace_defaults_and_legacy_addresses()
    {
        var config = Configuration();
        config["Elasticsearch:Uris:1"] = "https://es-two.example:9200";
        config["Elasticsearch:Url:0"] = "http://localhost:9200";
        config["ElasticUris:Uris:0"] = "http://old.example:9200";
        using var app = CreateApplication(config);
        var endpoints = app.ServiceProvider.GetRequiredService<IElasticClient>().ConnectionSettings.ConnectionPool.Nodes;
        Assert.Equal(new[] { "es.example", "es-two.example" }.OrderBy(x => x), endpoints.Select(x => x.Uri.Host).OrderBy(x => x));
        var legacy = app.ServiceProvider.GetRequiredService<IOptions<AElf.Indexing.Elasticsearch.Options.EsEndpointOption>>().Value;
        var mapping = app.ServiceProvider.GetRequiredService<IOptions<AElf.EntityMapping.Elasticsearch.Options.ElasticsearchOptions>>().Value;
        Assert.Equal(legacy.Uris, mapping.Uris);
        Assert.Equal(2, mapping.Uris.Count);
    }

    [Fact]
    public void Environment_configuration_uses_the_same_binding_and_preserves_password()
    {
        var prefix = "SCAN_TEST_" + Guid.NewGuid().ToString("N") + "_";
        var password = " " + Guid.NewGuid().ToString("N") + " ";
        var values = new Dictionary<string, string>
        {
            [prefix + "ELASTICSEARCH__URIS__0"] = "https://env.example:9200",
            [prefix + "ELASTICSEARCH__USERNAME"] = "test-user",
            [prefix + "ELASTICSEARCH__PASSWORD"] = password
        };
        try
        {
            foreach (var pair in values) Environment.SetEnvironmentVariable(pair.Key, pair.Value);
            var configuration = new ConfigurationBuilder().AddEnvironmentVariables(prefix).Build();
            using var owner = new SecureElasticsearchClient(Options.Create(ScanElasticsearchOptions.Read(configuration)));
            Assert.Equal("env.example", Assert.Single(owner.GetClient().ConnectionSettings.ConnectionPool.Nodes).Uri.Host);
            Assert.Equal(password, new System.Net.NetworkCredential("", owner.GetClient().ConnectionSettings.BasicAuthenticationCredentials.Password).Password);
        }
        finally
        {
            foreach (var key in values.Keys) Environment.SetEnvironmentVariable(key, null);
        }
    }

    [Theory]
    [InlineData("http://es.example:9200")]
    [InlineData("ftp://es.example:9200")]
    [InlineData("not-an-endpoint")]
    [InlineData("https://user:secret@es.example:9200")]
    [InlineData("https://es.example:9200?secret=value")]
    [InlineData("https://es.example:9200#secret")]
    public void Unsafe_endpoints_fail_without_echoing_values(string endpoint)
    {
        var config = Configuration();
        config["Elasticsearch:Uris:0"] = endpoint;
        var error = Assert.Throws<OptionsValidationException>(() => CreateOwner(config));
        Assert.DoesNotContain(endpoint, error.Message);
        Assert.DoesNotContain(config["Elasticsearch:Password"]!, error.Message);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("test-user", null)]
    [InlineData(null, "dummy")]
    [InlineData(" ", "dummy")]
    [InlineData("test:user", "dummy")]
    [InlineData("test\nuser", "dummy")]
    [InlineData("test-user", " ")]
    public void Missing_or_invalid_credentials_are_rejected(string? username, string? password)
    {
        var config = Configuration();
        config["Elasticsearch:Username"] = username;
        config["Elasticsearch:Password"] = password;
        Assert.Throws<OptionsValidationException>(() => CreateOwner(config));
    }

    [Fact]
    public void Missing_or_explicitly_empty_nodes_never_fall_back_to_localhost()
    {
        var config = Configuration();
        config.Remove("Elasticsearch:Uris:0");
        Assert.Throws<OptionsValidationException>(() => CreateOwner(config));
        config["Elasticsearch:Uris"] = "";
        config["Elasticsearch:Url:0"] = "https://old.example:9200";
        Assert.Throws<OptionsValidationException>(() => CreateOwner(config));
    }

    [Fact]
    public void Explicit_empty_json_array_does_not_select_legacy_endpoint()
    {
        // Test the JSON provider by itself for endpoints; credentials come from deployment secrets.
        using var emptyJson = new MemoryStream(Encoding.UTF8.GetBytes("""
            {"Elasticsearch":{"Uris":[],"Url":["https://legacy.example:9200"]}}
            """));
        var credentials = Configuration();
        credentials.Remove("Elasticsearch:Uris:0");
        var options = ScanElasticsearchOptions.Read(new ConfigurationBuilder()
            .AddInMemoryCollection(credentials).AddJsonStream(emptyJson).Build());
        Assert.Throws<OptionsValidationException>(() => new SecureElasticsearchClient(Options.Create(options)));
    }

    [Theory]
    [InlineData(0, 60)]
    [InlineData(301, 301)]
    [InlineData(30, 29)]
    [InlineData(30, 301)]
    [InlineData(double.NaN, 60)]
    [InlineData(30, double.PositiveInfinity)]
    public void Invalid_timeout_budgets_fail_before_network_access(double request, double retry)
    {
        var options = ScanElasticsearchOptions.Read(new ConfigurationBuilder().AddInMemoryCollection(Configuration()).Build());
        options.RequestTimeoutSeconds = request;
        options.MaxRetryTimeoutSeconds = retry;
        Assert.Throws<OptionsValidationException>(() => new SecureElasticsearchClient(Options.Create(options)));
    }

    [Fact]
    public async Task Wire_requests_include_auth_and_compatibility_headers_and_dispose_transport()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(Configuration()).Build();
        var connection = new RecordingConnection();
        using (var owner = new SecureElasticsearchClient(Options.Create(ScanElasticsearchOptions.Read(config)), connection))
        {
            var response = await owner.GetClient().SearchAsync<object>(x => x.Index("test-index").Query(q => q.MatchAll()));
            Assert.True(response.IsValid);
            var request = Assert.Single(connection.Requests.Where(x => x.PathAndQuery.Contains("_search")));
            Assert.Contains("compatible-with=7", request.Accept.Replace(" ", ""));
            Assert.Contains("compatible-with=7", request.RequestMimeType.Replace(" ", ""));
            Assert.Equal("test-user", request.BasicAuthorizationCredentials.Username);
        }
        Assert.True(connection.Disposed);
    }

    internal static IAbpApplicationWithInternalServiceProvider CreateApplication(Dictionary<string, string?> values)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        var app = AbpApplicationFactory.Create<ConnectionTestModule>(options =>
        {
            options.UseAutofac();
            options.Services.ReplaceConfiguration(config);
        });
        app.CreateServiceProvider();
        return app;
    }

    private static SecureElasticsearchClient CreateOwner(Dictionary<string, string?> config) =>
        new(Options.Create(ScanElasticsearchOptions.Read(new ConfigurationBuilder().AddInMemoryCollection(config).Build())));

    private sealed class RecordingConnection : InMemoryConnection
    {
        public List<RequestData> Requests { get; } = new();
        public bool Disposed { get; private set; }
        public RecordingConnection() : base(Encoding.UTF8.GetBytes("{\"took\":1,\"timed_out\":false,\"_shards\":{\"total\":1,\"successful\":1,\"failed\":0},\"hits\":{\"total\":{\"value\":0,\"relation\":\"eq\"},\"hits\":[]}}")) { }
        public override Task<T> RequestAsync<T>(RequestData data, CancellationToken cancellationToken)
        {
            Requests.Add(data);
            return base.RequestAsync<T>(data, cancellationToken);
        }
        protected override void DisposeManagedResources() { Disposed = true; base.DisposeManagedResources(); }
    }
}

[DependsOn(typeof(ScanElasticsearchModule), typeof(AbpAutofacModule))]
public class ConnectionTestModule : AbpModule { }
