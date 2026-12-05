using System;
using System.IO;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace GbxRemoteNet.XmlRpc;

/// <summary>
///     Handles reading and writing to the XML-RPC server.
/// </summary>
public class XmlRpcIO(Stream stream)
{
    /// <summary>
    ///     Create a new instance using the provided TCP connection.
    /// </summary>
    /// <param name="tcpClient">Instance to an active TCP connection.</param>
    public XmlRpcIO(TcpClient tcpClient) : this(tcpClient.GetStream())
    {
    }

    /// <summary>
    ///     Read a specific number of bytes from the connection.
    ///     This method will always read exactly n amount of bytes, so
    ///     if there is nothing to read until the number of bytes to read
    ///     is fulfilled, it will block.
    /// </summary>
    /// <param name="n">Number of bytes to read.</param>
    /// <returns>The bytes that was read from the connection.</returns>
    public Task<byte[]> ReadBytesAsync(int n) => ReadBytesAsync(n, CancellationToken.None);

    /// <summary>
    ///     Read a specific number of bytes from the connection.
    ///     This method will always read exactly n amount of bytes, so
    ///     if there is nothing to read until the number of bytes to read
    ///     is fulfilled, it will block.
    /// </summary>
    /// <param name="n">Number of bytes to read.</param>
    /// <param name="token">
    ///     The token to monitor for cancellation requests. The default value is
    ///     <see cref="P:System.Threading.CancellationToken.None" />.
    /// </param>
    /// <returns>The bytes that was read from the connection.</returns>
    /// <exception cref="EndOfStreamException">The connection was closed before n bytes arrived.</exception>
    public async Task<byte[]> ReadBytesAsync(int n, CancellationToken token)
    {
        var data = new byte[n];
        await stream.ReadExactlyAsync(data, token).ConfigureAwait(false);
        return data;
    }

    /// <summary>
    ///     Send and write some bytes to the connection.
    /// </summary>
    /// <param name="bytes">The bytes to write.</param>
    /// <returns></returns>
    public Task WriteBytesAsync(byte[] bytes) => WriteBytesAsync(bytes, CancellationToken.None);

    /// <summary>
    ///     Send and write some bytes to the connection.
    /// </summary>
    /// <param name="bytes">The bytes to write.</param>
    /// <param name="token">The token to monitor for cancellation requests.</param>
    /// <returns></returns>
    public async Task WriteBytesAsync(byte[] bytes, CancellationToken token)
    {
        await stream.WriteAsync(bytes, token).ConfigureAwait(false);
        await stream.FlushAsync(token).ConfigureAwait(false);
    }
}