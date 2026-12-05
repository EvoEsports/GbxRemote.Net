using System;
using System.IO;

namespace GbxRemoteNet.Exceptions;

/// <summary>
///     The connection to the XML-RPC server was closed while a call waited for its response.
/// </summary>
public class XmlRpcConnectionClosedException(Exception innerException = null)
    : IOException("The connection to the XML-RPC server was closed.", innerException);
