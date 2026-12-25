using NETWebServer.Net;

namespace NETWebServer.Http;

/// <summary>
/// The client's connection after it has changed to another protocol, such as WebSocket. One receive
/// and one send may be in progress together.
/// </summary>
public interface IClientTunnel
{
    /// <summary>Waits until something can be received, without holding a buffer.</summary>
    ValueTask<IoResult> WaitForDataAsync();

    /// <summary>Zero bytes mean that the client has finished sending.</summary>
    ValueTask<IoResult> ReceiveAsync(Memory<byte> buffer);

    /// <summary>Sends everything. Returns false if the client is gone.</summary>
    ValueTask<bool> SendAsync(ReadOnlyMemory<byte> data);

    /// <summary>Tells the client that nothing more will be sent.</summary>
    ValueTask ShutdownSendAsync();

    /// <summary>Closes the connection and ends any operation in progress. It may be called from any thread.</summary>
    void Close();
}

/// <summary>What a load balancer in front of the server said about a connection, with the PROXY protocol.</summary>
/// <param name="Source">The real client.</param>
/// <param name="Destination">The address the client connected to.</param>
public sealed record ProxyPreface(ClientAddress Source, ClientAddress Destination);
