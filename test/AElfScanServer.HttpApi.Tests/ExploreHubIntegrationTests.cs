using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using AElfScanServer.Common.Options;
using AElfScanServer.HttpApi.Controllers;
using AElfScanServer.HttpApi.Dtos;
using AElfScanServer.HttpApi.Dtos.address;
using AElfScanServer.HttpApi.Hubs;
using AElfScanServer.HttpApi.Hubs.Push;
using AElfScanServer.HttpApi.Service;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Moq;
using Xunit;

namespace AElfScanServer.HttpApi.Tests;

public class ExploreHubIntegrationTests
{
    [Fact]
    public async Task Real_hub_sends_first_snapshot_and_http_route_works_while_a_push_is_waiting()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var publisher = new Mock<IExplorePushPublisher>();
        publisher.Setup(x => x.ReadAsync(It.IsAny<ExplorePushKey>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HomeOverviewResponseDto { BlockHeight = 123 });
        publisher.Setup(x => x.PublishAsync(It.IsAny<ExplorePushKey>(), It.IsAny<CancellationToken>()))
            .Returns(async () => { entered.TrySetResult(); await release.Task; });
        var address = new Mock<IAddressAppService>();
        address.Setup(x => x.GetAddressTokenListAsync(It.IsAny<GetAddressTokenListInput>()))
            .ReturnsAsync(new GetAddressTokenListResultDto { Total = 0, List = new() });
        using var host = await new HostBuilder().ConfigureWebHost(web => web.UseTestServer()
            .ConfigureServices(services =>
            {
                services.AddRouting();
                services.AddSignalR();
                services.AddControllers().AddApplicationPart(typeof(AddressController).Assembly);
                services.Configure<GlobalOptions>(options => options.SideChainId = "tDVV");
                services.Configure<ExplorePushOptions>(options => options.IntervalSeconds = 0.01);
                services.AddExplorePush();
                services.AddSingleton(publisher.Object);
                services.AddSingleton(address.Object);
                services.AddSingleton(Mock.Of<IContractAppService>());
            })
            .Configure(app =>
            {
                app.UseRouting();
                app.UseEndpoints(endpoints =>
                {
                    endpoints.MapHub<ExploreHub>("/api/app/blockchain/explore");
                    endpoints.MapControllers();
                });
            })).StartAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            using var socket = await host.GetTestServer().CreateWebSocketClient()
                .ConnectAsync(new Uri("ws://localhost/api/app/blockchain/explore"), timeout.Token);
            await SendAsync(socket, "{\"protocol\":\"json\",\"version\":1}", timeout.Token);
            await ReceiveAsync(socket, timeout.Token); // SignalR handshake.
            await SendAsync(socket,
                "{\"type\":1,\"invocationId\":\"1\",\"target\":\"RequestBlockchainOverview\",\"arguments\":[{\"chainId\":\"\"}]}", timeout.Token);
            var received = await ReceiveAsync(socket, timeout.Token);
            Assert.Contains("ReceiveBlockchainOverview", received);
            Assert.Contains("123", received);
            await entered.Task.WaitAsync(timeout.Token);
            var service = host.Services.GetRequiredService<ExplorePushService>();
            Assert.Equal(1, service.ActiveTaskCount);

            using var client = host.GetTestClient();
            using var response = await client.GetAsync("/api/app/address/tokens?address=fixture-address&chainId=AELF", timeout.Token);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var data = JsonDocument.Parse(await response.Content.ReadAsStringAsync(timeout.Token));
            Assert.Equal(0, data.RootElement.GetProperty("total").GetInt32());
            address.Verify(x => x.GetAddressTokenListAsync(It.Is<GetAddressTokenListInput>(input =>
                input.Address == "fixture-address" && input.ChainId == "AELF")), Times.Once);
            await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "complete", timeout.Token);
        }
        finally
        {
            release.TrySetResult();
            await host.StopAsync(timeout.Token);
        }
        Assert.Equal(0, host.Services.GetRequiredService<ExplorePushService>().ActiveTaskCount);
    }

    private static Task SendAsync(WebSocket socket, string message, CancellationToken token) =>
        socket.SendAsync(new ArraySegment<byte>(Encoding.UTF8.GetBytes(message + '\u001e')), WebSocketMessageType.Text, true, token);

    private static async Task<string> ReceiveAsync(WebSocket socket, CancellationToken token)
    {
        var bytes = new byte[4096];
        var message = new StringBuilder();
        WebSocketReceiveResult result;
        do
        {
            result = await socket.ReceiveAsync(new ArraySegment<byte>(bytes), token);
            Assert.Equal(WebSocketMessageType.Text, result.MessageType);
            message.Append(Encoding.UTF8.GetString(bytes, 0, result.Count));
        } while (!result.EndOfMessage);
        return message.ToString();
    }
}
