namespace NETWebServer.Http.Access;

internal sealed class AddressHandler(AddressRules settings) : IAccessRule
{
    public ValueTask<AccessResult> CheckAsync(HttpExchange exchange)
    {
        switch (settings.Check(exchange.Client))
        {
            case true:
                return new ValueTask<AccessResult>(AccessResult.Allowed);
            case false:
                ErrorPages.Set(exchange, 403);
                return new ValueTask<AccessResult>(AccessResult.Denied);
            default:
                return new ValueTask<AccessResult>(AccessResult.NoOpinion);
        }
    }
}
