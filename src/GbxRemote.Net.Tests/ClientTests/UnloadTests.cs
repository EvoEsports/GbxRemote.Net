using System;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Threading.Tasks;
using GbxRemote.Net.Tests.Fakes;
using Xunit;

namespace GbxRemote.Net.Tests.ClientTests;

/// <summary>
///     The client runs in a collectible context, like in a plugin, and the context unloads once the client is disposed.
/// </summary>
[Collection(nameof(UnloadTests))]
[CollectionDefinition(nameof(UnloadTests), DisableParallelization = true)]
public class UnloadTests
{
    [Fact]
    public async Task A_Disposed_Client_Lets_Its_Context_Unload()
    {
        await using var server = new FakeXmlRpcServer(ModeScriptServer.Respond);

        var context = await RunInContextAsync(server.Port);

        for (var i = 0; context.IsAlive && i < 20; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            await Task.Delay(50, TestContext.Current.CancellationToken);
        }

        Assert.False(context.IsAlive, "The probe's context is still alive after unloading.");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<WeakReference> RunInContextAsync(int port)
    {
        var context = new ProbeContext(AppContext.BaseDirectory);
        var probe = context.LoadFromAssemblyName(new AssemblyName("GbxRemote.Net.UnloadProbe"))
            .GetType("GbxRemote.Net.UnloadProbe.Probe", true)!
            .GetMethod("RunAsync")!;

        var result = await ((Task<string>)probe.Invoke(null, [port])!).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal("probe:42:hello:probe", result);
        context.Unload();
        return new WeakReference(context);
    }

    /// <summary>
    ///     Loads the probe and what a plugin ships itself; everything else, like the logging abstractions, comes from the
    ///     default context as in the host.
    /// </summary>
    private sealed class ProbeContext(string directory) : AssemblyLoadContext("probe", true)
    {
        protected override Assembly Load(AssemblyName name)
        {
            var path = Path.Combine(directory, name.Name + ".dll");
            return name.Name is "GbxRemote.Net.UnloadProbe" or "GbxRemote.Net"
                ? LoadFromAssemblyPath(path)
                : null;
        }
    }
}
