namespace NETWebServer.Protocols.Http1;

/// <summary>Why a message was refused. The name is written to the error log.</summary>
public enum Http1Error
{
    None,
    InvalidMethod,
    InvalidRequestLine,
    InvalidTarget,
    UnsupportedVersion,
    BareLineFeed,
    InvalidHeaderName,
    InvalidHeaderValue,
    HeaderLineFolding,
    TooManyHeaders,
    HeadTooLarge,
    TargetTooLong,
    MissingHost,
    DuplicateHost,
    InvalidHost,
    HostMismatch,
    InvalidContentLength,
    DuplicateContentLength,
    ContentLengthWithTransferEncoding,
    TransferEncodingInHttp10,
    DuplicateTransferEncoding,
    UnsupportedTransferEncoding,
    InvalidConnectionHeader,
    UnsupportedExpectation,
    InvalidChunkSize,
    InvalidChunkExtension,
    ChunkExtensionsTooLarge,
    InvalidChunkEnd,
    InvalidTrailer,
    TrailersTooLarge,
    InvalidStatusLine,
}

public static class Http1Errors
{
    public static int StatusCode(this Http1Error error) => error switch
    {
        Http1Error.None => 200,
        Http1Error.TargetTooLong => 414,
        Http1Error.HeadTooLarge or Http1Error.TooManyHeaders => 431,
        Http1Error.UnsupportedVersion => 505,
        Http1Error.UnsupportedTransferEncoding => 501,
        Http1Error.UnsupportedExpectation => 417,
        _ => 400,
    };
}
