using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using GbxRemoteNet.Exceptions;
using GbxRemoteNet.Interfaces.XmlRpc;
using GbxRemoteNet.XmlRpc.Packets;
using GbxRemoteNet.XmlRpc.Types;
using Microsoft.Extensions.Logging;

namespace GbxRemoteNet.XmlRpc;

/// <summary>
///     Client for the XML-RPC protocol of Nadeo's dedicated servers. Callbacks reach <see cref="OnCallback" /> in parallel,
///     or in the order the server sent them (<see cref="CallbackDispatch" />). Everything the client runs in the background
///     (the receive loop, the callback handlers) ends when it disconnects, and <see cref="DisposeAsync" /> waits for it, so
///     a disposed client keeps nothing alive.
/// </summary>
/// <param name="host">The server's host name or address.</param>
/// <param name="port">The server's XML-RPC port.</param>
/// <param name="logger">Logs the connection and, at trace level, every message.</param>
/// <param name="callbackDispatch">Whether callbacks are handled in parallel or one after another.</param>
public class NadeoXmlRpcClient(
    string host,
    int port,
    ILogger logger = null,
    CallbackDispatch callbackDispatch = CallbackDispatch.Concurrent) : INadeoXmlRpcClient
{
    private static readonly TimeSpan ConnectHeaderTimeout = TimeSpan.FromSeconds(1);

    private readonly Lock _gate = new();
    private readonly AsyncLocal<bool> _inCallback = new();
    private Task _callbacksDone = Task.CompletedTask;
    private Task _closing = Task.CompletedTask;
    private Connection _connection;
    private uint _handler = 0x80000000;

    public event INadeoXmlRpcClient.TaskAction OnConnected;

    public event INadeoXmlRpcClient.CallbackAction OnCallback;

    public event INadeoXmlRpcClient.TaskAction OnDisconnected;

    public bool IsConnected => Volatile.Read(ref _connection) is not null;

    public async Task<bool> ConnectAsync(int retries = 0, int retryTimeout = 1000,
        CancellationToken cancellationToken = default)
    {
        if (IsConnected)
            throw new InvalidOperationException("The client is already connected.");

        logger?.LogDebug("Client connecting to the remote XML-RPC server");
        var tcpClient = await OpenAsync(retries, retryTimeout, cancellationToken);
        if (tcpClient is null)
            return false;

        var io = new XmlRpcIO(tcpClient);
        ConnectHeader header;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(ConnectHeaderTimeout);
            header = await ConnectHeader.FromIOAsync(io, timeout.Token);
        }
        catch (Exception e) when (!cancellationToken.IsCancellationRequested)
        {
            tcpClient.Dispose();
            logger?.LogError("Failed to get the connect header: {Msg}", e.Message);
            return false;
        }
        catch
        {
            tcpClient.Dispose();
            throw;
        }

        if (!header.IsValid)
        {
            tcpClient.Dispose();
            logger?.LogError("Client is using an invalid header protocol: {Protocol}", header.Protocol);
            throw new InvalidProtocolException(header.Protocol);
        }

        var connection = new Connection(tcpClient, io);
        lock (_gate)
        {
            if (_connection is not null)
            {
                connection.Close();
                throw new InvalidOperationException("The client is already connected.");
            }

            // Started under the gate, so whoever closes the connection finds its loops.
            _connection = connection;
            _callbacksDone = connection.CallbackLoop = Task.Run(() => RunCallbacksAsync(connection), CancellationToken.None);
            connection.ReceiveLoop = Task.Run(() => ReceiveLoopAsync(connection), CancellationToken.None);
        }

        logger?.LogDebug("Client connected to the XML-RPC server at {Host}:{Port}", host, port);
        await RaiseAsync(OnConnected, nameof(OnConnected));
        return true;
    }

    public Task DisconnectAsync() => CloseAsync(null, null, false);

    public Task<uint> GetNextHandle()
    {
        lock (_gate)
        {
            if (_handler + 1 == 0xffffffff)
                _handler = 0x80000000;

            logger?.LogTrace("Next handler value: {Handler}", _handler);
            return Task.FromResult(_handler++);
        }
    }

    public Task<ResponseMessage> CallAsync(string method, params XmlRpcBaseType[] args) =>
        CallAsync(method, args, CancellationToken.None);

    public async Task<ResponseMessage> CallAsync(string method, XmlRpcBaseType[] args,
        CancellationToken cancellationToken)
    {
        var connection = Volatile.Read(ref _connection) ??
                         throw new InvalidOperationException(
                             "Client is not connected. Failed to call remote XMLRPC method.");

        var handle = await GetNextHandle();
        MethodCall call = new(method, handle, args);

        logger?.LogTrace("Calling remote method: {Method}", method);
        logger?.LogTrace("================== CALL START ==================");
        logger?.LogTrace("{Xml}", call.Call.MainDocument.ToString());
        logger?.LogTrace("================== CALL END ==================");

        var response = new TaskCompletionSource<ResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        connection.Pending[handle] = response;
        try
        {
            // A connection that closed before the call was registered never fails it, so check after registering.
            if (connection.IsClosed)
                throw new XmlRpcConnectionClosedException();

            await connection.WriteAsync(await call.Serialize(), cancellationToken);
            return await response.Task.WaitAsync(cancellationToken);
        }
        // Closing the socket ends a write with any of these; only the caller's own cancellation stays one.
        catch (Exception e) when (connection.IsClosed && e is not XmlRpcConnectionClosedException &&
                                  (e is IOException or ObjectDisposedException ||
                                   (e is OperationCanceledException && !cancellationToken.IsCancellationRequested)))
        {
            throw new XmlRpcConnectionClosedException(e);
        }
        finally
        {
            connection.Pending.TryRemove(handle, out _);
        }
    }

    /// <summary>
    ///     Disconnects and waits for the callback handlers that still run.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        await DisconnectAsync();
        if (!_inCallback.Value)
            await Volatile.Read(ref _callbacksDone);
        GC.SuppressFinalize(this);
    }

    /// <summary>
    ///     Called when the connection closed, after the pending calls failed and before <see cref="OnDisconnected" />.
    /// </summary>
    /// <param name="error">Why the connection closed, or null if it was disconnected.</param>
    protected virtual void OnConnectionClosed(Exception error)
    {
    }

    /// <summary>
    ///     Sees every callback as it arrives, before the ordered delivery to <see cref="OnCallback" />: for answers a call
    ///     waits for, which must not queue behind the handler that waits. Runs on the receive loop, so it must be quick.
    /// </summary>
    /// <param name="call">The callback.</param>
    /// <returns>Whether the callback was handled and must not reach <see cref="OnCallback" />.</returns>
    protected virtual bool InterceptCallback(MethodCall call) => false;

    private async Task<TcpClient> OpenAsync(int retries, int retryTimeout, CancellationToken cancellationToken)
    {
        while (true)
        {
            var tcpClient = new TcpClient();
            try
            {
                await tcpClient.ConnectAsync(host, port, cancellationToken);
                return tcpClient;
            }
            catch (Exception e) when (!cancellationToken.IsCancellationRequested)
            {
                tcpClient.Dispose();
                logger?.LogError("Failed to connect to the server: {Msg}", e.Message);
            }
            catch
            {
                tcpClient.Dispose();
                throw;
            }

            if (--retries < 0)
                return null;

            await Task.Delay(retryTimeout, cancellationToken);
        }
    }

    /// <summary>
    ///     Handles all responses from the XML-RPC server until the connection closes.
    /// </summary>
    private async Task ReceiveLoopAsync(Connection connection)
    {
        logger?.LogDebug("Receive loop initiated");
        Exception error;
        try
        {
            while (true)
            {
                var response = await ResponseMessage.FromIOAsync(connection.IO, connection.Token);

                logger?.LogTrace("================== MESSAGE START ==================");
                logger?.LogTrace("Message length: {Length}", response.Header.MessageLength);
                logger?.LogTrace("Handle: {Handle}", response.Header.Handle);
                logger?.LogTrace("Is callback: {IsCallback}", response.Header.IsCallback);
                logger?.LogTrace("{Xml}", response.MessageXml.ToString());
                logger?.LogTrace("================== MESSAGE END ==================");

                if (response.IsCallback)
                    Enqueue(connection, new MethodCall(response));
                else if (connection.Pending.TryRemove(response.Header.Handle, out var pending))
                    pending.TrySetResult(response);
            }
        }
        catch (Exception) when (connection.IsClosed)
        {
            return;
        }
        catch (Exception e)
        {
            error = e;
        }

        logger?.LogError("Receive loop raised an exception: {Msg}", error.Message);
        await CloseAsync(connection, error, true);
    }

    /// <summary>
    ///     Closes the connection once: the receive loop ends, pending calls fail, callback handlers finish, then
    ///     <see cref="OnDisconnected" /> runs. Everyone else waits for whoever closes it.
    /// </summary>
    /// <param name="expected">The connection to close; null for the current one.</param>
    /// <param name="error">Why it closes, or null if it was disconnected.</param>
    /// <param name="fromReceiveLoop">Whether the receive loop closes it, which must not wait for itself.</param>
    private async Task CloseAsync(Connection expected, Exception error, bool fromReceiveLoop)
    {
        Connection connection;
        TaskCompletionSource closed = null;
        Task closing;
        lock (_gate)
        {
            connection = _connection;
            if (connection is not null && (expected is null || connection == expected))
            {
                _connection = null;
                closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _closing = closed.Task;
            }

            closing = _closing;
        }

        // A callback handler that disconnects must not wait for the handlers, which include itself.
        if (closed is null)
        {
            if (!fromReceiveLoop && !_inCallback.Value)
                await closing;
            return;
        }

        try
        {
            logger?.LogDebug("Client is disconnecting from XML-RPC server");
            connection.Close();
            if (!fromReceiveLoop)
                await connection.ReceiveLoop;

            connection.FailPending(error);
            OnConnectionClosed(error);

            // The callbacks that arrived are still delivered; a handler that disconnects doesn't wait for itself.
            connection.Callbacks.Writer.TryComplete();
            if (!_inCallback.Value)
                await connection.CallbackLoop;

            await RaiseAsync(OnDisconnected, nameof(OnDisconnected));
            logger?.LogDebug("Client disconnected from XML-RPC server");
        }
        finally
        {
            closed.SetResult();
        }
    }

    /// <summary>
    ///     Queues a callback for the ordered delivery, unless <see cref="InterceptCallback" /> handles it.
    /// </summary>
    private void Enqueue(Connection connection, MethodCall call)
    {
        try
        {
            if (InterceptCallback(call))
                return;
        }
        catch (Exception e)
        {
            logger?.LogError(e, "Intercepting the callback {Method} failed", call.Method);
        }

        connection.Callbacks.Writer.TryWrite(call);
    }

    /// <summary>
    ///     Delivers the callbacks of a connection off the receive loop, one after another or each in a task of its own,
    ///     until the connection closed, the queue is empty and the handlers finished.
    /// </summary>
    private async Task RunCallbacksAsync(Connection connection)
    {
        _inCallback.Value = true;
        var running = new ConcurrentDictionary<Task, byte>();
        await foreach (var call in connection.Callbacks.Reader.ReadAllAsync())
        {
            if (callbackDispatch == CallbackDispatch.Ordered)
            {
                await InvokeCallbackAsync(call);
                continue;
            }

            var task = Task.Run(() => InvokeCallbackAsync(call), CancellationToken.None);
            running.TryAdd(task, 0);
            _ = task.ContinueWith(static (done, state) => ((ConcurrentDictionary<Task, byte>)state).TryRemove(done, out _),
                running, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }

        while (!running.IsEmpty)
            await Task.WhenAll(running.Keys);
    }

    private async Task InvokeCallbackAsync(MethodCall call)
    {
        if (OnCallback is not { } handlers)
            return;

        foreach (INadeoXmlRpcClient.CallbackAction handler in handlers.GetInvocationList())
        {
            try
            {
                await handler(call);
            }
            catch (Exception e)
            {
                logger?.LogError(e, "A callback handler for {Method} failed", call.Method);
            }
        }
    }

    private async Task RaiseAsync(INadeoXmlRpcClient.TaskAction handlers, string name)
    {
        if (handlers is null)
            return;

        foreach (INadeoXmlRpcClient.TaskAction handler in handlers.GetInvocationList())
        {
            try
            {
                await handler();
            }
            catch (Exception e)
            {
                logger?.LogError(e, "An {Event} handler failed", name);
            }
        }
    }

    /// <summary>
    ///     One TCP connection with its receive loop, its queue of callbacks and the calls waiting for a response.
    /// </summary>
    private sealed class Connection(TcpClient tcpClient, XmlRpcIO io)
    {
        private readonly CancellationTokenSource _closed = new();
        private readonly SemaphoreSlim _writeLock = new(1, 1);

        public XmlRpcIO IO { get; } = io;

        public ConcurrentDictionary<uint, TaskCompletionSource<ResponseMessage>> Pending { get; } = new();

        public Task ReceiveLoop { get; set; } = Task.CompletedTask;

        public Channel<MethodCall> Callbacks { get; } =
            Channel.CreateUnbounded<MethodCall>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });

        public Task CallbackLoop { get; set; } = Task.CompletedTask;

        public CancellationToken Token => _closed.Token;

        public bool IsClosed => _closed.IsCancellationRequested;

        /// <summary>
        ///     Writes one message; messages never interleave. A cancelled call stops waiting for its turn, but a write
        ///     that started finishes, so the stream stays intact.
        /// </summary>
        public async Task WriteAsync(byte[] data, CancellationToken cancellationToken)
        {
            await _writeLock.WaitAsync(cancellationToken);
            try
            {
                await IO.WriteBytesAsync(data, _closed.Token);
            }
            finally
            {
                _writeLock.Release();
            }
        }

        /// <summary>
        ///     Cancels the receive loop and closes the socket, which ends any read or write in progress.
        /// </summary>
        public void Close()
        {
            _closed.Cancel();
            tcpClient.Dispose();
        }

        public void FailPending(Exception error)
        {
            foreach (var handle in Pending.Keys)
            {
                if (Pending.TryRemove(handle, out var pending))
                    pending.TrySetException(new XmlRpcConnectionClosedException(error));
            }
        }
    }
}
