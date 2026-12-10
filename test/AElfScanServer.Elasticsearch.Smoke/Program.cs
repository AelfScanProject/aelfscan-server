using System.Security.Authentication;
using AElf.EntityMapping.Elasticsearch;
using AElf.EntityMapping.Elasticsearch.Repositories;
using AElf.EntityMapping.Repositories;
using AElf.Indexing.Elasticsearch;
using AElf.Indexing.Elasticsearch.Options;
using AElf.Indexing.Elasticsearch.Provider;
using AElfScanServer.Common.Dtos.Indexer;
using AElfScanServer.Common.Elasticsearch;
using AElfScanServer.Common.Enums;
using AElfScanServer.HttpApi.Dtos;
using AElfScanServer.Worker;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Nest;
using Volo.Abp;
using Volo.Abp.Autofac;
using Volo.Abp.Modularity;

// The executable only targets the disposable network created by scripts/es8/run.py.
var mode = args.SingleOrDefault();
if (mode is not ("crud" or "tls-untrusted" or "tls-hostname")) throw new ArgumentException("Unknown test mode.");
var password = File.ReadAllText("/run/scan-secrets/app-password");
var stage = "connect";
var passed = 0;
try
{
    if (mode != "crud")
    {
        if (mode == "tls-hostname")
        {
            using var matching = Owner(password);
            Valid(await matching.GetClient().RootNodeInfoAsync());
        }
        using var invalid = Owner(password, mode == "tls-hostname" ? "https://wrong-scan-es:9200" : "https://scan-es:9200");
        var result = await invalid.GetClient().RootNodeInfoAsync();
        Check(!result.IsValid && AuthenticationFailure(result.OriginalException), mode);
        return 0;
    }

    var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
    {
        ["Elasticsearch:Uris:0"] = "https://scan-es:9200",
        ["Elasticsearch:Username"] = "scan-app",
        ["Elasticsearch:Password"] = password,
        ["Elasticsearch:Refresh"] = "True",
        ["AElfEntityMapping:CollectionPrefix"] = "scan-smoke",
        ["AELFIndexer:ChainIds:0"] = "AELF",
        ["AELFIndexer:ChainIds:1"] = "tDVV",
        ["BlockChain:TransactionListMaxCount"] = "123456",
        ["BlockChain:ContractNames:AELF:synthetic-address"] = "Synthetic Contract"
    }).Build();
    using var app = AbpApplicationFactory.Create<SmokeModule>(options =>
    {
        options.UseAutofac();
        options.Services.ReplaceConfiguration(configuration);
    });
    app.Initialize();
    using var scope = app.ServiceProvider.CreateScope();
    var services = scope.ServiceProvider;
    var client = services.GetRequiredService<IElasticClient>();
    var mapping = services.GetRequiredService<IEntityMappingRepository<TransactionIndex, string>>();
    var legacy = services.GetRequiredService<INESTRepository<TransactionIndex, string>>();
    Check(ReferenceEquals(client, services.GetRequiredService<IEsClientProvider>().GetClient()) &&
          ReferenceEquals(client, await services.GetRequiredService<IElasticsearchRepository<TransactionIndex, string>>().GetElasticsearchClientAsync()),
        "formal ABP/Autofac module resolves both repositories to shared secure client");
    var info = await client.RootNodeInfoAsync();
    Valid(info);
    Check(info.Version.Number == "8.17.10", "authenticated HTTPS ES 8.17.10");
    using (var wrong = Owner(password + "-incorrect"))
    {
        var denied = await wrong.GetClient().RootNodeInfoAsync();
        Check(!denied.IsValid && denied.ApiCall.HttpStatusCode == 401, "wrong password returns 401");
    }
    var forbidden = await client.SearchAsync<TransactionIndex>(s => s.Index("outside-permission"));
    Check(!forbidden.IsValid && forbidden.ApiCall.HttpStatusCode == 403, "out-of-scope index returns 403");
    using (var failover = Owner(password, "https://scan-es:1", "https://scan-es:9200"))
    {
        var attemptedBadNode = false;
        for (var i = 0; i < 4; i++)
        {
            var response = await failover.GetClient().RootNodeInfoAsync();
            Valid(response);
            attemptedBadNode |= response.ApiCall.AuditTrail.Any(a => a.Node?.Uri.Port == 1);
        }
        Check(attemptedBadNode, "multiple nodes survive an actually attempted unavailable endpoint");
    }

    stage = "worker-initialization";
    var worker = new AElfScanServerWorkerModule();
    worker.ConfigureEsIndex(configuration);
    worker.ConfigureEsIndex(configuration);
    foreach (var name in new[] { "transactionindex", "aelf_address", "aelf_transaction", "aelf_logevent", "tdvv_address", "tdvv_transaction", "tdvv_logevent" })
        Check((await client.Indices.ExistsAsync(name)).Exists, "Worker index retained: " + name);
    var settings = await client.Indices.GetSettingsAsync("transactionindex,aelf_transaction,tdvv_transaction");
    Valid(settings);
    Check(Convert.ToInt64(settings.Indices["transactionindex"].Settings["index.max_result_window"]) == 200000 &&
          Convert.ToInt64(settings.Indices["aelf_transaction"].Settings["index.max_result_window"]) == 123456 &&
          Convert.ToInt64(settings.Indices["tdvv_transaction"].Settings["index.max_result_window"]) == 123456,
        "Worker initialization is idempotent and preserves max_result_window");
    var address = new AddressIndex { Id = "synthetic-id", Address = "synthetic-address", ChainId = "AELF", Name = "before" };
    Valid(await client.IndexAsync(address, i => i.Index("aelf_address").Refresh(Elasticsearch.Net.Refresh.True)));
    worker.ConfigureContractNameIndex(configuration);
    var updatedAddress = await client.GetAsync<AddressIndex>(address.Id, g => g.Index("aelf_address"));
    Valid(updatedAddress);
    Check(updatedAddress.Source.Name == "Synthetic Contract" && updatedAddress.Source.LowerName == "synthetic contract", "Worker contract-name update retains existing address index");

    stage = "repository-crud";
    const string index = "scan-smoke.transactionindex";
    var indexService = services.GetRequiredService<AElf.EntityMapping.Elasticsearch.Services.IElasticIndexService>();
    await indexService.CreateIndexAsync(index, typeof(TransactionIndex), 1, 0);
    await indexService.CreateIndexAsync(index, typeof(TransactionIndex), 1, 0);
    var mappings = await client.Indices.GetMappingAsync<TransactionIndex>(m => m.Index(index));
    Valid(mappings);
    var fields = mappings.Indices[index].Mappings.Properties;
    Check(fields["transactionId"] is KeywordProperty && fields["blockTime"] is DateProperty &&
          fields["blockHeight"] is INumberProperty { Type: "long" }, "production keyword/date/long mappings");
    var deniedDeletion = await client.Indices.DeleteAsync(index);
    Check(!deniedDeletion.IsValid && deniedDeletion.ApiCall.HttpStatusCode == 403, "application account cannot delete indices");
    var first = Transaction(1);
    await mapping.AddAsync(first);
    Check((await legacy.GetAsync(first.Id)).BlockHeight == first.BlockHeight, "EntityMapping insert read through legacy repository");
    first.MethodName = "Updated";
    await legacy.UpdateAsync(first);
    Check((await mapping.GetAsync(first.Id)).MethodName == "Updated", "legacy update read through EntityMapping");
    var second = Transaction(2);
    await mapping.AddOrUpdateAsync(second);
    second.MethodName = "Updated";
    await mapping.AddOrUpdateAsync(second);
    Check((await legacy.GetAsync(second.Id)).MethodName == "Updated", "EntityMapping upsert update branch");
    var bulk = new List<TransactionIndex> { Transaction(3), Transaction(4) };
    await mapping.AddOrUpdateManyAsync(bulk);
    Check((await legacy.CountAsync(q => q.MatchAll())).Count == 4, "EntityMapping upsert and bulk visible through legacy count");
    var loaded = (await client.GetAsync<TransactionIndex>(first.Id, g => g.Index(index))).Source;
    Check(loaded.BlockHeight == 9007199254740993L && loaded.BlockTime == first.BlockTime &&
          loaded.Status == TransactionStatus.Mined && loaded.Signature == null,
        "direct client preserves long precision, UTC date, enum and null");
    Check(loaded.ExtraProperties["MixedCaseKey"] == "SyntheticValue" &&
          loaded.LogEvents.Single().ExtraProperties["EventKey"] == "EventValue",
        "dictionary keys and nested log events survive cross-repository round trip");
    var page = await legacy.GetListAsync(q => q.Term(t => t.Field(x => x.ChainId).Value("AELF")),
        sortExp: x => x.BlockHeight, sortType: SortOrder.Descending, limit: 1, skip: 1);
    Check(page.Item1 == 4 && page.Item2.Single().Id == bulk[0].Id, "legacy filter/count/sort/pagination");
    var query = await mapping.GetQueryableAsync(index);
    Check(query.Where(x => x.ChainId == "AELF").Count() == 4, "EntityMapping LINQ query uses same index");
    var aggregate = await client.SearchAsync<TransactionIndex>(s => s.Index(index).Size(0)
        .Aggregations(a => a.Terms("chains", t => t.Field(x => x.ChainId))));
    Valid(aggregate);
    Check(aggregate.Aggregations.Terms("chains").Buckets.Single().DocCount == 4, "direct keyword aggregation");
    await mapping.DeleteAsync(first.Id);
    Check(await legacy.GetAsync(first.Id) == null, "EntityMapping default-index delete visible through legacy repository");
    await legacy.BulkDeleteAsync(new List<TransactionIndex> { second, bulk[0], bulk[1] });
    Check((await mapping.GetCountAsync(index)) == 0, "legacy bulk delete visible through EntityMapping");
    app.Shutdown();
    Console.WriteLine($"PASS: {passed} real ES checks completed.");
    return 0;
}
catch (Exception error)
{
    // Avoid exception/debug dumps containing credentials or response documents.
    Console.Error.WriteLine($"FAIL: mode={mode}, stage={stage}, exception={error.GetType().Name}");
    return 1;
}

