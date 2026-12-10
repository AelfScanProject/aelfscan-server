using System;
using AElfScanServer.HttpApi.Helper;

namespace AElfScanServer.HttpApi.Hubs.Push;

public enum ExplorePushTopic
{
    Overview,
    BpProduce,
    MergeBlocks,
    TransactionChart
}

public readonly record struct ExplorePushKey(ExplorePushTopic Topic, string ChainId)
{
    public string GroupName => Topic switch
    {
        ExplorePushTopic.Overview => HubGroupHelper.GetBlockOverviewGroupName(ChainId),
        ExplorePushTopic.BpProduce => HubGroupHelper.GetBpProduceGroupName(ChainId),
        ExplorePushTopic.MergeBlocks => HubGroupHelper.GetMergeBlockInfoGroupName(),
        ExplorePushTopic.TransactionChart => HubGroupHelper.GetTransactionCountPerMinuteGroupName(ChainId),
        _ => throw new ArgumentOutOfRangeException(nameof(Topic))
    };

    public string EventName => Topic switch
    {
        ExplorePushTopic.Overview => "ReceiveBlockchainOverview",
        ExplorePushTopic.BpProduce => "ReceiveBpProduce",
        ExplorePushTopic.MergeBlocks => "ReceiveMergeBlockInfo",
        ExplorePushTopic.TransactionChart => "ReceiveTransactionDataChart",
        _ => throw new ArgumentOutOfRangeException(nameof(Topic))
    };
}
