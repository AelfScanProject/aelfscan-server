using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AElfScanServer.Common.Constant;
using AElfScanServer.Common.EsIndex;
using AElfScanServer.Common.Options;
using AElfScanServer.DataStrategy;
using AElfScanServer.HttpApi.Dtos;
using AElfScanServer.HttpApi.Service;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Options;
using Volo.Abp.Caching;

namespace AElfScanServer.HttpApi.Hubs.Push;

public sealed class ExplorePushPublisher : IExplorePushPublisher
{
    private readonly DataStrategyContext<string, HomeOverviewResponseDto> _overview;
    private readonly DataStrategyContext<string, BlockProduceInfoDto> _bp;
    private readonly DataStrategyContext<string, TransactionsResponseDto> _transactions;
    private readonly IHomePageService _home;
    private readonly IOptionsMonitor<GlobalOptions> _global;
    private readonly IDistributedCache<BlocksResponseDto> _blocksCache;
    private readonly IHubContext<ExploreHub> _hub;

    public ExplorePushPublisher(IDataStrategy<string, HomeOverviewResponseDto> overview,
        IDataStrategy<string, BlockProduceInfoDto> bp,
        IDataStrategy<string, TransactionsResponseDto> transactions, IHomePageService home,
        IOptionsMonitor<GlobalOptions> global, IDistributedCache<BlocksResponseDto> blocksCache,
        IHubContext<ExploreHub> hub)
    {
        _overview = new(overview);
        _bp = new(bp);
        _transactions = new(transactions);
        _home = home;
        _global = global;
        _blocksCache = blocksCache;
        _hub = hub;
    }

    public async Task<object> ReadAsync(ExplorePushKey key, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        object result;
        switch (key.Topic)
        {
            case ExplorePushTopic.Overview:
                result = await _overview.DisplayData(key.ChainId);
                break;
            case ExplorePushTopic.BpProduce:
                result = await _bp.DisplayData(key.ChainId);
                break;
            case ExplorePushTopic.MergeBlocks:
                var blocks = await ReadLatestBlocksAsync(cancellationToken);
                result = new WebSocketMergeBlockInfoDto
                {
                    LatestBlocks = blocks,
                    LatestTransactions = await _transactions.DisplayData("")
                };
                break;
            case ExplorePushTopic.TransactionChart:
                result = await ReadChartAsync(key.ChainId, cancellationToken);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(key));
        }
        // Existing data providers have no cancellation parameter. Never abandon their in-flight calls.
        cancellationToken.ThrowIfCancellationRequested();
        return result;
    }

    public async Task PublishAsync(ExplorePushKey key, CancellationToken cancellationToken)
    {
        var data = await ReadAsync(key, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        await _hub.Clients.Group(key.GroupName).SendAsync(key.EventName, data, cancellationToken);
    }

    public async Task<BlocksResponseDto> ReadLatestBlocksAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var cached = await _blocksCache.GetAsync("mergeBlocks");
        cancellationToken.ThrowIfCancellationRequested();
        if (cached != null) return cached;
        var blocks = await EsIndex.SearchMergeBlockList(0, 10);
        cancellationToken.ThrowIfCancellationRequested();
        var result = new BlocksResponseDto
        {
            Blocks = blocks.list.Select(block => new BlockRespDto
            {
                BlockHeight = block.BlockHeight,
                Timestamp = block.Timestamp,
                TransactionCount = block.TransactionCount,
                ChainIds = block.ChainIds
            }).ToList()
        };
        await _blocksCache.SetAsync("mergeBlocks", result, new DistributedCacheEntryOptions
        {
            AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(2)
        });
        cancellationToken.ThrowIfCancellationRequested();
        return result;
    }

    private async Task<TransactionPerMinuteResponseDto> ReadChartAsync(string chainId, CancellationToken cancellationToken)
    {
        var main = await _home.GetTransactionPerMinuteAsync(chainId.Length == 0 ? CommonConstant.MainChainId : chainId);
        cancellationToken.ThrowIfCancellationRequested();
        if (chainId.Length > 0)
        {
            return new TransactionPerMinuteResponseDto
            {
                All = Trim(main.All), Owner = Trim(main.Owner), MainChain = main.MainChain, SideChain = main.SideChain
            };
        }
        var side = await _home.GetTransactionPerMinuteAsync(_global.CurrentValue.SideChainId);
        cancellationToken.ThrowIfCancellationRequested();
        return new TransactionPerMinuteResponseDto
        {
            All = Trim(main.All), Owner = main.Owner, MainChain = Trim(main.Owner), SideChain = Trim(side.Owner)
        };
    }

    private static List<TransactionCountPerMinuteDto> Trim(List<TransactionCountPerMinuteDto>? items)
    {
        if (items == null) throw new InvalidOperationException("Transaction chart data is unavailable.");
        return items.Take(Math.Max(0, items.Count - 3)).ToList();
    }
}
