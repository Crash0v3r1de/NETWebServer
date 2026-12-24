using NETWebServer.Http;
using NETWebServer.Logging;

namespace NETWebServer.Server;

/// <summary>The open log files. A file that both the old and the new configuration use stays open during a reload.</summary>
internal sealed class ServerLogs(LogPump pump)
{
    private const string ConsoleName = "\0stderr";

    private readonly Lock _lock = new();
    private readonly Dictionary<string, (LogChannel Channel, int Users)> _open = new(LogFiles.Comparer);
    private long _droppedInClosed;

    /// <summary>Entries that were lost since the server started.</summary>
    public long Dropped
    {
        get
        {
            lock (_lock)
            {
                return _droppedInClosed + _open.Values.Sum(o => o.Channel.Dropped);
            }
        }
    }

    /// <summary>Opens the error log of a configuration. The access logs follow when its request settings are built.</summary>
    /// <exception cref="IOException">The file cannot be opened.</exception>
    /// <exception cref="UnauthorizedAccessException">The account may not open the file.</exception>
    public LogSet Open(ServerConfig config) => new(this, config);

    private LogChannel Acquire(string name, Func<LogOutput> open, LogOverflow overflow, int stripes, bool immediate)
    {
        // The file must exist before its identity can be known, so it is always opened first.
        LogOutput output = open();
        string identity = name == ConsoleName ? name : LogFiles.Identity(name);
        lock (_lock)
        {
            if (_open.TryGetValue(identity, out (LogChannel Channel, int Users) found))
            {
                output.Dispose();
                _open[identity] = (found.Channel, found.Users + 1);
                return found.Channel;
            }

            LogChannel channel = pump.Open(output, overflow, stripes, immediate);
            _open.Add(identity, (channel, 1));
            return channel;
        }
    }

    private void Release(LogChannel channel)
    {
        lock (_lock)
        {
            (string identity, (LogChannel _, int users)) = _open.First(o => o.Value.Channel == channel);
            if (users > 1)
            {
                _open[identity] = (channel, users - 1);
                return;
            }

            _open.Remove(identity);
        }

        pump.Close(channel);
        lock (_lock)
        {
            _droppedInClosed += channel.Dropped;
        }
    }

    /// <summary>The logs of one configuration.</summary>
    internal sealed class LogSet : IDisposable
    {
        private readonly ServerLogs _owner;
        private readonly ServerConfig _config;
        private readonly Dictionary<LogChannel, LogOverflow> _channels = [];

        public LogSet(ServerLogs owner, ServerConfig config)
        {
            _owner = owner;
            _config = config;
            ErrorChannel = config.Main.LogToConsole
                ? Add(ConsoleName, () => new ConsoleLogOutput(), LogOverflow.Drop, stripes: 1, immediate: true)
                : Add(config.ErrorLogPath, () => OpenFile(config.ErrorLogPath), LogOverflow.Drop, stripes: 1, immediate: true);
        }

        public LogChannel ErrorChannel { get; }

        public AccessLog OpenAccessLog(AccessLogSpec spec)
        {
            int stripes = Math.Clamp(Environment.ProcessorCount / 4, 1, 4);
            return new AccessLog(spec.Format, Add(spec.Path, () => OpenFile(spec.Path), spec.Overflow, stripes, immediate: false), spec.Condition);
        }

        /// <summary>Applies the settings of files that were open already. Call it when the configuration takes effect.</summary>
        public void Commit(ErrorLog log)
        {
            foreach ((LogChannel channel, LogOverflow overflow) in _channels)
            {
                channel.Change(overflow, _config.Main.LogRotation);
            }

            log.Redirect(ErrorChannel, _config.Main.ErrorLogLevel);
        }

        /// <summary>Closes the files that no other configuration uses.</summary>
        public void Dispose()
        {
            foreach (LogChannel channel in _channels.Keys)
            {
                _owner.Release(channel);
            }

            _channels.Clear();
        }

        private LogChannel Add(string name, Func<LogOutput> open, LogOverflow overflow, int stripes, bool immediate)
        {
            LogChannel channel = _owner.Acquire(name, open, overflow, stripes, immediate);
            if (_channels.TryGetValue(channel, out LogOverflow other))
            {
                // One channel for each real file, whatever names the configuration uses for it. Two
                // writers would rotate the file under each other.
                _owner.Release(channel);
                if (other != overflow)
                {
                    throw new IOException($"\"{name}\" is already in use as \"{channel.Name}\" with a different \"overflow\" setting");
                }
            }
            else
            {
                _channels.Add(channel, overflow);
            }

            return channel;
        }

        private FileLogOutput OpenFile(string path)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            return new FileLogOutput(path, _config.Main.LogRotation);
        }
    }
}
