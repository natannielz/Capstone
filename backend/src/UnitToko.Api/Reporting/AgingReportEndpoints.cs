using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Mvc;
using UnitToko.Api.Authorization;
using UnitToko.Modules.Identity.Contracts;
using UnitToko.Platform.Authorization;
using UnitToko.Platform.Billing;
using UnitToko.Platform.Procurement;

namespace UnitToko.Api.Reporting;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record AgingReportQueryDto([property: JsonRequired] string From, [property: JsonRequired] string To);

/// <summary>Read-only receivable, payable and invoice-ready reports over the actor's whole scope; each needs only its existing read permissions.</summary>
public static class AgingReportEndpoints
{
    public static void MapAgingReportEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/v1/reporting").RequireAuthorization().AddEndpointFilter<ActorRequiredFilter>();
        foreach (var status in new[] { 400, 401, 403, 409, 503 })
            group.WithMetadata(new ProducesResponseTypeMetadata(status, typeof(ApiProblem), ["application/problem+json"]));
        group.MapPost("/receivables-aging/query", async (AgingReportQueryDto request, HttpContext http, [FromServices] InvoiceService service,
            CancellationToken ct) => { var row = await service.AgingAsync(Actor(http), request.From, request.To, ct); NoStore(http); return TypedResults.Ok(row); })
            .WithName("ReadReceivablesAging");
        group.MapPost("/payables-aging/query", async (AgingReportQueryDto request, HttpContext http, [FromServices] ProcurementSupplierPayableService service,
            CancellationToken ct) => { var row = await service.AgingAsync(Actor(http), request.From, request.To, ct); NoStore(http); return TypedResults.Ok(row); })
            .WithName("ReadPayablesAging");
        group.MapPost("/invoice-ready/query", async (AgingReportQueryDto request, HttpContext http, [FromServices] InvoiceReleaseService service,
            CancellationToken ct) => { var row = await service.ReadyAsync(Actor(http), request.From, request.To, ct); NoStore(http); return TypedResults.Ok(row); })
            .WithName("ReadInvoiceReady");
    }

    private static ActorContext Actor(HttpContext http) => http.Features.Get<ResolvedActor>()?.Actor ??
        throw new AuthorizationDeniedException("unauthenticated");
    private static void NoStore(HttpContext http)
    {
        http.Response.Headers.CacheControl = "private, no-store";
        http.Response.Headers.Pragma = "no-cache";
    }
}
