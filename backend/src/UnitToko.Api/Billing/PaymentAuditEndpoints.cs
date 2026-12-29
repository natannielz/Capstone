using System.Text.Json.Serialization;
using UnitToko.Api.Authorization;
using UnitToko.Modules.Contracts;
using UnitToko.Platform.Billing;

namespace UnitToko.Api.Billing;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record PaymentAuditQueryDto([property: JsonRequired] string Purpose, [property: JsonRequired] LongId? BeforeId);
public sealed record PaymentAuditEntryDto(LongId AuditId, string Kind, LongId ActorId, string? ActorName, DateTimeOffset RecordedAt, string? Reason, string? Action);
public sealed record PaymentAuditPageDto(PaymentAuditEntryDto[] Items, LongId? NextBeforeId);

public static class PaymentAuditEndpoints
{
    public static void MapPaymentAuditEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/v1/billing/payment-audit").RequireAuthorization().AddEndpointFilter<ActorRequiredFilter>();
        foreach (var status in new[] { 400, 401, 403, 409, 503 })
            group.WithMetadata(new ProducesResponseTypeMetadata(status, typeof(ApiProblem), ["application/problem+json"]));
        group.MapPost("/query", async (PaymentAuditQueryDto request, HttpContext http, PaymentAuditTrailService service, CancellationToken ct) => {
            http.Response.Headers.CacheControl = "private, no-store, max-age=0"; http.Response.Headers.Pragma = "no-cache";
            if (request.Purpose != "payment-audit-review") throw new DomainValidationException("invalid_payment_audit_query", "Use the payment audit review purpose");
            var page = await service.ListAsync(http.Features.Get<ResolvedActor>()!.Actor, request.BeforeId?.Value, ct);
            return TypedResults.Ok(new PaymentAuditPageDto([.. page.Items.Select(item => new PaymentAuditEntryDto(new(item.AuditId), item.Kind, new(item.ActorId), item.ActorName, item.RecordedAt, item.Reason, item.Action))],
                page.NextBeforeId is { } next ? new LongId(next) : null));
        }).WithName("ListPaymentAuditTrail");
    }
}
