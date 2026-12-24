namespace NETWebServer.Protocols.Http1;

/// <summary>Header names the server acts on. Everything else is <see cref="Other"/>.</summary>
public enum KnownHeader : byte
{
    Other,
    Host,
    ContentLength,
    TransferEncoding,
    Connection,
    Expect,
    Upgrade,
    UserAgent,
    Referer,
    Accept,
    AcceptEncoding,
    AcceptLanguage,
    Cookie,
    Authorization,
    ContentType,
    IfModifiedSince,
    IfNoneMatch,
    Range,
    IfRange,
    IfMatch,
    IfUnmodifiedSince,
}

public static class KnownHeaders
{
    public static KnownHeader Find(ReadOnlySpan<byte> name) => name.Length switch
    {
        4 => Match(name, "host"u8, KnownHeader.Host),
        5 => Match(name, "range"u8, KnownHeader.Range),
        6 => Match(name, "accept"u8, KnownHeader.Accept) | Match(name, "cookie"u8, KnownHeader.Cookie) | Match(name, "expect"u8, KnownHeader.Expect),
        7 => Match(name, "referer"u8, KnownHeader.Referer) | Match(name, "upgrade"u8, KnownHeader.Upgrade),
        8 => Match(name, "if-range"u8, KnownHeader.IfRange) | Match(name, "if-match"u8, KnownHeader.IfMatch),
        10 => Match(name, "connection"u8, KnownHeader.Connection) | Match(name, "user-agent"u8, KnownHeader.UserAgent),
        12 => Match(name, "content-type"u8, KnownHeader.ContentType),
        13 => Match(name, "if-none-match"u8, KnownHeader.IfNoneMatch) | Match(name, "authorization"u8, KnownHeader.Authorization),
        14 => Match(name, "content-length"u8, KnownHeader.ContentLength),
        15 => Match(name, "accept-encoding"u8, KnownHeader.AcceptEncoding) | Match(name, "accept-language"u8, KnownHeader.AcceptLanguage),
        17 => Match(name, "if-modified-since"u8, KnownHeader.IfModifiedSince) | Match(name, "transfer-encoding"u8, KnownHeader.TransferEncoding),
        19 => Match(name, "if-unmodified-since"u8, KnownHeader.IfUnmodifiedSince),
        _ => KnownHeader.Other,
    };

    // At most one name can match, so combining the results with | gives that one or Other (zero).
    private static KnownHeader Match(ReadOnlySpan<byte> name, ReadOnlySpan<byte> candidate, KnownHeader result) =>
        System.Text.Ascii.EqualsIgnoreCase(name, candidate) ? result : KnownHeader.Other;
}
