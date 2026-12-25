using System.IO.Pipes;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using NETWebServer.Php.Contracts;
using NETWebServer.Platform;

namespace NETWebServer.PhpHost;

/// <summary>Answers questions about the pool. Only the account of the web server can connect.</summary>
internal sealed class StatusServer : IDisposable
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(5);

    private readonly PhpPool _pool;
    private readonly Func<PoolStatus> _status;
    private readonly Action _reload;
    private readonly CancellationTokenSource _stop = new();
    private readonly NamedPipeServerStream? _pipe;
    private readonly Socket? _listener;

    /// <param name="pool">Names the pipe or socket.</param>
    /// <param name="status">Gets the state.</param>
    /// <param name="reload">Called when the web server has a new configuration.</param>
    /// <exception cref="IOException">The pipe or socket cannot be created.</exception>
    /// <exception cref="UnauthorizedAccessException">The name is in use.</exception>
    public StatusServer(PhpPool pool, Func<PoolStatus> status, Action reload)
    {
        _pool = pool;
        _status = status;
        _reload = reload;
        if (OperatingSystem.IsWindows())
        {
            _pipe = CreatePipe();
            _ = Task.Run(ServePipeAsync);
        }
        else
        {
            _listener = LocalSocket.Listen(pool.StatusSocket, forGroup: true);
            _ = Task.Run(ServeSocketAsync);
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        _pipe?.Dispose();
        if (_listener is not null)
        {
            _listener.Dispose();
            File.Delete(_pool.StatusSocket);
        }
    }

    [SupportedOSPlatform("windows")]
    private NamedPipeServerStream CreatePipe()
    {
        using var self = WindowsIdentity.GetCurrent();
        SecurityIdentifier client = _pool.Mode == PhpMode.Development ? self.User! : ServiceAccount.SidOf(PhpPool.WebServerService);
        var security = new PipeSecurity();
        security.SetOwner(self.User!);
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null), PipeAccessRights.FullControl, AccessControlType.Deny));
        security.AddAccessRule(new PipeAccessRule(client, PipeAccessRights.ReadWrite | PipeAccessRights.Synchronize, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(self.User!, PipeAccessRights.FullControl, AccessControlType.Allow));
        return NamedPipeServerStreamAcl.Create(
            _pool.StatusPipe, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance, PoolStatus.MaxBytes, PoolStatus.MaxBytes, security);
    }

    private async Task ServePipeAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                await _pipe!.WaitForConnectionAsync(_stop.Token).ConfigureAwait(false);
                await AnswerAsync(_pipe).ConfigureAwait(false);
                _pipe.Disconnect();
            }
            catch (Exception e) when (e is IOException or InvalidOperationException or OperationCanceledException)
            {
                Disconnect();
            }
        }
    }

    private void Disconnect()
    {
        try
        {
            _pipe!.Disconnect();
        }
        catch (Exception e) when (e is IOException or InvalidOperationException)
        {
            // Nobody was connected, or the pipe is closed.
        }
    }

    private async Task ServeSocketAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                using Socket client = await _listener!.AcceptAsync(_stop.Token).ConfigureAwait(false);
                using var stream = new NetworkStream(client);
                await AnswerAsync(stream).ConfigureAwait(false);
            }
            catch (Exception e) when (e is IOException or SocketException or ObjectDisposedException or OperationCanceledException)
            {
                // The client has gone, or the pool stops.
            }
        }
    }

    private async Task AnswerAsync(Stream stream)
    {
        using var patience = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        patience.CancelAfter(Patience);
        byte[] request = new byte[1];
        if (await stream.ReadAsync(request, patience.Token).ConfigureAwait(false) == 0)
        {
            return;
        }

        if (request[0] == PoolRequest.Reload)
        {
            _reload();
        }

        await stream.WriteAsync(_status().ToBytes(), patience.Token).ConfigureAwait(false);

        // Closing a pipe drops what was not read yet, so wait until the client has closed it.
        _ = await stream.ReadAsync(request, patience.Token).ConfigureAwait(false);
    }
}
