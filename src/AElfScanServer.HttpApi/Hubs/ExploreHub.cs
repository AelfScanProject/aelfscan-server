using System;
using System.Threading.Tasks;
using AElfScanServer.HttpApi.Dtos;
using AElfScanServer.HttpApi.Hubs.Push;
using Microsoft.AspNetCore.SignalR;
using Volo.Abp.AspNetCore.SignalR;

namespace AElfScanServer.HttpApi.Hubs;

public class ExploreHub : AbpHub
{
    private readonly ExplorePushService _push;
    private readonly IExplorePushPublisher _publisher;

    public ExploreHub(ExplorePushService push, IExplorePushPublisher publisher)
    {
        _push = push;
        _publisher = publisher;
    }

    public override async Task OnConnectedAsync()
    {
        Context.ConnectionAborted.ThrowIfCancellationRequested();
        _push.Connect(Context.ConnectionId);
        try { await base.OnConnectedAsync(); }
        catch { _push.Disconnect(Context.ConnectionId); throw; }
    }

    public override async Task OnDisconnectedAsync(Exception? exception)
    {
        _push.Disconnect(Context.ConnectionId);
        await base.OnDisconnectedAsync(exception);
    }

    public Task RequestBpProduce(CommonRequest request) =>
        Subscribe(ExplorePushTopic.BpProduce, Require(request).ChainId);

    public Task UnsubscribeBpProduce(CommonRequest request) =>
        Unsubscribe(ExplorePushTopic.BpProduce, Require(request).ChainId);

    public Task RequestMergeBlockInfo(MergeBlockInfoReq request) =>
        Subscribe(ExplorePushTopic.MergeBlocks, Require(request).ChainId);

    public Task UnsubscribeMergeBlockInfo(CommonRequest request) =>
        Unsubscribe(ExplorePushTopic.MergeBlocks, Require(request).ChainId);

    public Task RequestBlockchainOverview(BlockchainOverviewRequestDto request) =>
        Subscribe(ExplorePushTopic.Overview, Require(request).ChainId);

    public Task UnsubscribeBlockchainOverview(CommonRequest request) =>
        Unsubscribe(ExplorePushTopic.Overview, Require(request).ChainId);

    public Task RequestTransactionDataChart(GetTransactionPerMinuteRequestDto request) =>
        Subscribe(ExplorePushTopic.TransactionChart, Require(request).ChainId);

    public Task UnsubscribeTransactionDataChart(CommonRequest request) =>
        Unsubscribe(ExplorePushTopic.TransactionChart, Require(request).ChainId);

    public Task<BlocksResponseDto> GetLatestBlocks() =>
        _publisher.ReadLatestBlocksAsync(Context.ConnectionAborted);

    // Legacy public Hub methods remain callable, but can only affect the caller's subscription.
    [Obsolete("Use RequestMergeBlockInfo.")]
    public Task RequestMergeChainInfo() => Subscribe(ExplorePushTopic.MergeBlocks, "");

    [Obsolete("Use RequestTransactionDataChart.")]
    public Task RequestMergeTransactionDataChart() => Subscribe(ExplorePushTopic.TransactionChart, "");

    [Obsolete("Use RequestBpProduce.")]
    public Task PushRequestBpProduceAsync(string chainId) => Subscribe(ExplorePushTopic.BpProduce, chainId);

    [Obsolete("Use UnsubscribeBpProduce.")]
    public Task FinallyPushRequestBpProduceAsync(string chainId) => Unsubscribe(ExplorePushTopic.BpProduce, chainId);

    [Obsolete("Use RequestMergeBlockInfo.")]
    public Task PushMergeBlockInfoAsync() => Subscribe(ExplorePushTopic.MergeBlocks, "");

    [Obsolete("Use UnsubscribeMergeBlockInfo.")]
    public Task FinallyPushMergeBlockInfoAsync(string chainId) => Unsubscribe(ExplorePushTopic.MergeBlocks, chainId);

    [Obsolete("Use RequestBlockchainOverview.")]
    public Task PushBlockOverViewAsync(string chainId) => Subscribe(ExplorePushTopic.Overview, chainId);

    [Obsolete("Use UnsubscribeBlockchainOverview.")]
    public Task FinallyPushBlockOverViewAsync(string chainId) => Unsubscribe(ExplorePushTopic.Overview, chainId);

    [Obsolete("Use RequestTransactionDataChart.")]
    public Task PushTransactionCountPerMinuteAsync(string chainId = "") => Subscribe(ExplorePushTopic.TransactionChart, chainId);

    [Obsolete("Use UnsubscribeTransactionDataChart.")]
    public Task FinallyPushTransactionCountPerMinuteAsync(string chainId) => Unsubscribe(ExplorePushTopic.TransactionChart, chainId);

    private Task Subscribe(ExplorePushTopic topic, string? chainId) =>
        _push.SubscribeAsync(Context.ConnectionId, topic, chainId, Context.ConnectionAborted);

    private Task Unsubscribe(ExplorePushTopic topic, string? chainId) =>
        _push.UnsubscribeAsync(Context.ConnectionId, topic, chainId, Context.ConnectionAborted);

    private static T Require<T>(T? request) where T : class =>
        request ?? throw new HubException("Request is required.");
}
