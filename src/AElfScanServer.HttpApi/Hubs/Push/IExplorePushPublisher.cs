using System.Threading;
using System.Threading.Tasks;
using AElfScanServer.HttpApi.Dtos;

namespace AElfScanServer.HttpApi.Hubs.Push;

public interface IExplorePushPublisher
{
    Task<object> ReadAsync(ExplorePushKey key, CancellationToken cancellationToken);
    Task<BlocksResponseDto> ReadLatestBlocksAsync(CancellationToken cancellationToken);
    Task PublishAsync(ExplorePushKey key, CancellationToken cancellationToken);
}
