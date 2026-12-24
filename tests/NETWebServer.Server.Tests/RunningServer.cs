using System.Diagnostics;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;

namespace NETWebServer.Server.Tests;

/// <summary>The program with its own directory, started and ready.</summary>
internal sealed class RunningServer : IDisposable
{
    public RunningServer(string config)
    {
        Configure(config);
        Process = ServerProgram.Start("-p", Prefix);
        try
        {
            Wait(() => ErrorLog.Contains("E1001 started", StringComparison.Ordinal), "the program did not start");
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public string Prefix { get; } = Directory.CreateTempSubdirectory("nws-run-").FullName;

    public Process Process { get; }

    public string ErrorLog => Read(Path.Combine(Prefix, "logs", "error.log"));

    public string AuditFile => Path.Combine(Prefix, "logs", "audit.log");

    /// <summary>The addresses in the order in which the server began to listen on them.</summary>
    public IReadOnlyList<string> Addresses => [.. Regex.Matches(ErrorLog, @"[^r] listening on (127\.0\.0\.1:\d+)").Select(m => m.Groups[1].Value)];

    public int Port(int index) => int.Parse(Addresses[index].Split(':')[1], System.Globalization.CultureInfo.InvariantCulture);

    public void Configure(string text)
    {
        Directory.CreateDirectory(Path.Combine(Prefix, "conf"));
        File.WriteAllText(Path.Combine(Prefix, "conf", "netwebserver.conf"), "error_log logs/error.log notice;\n" + text.Replace("PREFIX", Prefix.Replace('\\', '/'), StringComparison.Ordinal));
    }

    /// <summary>Runs <c>netwebserver -s</c>.</summary>
    public (int ExitCode, string Output, string Error) Signal(string command) => ServerProgram.Run("-p", Prefix, "-s", command);

    /// <summary>Sends any text to the control socket and returns the answer.</summary>
    public async Task<string> ControlAsync(string text)
    {
        using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        await socket.ConnectAsync(new UnixDomainSocketEndPoint(Path.Combine(Prefix, "run", "control.sock")));
        await socket.SendAsync(Encoding.UTF8.GetBytes(text));
        var answer = new StringBuilder();
        byte[] buffer = new byte[4096];
        int count;
        while (!answer.ToString().EndsWith("\n\n", StringComparison.Ordinal) && (count = await socket.ReceiveAsync(buffer).WaitAsync(TimeSpan.FromSeconds(30))) > 0)
        {
            answer.Append(Encoding.UTF8.GetString(buffer, 0, count));
        }

        return answer.ToString().TrimEnd('\n');
    }

    public void Wait(Func<bool> condition, string problem)
    {
        var clock = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.False(Process.HasExited, $"the program ended: {ErrorLog}");
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(20), $"{problem}: {ErrorLog}");
            Thread.Sleep(30);
        }
    }

    /// <summary>Waits for the program to end after it was told to.</summary>
    public void AssertEnds()
    {
        Assert.True(Process.WaitForExit(15_000), "the program did not stop");
        Assert.Equal(0, Process.ExitCode);
        Assert.DoesNotContain("[crit]", ErrorLog, StringComparison.Ordinal);
    }

    public void Dispose()
    {
        if (!Process.HasExited)
        {
            Process.Kill();
            Process.WaitForExit();
        }

        Process.Dispose();
        Directory.Delete(Prefix, true);
    }

    public static string Read(string path)
    {
        if (!File.Exists(path))
        {
            return "";
        }

        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
