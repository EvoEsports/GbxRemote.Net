using System;
using System.Threading.Tasks;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using GbxRemoteNet;
using Xunit;

namespace GbxRemote.Net.Tests.ServerTests;

/// <summary>
///     A Trackmania dedicated server in Docker, in LAN mode, so it needs no server account. The tests against it are
///     opt-in: set <c>GBXREMOTE_SERVER_TESTS=true</c>; <c>GBXREMOTE_SERVER_IMAGE</c> picks another image.
/// </summary>
public sealed class TrackmaniaServer : IAsyncLifetime
{
    public const string EnableVariable = "GBXREMOTE_SERVER_TESTS";
    public const string SuperAdminPassword = "SuperAdmin";
    public const string ServerName = "GbxRemoteTests";

    private IContainer _container;

    public static bool Enabled => Environment.GetEnvironmentVariable(EnableVariable) is "1" or "true";

    public string Host => _container.Hostname;

    public int Port => _container.GetMappedPublicPort(5000);

    /// <summary>
    ///     Skips the calling test unless the server tests are enabled.
    /// </summary>
    public static void SkipUnlessEnabled() =>
        Assert.SkipUnless(Enabled, $"Set {EnableVariable}=true to run the tests against a Trackmania server in Docker.");

    /// <summary>
    ///     A server container that is ready once its first map has loaded.
    /// </summary>
    public static IContainer Create() =>
        new ContainerBuilder(Environment.GetEnvironmentVariable("GBXREMOTE_SERVER_IMAGE") ?? "evoesports/trackmania:latest")
        .WithEnvironment("TM_SERVER_NAME", ServerName)
        .WithEnvironment("TM_SYSTEM_XMLRPC_ALLOWREMOTE", "True")
        .WithEnvironment("TM_AUTHORIZATION_SUPERADMIN_PASSWORD", SuperAdminPassword)
        .WithPortBinding(5000, true)
        .WithWaitStrategy(Wait.ForUnixContainer().UntilMessageIsLogged("Load succeeds"))
        .Build();

    public async ValueTask InitializeAsync()
    {
        if (!Enabled)
            return;

        _container = Create();
        await _container.StartAsync();
        await WaitUntilPlayingAsync(Host, Port);
    }

    /// <summary>
    ///     Waits until the server plays its map (status 4): the log reports the map loaded while the server is still
    ///     launching.
    /// </summary>
    public static async Task WaitUntilPlayingAsync(string host, int port)
    {
        await using var client = new GbxRemoteClient(host, port);
        if (!await client.LoginAsync("SuperAdmin", SuperAdminPassword))
            throw new InvalidOperationException("Could not log in to the Trackmania server.");

        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(60);
        while ((await client.GetStatusAsync()).Code != 4)
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException("The Trackmania server did not start playing within 60 seconds.");

            await Task.Delay(200);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_container is not null)
            await _container.DisposeAsync();
    }
}

[CollectionDefinition(nameof(TrackmaniaServer))]
public sealed class TrackmaniaServerCollection : ICollectionFixture<TrackmaniaServer>;
