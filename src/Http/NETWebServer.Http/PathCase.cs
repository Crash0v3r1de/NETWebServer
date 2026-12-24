using System.Text;

namespace NETWebServer.Http;

/// <summary>Compares paths as Windows does, where "é" and "É" name the same file as well.</summary>
public static class PathCase
{
    public static bool EqualsIgnoreCase(ReadOnlySpan<byte> left, ReadOnlySpan<byte> right)
    {
        if (Ascii.EqualsIgnoreCase(left, right))
        {
            return true;
        }

        if (Ascii.IsValid(left) && Ascii.IsValid(right))
        {
            return false;
        }

        // Rare enough for strings. The case tables are part of .NET, also without culture data.
        return string.Equals(Encoding.UTF8.GetString(left), Encoding.UTF8.GetString(right), StringComparison.OrdinalIgnoreCase);
    }
}
