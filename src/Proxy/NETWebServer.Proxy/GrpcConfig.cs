using NETWebServer.Configuration;

namespace NETWebServer.Proxy;

/// <summary>The <c>grpc_*</c> directives of one block.</summary>
internal sealed class GrpcConfig : ProxyConfig
{
    public static new IReadOnlyList<DirectiveSpec> Directives { get; } =
        [.. Common("grpc_"), .. Headers("grpc_"), .. Answers("grpc_"), .. Tls("grpc_")];

    protected override bool IsGrpc => true;

    protected override string AddressExample => "grpc://host:port\" or \"grpcs://host:port";

    protected override ProxyTarget? ParseTarget(string text) => ProxyTarget.ParseGrpc(text);
}
