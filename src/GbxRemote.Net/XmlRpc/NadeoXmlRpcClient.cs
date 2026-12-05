using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using GbxRemoteNet.Exceptions;
using GbxRemoteNet.Interfaces.XmlRpc;
using GbxRemoteNet.XmlRpc.Packets;
using GbxRemoteNet.XmlRpc.Types;
using Microsoft.Extensions.Logging;

namespace GbxRemoteNet.XmlRpc;

/// <summary>
///     Client for the XML-RPC protocol of Nadeo's dedicated servers. Everything the client runs in the background (the
///     receive loop, callback handlers) ends when it disconnects, and <see cref="DisposeAsync" /> waits for it, so a
///     disposed client keeps nothing alive.
/// </summary>
public class NadeoXmlRpcClient(string host, int port, ILogger logger = null) : INadeoXmlRpcClient
{
    private static readonly TimeSpan ConnectHeaderTimeout = TimeSpan.FromSeconds(1);

    private readonly ConcurrentDictionary<Task, byte> _callbacks = new();
    private readonly Lock _gate = new();
    private readonly AsyncLocal<bool> _inCallback = new();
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
        var tcpClient = await OpenAsync(retries, retryTimeout, cancellationToken).ConfigureAwait(false);
        if (tcpClient is null)
            return false;

        var io = new XmlRpcIO(tcpClient);
        ConnectHeader header;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(ConnectHeaderTimeout);
            header = await ConnectHeader.FromIOAsync(io, timeout.Token).ConfigureAwait(false);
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

            // Started under the gate, so whoever closes the connection finds its loop.
            _connection = connection;
            connection.ReceiveLoop = Task.Run(() => ReceiveLoopAsync(connection), CancellationToken.None);
        }

        logger?.LogDebug("Client connected to the XML-RPC server at {Host}:{Port}", host, port);
        await RaiseAsync(OnConnected, nameof(OnConnected)).ConfigureAwait(false);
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

        var handle = await GetNextHandle().ConfigureAwait(false);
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

            await connection.WriteAsync(await call.Serialize().ConfigureAwait(false), cancellationToken)
                .ConfigureAwait(false);
            return await response.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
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
        await DisconnectAsync().ConfigureAwait(false);
        await DrainCallbacksAsync().ConfigureAwait(false);
        GC.SuppressFinalize(this);
    }

    /// <summary>
    ///     Called when the connection closed, after the pending calls failed and before <see cref="OnDisconnected" />.
    /// </summary>
    /// <param name="error">Why the connection closed, or null if it was disconnected.</param>
    protected virtual void OnConnectionClosed(Exception error)
    {
    }

    private async Task<TcpClient> OpenAsync(int retries, int retryTimeout, CancellationToken cancellationToken)
    {
        while (true)
        {
            var tcpClient = new TcpClient();
            try
            {
                await tcpClient.ConnectAsync(host, port, cancellationToken).ConfigureAwait(false);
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

            await Task.Delay(retryTimeout, cancellationToken).ConfigureAwait(false);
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
                var response = await ResponseMessage.FromIOAsync(connection.IO, connection.Token)
                    .ConfigureAwait(false);

                logger?.LogTrace("================== MESSAGE START ==================");
                logger?.LogTrace("Message length: {Length}", response.Header.MessageLength);
                logger?.LogTrace("Handle: {Handle}", response.Header.Handle);
                logger?.LogTrace("Is callback: {IsCallback}", response.Header.IsCallback);
                logger?.LogTrace("{Xml}", response.MessageXml.ToString());
                logger?.LogTrace("================== MESSAGE END ==================");

                if (response.IsCallback)
                    Dispatch(new MethodCall(response));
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
        await CloseAsync(connection, error, true).ConfigureAwait(false);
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
                await closing.ConfigureAwait(false);
            return;
        }

        try
        {
            logger?.LogDebug("Client is disconnecting from XML-RPC server");
            connection.Close();
            if (!fromReceiveLoop)
                await connection.ReceiveLoop.ConfigureAwait(false);

            connection.FailPending(error);
            OnConnectionClosed(error);
            await DrainCallbacksAsync().ConfigureAwait(false);
            await RaiseAsync(OnDisconnected, nameof(OnDisconnected)).ConfigureAwait(false);
            logger?.LogDebug("Client disconnected from XML-RPC server");
        }
        finally
        {
            closed.SetResult();
        }
    }

    /// <summary>
    ///     Runs the callback handlers off the receive loop, so a slow handler doesn't hold back responses.
    /// </summary>
    private void Dispatch(MethodCall call)
    {
        var task = Task.Run(() => InvokeCallbackAsync(call), CancellationToken.None);
        _callbacks.TryAdd(task, 0);
        task.ContinueWith(static (done, state) => ((ConcurrentDictionary<Task, byte>)state).TryRemove(done, out _),
            _callbacks, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private async Task InvokeCallbackAsync(MethodCall call)
    {
        _inCallback.Value = true;
        if (OnCallback is not { } handlers)
            return;

        foreach (INadeoXmlRpcClient.CallbackAction handler in handlers.GetInvocationList())
        {
            try
            {
                await handler(call).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                logger?.LogError(e, "A callback handler for {Method} failed", call.Method);
            }
        }
    }

    /// <summary>
    ///     Waits for the callback handlers that run, unless a handler asks, which would wait for itself.
    /// </summary>
    private async Task DrainCallbacksAsync()
    {
        if (_inCallback.Value)
            return;

        while (!_callbacks.IsEmpty)
            await Task.WhenAll(_callbacks.Keys).ConfigureAwait(false);
    }

    private async Task RaiseAsync(INadeoXmlRpcClient.TaskAction handlers, string name)
    {
        if (handlers is null)
            return;

        foreach (INadeoXmlRpcClient.TaskAction handler in handlers.GetInvocationList())
        {
            try
            {
                await handler().ConfigureAwait(false);
            }
            catch (Exception e)
            {
                logger?.LogError(e, "An {Event} handler failed", name);
            }
        }
    }

    /// <summary>
    ///     One TCP connection with its receive loop and the calls waiting for a response.
    /// </summary>
    private sealed class Connection(TcpClient tcpClient, XmlRpcIO io)
    {
        private readonly CancellationTokenSource _closed = new();
        private readonly SemaphoreSlim _writeLock = new(1, 1);

        public XmlRpcIO IO { get; } = io;

        public ConcurrentDictionary<uint, TaskCompletionSource<ResponseMessage>> Pending { get; } = new();

        public Task ReceiveLoop { get; set; } = Task.CompletedTask;

        public CancellationToken Token => _closed.Token;

        public bool IsClosed => _closed.IsCancellationRequested;

        /// <summary>
        ///     Writes one message; messages never interleave. A cancelled call stops waiting for its turn, but a write
        ///     that started finishes, so the stream stays intact.
        /// </summary>
        public async Task WriteAsync(byte[] data, CancellationToken cancellationToken)
        {
            await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await IO.WriteBytesAsync(data, _closed.Token).ConfigureAwait(false);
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
