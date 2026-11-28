using NeonLedger.Payments;

namespace NeonLedger.Api;

public static class SettlementEndpoints
{
    public static void MapSettlementEndpoints(this IEndpointRouteBuilder routes)
    {
        routes.MapPost("/v1/settlement-runs", RunAsync)
            .WithTags("Payments")
            .Produces<SettlementRunResponse>();
    }

    /// <summary>
    /// Starts a settlement run and answers when it has finished. It takes no idempotency key
    /// because it needs none: a payment settles once however many runs see it, so sending
    /// this twice settles nothing twice.
    /// </summary>
    private static async Task<IResult> RunAsync(SettlementRunRequest? request, SettlementRunner runner, CancellationToken cancellationToken) =>
        Results.Ok(SettlementRunResponse.From(await runner.RunAsync(request?.AsOf, cancellationToken)));
}