SecureElasticsearchClient Owner(string secret, params string[] endpoints) => new(Options.Create(new ScanElasticsearchOptions
{
    Uris = endpoints.Length == 0 ? new[] { "https://scan-es:9200" } : endpoints,
    Username = "scan-app", Password = secret, RequestTimeoutSeconds = 5, MaxRetryTimeoutSeconds = 15
}));
void Check(bool valid, string name)
{
    stage = name;
    if (!valid) throw new InvalidOperationException(name);
    passed++;
    Console.WriteLine("PASS: " + name);
}
static void Valid(IResponse response)
{
    if (!response.IsValid) throw new InvalidOperationException("Unexpected response status: " + response.ApiCall?.HttpStatusCode);
}
static bool AuthenticationFailure(Exception? error)
{
    while (error != null)
    {
        if (error is AuthenticationException) return true;
        error = error.InnerException;
    }
    return false;
}
static TransactionIndex Transaction(int number) => new()
{
    TransactionId = "synthetic-" + number, ChainId = "AELF", From = "synthetic-from", To = "synthetic-to",
    BlockHeight = 9007199254740992L + number, BlockTime = new DateTime(2026, 1, number, 0, 0, 0, DateTimeKind.Utc),
    MethodName = "Transfer", Status = TransactionStatus.Mined,
    ExtraProperties = new Dictionary<string, string> { ["MixedCaseKey"] = "SyntheticValue" },
    LogEvents = new List<IndexerLogEventDto> { new()
    {
        ChainId = "AELF", EventName = "Transferred", Index = 0,
        ExtraProperties = new Dictionary<string, string> { ["EventKey"] = "EventValue" }
    } }
};

[DependsOn(typeof(ScanElasticsearchModule), typeof(AbpAutofacModule))]
public class SmokeModule : AbpModule
{
    public override void ConfigureServices(ServiceConfigurationContext context)
    {
        Configure<IndexSettingOptions>(options =>
        {
            options.IndexPrefix = "scan-smoke";
            options.NumberOfShards = 1;
            options.NumberOfReplicas = 0;
            options.Refresh = Elasticsearch.Net.Refresh.True;
        });
    }
}
