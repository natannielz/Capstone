using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using UnitToko.Api.Authorization;
using UnitToko.Api.Identity;
using UnitToko.Modules.Contracts;
using UnitToko.Modules.Identity.Contracts;
using UnitToko.Platform.Authorization;
using UnitToko.Platform.Identity;
using UnitToko.Platform.Operations;

namespace UnitToko.Api.Operations;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record OperatorHealthQueryDto([property: JsonRequired] string Purpose);

/// <summary>Q10: the operator health report (queues, last purge, schema, replication and runtime dependencies). Counts, ages
/// and states only.</summary>
public static class OperatorHealthEndpoints
{
    public static void MapOperatorHealthEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/v1/operations/health").RequireAuthorization().AddEndpointFilter<ActorRequiredFilter>();
        foreach (var status in new[] { 400, 401, 403, 503 })
            group.WithMetadata(new ProducesResponseTypeMetadata(status, typeof(ApiProblem), ["application/problem+json"]));
        group.MapPost("/query", async (OperatorHealthQueryDto request, HttpContext http, [FromServices] OperatorHealthService service, CancellationToken ct) => {
            if (request.Purpose != "operator-health") throw new DomainValidationException("invalid_health_query", "Health reads state their purpose");
            http.Response.Headers.CacheControl = "private, no-store"; http.Response.Headers.XContentTypeOptions = "nosniff";
            return TypedResults.Ok(await service.ReadAsync(Actor(http), ct));
        }).WithName("QueryOperatorHealth");
    }

    private static ActorContext Actor(HttpContext http) => http.Features.Get<ResolvedActor>()?.Actor ?? throw new AuthorizationDeniedException("unauthenticated");
}

/// <summary>The two dependencies only the API host holds. Null (not configured) when sign-in is off.</summary>
public static class OperatorHealthIdentityChecks
{
    // The provider's discovery document over the sign-in handler's own back channel: one GET, nothing sent or stored.
    public static DependencyCheck? SignInProvider(IServiceProvider services, bool enabled) => !enabled ? null : async ct =>
    {
        var options = services.GetRequiredService<IOptionsMonitor<OpenIdConnectOptions>>().Get(Auth0Options.Scheme);
        using var response = await options.Backchannel.GetAsync(options.MetadataAddress, HttpCompletionOption.ResponseHeadersRead, ct);
        return response.IsSuccessStatusCode ? OperatorDependencyChecks.Working : OperatorDependencyChecks.Failing;
    };

    // An in-memory protect and unprotect round trip with the persistent session keys.
    public static DependencyCheck? IdentityKeys(IServiceProvider services, bool enabled) => !enabled ? null : _ =>
    {
        var protector = services.GetRequiredService<SessionPayloadProtector>();
        return Task.FromResult(protector.Unprotect("operator-health", protector.Protect("operator-health", "probe")) == "probe"
            ? OperatorDependencyChecks.Working : OperatorDependencyChecks.Failing);
    };
}
