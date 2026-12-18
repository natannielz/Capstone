using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using MongoDB.Bson;
using MongoDB.Driver;
using UnitToko.Modules.Identity;
using UnitToko.Modules.Organizations;
using UnitToko.Platform.Authorization;
using UnitToko.Platform.Mongo;
using UnitToko.Platform.Operations;
using UnitToko.Tests.Authorization;

namespace UnitToko.Tests.Operations;

// Q10 (Phase E task 5): operators see whether background work is keeping up, using counts, ages and states only;
// no names, amounts, identifiers or payloads ever leave the database through this report.
[Collection("Mongo")]
public sealed class OperatorHealthTests(MongoFixture fixture)
{
    private static BsonDocument Outbox(long id, string kind, string status, DateTimeOffset createdAt) => new()
    {
        { "_id", id }, { "schemaVersion", 1 }, { "sourceKey", "synthetic-" + id }, { "kind", kind }, { "status", status }, { "attempts", 0 },
        { "payload", new BsonDocument { { "customer", "PT Rahasia Sejahtera" }, { "amount", "4250000.00" } } },
        { "dueAt", createdAt.UtcDateTime }, { "createdAt", createdAt.UtcDateTime },
    };

    [Fact]
    public async Task Health_report_counts_queues_and_ages_without_business_payload()
    {
        await using var data = await StoreTestData.CreateAsync(fixture);
        var operatorActor = await data.AddActorAsync(7700, new(GrantScopeKind.System), Permissions.TechnicalConfigure);
        var now = data.Clock.UtcNow;
        // Synthetic rows for a read-only report: the outbox validator's per-kind payload rules are not under test here.
        await data.Database.GetCollection<BsonDocument>("outboxEvents").InsertManyAsync([
            Outbox(1, "payment.ocr.requested", "pending", now.AddMinutes(-30)),
            Outbox(2, "supplierdocument.ocr.requested", "dead", now.AddHours(-5)),
            Outbox(3, "payment.review.notification", "retry", now.AddMinutes(-12)),
            Outbox(4, "payment.review.notification", "completed", now.AddDays(-2)),
        ], new InsertManyOptions { BypassDocumentValidation = true });
        await data.Database.GetCollection<BsonDocument>("auditEvents").InsertOneAsync(new BsonDocument {
            { "_id", 9001L }, { "kind", "ordering.draft.purged" }, { "createdAt", now.AddHours(-2).UtcDateTime },
            { "result", new BsonDocument { { "draftId", 77L }, { "ownerId", 12L } } } }, new InsertOneOptions { BypassDocumentValidation = true });
        // One discard whose restore window ended three days ago (overdue) and one that ended two hours ago (within the grace day).
        await data.Database.GetCollection<BsonDocument>("orderDraftDiscards").InsertManyAsync([
            new BsonDocument { { "_id", 501L }, { "discardedBy", 12L }, { "requestKey", "k-501" }, { "reason", "Rahasia" }, { "restorableUntil", now.AddDays(-3).UtcDateTime } },
            new BsonDocument { { "_id", 502L }, { "discardedBy", 12L }, { "requestKey", "k-502" }, { "reason", "Rahasia" }, { "restorableUntil", now.AddHours(-2).UtcDateTime } },
        ], new InsertManyOptions { BypassDocumentValidation = true });

        var report = await new OperatorHealthService(data.Database, data.Clock, data.Store).ReadAsync(operatorActor, default);

        Assert.Equal(new QueueHealth(1, 0, 1, 0, now.AddMinutes(-30)), report.Ocr); // the failed item is counted, not aged
        Assert.Equal(new QueueHealth(0, 1, 0, 0, now.AddMinutes(-12)), report.Outbox);
        Assert.Equal(now.AddHours(-2), report.LastDraftPurgeAt);
        Assert.Equal(1, report.OverdueDraftPurges);
        Assert.Equal(CollectionMigrations.CurrentVersion, report.TargetSchemaVersion);
        Assert.True(report.DatabaseWritable);
        Assert.Equal(now, report.ObservedAt);
        var json = JsonSerializer.Serialize(report);
        foreach (var secret in new[] { "Rahasia", "4250000", "synthetic-", "draftId", "77" }) Assert.DoesNotContain(secret, json);
    }

    [Fact]
    public async Task Health_report_requires_the_technical_configuration_permission()
    {
        await using var data = await StoreTestData.CreateAsync(fixture);
        var reviewer = await data.AddActorAsync(7701, new(GrantScopeKind.System), Permissions.AccessAuditRead);
        await Assert.ThrowsAsync<AuthorizationDeniedException>(() => new OperatorHealthService(data.Database, data.Clock, data.Store).ReadAsync(reviewer, default));
    }

