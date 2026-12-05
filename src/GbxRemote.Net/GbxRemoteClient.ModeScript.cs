using System;
using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Threading;
using System.Threading.Tasks;
using GbxRemoteNet.Exceptions;
using GbxRemoteNet.Interfaces;
using GbxRemoteNet.XmlRpc;
using GbxRemoteNet.XmlRpc.Packets;
using GbxRemoteNet.XmlRpc.Types;
using Microsoft.Extensions.Logging;

namespace GbxRemoteNet;

public partial class GbxRemoteClient
{
    private readonly ConcurrentDictionary<string, TaskCompletionSource<(JsonElement, XmlRpcBaseType[])>> _msResponses =
        new();

    private static (JsonElement, XmlRpcBaseType[]) ParseModeScriptCallback(MethodCall call)
    {
        var dataArr = (XmlRpcArray) call.Arguments[1];
        var dataStr = (XmlRpcString) dataArr.Values[0];
        using var document = JsonDocument.Parse(dataStr.Value);
        var extraArgs = dataArr.Values[1..];
        return (document.RootElement.Clone(), extraArgs);
    }

    /// <summary>
    ///     Triggered when any ModeScript callback is sent from the server.
    /// </summary>
    public event IGbxRemoteClient.ModeScriptCallbackAction OnModeScriptCallback;

    /// <summary>
    ///     Handle modescript callbacks and parse them.
    /// </summary>
    /// <param name="call"></param>
    /// <returns></returns>
    private async Task HandleModeScriptCallback(MethodCall call)
    {
        if (OnModeScriptCallback is not { } handlers)
            return;

        var (data, _) = ParseModeScriptCallback(call);

        var method = ((XmlRpcString) call.Arguments[0]).Value;
        foreach (IGbxRemoteClient.ModeScriptCallbackAction handler in handlers.GetInvocationList())
        {
            try
            {
                await handler(method, data);
            }
            catch (Exception e)
            {
                _logger?.LogError(e, "A mode script callback handler for {Method} failed", method);
            }
        }
    }

    /// <summary>
    ///     Call a ModeScript method and wait for the response.
    /// </summary>
    /// <param name="method">Name of the method.</param>
    /// <param name="args">Parameters to be passed with the method call.</param>
    /// <returns>Parsed JSON result from the method call.</returns>
    public Task<(JsonElement, XmlRpcBaseType[])> GetModeScriptResponseAsync(string method, params string[] args) =>
        GetModeScriptResponseAsync(method, args, CancellationToken.None);

    /// <summary>
    ///     Call a ModeScript method and wait for the response.
    /// </summary>
    /// <param name="method">Name of the method.</param>
    /// <param name="args">Parameters to be passed with the method call.</param>
    /// <param name="cancellationToken">Stops waiting for the response.</param>
    /// <returns>Parsed JSON result from the method call.</returns>
    /// <exception cref="XmlRpcConnectionClosedException">The connection closed before the response arrived.</exception>
    public async Task<(JsonElement, XmlRpcBaseType[])> GetModeScriptResponseAsync(string method, string[] args,
        CancellationToken cancellationToken)
    {
        var responseId = Guid.NewGuid().ToString();
        var response =
            new TaskCompletionSource<(JsonElement, XmlRpcBaseType[])>(TaskCreationOptions
                .RunContinuationsAsynchronously);
        _msResponses[responseId] = response;
        try
        {
            await TriggerModeScriptEventArrayAsync(method, [..args, responseId]);
            return await response.Task.WaitAsync(cancellationToken);
        }
        finally
        {
            _msResponses.TryRemove(responseId, out _);
        }
    }

