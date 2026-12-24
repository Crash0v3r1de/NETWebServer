using System.Net;

namespace NETWebServer.Bench.Runner.Remote;

/// <summary>Commands for the owner to run. This program never runs them.</summary>
internal static class FirewallAdvice
{
    private const string RuleName = "NETWebServer benchmark";

    public static string Text(IPAddress listen, IPAddress? client, int controlPort)
    {
        string from = client?.ToString() ?? "<address of the load machine>";
        string ports = $"{controlPort},{SpeedTest.Port}";
        return OperatingSystem.IsWindows()
            ? $"""
              If a firewall is on, allow only the load machine. In PowerShell as administrator:
                New-NetFirewallRule -DisplayName "{RuleName}" -Direction Inbound -Protocol TCP -LocalAddress {listen} -LocalPort {ports} -RemoteAddress {from} -Action Allow
              After the test, remove it again:
                Remove-NetFirewallRule -DisplayName "{RuleName}"
              """
            : $"""
              If a firewall is on, allow only the load machine. With ufw:
                sudo ufw allow proto tcp from {from} to {listen} port {ports}
              After the test, remove it again:
                sudo ufw delete allow proto tcp from {from} to {listen} port {ports}
              """;
    }
}
