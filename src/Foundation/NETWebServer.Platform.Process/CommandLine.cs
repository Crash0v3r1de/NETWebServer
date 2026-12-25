using System.Text;

namespace NETWebServer.Platform.Process;

/// <summary>Writes a Windows command line, which is one text that each program splits up itself.</summary>
internal static class CommandLine
{
    /// <summary>Joins arguments so that a C program gets exactly these back.</summary>
    public static string Quote(IEnumerable<string> arguments)
    {
        var line = new StringBuilder();
        foreach (string argument in arguments)
        {
            if (line.Length > 0)
            {
                line.Append(' ');
            }

            line.Append('"');
            int backslashes = 0;
            foreach (char c in argument)
            {
                // Backslashes have a meaning only in front of a quotation mark, where they must be doubled.
                line.Append('\\', c == '"' ? backslashes + 1 : 0).Append(c);
                backslashes = c == '\\' ? backslashes + 1 : 0;
            }

            line.Append('\\', backslashes).Append('"');
        }

        return line.ToString();
    }
}
