using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Driver;
using UnitToko.Api.Authorization;
using UnitToko.Modules.Identity.Contracts;
using UnitToko.Platform.Mongo;

namespace UnitToko.Tests.Authorization;

public sealed class ContendedReadRetryTests
{
    private static readonly MongoException Busy = new("WriteConflict");

    [Theory]
    [InlineData("/api/v1/billing/payment-reviews/1/workflow/query", "version_conflict", true, 3, 3, true)]   // another read of the same page held the rows
    [InlineData("/api/v1/billing/payment-reviews/1/workflow/query", "version_conflict", true, 99, 4, false)] // still bounded
    [InlineData("/api/v1/billing/payment-reviews/1/workflow/query", "version_conflict", false, 99, 1, false)] // a really stale version
    [InlineData("/api/v1/billing/payment-reviews/1/workflow/query", "actor_changed", true, 99, 1, false)]
    [InlineData("/api/v1/billing/payment-reviews/1/workflow", "version_conflict", true, 99, 1, false)]       // a write is never resent
    public async Task Only_reads_that_lost_a_storage_race_run_again(string path, string code, bool contended, int succeedsAt, int expectedCalls, bool succeeds)
    {
        var http = new DefaultHttpContext { RequestServices = new ServiceCollection().AddSingleton<IRequestActorResolver>(new Signed()).BuildServiceProvider() };
        http.Request.Method = "POST"; http.Request.Path = path; http.Request.Headers["X-Expected-Actor-Id"] = "7";
        http.User = new(new System.Security.Claims.ClaimsIdentity("test"));
        var calls = 0;
        ValueTask<object?> Next(EndpointFilterInvocationContext _) => ++calls >= succeedsAt ? ValueTask.FromResult<object?>("read")
            : throw new PersistenceConflictException(code, "Data changed", contended ? Busy : null);

        var run = new ActorRequiredFilter().InvokeAsync(EndpointFilterInvocationContext.Create(http), Next).AsTask();

        if (succeeds) Assert.Equal("read", await run);
        else Assert.Equal(code, (await Assert.ThrowsAsync<PersistenceConflictException>(() => run)).Code);
        Assert.Equal(expectedCalls, calls);
    }

    private sealed class Signed : IRequestActorResolver
    {
        public ValueTask<ActorContext?> ResolveAsync(HttpContext context, CancellationToken cancellationToken) =>
            ValueTask.FromResult<ActorContext?>(new(7, "https://issuer.example.test/", "subject-7", 1, DateTimeOffset.UtcNow, FactorAssurance.MultiFactor));
    }
}
