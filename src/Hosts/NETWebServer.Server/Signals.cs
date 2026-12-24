using System.Runtime.InteropServices;

namespace NETWebServer.Server;

/// <summary>
/// Turns system signals into requests for the main thread. Create it before anything else: a
/// signal without a handler ends the process, even while the configuration is still being read.
/// </summary>
internal sealed class Signals : IDisposable
{
    // SIGUSR1 has no name in .NET, but its number on Linux is accepted.
    private const int LinuxUser1 = 10;

    private readonly List<PosixSignalRegistration> _registrations = [];
    private readonly AutoResetEvent _changed = new(false);
    private volatile bool _stop;
    private volatile bool _reload;
    private volatile bool _reopen;

    public Signals()
    {
        On(PosixSignal.SIGINT, () => _stop = true);
        On(PosixSignal.SIGTERM, () => _stop = true);
        On(PosixSignal.SIGQUIT, () => _stop = true);
        On(PosixSignal.SIGHUP, () => _reload = true);
        if (OperatingSystem.IsLinux())
        {
            On((PosixSignal)LinuxUser1, () => _reopen = true);
        }
    }

    /// <summary>Waits for requests and handles them until asked to stop. Repeated signals may be handled once.</summary>
    public void Run(Action reload, Action reopen)
    {
        while (!_stop)
        {
            _changed.WaitOne();
            if (_reload)
            {
                _reload = false;
                reload();
            }

            if (_reopen)
            {
                _reopen = false;
                reopen();
            }
        }
    }

    public void Dispose()
    {
        _registrations.ForEach(r => r.Dispose());
        _changed.Dispose();
    }

    private void On(PosixSignal signal, Action request) => _registrations.Add(PosixSignalRegistration.Create(signal, context =>
    {
        // Cancelling the default action lets the main thread finish and flush the logs.
        context.Cancel = true;
        request();
        _changed.Set();
    }));
}
