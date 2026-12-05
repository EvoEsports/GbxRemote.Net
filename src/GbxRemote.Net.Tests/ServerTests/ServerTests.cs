using System;
using System.Globalization;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using GbxRemoteNet;
using GbxRemoteNet.Structs.ModeScript;
using Xunit;

namespace GbxRemote.Net.Tests.ServerTests;

public sealed class CallbacksList : TmModeScriptResponse
{
    public string[] Callbacks { get; set; }
}

[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(CallbacksList))]
internal partial class ServerJsonContext : JsonSerializerContext;

/// <summary>
///     The client against a real Trackmania server.
/// </summary>
[Collection(nameof(TrackmaniaServer))]
public class ServerTests(TrackmaniaServer server)
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_Default_Api_Version_Is_The_Newest_The_Server_Knows()
    {
        await using var client = await LoginAsync();
        var selected = (await client.GetVersionAsync()).ApiVersion;

        // The server rounds a date down to the newest version it knows; dates far in the future are refused.
        Assert.True(await client.SetApiVersionAsync(DateTime.UtcNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)));
        var newest = (await client.GetVersionAsync()).ApiVersion;

        Assert.Equal(newest, selected);
    }

    [Fact]
    public async Task Server_Information_Is_Converted()
    {
        await using var client = await LoginAsync();

        var version = await client.GetVersionAsync();
        var options = await client.GetServerOptionsAsync();
        var map = await client.GetCurrentMapInfoAsync();
        var maps = await client.GetMapListAsync(10, 0);
        var status = await client.GetStatusAsync();
        var system = await client.GetSystemInfoAsync();
        await client.GetPlayerListAsync(10, 0);

        Assert.Equal("Trackmania", version.Name);
        Assert.Equal(TrackmaniaServer.ServerName, options.Name);
        Assert.False(string.IsNullOrEmpty(map.UId));
        Assert.Contains(maps, entry => entry.UId == map.UId);
        Assert.Equal(4, status.Code);
        Assert.False(string.IsNullOrEmpty(system.ServerLogin));
    }

    [Fact]
    public async Task An_Echo_Arrives_As_A_Callback()
    {
        await using var client = await LoginAsync();
        var echo = new TaskCompletionSource<(string, string)>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.OnEcho += (_, e) =>
        {
            echo.TrySetResult((e.InternalParam, e.PublicParam));
            return Task.CompletedTask;
        };
        await client.EnableCallbacksAsync(true);

        await client.EchoAsync("public", "internal");

        Assert.Equal(("internal", "public"), await echo.Task.WaitAsync(Timeout, Token));
    }

    [Fact]
    public async Task A_ModeScript_Response_Is_Converted()
    {
        await using var client = await LoginAsync();
        await client.EnableCallbackTypeAsync();

        var response = await client.GetModeScriptResponseAsync("XmlRpc.GetCallbacksList",
            ServerJsonContext.Default.CallbacksList, [], Token).WaitAsync(Timeout, Token);

        Assert.NotEmpty(response.Callbacks);
    }

    [Fact]
    public async Task A_Stopped_Server_Disconnects_The_Client()
    {
        TrackmaniaServer.SkipUnlessEnabled();
        await using var container = TrackmaniaServer.Create();
        await container.StartAsync(Token);
        await using var client = await LoginAsync(container.Hostname, container.GetMappedPublicPort(5000));
        var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.OnDisconnected += () =>
        {
            disconnected.TrySetResult();
            return Task.CompletedTask;
        };

        await container.StopAsync(Token);

        await disconnected.Task.WaitAsync(Timeout, Token);
        Assert.False(client.IsConnected);
    }

    private Task<GbxRemoteClient> LoginAsync()
    {
        TrackmaniaServer.SkipUnlessEnabled();
        return LoginAsync(server.Host, server.Port);
    }

    private static async Task<GbxRemoteClient> LoginAsync(string host, int port)
    {
        var client = new GbxRemoteClient(host, port);
        Assert.True(await client.LoginAsync("SuperAdmin", TrackmaniaServer.SuperAdminPassword, Token));
        return client;
    }
}
