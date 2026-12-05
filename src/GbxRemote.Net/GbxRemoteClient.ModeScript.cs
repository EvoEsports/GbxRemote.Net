using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using GbxRemoteNet.Exceptions;
using GbxRemoteNet.Interfaces;
using GbxRemoteNet.XmlRpc;
using GbxRemoteNet.XmlRpc.Packets;
using GbxRemoteNet.XmlRpc.Types;
using Newtonsoft.Json.Linq;

namespace GbxRemoteNet;

public partial class GbxRemoteClient
{
    private readonly ConcurrentDictionary<string, TaskCompletionSource<(JObject, XmlRpcBaseType[])>> _msResponses =
        new();

    private (JObject, XmlRpcBaseType[]) ParseModeScriptCallback(MethodCall call)
    {
        var dataArr = (XmlRpcArray) call.Arguments[1];
        var dataStr = (XmlRpcString) dataArr.Values[0];
        var responseData = JObject.Parse(dataStr.Value);
        var extraArgs = dataArr.Values[1..];
        return (responseData, extraArgs);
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
    private Task HandleModeScriptCallback(MethodCall call)
    {
        var (data, extraArgs) = ParseModeScriptCallback(call);

        if (data.ContainsKey("responseid"))
        {
            var responseId = data["responseid"].Value<string>();
            if (_msResponses.TryRemove(responseId, out var response))
            {
                // we have a modescript callback response
                response.TrySetResult((data, extraArgs));

                if (!_options.InvokeEventOnModeScriptMethodResponse)
                    return Task.CompletedTask;
            }
        }

        // invoke the generic event
        OnModeScriptCallback?.Invoke(
            ((XmlRpcString) call.Arguments[0]).Value,
            data
        );

        return Task.CompletedTask;
    }

    /// <summary>
    ///     Call a ModeScript method and wait for the response.
    /// </summary>
    /// <param name="method">Name of the method.</param>
    /// <param name="args">Parameters to be passed with the method call.</param>
    /// <returns>Parsed JSON result from the method call.</returns>
    public Task<(JObject, XmlRpcBaseType[])> GetModeScriptResponseAsync(string method, params string[] args) =>
        GetModeScriptResponseAsync(method, args, CancellationToken.None);

    /// <summary>
    ///     Call a ModeScript method and wait for the response.
    /// </summary>
    /// <param name="method">Name of the method.</param>
    /// <param name="args">Parameters to be passed with the method call.</param>
    /// <param name="cancellationToken">Stops waiting for the response.</param>
    /// <returns>Parsed JSON result from the method call.</returns>
    /// <exception cref="XmlRpcConnectionClosedException">The connection closed before the response arrived.</exception>
    public async Task<(JObject, XmlRpcBaseType[])> GetModeScriptResponseAsync(string method, string[] args,
        CancellationToken cancellationToken)
    {
        var responseId = Guid.NewGuid().ToString();
        var response =
            new TaskCompletionSource<(JObject, XmlRpcBaseType[])>(TaskCreationOptions.RunContinuationsAsynchronously);
        _msResponses[responseId] = response;
        try
        {
            await TriggerModeScriptEventArrayAsync(method, [..args, responseId]).ConfigureAwait(false);
            return await response.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _msResponses.TryRemove(responseId, out _);
        }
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
    /// <param name="args">Parameters to be passed with the method call.</param>
    /// <typeparam name="TResponse">Type of the response data.</typeparam>
    /// <returns>Parsed JSON result from the method call.</returns>
    /// <exception cref="InvalidOperationException"></exception>
    public async Task<TResponse> GetModeScriptResponseAsync<TResponse>(string method, params string[] args)
    {
        var (data, _) = await GetModeScriptResponseAsync(method, args);

        return data.ToObject<TResponse>();
    }

    /// <summary>
    ///     Call a ModeScript method and wait for the response and convert it to a native type.
    /// </summary>
    /// <param name="method">Name of the method.</param>
    /// <param name="args">Parameters to be passed with the method call.</param>
    /// <typeparam name="TResponse">Type of the response data.</typeparam>
    /// <typeparam name="TExtraArg">Type of the extra argument of the callback.</typeparam>
    /// <returns>Parsed JSON result from the method call.</returns>
    /// <exception cref="InvalidOperationException"></exception>
    public async Task<(TResponse, TExtraArg)> GetModeScriptResponseAsync<TResponse, TExtraArg>(string method,
        params string[] args)
    {
        var (data, extraArg) = await GetModeScriptResponseAsync(method, args);
        var dataNative = data.ToObject<TResponse>();

        if (extraArg.Length < 1)
            throw new XmlRpcResponseException("The response does not contain an extra argument.");

        var extraArgNative = XmlRpcTypes.ToNativeValue<TExtraArg>(extraArg[0]);

        return (dataNative, (TExtraArg) extraArgNative);
    }
}