    // J15: every runtime dependency reads as working, failing or not configured, with its check time. A check that hangs or
    // throws cannot hold the page or hide the others, and its reason (a path, a host, a secret) never reaches the report.
    [Fact]
    public async Task Health_report_reads_each_dependency_within_its_time_limit_without_reasons()
    {
        await using var data = await StoreTestData.CreateAsync(fixture);
        var operatorActor = await data.AddActorAsync(7702, new(GrantScopeKind.System), Permissions.TechnicalConfigure);
        var now = data.Clock.UtcNow;
        var closed = new TcpListener(IPAddress.Loopback, 0); closed.Start(); var port = ((IPEndPoint)closed.LocalEndpoint).Port; closed.Stop();
        var missing = Path.Combine(Path.GetTempPath(), "unit-toko-health-missing-" + Guid.NewGuid().ToString("N"));
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
            ["Evidence:PrivateWindows:Root"] = missing, ["Evidence:PrivateWindows:StoreId"] = "healthprobe",
            ["Evidence:Validation:Scanner:Port"] = port.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["Evidence:Validation:Scanner:EngineVersion"] = "1.4.3", ["Evidence:Validation:Scanner:MinimumSignatureVersion"] = "1",
            ["Evidence:Validation:Scanner:MaximumSignatureAge"] = "1.00:00:00", ["Evidence:Validation:Scanner:MaximumBytes"] = "1048576",
            ["Evidence:Validation:Scanner:Timeout"] = "00:00:02",
        }).Build();
        DependencyCheck hangs = async _ => { await Task.Delay(Timeout.InfiniteTimeSpan); return OperatorDependencyChecks.Working; }; // ignores its token
        DependencyCheck throws = _ => throw new InvalidOperationException(@"C:\keys\identity.pfx password=hunter2 mongodb://admin:s3cret@db");
        await data.Database.GetCollection<BsonDocument>("outboxEvents").InsertOneAsync(
            Outbox(11, "payment.review.notification", "leased", now.AddMinutes(-1)).Add("leaseUntil", now.AddMinutes(1).UtcDateTime),
            new InsertOneOptions { BypassDocumentValidation = true });

        var timer = Stopwatch.StartNew();
        var report = await new OperatorHealthService(data.Database, data.Clock, data.Store,
            new OperatorDependencyChecks(configuration, data.Clock, hangs, throws)).ReadAsync(operatorActor, default);
        timer.Stop();

        Assert.True(timer.Elapsed < OperatorDependencyChecks.Limit * 3, "one hung check is cut off at its limit");
        var states = report.Dependencies.ToDictionary(dependency => dependency.Name, dependency => dependency.State);
        Assert.Equal(new[] { "evidenceStorage", "identityKeys", "ocrRuntime", "provenanceSeals", "signInProvider", "videoStorage", "virusScanner", "worker" },
            states.Keys.Order().ToArray());
        Assert.Equal(OperatorDependencyChecks.Failing, states["signInProvider"]); // timed out
        Assert.Equal(OperatorDependencyChecks.Failing, states["identityKeys"]); // threw
        Assert.Equal(OperatorDependencyChecks.Failing, states["evidenceStorage"]); // configured root is missing
        Assert.Equal(OperatorDependencyChecks.Failing, states["virusScanner"]); // nothing listens on the port
        Assert.Equal(OperatorDependencyChecks.NotConfigured, states["videoStorage"]);
        Assert.Equal(OperatorDependencyChecks.NotConfigured, states["ocrRuntime"]);
        Assert.Contains(states["provenanceSeals"], new[] { OperatorDependencyChecks.Working, OperatorDependencyChecks.NotConfigured });
        Assert.Equal(OperatorDependencyChecks.Working, states["worker"]); // a live lease
        Assert.All(report.Dependencies, dependency => Assert.Equal(now, dependency.CheckedAt));
        var json = JsonSerializer.Serialize(report);
        foreach (var secret in new[] { "hunter2", "s3cret", "identity.pfx", "unit-toko-health-missing", "healthprobe", "InvalidOperation", "1.4.3" })
            Assert.DoesNotContain(secret, json);
    }

    [Fact]
    public async Task Worker_reads_failing_after_an_abandoned_lease_and_unknown_without_any_signal()
    {
        await using var data = await StoreTestData.CreateAsync(fixture);
        var operatorActor = await data.AddActorAsync(7703, new(GrantScopeKind.System), Permissions.TechnicalConfigure);
        var service = new OperatorHealthService(data.Database, data.Clock, data.Store);
        string Worker(OperatorHealthReport report) => report.Dependencies.Single(dependency => dependency.Name == "worker").State;

        var idle = await service.ReadAsync(operatorActor, default);
        Assert.Equal(OperatorDependencyChecks.Unknown, Worker(idle));
        Assert.All(idle.Dependencies.Where(dependency => dependency.Name is not ("worker" or "provenanceSeals")),
            dependency => Assert.Equal(OperatorDependencyChecks.NotConfigured, dependency.State)); // nothing configured never reads as working

        var now = data.Clock.UtcNow;
        await data.Database.GetCollection<BsonDocument>("outboxEvents").InsertOneAsync(
            Outbox(12, "payment.review.notification", "leased", now.AddHours(-1)).Add("leaseUntil", now.AddMinutes(-10).UtcDateTime),
            new InsertOneOptions { BypassDocumentValidation = true });
        Assert.Equal(OperatorDependencyChecks.Failing, Worker(await service.ReadAsync(operatorActor, default)));
    }
}
