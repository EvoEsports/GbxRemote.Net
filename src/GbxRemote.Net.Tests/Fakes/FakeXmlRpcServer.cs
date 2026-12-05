using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;

namespace GbxRemote.Net.Tests.Fakes;

/// <summary>
///     A request the fake server received: the method name and the value elements of its parameters.
/// </summary>
public sealed record FakeRequest(string Method, IReadOnlyList<XElement> Params, FakeXmlRpcServer Server);

/// <summary>
///     A GBXRemote 2 server on the loopback interface for one client. The handler returns the response value as XML,
///     or null to never answer.
/// </summary>
public sealed class FakeXmlRpcServer : IAsyncDisposable
{
    private readonly CancellationTokenSource _stop = new();
    private readonly Func<FakeRequest, Task<string>> _handler;
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly TaskCompletionSource<NetworkStream> _stream = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private TcpClient _client;
    private readonly Task _serve;

    public FakeXmlRpcServer(Func<FakeRequest, Task<string>> handler = null)
    {
        _handler = handler ?? (_ => Task.FromResult(Xml.Bool(true)));
        _listener.Start();
        _serve = Task.Run(ServeAsync);
    }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    /// <summary>
    ///     Sends a callback to the client.
    /// </summary>
    public async Task SendCallbackAsync(string method, params string[] values)
    {
        var parameters = string.Concat(values.Select(value => $"<param><value>{value}</value></param>"));
        await SendAsync(0, $"<?xml version=\"1.0\" encoding=\"UTF-8\"?><methodCall><methodName>{method}</methodName><params>{parameters}</params></methodCall>");
    }

    /// <summary>
    ///     Closes the connection to the client as a server going away would.
    /// </summary>
    public async Task DropAsync()
    {
        await _stream.Task;
        _client.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        _listener.Stop();
        _client?.Dispose();
        try
        {
            await _serve;
        }
        catch (Exception)
        {
            // The connection ended.
        }
    }

    private async Task ServeAsync()
    {
        _client = await _listener.AcceptTcpClientAsync(_stop.Token);
        var stream = _client.GetStream();
        var protocol = Encoding.ASCII.GetBytes("GBXRemote 2");
        await stream.WriteAsync(BitConverter.GetBytes(protocol.Length), _stop.Token);
        await stream.WriteAsync(protocol, _stop.Token);
        _stream.SetResult(stream);

        var header = new byte[8];
        while (true)
        {
            await stream.ReadExactlyAsync(header, _stop.Token);
            var body = new byte[BitConverter.ToInt32(header, 0)];
            var handle = BitConverter.ToUInt32(header, 4);
            await stream.ReadExactlyAsync(body, _stop.Token);

            var call = XDocument.Parse(Encoding.UTF8.GetString(body)).Root!;
            var request = new FakeRequest(
                call.Element("methodName")!.Value,
                call.Element("params")?.Elements("param").Select(param => param.Element("value")!.Elements().First()).ToList() ?? [],
                this);

            // Answered off the read loop, so a handler may wait for a later request.
            _ = Task.Run(async () =>
            {
                var value = await _handler(request);
                if (value is not null)
                    await SendAsync(handle, $"<?xml version=\"1.0\" encoding=\"UTF-8\"?><methodResponse><params><param><value>{value}</value></param></params></methodResponse>");
            });
        }
    }

    private async Task SendAsync(uint handle, string xml)
    {
        var stream = await _stream.Task;
        var body = Encoding.UTF8.GetBytes(xml);
        await _writeLock.WaitAsync();
        try
        {
            await stream.WriteAsync(BitConverter.GetBytes(body.Length));
            await stream.WriteAsync(BitConverter.GetBytes(handle));
            await stream.WriteAsync(body);
        }
        finally
        {
            _writeLock.Release();
        }
    }
}

/// <summary>
///     XML-RPC values for the fake server.
/// </summary>
public static class Xml
{
    public static string Bool(bool value) => $"<boolean>{(value ? 1 : 0)}</boolean>";

    public static string Int(int value) => $"<i4>{value}</i4>";

    public static string String(string value) => $"<string>{new XText(value)}</string>";

    public static string Array(params string[] values) =>
        $"<array><data>{string.Concat(values.Select(value => $"<value>{value}</value>"))}</data></array>";
}
