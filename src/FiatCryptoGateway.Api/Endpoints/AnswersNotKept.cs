namespace FiatCryptoGateway.Api.Endpoints;

/// <summary>For answers that hold a token, or say who somebody is or what they have: neither a browser nor a proxy may keep them.</summary>
internal static class AnswersNotKept
{
    public static TBuilder WithAnswersNotKept<TBuilder>(this TBuilder endpoints)
        where TBuilder : IEndpointConventionBuilder =>
        endpoints.AddEndpointFilter<TBuilder>((context, next) =>
        {
            context.HttpContext.Response.Headers.CacheControl = "no-store";
            return next(context);
        });
}
