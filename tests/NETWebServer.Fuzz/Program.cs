using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace NETWebServer.Fuzz;

/// <summary>Coverage-guided fuzzing. See README.md.</summary>
internal static class Program
{
    private const int MapSize = 65536;
    private const int MaxInput = 8192;

    private static readonly byte[] Coverage = GC.AllocateArray<byte>(MapSize, pinned: true);

    private static readonly string[] Instrumented = ["NETWebServer.Protocols.Http1", "NETWebServer.Protocols.Dns", "NETWebServer.Protocols.Cgi", "NETWebServer.Protocols.Http2", "NETWebServer.Protocols.Jwt", "NETWebServer.Protocols.Preface", "NETWebServer.Cache", "NETWebServer.Configuration"];

    private static int Main(string[] args)
    {
        if (args is ["--instrument", var directory])
        {
            foreach (string name in Instrumented)
            {
                _ = SharpFuzz.Fuzzer.Instrument(Path.Combine(directory, name + ".dll"), _ => true, SharpFuzz.Options.Value).ToList();
            }

            return 0;
        }

        // Instrumented code writes here from its first call, so this must come before anything else.
        unsafe
        {
            SharpFuzz.Common.Trace.SharedMem = (byte*)Marshal.UnsafeAddrOfPinnedArrayElement(Coverage, 0);
        }

        if (args.Length != 5 || !Targets.All.TryGetValue(args[0], out Action<byte[], Random>? target))
        {
            Console.Error.WriteLine("usage: fuzz <target> <minutes> <corpus> <output> <seed>");
            Console.Error.WriteLine("targets: " + string.Join(", ", Targets.All.Keys));
            return 2;
        }

        TimeSpan duration = TimeSpan.FromMinutes(double.Parse(args[1], CultureInfo.InvariantCulture));
        return new Loop(target, args[3], int.Parse(args[4], CultureInfo.InvariantCulture)).Run(args[0], args[2], duration);
    }

    private sealed class Loop(Action<byte[], Random> target, string output, int seed)
    {
        private readonly Random _random = new(seed);
        private readonly byte[] _seen = new byte[MapSize];
        private readonly List<byte[]> _queue = [];
        private long _runs;
        private int _edges;
        private byte[] _current = [];
        private long _startedAt;

        public int Run(string name, string corpus, TimeSpan duration)
        {
            Directory.CreateDirectory(Path.Combine(output, "queue"));
            using var watchdog = new Timer(CheckForHang, null, 500, 500);
            foreach (string directory in (string[])[corpus, Path.Combine(output, "queue")])
            {
                foreach (string file in Directory.EnumerateFiles(directory))
                {
                    if (!Try(File.ReadAllBytes(file), keep: true))
                    {
                        return 1;
                    }
                }
            }

            if (_edges == 0)
            {
                Console.Error.WriteLine("No coverage was recorded. Run through the fuzz script, which instruments the assemblies.");
                return 2;
            }

            var clock = Stopwatch.StartNew();
            TimeSpan nextReport = TimeSpan.Zero;
            while (clock.Elapsed < duration)
            {
                if (!Try(Mutator.Mutate(_queue, _random, MaxInput), keep: false))
                {
                    return 1;
                }

                if (clock.Elapsed >= nextReport)
                {
                    nextReport = clock.Elapsed + TimeSpan.FromMinutes(1);
                    Report(name, clock.Elapsed);
                }
            }

            Report(name, clock.Elapsed);
            Console.WriteLine($"{name}: finished without a failure");
            return 0;
        }

        private void Report(string name, TimeSpan elapsed) => Console.WriteLine(
            $"{name}: {elapsed:hh\\:mm\\:ss} {_runs:N0} runs, {_edges} coverage points, {_queue.Count} inputs, {GC.GetTotalMemory(false) >> 20} MB");

        private bool Try(byte[] input, bool keep)
        {
            Coverage.AsSpan().Clear();
            _current = input;
            Volatile.Write(ref _startedAt, Stopwatch.GetTimestamp());
            try
            {
                target(input, _random);
            }
            catch (Exception e)
            {
                Console.Error.WriteLine($"FAILURE: {e}");
                Console.Error.WriteLine($"saved as {Save("failures", input)}");
                return false;
            }
            finally
            {
                Volatile.Write(ref _startedAt, 0);
            }

            _runs++;
            bool isNew = false;
            ReadOnlySpan<ulong> words = MemoryMarshal.Cast<byte, ulong>(Coverage);
            for (int word = 0; word < words.Length; word++)
            {
                if (words[word] != 0)
                {
                    isNew |= IsNew(word * 8);
                }
            }

            if (isNew || keep)
            {
                _queue.Add(input);
                if (!keep)
                {
                    Save("queue", input);
                }
            }

            return true;
        }

        private bool IsNew(int start)
        {
            bool isNew = false;
            for (int i = start; i < start + 8; i++)
            {
                // Grouped counts, so that 3 loop turns differ from 30 but not from 2.
                int bucket = Coverage[i] == 0 ? 0 : 1 << System.Numerics.BitOperations.Log2(Coverage[i]);
                if ((_seen[i] & bucket) != bucket)
                {
                    _edges += _seen[i] == 0 ? 1 : 0;
                    _seen[i] |= (byte)bucket;
                    isNew = true;
                }
            }

            return isNew;
        }

        private void CheckForHang(object? state)
        {
            long started = Volatile.Read(ref _startedAt);
            if (started != 0 && Stopwatch.GetElapsedTime(started) > TimeSpan.FromSeconds(2))
            {
                Console.Error.WriteLine($"HANG: saved as {Save("failures", _current)}");
                Environment.Exit(1);
            }
        }

        private string Save(string folder, byte[] input)
        {
            string directory = Directory.CreateDirectory(Path.Combine(output, folder)).FullName;
            string path = Path.Combine(directory, Convert.ToHexStringLower(SHA256.HashData(input))[..16]);
            File.WriteAllBytes(path, input);
            return path;
        }
    }
}
