namespace NETWebServer.Configuration.Tests;

public sealed class BinderAndEditorTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("nws-config-").FullName;

    private static readonly ConfigBinder Binder = new(
    [
        new DirectiveSpec("http", ["main"], 0, 0, _ => { }) { Opens = "http" },
        new DirectiveSpec("server", ["http"], 0, 0, _ => { }) { Opens = "server", Repeatable = true },
        new DirectiveSpec("size", ["http", "server"], 1, 1, c => c.Scope.Get<Sample>().Size = c.Size(0, 1, 100)),
        new DirectiveSpec("name", ["main", "server"], 1, 9, c => c.Scope.Get<Sample>().Names.AddRange(c.Directive.Args.Select(a => a.Value))) { Repeatable = true },
    ]);

    public void Dispose() => Directory.Delete(_directory, true);

    private string Write(string name, string text)
    {
        string path = Path.Combine(_directory, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    private ConfigResult Bind(string text) => Binder.Bind(ConfigDocument.Load(Write("main.conf", text)));

    [Fact]
    public void Inner_blocks_inherit_what_they_do_not_set()
    {
        ConfigResult result = Bind("http { size 5; server { } server { size 7; } }");
        Assert.True(result.Ok);
        result.Root.Inherit<Sample>();
        Assert.Equal([5L, 7L], result.Root.Children[0].Children.Select(s => s.Get<Sample>().Size!.Value));
        Assert.Equal(1, result.Root.Get<Sample>().Size);
    }

    [Theory]
    [InlineData("sizes 1;", "unknown or unsupported directive \"sizes\"")]
    [InlineData("size 1;", "not allowed in \"main\"")]
    [InlineData("http { size 1; size 2; }", "already set")]
    [InlineData("http { size; }", "wrong number of parameters")]
    [InlineData("http { size 1 { } }", "does not take a block")]
    [InlineData("http;", "needs a block")]
    [InlineData("http { size 101; }", "must be between 1 and 100")]
    [InlineData("http { size x; }", "invalid size")]
    public void Reports_mistakes(string text, string message)
    {
        ConfigProblem problem = Assert.Single(Bind(text).Errors);
        Assert.Contains(message, problem.Message, StringComparison.Ordinal);
        Assert.Equal(1, problem.Location.Line);
    }

    [Fact]
    public void Reports_every_mistake_at_once() => Assert.Equal(3, Bind("a; http { b; size x; }").Errors.Count);

    [Fact]
    public void Includes_are_sorted_relative_and_skip_hidden_files()
    {
        Write("sites/b.conf", "server { name b; }");
        Write("sites/a.conf", "server { name a; }");
        Write("sites/.hidden.conf", "broken");
        Write("sites/readme.txt", "broken");
        ConfigResult result = Bind("http { include sites/*.conf; include none/*.conf; }");
        Assert.True(result.Ok);
        Assert.Equal(["a", "b"], result.Root.Children[0].Children.SelectMany(s => s.Get<Sample>().Names));
    }

    [Fact]
    public void Missing_and_endless_includes_are_errors()
    {
        Assert.Contains("cannot read", Assert.Throws<ConfigException>(() => Bind("include nothing.conf;")).Message, StringComparison.Ordinal);
        Assert.Contains("may include itself", Assert.Throws<ConfigException>(() => Bind("include main.conf;")).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Editing_keeps_everything_else()
    {
        const string Before = "# keep\nhttp {\n\tsize  5 ;  # five\n\tserver {\n\t\tname a;\n\t}\n}\n";
        var editor = new ConfigEditor(ConfigParser.Parse("x", Before));
        editor.SetArgs(editor.Find("http", "size").Single(), "6");
        editor.Add(editor.Find("http", "server").Single(), "name", "x; evil on", "c");
        Assert.Equal(
            "# keep\nhttp {\n\tsize 6 ;  # five\n\tserver {\n\t\tname a;\n\t\tname \"x; evil on\" c;\n\t}\n}\n", editor.File.Text);
        editor.Remove(editor.Find("http", "size").Single());
        Assert.Equal("# keep\nhttp {\n\tserver {\n\t\tname a;\n\t\tname \"x; evil on\" c;\n\t}\n}\n", editor.File.Text.Replace("  # five", "", StringComparison.Ordinal).Replace("\t\n", "", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("http {}", "http {\n    server;\n}")]
    [InlineData("http { }\r\n", "http { \r\n    server;\r\n}\r\n")]
    [InlineData("http {\n}\n", "http {\n    server;\n}\n")]
    [InlineData("http {\n    a;\n}\n", "http {\n    a;\n    server;\n}\n")]
    [InlineData("http { a; # note\n}\n", "http { a; # note\nserver;\n}\n")]
    public void Adding_fits_the_layout(string before, string after)
    {
        var editor = new ConfigEditor(ConfigParser.Parse("x", before));
        editor.Add(editor.Find("http").Single(), "server");
        Assert.Equal(after, editor.File.Text);
    }

    [Fact]
    public void Old_nodes_and_bad_names_are_refused()
    {
        var editor = new ConfigEditor(ConfigParser.Parse("x", "a 1;"));
        ConfigDirective old = editor.File.Directives[0];
        editor.SetArgs(old, "2");
        Assert.Throws<ArgumentException>(() => editor.SetArgs(old, "3"));
        Assert.Throws<ArgumentException>(() => editor.Add(null, "a; b"));
    }

    [Fact]
    public void Save_checks_everything_before_replacing_and_keeps_a_backup()
    {
        string main = Write("main.conf", "http { include site.conf; }");
        string site = Write("site.conf", "size 5;\n");
        var editor = new ConfigEditor(ConfigParser.ParseFile(site));
        editor.SetArgs(editor.Find("size").Single(), "500");
        Assert.False(editor.Save(main, Binder).Ok);
        Assert.Equal("size 5;\n", File.ReadAllText(site));

        editor.SetArgs(editor.Find("size").Single(), "50");
        Assert.True(editor.Save(main, Binder).Ok);
        Assert.Equal("size 50;\n", File.ReadAllText(site));
        Assert.Equal("size 5;\n", File.ReadAllText(site + ".bak"));
        Assert.Empty(Directory.GetFiles(_directory, "*.tmp"));
    }

    [Fact]
    public void Save_refuses_a_file_the_main_file_does_not_include()
    {
        string main = Write("main.conf", "http { }");
        var editor = new ConfigEditor(ConfigParser.ParseFile(Write("other.conf", "size 5;")));
        Assert.Throws<InvalidOperationException>(() => editor.Save(main, Binder));
    }

    [Fact]
    public void Save_keeps_unix_permissions()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Unix only");
        string main = Write("main.conf", "name a;");
        const UnixFileMode Mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.GroupWrite;
#pragma warning disable CA1416 // Skipped on Windows above
        File.SetUnixFileMode(main, Mode);
        var editor = new ConfigEditor(ConfigParser.ParseFile(main));
        editor.Add(null, "name", "b");
        Assert.True(editor.Save(main, Binder).Ok);
        Assert.Equal(Mode, File.GetUnixFileMode(main));
#pragma warning restore CA1416
    }

    private sealed class Sample : IConfigSettings
    {
        public long? Size { get; set; }

        public List<string> Names { get; } = [];

        public void InheritFrom(IConfigSettings? outer) => Size ??= ((Sample?)outer)?.Size ?? 1;
    }
}
