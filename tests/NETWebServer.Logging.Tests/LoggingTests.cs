using System.IO.Compression;
using System.Text;
using System.Text.Json;
using NETWebServer.Core;

namespace NETWebServer.Logging.Tests;

public sealed class LoggingTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("nws-log-").FullName;

    public void Dispose() => Directory.Delete(_directory, true);

    private string PathOf(string name) => Path.Combine(_directory, name);

    private static string Text(ReadOnlySpan<byte> input)
    {
        var writer = new ByteWriter(new byte[4096]);
        LogEscape.Text(ref writer, input);
        return Encoding.UTF8.GetString(writer.Written);
    }

    [Fact]
    public void Text_escape_leaves_no_way_to_forge_a_line()
    {
        Assert.Equal("a\\x0A\\x22b\\x5C\\xC3\\xA9\\x7F", Text("a\n\"b\\\u00e9\x7f"u8));
        byte[] all = [.. Enumerable.Range(0, 256).Select(i => (byte)i)];
        Assert.All(Text(all), c => Assert.InRange(c, ' ', '~'));
    }

    [Fact]
    public void Json_escape_is_always_valid_json()
    {
        var random = new Random(3);
        byte[] input = new byte[40];
        for (int i = 0; i < 20_000; i++)
        {
            random.NextBytes(input);
            var writer = new ByteWriter(new byte[1024]);
            writer.Append((byte)'"');
            int limit = random.Next(10, 300);
            LogEscape.Json(ref writer, input, limit);
            Assert.InRange(writer.Length, 1, limit + 1);
            writer.Append((byte)'"');
            using JsonDocument parsed = JsonDocument.Parse(writer.Written.ToArray());
            Assert.Equal(JsonValueKind.String, parsed.RootElement.ValueKind);
        }

        var known = new ByteWriter(new byte[64]);
        LogEscape.Json(ref known, "é\n\xff"u8);
        Assert.Equal("é\\nÿ", Encoding.UTF8.GetString(known.Written));
    }

    [Fact]
    public async Task Every_entry_is_written_once_and_whole()
    {
        string path = PathOf("a.log");
        using (var pump = new LogPump())
        {
            LogChannel channel = pump.Open(new FileLogOutput(path), LogOverflow.Wait, stripes: 4);
            await Task.WhenAll(Enumerable.Range(0, 8).Select(t => Task.Run(() =>
            {
                for (int i = 0; i < 20_000; i++)
                {
                    Assert.True(channel.Write(Encoding.ASCII.GetBytes($"{t}:{i}\n")));
                }
            })));
        }

        string[] lines = File.ReadAllLines(path);
        Assert.Equal(160_000, lines.Length);
        Assert.Equal(160_000, lines.Distinct().Count());
    }

    [Fact]
    public async Task A_busy_log_does_not_hold_up_the_others()
    {
        using var pump = new LogPump();
        LogChannel busy = pump.Open(new FileLogOutput(PathOf("busy.log")), LogOverflow.Wait);
        using var stop = new CancellationTokenSource();
        Task[] writers = [.. Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
        {
            while (!stop.IsCancellationRequested)
            {
                busy.Write("a line that keeps the log thread busy all the time\n"u8);
            }
        }))];
        try
        {
            for (int i = 0; i < 20; i++)
            {
                LogChannel other = pump.Open(new FileLogOutput(PathOf("other.log")), LogOverflow.Drop, immediate: true);
                other.Write("x\n"u8);
                await Task.Run(() => busy.Change(LogOverflow.Wait, null), TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
                for (int wait = 0; wait < 200 && new FileInfo(PathOf("other.log")).Length < 2 * (i + 1); wait++)
                {
                    await Task.Delay(20, TestContext.Current.CancellationToken);
                }

                Assert.Equal(2 * (i + 1), new FileInfo(PathOf("other.log")).Length);
                pump.Close(other);
            }
        }
        finally
        {
            await stop.CancelAsync();
            await Task.WhenAll(writers);
        }
    }

    [Fact]
    public async Task A_stuck_disk_drops_and_counts_but_never_blocks()
    {
        var output = new StuckOutput();
        using var pump = new LogPump();
        LogChannel channel = pump.Open(output, LogOverflow.Drop);
        byte[] entry = new byte[1000];
        Task<int> writer = Task.Run(() => Enumerable.Range(0, 10_000).Count(_ => channel.Write(entry)));
        int accepted = await writer.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.InRange(accepted, LogChannel.MaxExtraBytes / 1100, LogChannel.MaxExtraBytes / 1000 + 200);
        Assert.Equal(10_000 - accepted, channel.Dropped);
        output.Release.Set();
    }

    [Fact]
    public async Task Waiting_logs_block_until_there_is_room()
    {
        var output = new StuckOutput();
        using var pump = new LogPump();
        LogChannel channel = pump.Open(output, LogOverflow.Wait);
        byte[] entry = new byte[1000];
        Task writer = Task.Run(() =>
        {
            for (int i = 0; i < 20_000; i++)
            {
                Assert.True(channel.Write(entry));
            }
        });
        await Task.Delay(1000);
        Assert.False(writer.IsCompleted);
        output.Release.Set();
        await writer.WaitAsync(TimeSpan.FromSeconds(10));
        pump.Close(channel);
        Assert.Equal(20_000_000, output.Bytes);
        Assert.Equal(0, channel.Dropped);
    }

    [Fact]
    public void A_failing_output_is_reported_and_recovers()
    {
        var output = new FailingOutput { Fail = true };
        using var failed = new CountdownEvent(1);
        using var pump = new LogPump { OnWriteFailed = (_, _) => failed.Signal() };
        LogChannel channel = pump.Open(output, LogOverflow.Drop, immediate: true);
        channel.Write("a\n"u8);
        Assert.True(failed.Wait(5000));
        output.Fail = false;
        channel.Write("b\n"u8);
        pump.Close(channel);
        Assert.Equal(1, channel.FailedWrites);
        Assert.Equal(4, output.Bytes);
        Assert.Equal(0, channel.Dropped);
        Assert.False(channel.Write("late\n"u8));
    }

    [Fact]
    public void Buffers_are_charged_and_released()
    {
        var budget = new MemoryBudget(1 << 20);
        using var pump = new LogPump(budget);
        LogChannel channel = pump.Open(new FailingOutput(), LogOverflow.Drop, stripes: 1);
        Assert.Equal(2 * LogChannel.ChunkBytes, budget.Used);
        channel.Write("x\n"u8);
        Assert.Equal(2 * LogChannel.ChunkBytes, budget.Used);
        pump.Close(channel);
        Assert.Equal(0, budget.Used);
    }

    /// <summary>A disk that stops for a moment loses nothing, and the memory for it is given back.</summary>
    [Fact]
    public async Task A_short_pause_of_the_disk_loses_nothing()
    {
        var output = new StuckOutput();
        var budget = new MemoryBudget(64 << 20);
        using var pump = new LogPump(budget);
        LogChannel channel = pump.Open(output, LogOverflow.Drop);
        string text = "";
        for (int i = 0; i < 60_000; i++)
        {
            Assert.True(channel.Write(Encoding.ASCII.GetBytes(text = $"entry {i:D8} 0123456789012345678901234567890123456789\n")));
        }

        Assert.InRange(budget.Used, 60_000 * text.Length, LogChannel.MaxExtraBytes);
        output.Release.Set();
        for (int i = 0; i < 100 && budget.Used > 2 * LogChannel.ChunkBytes; i++)
        {
            await Task.Delay(50, TestContext.Current.CancellationToken);
        }

        Assert.Equal(2 * LogChannel.ChunkBytes, budget.Used);
        pump.Close(channel);
        Assert.Equal(0, budget.Used);
        Assert.Equal(60_000L * text.Length, output.Bytes);
        Assert.Equal(0, channel.Dropped);
    }

    /// <summary>When memory is short, a log keeps to the buffers that it has.</summary>
    [Fact]
    public void Logs_do_not_grow_when_memory_is_short()
    {
        var output = new StuckOutput();
        var budget = new MemoryBudget(2 << 20);
        using var pump = new LogPump(budget);
        LogChannel channel = pump.Open(output, LogOverflow.Drop);
        Assert.True(budget.TryCharge(MemoryUse.Buffers, 1600 << 10));
        long before = budget.Used;
        for (int i = 0; i < 5000; i++)
        {
            channel.Write(new byte[100]);
        }

        Assert.Equal(before, budget.Used);
        Assert.InRange(channel.Dropped, 1000, 5000);
        output.Release.Set();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Rotates_by_size_and_keeps_the_newest(bool compress)
    {
        string path = PathOf("r.log");
        using (var output = new FileLogOutput(path, new LogRotation(MaxBytes: 10, Daily: false, Keep: 2, Compress: compress)))
        {
            foreach (string part in (string[])["11111111", "22222222", "33333333", "44444444"])
            {
                output.Write(Encoding.ASCII.GetBytes(part));
            }
        }

        string suffix = compress ? ".gz" : "";
        Assert.Equal("44444444", File.ReadAllText(path));
        Assert.Equal("33333333", Read(path + ".1" + suffix, compress));
        Assert.Equal("22222222", Read(path + ".2" + suffix, compress));
        Assert.Equal(3, Directory.GetFiles(_directory).Length);
    }

    /// <summary>Clients must not be able to hide what they do by using up the server's memory.</summary>
    [Fact]
    public void Logs_everything_when_memory_is_used_up()
    {
        var budget = new MemoryBudget(1 << 20);
        using var pump = new LogPump(budget);
        var output = new FailingOutput();
        LogChannel channel = pump.Open(output, LogOverflow.Wait, stripes: 8);
        while (budget.TryCharge(MemoryUse.Buffers, 4096))
        {
        }

        Assert.Throws<IOException>(() => pump.Open(new FailingOutput(), LogOverflow.Wait));
        Parallel.For(0, 10_000, _ => Assert.True(channel.Write("entry\n"u8)));
        pump.Close(channel);
        Assert.Equal(60_000, output.Bytes);
        Assert.Equal(0, channel.Dropped);
    }

    /// <summary>The disk fills up in the middle of entries again and again. None may be lost, torn or repeated.</summary>
    [Fact]
    public async Task A_full_disk_loses_and_tears_nothing()
    {
        var output = new FullDiskOutput();
        using var pump = new LogPump();
        LogChannel channel = pump.Open(output, LogOverflow.Wait, stripes: 4, immediate: true);
        await Parallel.ForAsync(0, 20_000, (i, _) =>
        {
            Assert.True(channel.Write(Encoding.ASCII.GetBytes($"entry {i} end\n")));
            return ValueTask.CompletedTask;
        });
        for (int i = 0; i < 20 && output.Failures < 3; i++)
        {
            await Task.Delay(500);
            channel.Write("extra\n"u8);
        }

        output.Full = false;
        pump.Close(channel);
        string[] lines = Encoding.ASCII.GetString(output.Stored.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.InRange(output.Failures, 3, int.MaxValue);
        Assert.Equal(0, channel.Dropped);
        Assert.Equal(
            Enumerable.Range(0, 20_000).Select(i => $"entry {i} end").Order(StringComparer.Ordinal),
            lines.Where(l => l != "extra").Order(StringComparer.Ordinal));
    }

    [Fact]
    public void A_failed_rotation_does_not_stop_logging()
    {
        string path = PathOf("b.log");
        Directory.CreateDirectory(path + ".1");
        File.WriteAllText(Path.Combine(path + ".1", "x"), "in the way");
        var problems = new List<Exception>();
        using (var output = new FileLogOutput(path, new LogRotation(MaxBytes: 4, Daily: false, Keep: 3, Compress: false)) { Problem = problems.Add })
        {
            foreach (string part in (string[])["111\n", "222\n", "333\n"])
            {
                output.Write(Encoding.ASCII.GetBytes(part));
            }
        }

        Assert.Single(problems);
        string all = string.Concat(Directory.GetFiles(_directory, "b.log*").Order(StringComparer.Ordinal).Select(File.ReadAllText));
        Assert.Equal("222\n333\n111\n", all);
    }

    [Fact]
    public void A_rotation_that_was_interrupted_loses_no_file()
    {
        string path = PathOf("i.log");
        for (int round = 0; round < 100; round++)
        {
            File.WriteAllText(path + ".rotating", string.Concat(Enumerable.Repeat("left over\n", 2000)));
            File.WriteAllText(path, "current\n");
            using (var output = new FileLogOutput(path, new LogRotation(MaxBytes: 5, Daily: false, Keep: 4, Compress: true)))
            {
                output.Write("new\n"u8);
            }

            Assert.Equal("new\n", File.ReadAllText(path));
            Assert.Equal("current\n", Read(path + ".1.gz", true));
            Assert.Equal(20_000, Read(path + ".2.gz", true).Length);
            Directory.GetFiles(_directory).ToList().ForEach(File.Delete);
        }
    }

    [Fact]
    public void A_torn_last_line_does_not_join_the_next_entry()
    {
        string path = PathOf("t.log");
        File.WriteAllText(path, "whole\ntorn by a cr");
        using (var output = new FileLogOutput(path))
        {
            output.Write("next\n"u8);
        }

        Assert.Equal(["whole", "torn by a cr", "next"], File.ReadAllLines(path));
    }

    [Fact]
    public void Entries_lost_at_shutdown_are_reported()
    {
        var problems = new List<string>();
        var pump = new LogPump { OnWriteFailed = (_, e) => problems.Add(e.Message) };
        LogChannel channel = pump.Open(new FailingOutput { Fail = true }, LogOverflow.Wait);
        channel.Write("a\n"u8);
        channel.Write("b\n"u8);
        pump.Dispose();
        Assert.Equal(2, channel.Dropped);
        Assert.Contains(problems, p => p.StartsWith("2 entries", StringComparison.Ordinal));
    }

    [Fact]
    public void Two_writers_and_an_emptied_file_tear_nothing()
    {
        string path = PathOf("two.log");
        using var one = new FileLogOutput(path);
        using var two = new FileLogOutput(path);
        for (int i = 0; i < 100; i++)
        {
            one.Write("one one one\n"u8);
            two.Write("two\n"u8);
        }

        Assert.Equal(Enumerable.Repeat("one one one\ntwo\n", 100), ReadOpen(path).Chunk(16).Select(c => new string(c)));
        using (var file = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
        {
            file.SetLength(0);
        }

        one.Write("after\n"u8);
        Assert.Equal("after\n", ReadOpen(path));
    }

    [Fact]
    public void Json_escape_shows_misleading_characters()
    {
        var writer = new ByteWriter(new byte[200]);
        LogEscape.Json(ref writer, Encoding.UTF8.GetBytes("é\u009B\u2028\u202E\u2066ü"));
        Assert.Equal("é\\u009B\\u2028\\u202E\\u2066ü", Encoding.UTF8.GetString(writer.Written));
    }

    [Fact]
    public void Reopen_follows_an_outside_rename()
    {
        string path = PathOf("o.log");
        using var output = new FileLogOutput(path);
        output.Write("1"u8);
        File.Move(path, path + ".old");
        output.Write("2"u8);
        output.Reopen();
        output.Write("3"u8);
        output.Dispose();
        Assert.Equal("12", File.ReadAllText(path + ".old"));
        Assert.Equal("3", File.ReadAllText(path));
    }

    [Fact]
    public void Error_log_escapes_numbers_and_limits_repeats()
    {
        string path = PathOf("e.log");
        using (var pump = new LogPump())
        {
            var log = new ErrorLog(pump.Open(new FileLogOutput(path), LogOverflow.Drop), LogLevel.Notice);
            log.Write(LogLevel.Info, LogEvent.Started, "hidden");
            for (int i = 0; i < 100; i++)
            {
                log.Write(LogLevel.Error, LogEvent.AcceptFailed, "bad\r\nforged \u202Eline");
            }

            Thread.Sleep(1100);
            log.ReportSuppressed();
        }

        string[] lines = File.ReadAllLines(path);
        Assert.Equal(ErrorLog.BurstPerSecond + 1, lines.Length);
        Assert.Matches(@"^\d{4}/\d\d/\d\d \d\d:\d\d:\d\d \[error\] \d+: E2002 bad\\u000D\\u000Aforged \\u202Eline$", lines[0]);
        Assert.Contains("80 more messages like E2002", lines[^1], StringComparison.Ordinal);
    }

    [Fact]
    public void Writing_does_not_allocate()
    {
        using var pump = new LogPump();
        LogChannel channel = pump.Open(new FailingOutput(), LogOverflow.Drop);
        byte[] entry = new byte[50];
        channel.Write(entry);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; i++)
        {
            channel.Write(entry);
        }

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    private static string ReadOpen(string path)
    {
        using var file = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
        return file.ReadToEnd();
    }

    private static string Read(string path, bool compressed)
    {
        using Stream file = File.OpenRead(path);
        using Stream source = compressed ? new GZipStream(file, CompressionMode.Decompress) : file;
        using var reader = new StreamReader(source);
        return reader.ReadToEnd();
    }

    private sealed class StuckOutput : LogOutput
    {
        public readonly ManualResetEventSlim Release = new(false);
        public long Bytes;

        public override string Name => "stuck";

        public override void Write(ReadOnlySpan<byte> bytes)
        {
            Release.Wait();
            Bytes += bytes.Length;
        }
    }

    /// <summary>Stores only a part of every other write and then fails, as a full disk does.</summary>
    private sealed class FullDiskOutput : LogOutput
    {
        public readonly MemoryStream Stored = new();
        public volatile bool Full = true;
        public volatile int Failures;
        private int _calls;

        public override string Name => "full";

        public override void Write(ReadOnlySpan<byte> bytes)
        {
            bool fail = Full && ++_calls % 2 == 1;
            Written = fail ? bytes.Length / 3 : bytes.Length;
            Stored.Write(bytes[..Written]);
            if (fail)
            {
                Failures++;
                throw new IOException("disk full");
            }
        }
    }

    private sealed class FailingOutput : LogOutput
    {
        public volatile bool Fail;
        public long Bytes;

        public override string Name => "failing";

        public override void Write(ReadOnlySpan<byte> bytes)
        {
            if (Fail)
            {
                throw new IOException("disk full");
            }

            Bytes += bytes.Length;
        }
    }
}
