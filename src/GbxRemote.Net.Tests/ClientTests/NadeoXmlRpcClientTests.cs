using System;
using System.Linq;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using GbxRemote.Net.Tests.Fakes;
using GbxRemoteNet;
using GbxRemoteNet.Exceptions;
using GbxRemoteNet.XmlRpc;
using GbxRemoteNet.XmlRpc.Types;
using Xunit;

namespace GbxRemote.Net.Tests.ClientTests;

[JsonSerializable(typeof(ModeScriptServer.Score))]
internal partial class ModeScriptJsonContext : JsonSerializerContext;

public class NadeoXmlRpcClientTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Call_Returns_The_Response()
    {
        await using var server = new FakeXmlRpcServer(request => Task.FromResult(Xml.String(request.Method)));
        await using var client = new NadeoXmlRpcClient("127.0.0.1", server.Port);

        Assert.True(await client.ConnectAsync(cancellationToken: Token));
        var response = await client.CallAsync("Echo.Method", [], Token);

        Assert.Equal("Echo.Method", ((XmlRpcString)response.ResponseData).Value);
    }

    [Fact]
    public async Task Concurrent_Calls_Get_Their_Own_Responses()
    {
        await using var server = new FakeXmlRpcServer(request => Task.FromResult(Xml.String(request.Method)));
        await using var client = new NadeoXmlRpcClient("127.0.0.1", server.Port);
        await client.ConnectAsync(cancellationToken: Token);

        var calls = Enumerable.Range(0, 50).Select(i => client.CallAsync($"Method{i}", [], Token)).ToArray();
        var responses = await Task.WhenAll(calls);

        Assert.Equal(Enumerable.Range(0, 50).Select(i => $"Method{i}"),
            responses.Select(response => ((XmlRpcString)response.ResponseData).Value));
    }

    [Fact]
    public async Task Disconnect_Fails_A_Waiting_Call()
    {
        await using var server = new FakeXmlRpcServer(_ => Task.FromResult<string>(null));
        await using var client = new NadeoXmlRpcClient("127.0.0.1", server.Port);
        await client.ConnectAsync(cancellationToken: Token);

        var call = client.CallAsync("Never.Answered", [], Token);
        await client.DisconnectAsync();

        await Assert.ThrowsAsync<XmlRpcConnectionClosedException>(() => call.WaitAsync(Timeout, Token));
        Assert.False(client.IsConnected);
    }

    [Fact]
    public async Task A_Dropped_Connection_Fails_Waiting_Calls_And_Disconnects_Once()
    {
        await using var server = new FakeXmlRpcServer(_ => Task.FromResult<string>(null));
        await using var client = new NadeoXmlRpcClient("127.0.0.1", server.Port);
        var disconnects = 0;
        var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.OnDisconnected += () =>
        {
            Interlocked.Increment(ref disconnects);
            disconnected.TrySetResult();
            return Task.CompletedTask;
        };
        await client.ConnectAsync(cancellationToken: Token);

        var call = client.CallAsync("Never.Answered", [], Token);
        await server.DropAsync();

        await Assert.ThrowsAsync<XmlRpcConnectionClosedException>(() => call.WaitAsync(Timeout, Token));
        await disconnected.Task.WaitAsync(Timeout, Token);
        await client.DisconnectAsync();
        Assert.Equal(1, disconnects);
    }

    [Fact]
    public async Task A_Cancelled_Call_Stops_Waiting()
    {
        await using var server = new FakeXmlRpcServer(_ => Task.FromResult<string>(null));
        await using var client = new NadeoXmlRpcClient("127.0.0.1", server.Port);
        await client.ConnectAsync(cancellationToken: Token);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);

        var call = client.CallAsync("Never.Answered", [], cancel.Token);
        cancel.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call.WaitAsync(Timeout, Token));
        Assert.True(client.IsConnected);
    }

    [Fact]
    public async Task Dispose_Waits_For_Running_Callback_Handlers()
    {
        await using var server = new FakeXmlRpcServer();
        var client = new NadeoXmlRpcClient("127.0.0.1", server.Port);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.OnCallback += async _ =>
        {
            started.TrySetResult();
            await release.Task;
        };
        await client.ConnectAsync(cancellationToken: Token);

        await server.SendCallbackAsync("Some.Callback");
        await started.Task.WaitAsync(Timeout, Token);
        var dispose = client.DisposeAsync().AsTask();
        await Task.Delay(100, Token);

        Assert.False(dispose.IsCompleted);
        release.SetResult();
        await dispose.WaitAsync(Timeout, Token);
    }

    [Fact]
    public async Task A_Callback_Handler_May_Disconnect()
    {
        await using var server = new FakeXmlRpcServer();
        await using var client = new NadeoXmlRpcClient("127.0.0.1", server.Port);
        var handled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.OnCallback += async _ =>
        {
            await client.DisconnectAsync();
            handled.TrySetResult();
        };
        await client.ConnectAsync(cancellationToken: Token);

        await server.SendCallbackAsync("Some.Callback");

        await handled.Task.WaitAsync(Timeout, Token);
        Assert.False(client.IsConnected);
    }

    [Fact]
    public async Task ModeScript_Response_Is_Returned_And_Converted()
    {
        await using var server = new FakeXmlRpcServer(ModeScriptServer.Respond);
        await using var client = new GbxRemoteClient("127.0.0.1", server.Port);
        await client.ConnectAsync(cancellationToken: Token);

        var response = await client.GetModeScriptResponseAsync("Probe.GetScore", ModeScriptJsonContext.Default.Score, [], Token)
            .WaitAsync(Timeout, Token);

        Assert.Equal("probe", response.Login);
        Assert.Equal(42, response.Points);
    }

    [Fact]
    public async Task Disconnect_Fails_A_Waiting_ModeScript_Call()
    {
        await using var server = new FakeXmlRpcServer();
        await using var client = new GbxRemoteClient("127.0.0.1", server.Port);
        await client.ConnectAsync(cancellationToken: Token);

        var call = client.GetModeScriptResponseAsync("Never.Answered", [], Token);
        await Task.Delay(100, Token);
        await client.DisconnectAsync();

        await Assert.ThrowsAsync<XmlRpcConnectionClosedException>(() => call.WaitAsync(Timeout, Token));
    }

    [Fact]
    public async Task Connect_Returns_False_When_Nothing_Listens()
    {
        int port;
        await using (var server = new FakeXmlRpcServer())
            port = server.Port;
        await using var client = new NadeoXmlRpcClient("127.0.0.1", port);

        Assert.False(await client.ConnectAsync(0, 0, Token));
    }
}
