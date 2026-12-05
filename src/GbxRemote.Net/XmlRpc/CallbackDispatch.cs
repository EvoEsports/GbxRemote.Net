namespace GbxRemoteNet.XmlRpc;

/// <summary>
///     How callbacks reach <see cref="NadeoXmlRpcClient.OnCallback" />.
/// </summary>
public enum CallbackDispatch
{
    /// <summary>
    ///     Every callback runs in a task of its own, as soon as it arrives: handlers run in parallel, and a later callback
    ///     may be handled before an earlier one.
    /// </summary>
    Concurrent,

    /// <summary>
    ///     Callbacks are handled one after another, in the order the server sent them: a slow handler delays the next
    ///     callback, but never a response.
    /// </summary>
    Ordered
}
