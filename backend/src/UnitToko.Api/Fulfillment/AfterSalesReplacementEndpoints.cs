using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Mvc;
using MongoDB.Bson;
using UnitToko.Api.Authorization;
using UnitToko.Api.Ordering;
using UnitToko.Modules.Contracts;
using UnitToko.Modules.Fulfillment;
using UnitToko.Platform.Fulfillment;
using UnitToko.Platform.Ordering;

namespace UnitToko.Api.Fulfillment;
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ReplacementApproveDto([property: JsonRequired] string ResolutionHash, [property: JsonRequired] int Packages, [property: JsonRequired] string Reason);
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ReplacementConfirmDto([property: JsonRequired] string RecordHash, [property: JsonRequired] string Reason);
/// <summary>At is the approval time, or the confirmation time once the buyer confirmed.</summary>
public sealed record ReplacementResultDto(LongId ReturnId, LongId CaseId, LongId OrderId, LongId SuborderId, LongId SkuId, long Packages, string State, bool StockReserved, DateTimeOffset At, string Operation);
public static class AfterSalesReplacementEndpoints
{
    public static void MapAfterSalesReplacementEndpoints(this WebApplication app) {
        var cases = app.MapGroup("/api/v1/fulfillment/cases/{id}/returns/{returnId}/replacement").RequireAuthorization().AddEndpointFilter<ActorRequiredFilter>();
        var buyer = app.MapGroup("/api/v1/ordering/replacements").RequireAuthorization().AddEndpointFilter<ActorRequiredFilter>();
        foreach (var group in new[] { cases, buyer }) foreach (var status in new[] { 400, 401, 403, 409, 503 })
            group.WithMetadata(new ProducesResponseTypeMetadata(status, typeof(ApiProblem), ["application/problem+json"]));
        cases.MapPost("/query", async (string id, string returnId, OrderReadDto request, HttpContext http, AfterSalesCaseService service, CancellationToken ct) => {
            Private(http); if (request.Purpose != "after-sales-replacement") throw ReturnResolutionPolicy.Invalid();
            return TypedResults.Ok(await service.ReadReplacementAsync(Actor(http), LongId.Parse(id).Value, LongId.Parse(returnId).Value, ct));
        }).WithName("ReadAfterSalesReplacement");
        cases.MapPost("", async (string id, string returnId, ReplacementApproveDto request, HttpContext http, AfterSalesCaseService service,
            [FromHeader(Name = "Idempotency-Key")] string key, CancellationToken ct) => {
            Private(http); return TypedResults.Ok(Result(await service.ApproveReplacementAsync(Actor(http), LongId.Parse(id).Value, LongId.Parse(returnId).Value,
                request.ResolutionHash, request.Packages, new(AccessRequestMetadata.IdempotencyKey(http.Request), request.Reason, http.TraceIdentifier), ct)));
        }).WithName("ApproveAfterSalesReplacement");
        buyer.MapPost("/{returnId}/confirm", async (string returnId, ReplacementConfirmDto request, HttpContext http, OrderSubmissionService service,
            [FromHeader(Name = "Idempotency-Key")] string key, CancellationToken ct) => {
            Private(http); return TypedResults.Ok(Result(await service.ConfirmReplacementAsync(Actor(http), LongId.Parse(returnId).Value, request.RecordHash,
                new(AccessRequestMetadata.IdempotencyKey(http.Request), request.Reason, http.TraceIdentifier), ct)));
        }).WithName("ConfirmOrderReplacement");
    }
    private static UnitToko.Modules.Identity.Contracts.ActorContext Actor(HttpContext http) => http.Features.Get<ResolvedActor>()!.Actor;
    private static ReplacementResultDto Result(BsonDocument value) => new(new(value["returnId"].AsInt64), new(value["caseId"].AsInt64), new(value["orderId"].AsInt64), new(value["suborderId"].AsInt64),
        new(value["skuId"].AsInt64), value["packages"].ToInt64(), value["state"].AsString, value["stockReserved"].AsBoolean,
        new(value[value.Contains("confirmedAt") ? "confirmedAt" : "approvedAt"].ToUniversalTime(), TimeSpan.Zero), value["operation"].AsString);
    private static void Private(HttpContext http) { http.Response.Headers.CacheControl = "private, no-store, max-age=0"; http.Response.Headers.Pragma = "no-cache"; }
}
