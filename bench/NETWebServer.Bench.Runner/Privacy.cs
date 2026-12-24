namespace NETWebServer.Bench.Runner;

/// <summary>
/// Removes names and addresses from text that goes into result files. Only text is changed, never
/// figures: a user name can look like a number.
/// </summary>
internal sealed class Privacy
{
    private readonly List<(string Text, string Replacement)> _secrets = [];

    public Privacy(Layout layout, params string[] addresses)
    {
        Add(layout.Results, "<results>");
        Add(layout.Root, "<package>");
        Add(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "<home>");
        Add(Environment.MachineName, "<machine>");
        foreach (string address in addresses)
        {
            Add(address, "<server>");
        }
    }

    public string Clean(string text)
    {
        foreach ((string secret, string replacement) in _secrets)
        {
            text = text.Replace(secret, replacement, StringComparison.OrdinalIgnoreCase);
        }

        return text;
    }

    private void Add(string secret, string replacement)
    {
        // Very short texts would match by accident.
        if (secret.Length >= 3)
        {
            _secrets.Add((secret, replacement));
            if (secret.Contains('\\', StringComparison.Ordinal))
            {
                _secrets.Add((secret.Replace('\\', '/'), replacement));
            }
        }
    }
}
