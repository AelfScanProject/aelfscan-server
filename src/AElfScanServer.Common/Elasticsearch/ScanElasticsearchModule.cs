using System.Linq;
using AElf.EntityMapping.Elasticsearch;
using AElf.Indexing.Elasticsearch;
using AElf.Indexing.Elasticsearch.Options;
using AElf.Indexing.Elasticsearch.Provider;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Nest;
using Volo.Abp.Modularity;
using MappingOptions = AElf.EntityMapping.Elasticsearch.Options.ElasticsearchOptions;

namespace AElfScanServer.Common.Elasticsearch;

[DependsOn(typeof(AElfEntityMappingElasticsearchModule), typeof(AElfIndexingElasticsearchModule))]
public class ScanElasticsearchModule : AbpModule
{
    public override void ConfigureServices(ServiceConfigurationContext context)
    {
        var configuration = context.Services.GetConfiguration();
        context.Services.AddSingleton<IOptions<ScanElasticsearchOptions>>(_ =>
            Microsoft.Extensions.Options.Options.Create(ScanElasticsearchOptions.Read(configuration)));
        context.Services.AddOptions<EsEndpointOption>().PostConfigure<IOptions<ScanElasticsearchOptions>>((target, source) =>
            target.Uris = source.Value.Uris.ToList());
        context.Services.AddOptions<MappingOptions>().PostConfigure<IOptions<ScanElasticsearchOptions>>((target, source) =>
        {
            target.Uris = source.Value.Uris.ToList();
            target.Username = source.Value.Username;
            target.Password = source.Value.Password;
            target.EnableApiVersioningHeader = true;
        });
        context.Services.AddSingleton<SecureElasticsearchClient>();
        context.Services.Replace(ServiceDescriptor.Singleton<IEsClientProvider>(services => services.GetRequiredService<SecureElasticsearchClient>()));
        context.Services.Replace(ServiceDescriptor.Singleton<IElasticsearchClientProvider>(services => services.GetRequiredService<SecureElasticsearchClient>()));
        context.Services.Replace(ServiceDescriptor.Singleton<IElasticClient>(services => services.GetRequiredService<SecureElasticsearchClient>().GetClient()));
    }
}
