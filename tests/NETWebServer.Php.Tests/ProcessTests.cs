using System.ComponentModel;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;
using NETWebServer.Net;
using NETWebServer.Platform;
using NETWebServer.Platform.Process;

namespace NETWebServer.Php.Tests;

/// <summary>Starting programs, and the pipes that connect to them.</summary>
public sealed partial class ProcessTests
{
    private static readonly string Shell = OperatingSystem.IsWindows() ? Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe") : "/bin/sh";

    private static ChildStart Command(string command, SafeHandle input, SafeHandle output) =>
        new(Shell, OperatingSystem.IsWindows() ? ["-NoProfile", "-Command", command] : ["-c", command],
            new Dictionary<string, string> { ["NWS_ONLY"] = "this", ["PATHEXT"] = ".EXE", ["SystemRoot"] = Environment.GetFolderPath(Environment.SpecialFolder.Windows) }, Path.GetTempPath(), input, output);

    private static SafeFileHandle Nothing() => File.OpenHandle(OperatingSystem.IsWindows() ? "NUL" : "/dev/null");

    private static async Task<(int Code, string Output)> RunAsync(string command)
    {
        using SafeFileHandle nothing = Nothing();
        using var output = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.None);
        using var child = ChildProcess.Start(Command(command, nothing, output.ClientSafePipeHandle));
        output.DisposeLocalCopyOfClientHandle();
        string text = await new StreamReader(output, Encoding.UTF8).ReadToEndAsync();
        return (await child.Exited, text);
    }

    [Fact]
    public async Task Gives_back_output_and_exit_code()
    {
        (int code, string output) = await RunAsync("echo hello; exit 7");
        Assert.Equal((7, "hello"), (code, output.Trim()));
    }

    [Fact]
    public async Task A_child_gets_only_the_environment_that_was_chosen()
    {
        (_, string output) = await RunAsync(OperatingSystem.IsWindows() ? "[Environment]::GetEnvironmentVariables().GetEnumerator() | ForEach-Object { $_.Key + '=' + $_.Value }" : "env");
        Assert.Contains("NWS_ONLY=this", output, StringComparison.Ordinal);
        Assert.DoesNotContain("USERNAME=", output, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("HOME=", output, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Killing_a_child_also_ends_what_it_started()
    {
        using SafeFileHandle nothing = Nothing();
        using var output = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.None);
        string wait = OperatingSystem.IsWindows() ? $"& '{Path.Combine(Environment.SystemDirectory, "ping.exe")}' -n 60 127.0.0.1 | Out-Null" : "/bin/sleep 60 & echo; wait";
        using var child = ChildProcess.Start(Command(wait, nothing, output.ClientSafePipeHandle));
        output.DisposeLocalCopyOfClientHandle();
        await Task.Delay(1500);
        Assert.False(child.Exited.IsCompleted, "it ended by itself");
        Assert.True(child.Memory > 0);
        child.Kill();
        Assert.NotEqual(0, await child.Exited.WaitAsync(TimeSpan.FromSeconds(10)));

        // The output ends only when nobody holds it any more, so not before the grandchild is gone too.
        await new StreamReader(output).ReadToEndAsync().WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public void A_missing_program_is_reported()
    {
        using SafeFileHandle nothing = Nothing();
        Assert.Throws<Win32Exception>(() => ChildProcess.Start(Command("x", nothing, nothing) with { Program = Path.Combine(Path.GetTempPath(), "nws-no-such-program") }));
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void Arguments_come_back_unchanged_on_windows()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Only Windows has command lines.");
        string[] arguments = ["", "a b", "a\"b", "\\", "a\\", "a\\\\", "\\\"", "a\\\\\"b\\", "tab\there", "%PATH%", "^&|<>", "ü", "-d", "x=\"C:\\dir\\\""];
        nint list = CommandLineToArgv("program " + CommandLine.Quote(arguments), out int count);
        try
        {
            string?[] back = [.. Enumerable.Range(1, count - 1).Select(i => Marshal.PtrToStringUni(Marshal.ReadIntPtr(list, i * nint.Size)))];
            Assert.Equal(arguments, back);
        }
        finally
        {
            Marshal.FreeHGlobal(list);
        }
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public async Task A_pipe_is_used_only_if_the_right_account_made_it()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Linux has sockets in protected folders.");
        string name = $"nws-test-{Guid.NewGuid():N}";
        using var self = WindowsIdentity.GetCurrent();
        string own = self.User!.Value;
        Assert.Null(LocalPipe.TryConnect(name, [own], out PipeError error));
        Assert.Equal(PipeError.NotFound, error);

        using WorkerPipe pipe = WorkerPipe.Create(name, self.User, isFirst: true);
        (PipeTransport? wrong, error) = await PipeTransport.ConnectAsync(new PipeEndPoint(name, ["S-1-5-18"]), 1000);
        Assert.Null(wrong);
        Assert.Equal(PipeError.WrongOwner, error);

        // That client is gone, and its end of the pipe has to be made free.
        Assert.NotEqual(PipeState.Connected, pipe.State);
        using WorkerPipe another = WorkerPipe.Create(name, self.User, isFirst: false);
        using PipeTransport? right = (await PipeTransport.ConnectAsync(new PipeEndPoint(name, ["S-1-5-18", own]), 1000)).Transport;
        Assert.NotNull(right);
        Assert.Equal(PipeState.Connected, another.State);
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public async Task Clients_wait_while_every_pipe_is_in_use()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Only Windows has these pipes.");
        string name = $"nws-test-{Guid.NewGuid():N}";
        using var self = WindowsIdentity.GetCurrent();
        var address = new PipeEndPoint(name, [self.User!.Value, self.Owner!.Value]);
        using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 4096, 4096);
        (PipeTransport? first, _) = await PipeTransport.ConnectAsync(address, 1000);
        Assert.NotNull(first);
        await server.WaitForConnectionAsync();
        Assert.Equal(PipeError.Busy, (await PipeTransport.ConnectAsync(address, 50)).Error);

        // Both directions, and the end.
        Assert.False(first.IsReadable(out _));
        Assert.True((await first.SendAsync("ping"u8.ToArray())).Ok);
        byte[] buffer = new byte[10];
        Assert.Equal(4, await server.ReadAsync(buffer));
        await server.WriteAsync("pong!"u8.ToArray());
        Assert.Equal(5, (await first.ReceiveAsync(buffer)).Bytes);
        Task<(PipeTransport? Transport, PipeError Error)> second = PipeTransport.ConnectAsync(address, 5000).AsTask();
        await Task.Delay(100);
        Assert.False(second.IsCompleted);
        server.Disconnect();
        Assert.False((await first.ReceiveAsync(buffer)) is { Ok: true, Bytes: > 0 });
        first.Dispose();
        Task waiting = server.WaitForConnectionAsync();
        using PipeTransport? next = (await second).Transport;
        Assert.NotNull(next);
        await waiting;
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void Nobody_can_share_the_name_of_a_pool()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Only Windows has these pipes.");
        string name = $"nws-test-{Guid.NewGuid():N}";
        using var self = WindowsIdentity.GetCurrent();
        using var squatter = new NamedPipeServerStream(name, PipeDirection.InOut, 10);
        Assert.Throws<Win32Exception>(() => WorkerPipe.Create(name, self.User!, isFirst: true));
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void The_identity_of_a_service_follows_from_its_name()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Only Windows has these identities.");

        // A well-known one, and any service that exists: Windows has to come to the same result.
        Assert.Equal("S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464", ServiceAccount.SidOf("TrustedInstaller").Value);
        Assert.Equal(new NTAccount(@"NT SERVICE\EventLog").Translate(typeof(SecurityIdentifier)), ServiceAccount.SidOf("EventLog"));
        Assert.Null(ServiceAccount.Read("NwsNoSuchService"));
        Assert.NotNull(ServiceAccount.Read("EventLog"));
    }

    [Fact]
    public void Finds_out_what_another_account_can_read()
    {
        string file = Path.GetTempFileName();
        try
        {
            if (OperatingSystem.IsWindows())
            {
                OtherAccount guest = OtherAccount.Find(@"NT SERVICE\EventLog")!;
                Assert.False(guest.CanRead(file));
                Assert.True(guest.CanRead(Path.Combine(Environment.SystemDirectory, "kernel32.dll")));
            }
            else
            {
                OtherAccount nobody = OtherAccount.Find("nobody")!;
                File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.GroupRead);
                Assert.False(nobody.CanRead(file));
                File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.OtherRead);
                Assert.True(nobody.CanRead(file));
                Assert.True(OtherAccount.Find("root")!.CanRead(file));
            }

            Assert.Null(OtherAccount.Find("nws-no-such-account"));
        }
        finally
        {
            File.Delete(file);
        }
    }

    [LibraryImport("shell32.dll", EntryPoint = "CommandLineToArgvW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint CommandLineToArgv(string line, out int count);
}
