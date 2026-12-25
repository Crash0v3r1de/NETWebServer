using System.Runtime.CompilerServices;

namespace NETWebServer.Http;

/// <summary>Asks the rules of one location, as <c>satisfy</c> says.</summary>
internal sealed class AccessHandler(IAccessRule[] rules, bool any) : IPhaseHandler
{
    public ValueTask<PhaseResult> HandleAsync(HttpExchange exchange)
    {
        // As in nginx: what the server asks for itself was allowed by its configuration.
        if (exchange.IsSubRequest)
        {
            return new ValueTask<PhaseResult>(PhaseResult.Next);
        }

        // Most rules answer at once, and one rule is the usual case.
        if (rules.Length == 1)
        {
            ValueTask<AccessResult> only = rules[0].CheckAsync(exchange);
            if (only.IsCompletedSuccessfully)
            {
                return new ValueTask<PhaseResult>(only.Result == AccessResult.Denied ? PhaseResult.Done : PhaseResult.Next);
            }

            return WaitAsync(only);
        }

        return any ? AnyAsync(exchange) : AllAsync(exchange);
    }

    private static async ValueTask<PhaseResult> WaitAsync(ValueTask<AccessResult> only) =>
        await only.ConfigureAwait(false) == AccessResult.Denied ? PhaseResult.Done : PhaseResult.Next;

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<PhaseResult> AllAsync(HttpExchange exchange)
    {
        foreach (IAccessRule rule in rules)
        {
            if (await rule.CheckAsync(exchange).ConfigureAwait(false) == AccessResult.Denied)
            {
                return PhaseResult.Done;
            }
        }

        return PhaseResult.Next;
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<PhaseResult> AnyAsync(HttpExchange exchange)
    {
        int denied = 0;
        ReadOnlyMemory<byte> challenge = default;
        foreach (IAccessRule rule in rules)
        {
            switch (await rule.CheckAsync(exchange).ConfigureAwait(false))
            {
                case AccessResult.Allowed:
                    return PhaseResult.Next;
                case AccessResult.Denied when exchange.Status is not (401 or 403):
                    // Not a decision but an error, for example an unreachable authority.
                    return PhaseResult.Done;
                case AccessResult.Denied:
                    // 401 tells the client what it can do, so it wins.
                    if (denied != 401)
                    {
                        denied = exchange.Status;
                        challenge = exchange.TryGetResponseHeader("WWW-Authenticate"u8, out ReadOnlySpan<byte> value) ? exchange.Store(value) : default;
                    }

                    exchange.ClearResponse();
                    break;
            }
        }

        if (denied == 0)
        {
            return PhaseResult.Next;
        }

        ErrorPages.Set(exchange, denied);
        if (!challenge.IsEmpty)
        {
            exchange.AddHeader("WWW-Authenticate"u8, challenge.Span);
        }

        return PhaseResult.Done;
    }
}
