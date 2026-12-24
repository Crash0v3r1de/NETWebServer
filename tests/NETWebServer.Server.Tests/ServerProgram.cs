using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;

namespace NETWebServer.Server.Tests;

/// <summary>Runs the real <c>netwebserver</c> program.</summary>
internal static class ServerProgram
{
    /// <summary>The build output, or the published program named by NWS_TEST_PROGRAM.</summary>
    private static readonly string Published = Environment.GetEnvironmentVariable("NWS_TEST_PROGRAM") ?? "";

    private static readonly string Assembly = System.Reflection.Assembly.GetExecutingAssembly()
        .GetCustomAttributes<AssemblyMetadataAttribute>().First(a => a.Key == "ServerProgram").Value!;

    public static Process Start(params string[] args)
    {
        var info = new ProcessStartInfo { RedirectStandardError = true, RedirectStandardOutput = true, UseShellExecute = false };
        if (Published.Length > 0)
        {
            info.FileName = Published;
        }
        else
        {
            info.FileName = "dotnet";
            info.ArgumentList.Add(Assembly);
        }

        if (OperatingSystem.IsWindows())
        {
            // A group of its own, so that Ctrl+Break reaches only this program.
            info.CreateNewProcessGroup = true;
        }

        foreach (string arg in args)
        {
            info.ArgumentList.Add(arg);
        }

        return Process.Start(info)!;
    }

    public static (int ExitCode, string Output, string Error) Run(params string[] args)
    {
        using Process process = Start(args);
        Task<string> output = process.StandardOutput.ReadToEndAsync();
        Task<string> error = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(30_000))
        {
            process.Kill();
            throw new TimeoutException("the program did not exit");
        }

        return (process.ExitCode, output.Result, error.Result);
    }

    /// <summary>Asks the program to stop as a service manager or console would.</summary>
    public static void RequestStop(Process process)
    {
        if (OperatingSystem.IsWindows())
        {
            const uint CtrlBreak = 1;
            Assert.True(GenerateConsoleCtrlEvent(CtrlBreak, (uint)process.Id), $"error {Marshal.GetLastPInvokeError()}");
        }
        else
        {
            Signal(process, "TERM");
        }
    }

    public static void Signal(Process process, string name)
    {
        using Process kill = Process.Start("kill", ["-" + name, $"{process.Id}"]);
        kill.WaitForExit();
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool GenerateConsoleCtrlEvent(uint controlEvent, uint processGroup);
}
