using System.Globalization;
using System.Text.Json.Serialization;
using UnitToko.Api.Authorization;
using UnitToko.Modules.Accounting;
using UnitToko.Modules.Contracts;
using UnitToko.Modules.Identity;
using UnitToko.Modules.Organizations;
using UnitToko.Platform.Authorization;
using UnitToko.Platform.Ordering;

namespace UnitToko.Api.Ordering;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
[JsonNumberHandling(JsonNumberHandling.Strict)]
public sealed record HistoricalOrderQueryDto([property: JsonRequired] string Purpose, [property: JsonRequired] OrderContextDto Context,
    [property: JsonRequired] int Offset);
public sealed record HistoricalOrderTargetDto(OrderContextDto Context, string? BranchName, string? DivisionName, string Status);
public sealed record HistoricalOrderTargetListDto(HistoricalOrderTargetDto[] Items);
public sealed record HistoricalOrderLineDto(string ItemName, int Packages, string PackageLabel);
public sealed record HistoricalOrderDto(LongId Id, DateTimeOffset OrderedAt, string Currency, Money Total, HistoricalOrderLineDto[] Lines);
public sealed record HistoricalOrderPageDto(string Total, HistoricalOrderDto[] Items);

public static class HistoricalOrderEndpoints
{
    private const int PageSize = 25;

    public static void MapHistoricalOrderEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/v1/ordering/history").RequireAuthorization().AddEndpointFilter<ActorRequiredFilter>();
        foreach (var status in new[] { 400, 401, 403, 409, 413, 503 })
            group.WithMetadata(new ProducesResponseTypeMetadata(status, typeof(ApiProblem), ["application/problem+json"]));
        group.MapPost("/targets/query", async (OrderReadDto request, HttpContext http, HistoricalReadStore store, CancellationToken ct) =>
        {
            Prepare(http, request.Purpose);
            var targets = await store.ListTargetsAsync(http.Features.Get<ResolvedActor>()!.Actor, ct);
            return TypedResults.Ok(new HistoricalOrderTargetListDto([.. targets.Select(target => new HistoricalOrderTargetDto(
                new(new(target.Scope.OrganizationId!.Value), new(target.Scope.BranchId!.Value), target.Scope.DivisionId is { } division ? new LongId(division) : null),
                target.BranchName, target.DivisionName, target.Status))]));
        }).WithName("ListHistoricalOrderTargets");
        group.MapPost("/orders/query", async (HistoricalOrderQueryDto request, HttpContext http, HistoricalReadStore store, CancellationToken ct) =>
        {
            Prepare(http, request.Purpose);
            if (request.Context is null) throw Invalid();
            var context = request.Context.Domain();
            var target = new GrantScope(context.DivisionId.HasValue ? GrantScopeKind.BuyingDivision : GrantScopeKind.BuyingBranch,
                context.OrganizationId.Value, context.BranchId.Value, context.DivisionId?.Value);
            var page = await store.QueryOrdersAsync(http.Features.Get<ResolvedActor>()!.Actor, target, http.TraceIdentifier, request.Offset, PageSize, ct);
            return TypedResults.Ok(new HistoricalOrderPageDto(page.Total.ToString(CultureInfo.InvariantCulture), [.. page.Items.Select(order =>
                new HistoricalOrderDto(new(order.Id), order.OrderedAt, order.Currency, order.Total,
                    [.. order.Lines.Select(line => new HistoricalOrderLineDto(line.ItemName, line.Packages, line.PackageLabel))]))]));
        }).WithName("ListHistoricalOrders");
    }

    private static void Prepare(HttpContext http, string purpose)
    {
        if (purpose != HistoricalReadPolicy.HistoricalReviewPurpose) throw Invalid();
        http.Response.Headers.CacheControl = "private, no-store, max-age=0"; http.Response.Headers.Pragma = "no-cache";
    }
    private static DomainValidationException Invalid() => new("invalid_historical_order_request", "Choose one granted branch or division and its order page");
}
