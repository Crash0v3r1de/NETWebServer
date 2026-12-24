using System.Text;

namespace NETWebServer.Configuration.Tests;

public class ParserTests
{
    private static ConfigFile Parse(string text) => ConfigParser.Parse("test.conf", text);

    private static string[] Args(string text) => [.. Parse(text).Directives.Single().Args.Select(a => a.Value)];

    [Fact]
    public void Reads_blocks_comments_and_positions()
    {
        ConfigFile file = Parse("# top\nhttp {\n  server { listen 80; } # after\n}\n");
        ConfigDirective http = Assert.Single(file.Directives);
        ConfigDirective listen = http.Block![0].Block![0];
        Assert.Equal("listen", listen.Name);
        Assert.Equal("80", listen.Arg(0));
        Assert.Equal(new ConfigLocation("test.conf", 3, 12), listen.Location);
    }

    // Expected values follow ngx_conf_read_token.
    [Theory]
    [InlineData("a b\\ c;", "b\\ c")]
    [InlineData("a \"x y\";", "x y")]
    [InlineData("a 'x \"y';", "x \"y")]
    [InlineData("a \"x\\\"y\";", "x\"y")]
    [InlineData("a \"x\\ny\\q\";", "x\ny\\q")]
    [InlineData("a \"\";", "")]
    [InlineData("a b#c;", "b#c")]
    [InlineData("a ${x}y;", "${x}y")]
    [InlineData("a b}c;", "b}c")]
    [InlineData("a b\"c;", "b\"c")]
    [InlineData("a ^/x\\.php$;", "^/x\\.php$")]
    [InlineData("a C:\\\\x;", "C:\\x")]
    public void Follows_nginx_token_rules(string text, string expected) => Assert.Equal([expected], Args(text));

    [Theory]
    [InlineData("a", "unexpected end of file, expecting \";\" or \"}\"")]
    [InlineData("a {", "unexpected end of file, expecting \"}\"")]
    [InlineData("}", "unexpected \"}\"")]
    [InlineData(";", "unexpected \";\"")]
    [InlineData("{", "unexpected \"{\"")]
    [InlineData("a { b }", "a \";\" may be missing")]
    [InlineData("a \"b", "never closed")]
    [InlineData("a \"b\"c;", "after a quoted value")]
    [InlineData("a b\0c;", "NUL")]
    [InlineData("a \"b\0\";", "NUL")]
    [InlineData("# \0", "NUL")]
    public void Rejects_broken_syntax(string text, string message) =>
        Assert.Contains(message, Assert.Throws<ConfigException>(() => Parse(text)).Message, StringComparison.Ordinal);

    [Fact]
    public void Enforces_limits()
    {
        Parse(string.Concat(Enumerable.Repeat("a {", ConfigParser.MaxDepth)) + new string('}', ConfigParser.MaxDepth));
        Assert.Throws<ConfigException>(() => Parse(string.Concat(Enumerable.Repeat("a {", 100_000))));
        Assert.Throws<ConfigException>(() => Parse("a " + new string('x', ConfigParser.MaxTokenLength + 1) + ";"));
        Assert.Throws<ConfigException>(() => Parse("a" + string.Concat(Enumerable.Repeat(" b", ConfigParser.MaxArgs + 1)) + ";"));
        Assert.Throws<ConfigException>(() => ConfigParser.Parse("x", "a \xff;"u8.ToArray().Append((byte)0xFF).ToArray()));
    }

    [Theory]
    [InlineData("\uFEFFa b;\r\n")]
    [InlineData("a   b\t;#é\n\n\nhttp{}\n  ")]
    [InlineData("")]
    public void Writing_back_gives_the_same_bytes(string text)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(text);
        Assert.Equal(bytes, ConfigParser.Parse("x", bytes).ToBytes());
    }

    /// <summary>Random input must either parse or be rejected with a position, and never crash or hang.</summary>
    [Fact]
    public void Random_input_is_handled()
    {
        const string Alphabet = "ab{};;{} \n\t\"'\\$#\0é${";
        var random = new Random(1);
        for (int i = 0; i < 100_000; i++)
        {
            string text = new([.. Enumerable.Range(0, random.Next(24)).Select(_ => Alphabet[random.Next(Alphabet.Length)])]);
            try
            {
                Assert.Equal(text, Parse(text).Text);
            }
            catch (ConfigException e)
            {
                Assert.InRange(e.Problem.Location.Line, 1, 25);
                Assert.InRange(e.Problem.Location.Column, 1, 25);
            }
        }
    }
}

public class ValueTests
{
    /// <summary>The injection test: whatever is written must read back as one identical value.</summary>
    [Fact]
    public void Quoted_values_always_read_back_unchanged()
    {
        const string Alphabet = "a;{}\"'\\ \n\r\t#$nrt)é/";
        var random = new Random(2);
        for (int i = 0; i < 100_000; i++)
        {
            string value = new([.. Enumerable.Range(0, random.Next(12)).Select(_ => Alphabet[random.Next(Alphabet.Length)])]);
            ConfigDirective directive = Assert.Single(ConfigParser.Parse("x", $"name {ConfigValue.Quote(value)};").Directives);
            Assert.Equal(value, Assert.Single(directive.Args).Value);
        }
    }

    [Fact]
    public void Control_characters_cannot_be_written() =>
        Assert.Throws<ArgumentException>(() => ConfigValue.Quote("a\0b"));

    [Theory]
    [InlineData("0", 0)]
    [InlineData("8k", 8192)]
    [InlineData("1M", 1048576)]
    [InlineData("2g", 2147483648)]
    public void Parses_sizes(string text, long expected)
    {
        Assert.True(ConfigValue.TryParseSize(text, out long value));
        Assert.Equal(expected, value);
    }

    [Theory]
    [InlineData("")]
    [InlineData("k")]
    [InlineData("-1")]
    [InlineData("1kk")]
    [InlineData("1.5m")]
    [InlineData(" 1")]
    [InlineData("9999999999999g")]
    public void Rejects_bad_sizes(string text) => Assert.False(ConfigValue.TryParseSize(text, out _));

    [Theory]
    [InlineData("30", 30_000)]
    [InlineData("500ms", 500)]
    [InlineData("1h30m", 5_400_000)]
    public void Parses_times(string text, long expected)
    {
        Assert.True(ConfigValue.TryParseTime(text, out TimeSpan value));
        Assert.Equal(expected, (long)value.TotalMilliseconds);
    }

    [Theory]
    [InlineData("")]
    [InlineData("s")]
    [InlineData("30m1h")]
    [InlineData("1x")]
    [InlineData("99999999999999999999")]
    [InlineData("9999999999999999w")]
    public void Rejects_bad_times(string text) => Assert.False(ConfigValue.TryParseTime(text, out _));
}
