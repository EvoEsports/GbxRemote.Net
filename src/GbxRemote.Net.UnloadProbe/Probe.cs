using System;
using System.Runtime.Loader;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using GbxRemoteNet;

namespace GbxRemote.Net.UnloadProbe;

/// <summary>
///     Uses the client the way a plugin does: log in, call, get a callback and a typed mode script response, dispose.
/// </summary>
public static class Probe
{
    public static async Task<string> RunAsync(int port)
    {
        await using var client = new GbxRemoteClient("127.0.0.1", port);
        var chat = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.OnPlayerChat += (_, e) =>
        {
            chat.TrySetResult(e.Text);
            return Task.CompletedTask;
        };

        if (!await client.LoginAsync("SuperAdmin", "SuperAdmin"))
            throw new InvalidOperationException("Login failed.");

        var score = await client.GetModeScriptResponseAsync("Probe.GetScore", ProbeJsonContext.Default.Score);
        var text = await chat.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var context = AssemblyLoadContext.GetLoadContext(typeof(GbxRemoteClient).Assembly)!.Name;
        return $"{score.Login}:{score.Points}:{text}:{context}";
    }

    public sealed class Score
    {
        public string Login { get; set; }

        public int Points { get; set; }
    }
}

[JsonSerializable(typeof(Probe.Score))]
internal partial class ProbeJsonContext : JsonSerializerContext;