    /// <summary>
    ///     Answers a waiting <see cref="GetModeScriptResponseAsync(string, string[], CancellationToken)" /> as the response
    ///     arrives, so a callback handler can wait for one; the response reaches <see cref="OnModeScriptCallback" /> only if
    ///     the options say so.
    /// </summary>
    protected override bool InterceptCallback(MethodCall call)
    {
        if (call.Method != "ManiaPlanet.ModeScriptCallbackArray" || _msResponses.IsEmpty)
            return false;

        var (data, extraArgs) = ParseModeScriptCallback(call);
        if (data.ValueKind != JsonValueKind.Object ||
            !data.TryGetProperty("responseid", out var responseId) ||
            responseId.ValueKind != JsonValueKind.String ||
            !_msResponses.TryRemove(responseId.GetString()!, out var response))
            return false;

        response.TrySetResult((data, extraArgs));
        return !_options.InvokeEventOnModeScriptMethodResponse;
    }

    /// <summary>
    ///     Fails the mode script calls that still wait for a response.
    /// </summary>
    protected override void OnConnectionClosed(Exception error)
    {
        foreach (var responseId in _msResponses.Keys)
        {
            if (_msResponses.TryRemove(responseId, out var response))
                response.TrySetException(new XmlRpcConnectionClosedException(error));
        }
    }

    /// <summary>
    ///     Call a ModeScript method and wait for the response and convert it to a native type.
    /// </summary>
    /// <param name="method">Name of the method.</param>
    /// <param name="responseType">
    ///     Metadata of the response type from a source-generated <c>JsonSerializerContext</c>; reflection-based
    ///     metadata would keep the caller's types in a static cache.
    /// </param>
    /// <param name="args">Parameters to be passed with the method call.</param>
    /// <typeparam name="TResponse">Type of the response data.</typeparam>
    /// <returns>Parsed JSON result from the method call.</returns>
    public Task<TResponse> GetModeScriptResponseAsync<TResponse>(string method, JsonTypeInfo<TResponse> responseType,
        params string[] args) =>
        GetModeScriptResponseAsync(method, responseType, args, CancellationToken.None);

    /// <summary>
    ///     Call a ModeScript method and wait for the response and convert it to a native type.
    /// </summary>
    /// <param name="method">Name of the method.</param>
    /// <param name="responseType">Metadata of the response type from a source-generated <c>JsonSerializerContext</c>.</param>
    /// <param name="args">Parameters to be passed with the method call.</param>
    /// <param name="cancellationToken">Stops waiting for the response.</param>
    /// <typeparam name="TResponse">Type of the response data.</typeparam>
    /// <returns>Parsed JSON result from the method call.</returns>
    public async Task<TResponse> GetModeScriptResponseAsync<TResponse>(string method,
        JsonTypeInfo<TResponse> responseType, string[] args, CancellationToken cancellationToken)
    {
        var (data, _) = await GetModeScriptResponseAsync(method, args, cancellationToken);

        return data.Deserialize(responseType);
    }

    /// <summary>
    ///     Call a ModeScript method and wait for the response and convert it to a native type.
    /// </summary>
    /// <param name="method">Name of the method.</param>
    /// <param name="responseType">Metadata of the response type from a source-generated <c>JsonSerializerContext</c>.</param>
    /// <param name="args">Parameters to be passed with the method call.</param>
    /// <typeparam name="TResponse">Type of the response data.</typeparam>
    /// <typeparam name="TExtraArg">Type of the extra argument of the callback.</typeparam>
    /// <returns>Parsed JSON result from the method call.</returns>
    /// <exception cref="XmlRpcResponseException">The response has no extra argument.</exception>
    public async Task<(TResponse, TExtraArg)> GetModeScriptResponseAsync<TResponse, TExtraArg>(string method,
        JsonTypeInfo<TResponse> responseType, params string[] args)
    {
        var (data, extraArg) = await GetModeScriptResponseAsync(method, args);
        var dataNative = data.Deserialize(responseType);

        if (extraArg.Length < 1)
            throw new XmlRpcResponseException("The response does not contain an extra argument.");

        var extraArgNative = XmlRpcTypes.ToNativeValue<TExtraArg>(extraArg[0]);

        return (dataNative, (TExtraArg) extraArgNative);
    }
}
