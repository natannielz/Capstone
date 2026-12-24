using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MongoDB.Bson;
using MongoDB.Driver;
using UnitToko.Api.Identity;
using UnitToko.Modules.Identity;
using UnitToko.Modules.Identity.Contracts;
using UnitToko.Modules.Organizations;
using UnitToko.Platform;
using UnitToko.Platform.Authorization;
using UnitToko.Platform.Identity;
using UnitToko.Platform.Mongo;
using UnitToko.Platform.Ordering;
using UnitToko.Tests.Catalog;
using UnitToko.Tests.Identity;

namespace UnitToko.Tests.Ordering;

/// <summary>R04 / J08: the history of a suspended branch stays readable for an approved reader and never becomes order authority.</summary>
[Collection("Mongo")]
public sealed class HistoricalOrderReadEndpointTests(MongoFixture fixture)
{
    private const string Origin = "https://portal.unit-toko.co.id";
    private static readonly GrantScope Organization = new(GrantScopeKind.BuyingOrganization, 10), Branch = new(GrantScopeKind.BuyingBranch, 10, 11);

    [Fact]
    public async Task Approved_reader_reads_the_suspended_branch_orders_and_leaves_one_audit_event()
    {
        await using var data = await OrderSubmissionTestData.CreateAsync(fixture);
        var orderId = await SubmitAsync(data);
        var reader = await ReaderAsync(data); await ApproveAsync(data, reader); await SuspendAsync(data);
        using var api = await Api.CreateAsync(data, reader);

        var current = await api.Client.GetFromJsonAsync<JsonElement>("/api/v1/access/current");
        Assert.Contains("history.read", current.GetProperty("allowedActions").EnumerateArray().Select(value => value.GetString()));
        var target = Assert.Single((await Ok(await api.PostAsync("/history/targets/query", new { purpose = "historical-review" }))).GetProperty("items").EnumerateArray());
        Assert.Equal("11", target.GetProperty("context").GetProperty("branchId").GetString());
        Assert.Equal("Cabang Lama", target.GetProperty("branchName").GetString()); Assert.Equal("suspended", target.GetProperty("status").GetString());
        Assert.Equal(0, await data.Rows("businessReadEvents").CountDocumentsAsync(new BsonDocument()));

        var response = await api.PostAsync("/history/orders/query", Orders(11));
        Assert.Contains("no-store", response.Headers.CacheControl!.ToString());
        var page = await Ok(response); Assert.Equal("1", page.GetProperty("total").GetString());
        var order = Assert.Single(page.GetProperty("items").EnumerateArray());
        Assert.Equal(orderId.ToString(), order.GetProperty("id").GetString()); Assert.Equal("25500.50", order.GetProperty("total").GetString());
        Assert.Equal("IDR", order.GetProperty("currency").GetString());
        Assert.Equal(data.Prices.Catalog.Clock.UtcNow, order.GetProperty("orderedAt").GetDateTimeOffset());
        var line = Assert.Single(order.GetProperty("lines").EnumerateArray());
        Assert.Equal(("Pensil", 2, "Dus"), (line.GetProperty("itemName").GetString(), line.GetProperty("packages").GetInt32(), line.GetProperty("packageLabel").GetString()));
        Assert.Equal(["id", "orderedAt", "currency", "total", "lines"], order.EnumerateObject().Select(property => property.Name));

        var audit = await data.Rows("businessReadEvents").Find(new BsonDocument()).SingleAsync();
        Assert.Equal(reader.UserId, audit["actorId"].AsInt64); Assert.Equal("query", audit["operation"].AsString); Assert.Equal("history.read", audit["permission"].AsString);

        var beyond = await Ok(await api.PostAsync("/history/orders/query", Orders(11, offset: 25)));
        Assert.Equal("1", beyond.GetProperty("total").GetString()); Assert.Empty(beyond.GetProperty("items").EnumerateArray());

        // A stored order that no longer matches its own hash is refused, never shown as history.
        await data.Rows("orders").UpdateOneAsync(new BsonDocument("_id", orderId), new BsonDocument("$set", new BsonDocument("terms.total", new Decimal128(1m))),
            new UpdateOptions { BypassDocumentValidation = true });
        await DeniedAsync(await api.PostAsync("/history/orders/query", Orders(11)));
    }

    [Theory]
    [InlineData("none")]
    [InlineData("revoked")]
    [InlineData("expired")]
    [InlineData("later")]
    public async Task Reader_without_a_current_grant_learns_nothing(string state)
    {
        await using var data = await OrderSubmissionTestData.CreateAsync(fixture);
        await SubmitAsync(data); var reader = await ReaderAsync(data); var clock = data.Prices.Catalog.Clock;
        if (state != "none")
        {
            var (grantId, approver) = await ApproveAsync(data, reader, state == "expired" ? clock.UtcNow.AddMinutes(1) : null, state == "later" ? clock.UtcNow.AddHours(1) : null);
            if (state == "revoked") await data.Prices.Catalog.Base.Administration.RevokeGrantAsync(approver, grantId, 1, CatalogAuthoringTestData.Metadata("history-revoke"));
        }
        await SuspendAsync(data);
        using var api = await Api.CreateAsync(data, reader);
        if (state == "expired") clock.UtcNow = clock.UtcNow.AddMinutes(2);
        var current = await api.Client.GetFromJsonAsync<JsonElement>("/api/v1/access/current");
        Assert.DoesNotContain("history.read", current.GetProperty("allowedActions").EnumerateArray().Select(value => value.GetString()));
        await DeniedAsync(await api.PostAsync("/history/targets/query", new { purpose = "historical-review" }));
        await DeniedAsync(await api.PostAsync("/history/orders/query", Orders(11)));
        Assert.Equal(0, await data.Rows("businessReadEvents").CountDocumentsAsync(new BsonDocument()));
    }

    [Fact]
    public async Task Grant_for_one_branch_opens_no_other_branch_and_no_order_function()
    {
        await using var data = await OrderSubmissionTestData.CreateAsync(fixture);
        var orderId = await SubmitAsync(data); var review = await data.Service.PreviewAsync(data.Buyer, data.Input);
        var reader = await ReaderAsync(data); await ApproveAsync(data, reader); await SuspendAsync(data);
        using var api = await Api.CreateAsync(data, reader);
        await DeniedAsync(await api.PostAsync("/history/orders/query", Orders(12)));
        await DeniedAsync(await api.PostAsync("/history/orders/query", Orders(21, organizationId: 20)));
        await DeniedAsync(await api.PostAsync("/orders/" + orderId + "/query", new { purpose = "order-preparation" }));
        await DeniedAsync(await api.PostAsync("/orders/query", new { purpose = "order-preparation", limit = 25 }));
        Assert.Equal(HttpStatusCode.BadRequest, (await api.PostAsync("/history/orders/query", Orders(11, purpose: "reporting"))).StatusCode);
        Assert.Equal(0, await data.Rows("businessReadEvents").CountDocumentsAsync(new BsonDocument()));

        // Neither the historical reader nor the branch's own buyer can quote or submit against the suspended branch.
        var selections = data.Input.Selections.Select(line => new { skuId = line.SkuId.ToString(), definitionId = line.DefinitionId.ToString(),
            definitionVersion = line.DefinitionVersion.ToString(), priceId = line.PriceId.ToString(), priceVersion = line.PriceVersion.ToString(), packages = line.Packages });
        await DeniedAsync(await api.PostAsync("/orders/preview/query", new { purpose = "order-preparation", input = new {
            context = new { organizationId = "10", branchId = "11", divisionId = (string?)null }, selections, delivery = data.Input.Delivery, purchaseReference = data.Input.PurchaseReference } }));
        await Assert.ThrowsAsync<AuthorizationDeniedException>(() => data.Service.PreviewAsync(data.Buyer, data.Input));
        await Assert.ThrowsAsync<AuthorizationDeniedException>(() => data.Service.SubmitAsync(data.Buyer, data.Input, review.Review, CatalogPriceTestData.Meta("after-suspension")));
        Assert.Equal(1, await data.Rows("orders").CountDocumentsAsync(new BsonDocument()));
    }

    private static object Orders(long branchId, long organizationId = 10, int offset = 0, string purpose = "historical-review") =>
        new { purpose, context = new { organizationId = organizationId.ToString(), branchId = branchId.ToString(), divisionId = (string?)null }, offset };
    private static async Task<JsonElement> Ok(HttpResponseMessage response)
    {
        var raw = await response.Content.ReadAsStringAsync(); Assert.True(response.IsSuccessStatusCode, response.StatusCode + " " + raw);
        return JsonSerializer.Deserialize<JsonElement>(raw);
    }
    private static async Task DeniedAsync(HttpResponseMessage response)
    {
        var raw = await response.Content.ReadAsStringAsync(); Assert.True(response.StatusCode == HttpStatusCode.Forbidden, response.StatusCode + " " + raw);
        foreach (var secret in new[] { "Pensil", "25500.50", "Cabang Lama" }) Assert.DoesNotContain(secret, raw);
    }
    private static async Task<long> SubmitAsync(OrderSubmissionTestData data)
    {
        var clock = data.Prices.Catalog.Clock;
        await data.Rows("organizationProfiles").InsertOneAsync(new BsonDocument {
            { "_id", 11L }, { "schemaVersion", 1 }, { "kind", "branch" }, { "parentId", 10L }, { "code", "LAMA" }, { "normalizedCode", "LAMA" },
            { "name", "Cabang Lama" }, { "version", 1L }, { "createdBy", 2L }, { "updatedBy", 2L }, { "createdAt", clock.UtcNow.UtcDateTime },
            { "updatedAt", clock.UtcNow.UtcDateTime }, { "approvedProposalId", 4L } });
        var review = await data.Service.PreviewAsync(data.Buyer, data.Input);
        await data.Service.SubmitAsync(data.Buyer, data.Input, review.Review, CatalogPriceTestData.Meta("history-order"));
        return (await data.Rows("orders").Find(new BsonDocument()).SingleAsync())["_id"].AsInt64;
    }
    private static Task<ActorContext> ReaderAsync(OrderSubmissionTestData data) => data.Prices.Catalog.ActorAsync(8200, Organization, Permissions.OrganizationWide);

    /// <summary>The real maker/checker path; nothing here writes a grant row directly.</summary>
    private static async Task<(long GrantId, ActorContext Approver)> ApproveAsync(OrderSubmissionTestData data, ActorContext reader, DateTimeOffset? expiresAt = null, DateTimeOffset? startsAt = null)
    {
        var store = data.Prices.Catalog.Base;
        var maker = await store.AddActorAsync(8201, new(GrantScopeKind.System), Permissions.AccessPropose);
        var approver = await store.AddActorAsync(8202, Organization, Permissions.AccessApprove, Permissions.AccessRevoke);
        await data.Rows("authorizationGrants").UpdateOneAsync(new BsonDocument("_id", approver.UserId),
            Builders<BsonDocument>.Update.Set("delegablePermissions", new BsonArray { Permissions.HistoryRead }));
        var proposal = await store.Administration.ProposeHistoricalGrantAsync(maker,
            new(reader.UserId, reader.UserId, [Permissions.HistoryRead], Branch, startsAt ?? store.Clock.UtcNow, expiresAt), CatalogAuthoringTestData.Metadata("history-propose"));
        return ((await store.Administration.ApproveGrantAsync(approver, proposal.Id, 1, CatalogAuthoringTestData.Metadata("history-approve"))).Id, approver);
    }
    private static Task SuspendAsync(OrderSubmissionTestData data) => data.Rows("authorizationScopes").UpdateOneAsync(
        new BsonDocument("_id", 11L), Builders<BsonDocument>.Update.Set("status", "suspended").Inc("version", 1L));

    private sealed class Api(IDisposable[] owned, HttpClient client, long actorId, string csrf) : IDisposable
    {
        internal HttpClient Client => client;
        internal static async Task<Api> CreateAsync(OrderSubmissionTestData data, ActorContext actor)
        {
            var catalog = data.Prices.Catalog; var keys = new IdentityRuntimeTests.RuntimeKeys(); var settings = IdentityRuntimeTests.Settings(keys);
            settings["Mongo:Database"] = data.Database.DatabaseNamespace.DatabaseName;
            var factory = IdentityRuntimeTests.Factory(settings).WithWebHostBuilder(web => web.ConfigureTestServices(services => {
                services.RemoveAll<IClock>(); services.AddSingleton<IClock>(catalog.Clock);
                services.RemoveAll<MongoIdentitySessionStore>(); services.AddSingleton(catalog.Sessions);
                services.RemoveAll<OrderSubmissionService>(); services.AddSingleton(data.Service);
            }));
            // Approval changes the reader's access version, so the person signs in again exactly as in production.
            var version = (await data.Rows("identities").Find(new BsonDocument("_id", actor.UserId)).SingleAsync())["grantVersion"].AsInt64;
            var proof = new ProviderIdentityProof(actor.ProviderIssuer, actor.ProviderSubject, "catalog-fixture@example.invalid", true,
                "fixture-connection", catalog.Clock.UtcNow, catalog.Clock.UtcNow, "otp", "fixture-policy");
            var issued = await new MongoUnitOfWork(catalog.Client).ExecuteAsync((tx, ct) => catalog.Sessions.CreateAsync(tx,
                new(actor.UserId, 1, version, actor.ProviderIssuer, actor.ProviderSubject), proof, "synthetic-history-provider", ct));
            var client = factory.CreateClient(new() { BaseAddress = new(Origin), AllowAutoRedirect = false });
            client.DefaultRequestHeaders.Add("Cookie", OpaqueSessionCookie.Name + "=" + issued.OpaqueToken);
            var csrf = (await client.GetFromJsonAsync<JsonElement>("/api/v1/identity/csrf")).GetProperty("requestToken").GetString()!;
            return new([client, factory, keys], client, actor.UserId, csrf);
        }
        internal async Task<HttpResponseMessage> PostAsync(string path, object body)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/ordering" + path) { Content = JsonContent.Create(body) };
            request.Headers.Add("Origin", Origin); request.Headers.Add("X-Expected-Actor-Id", actorId.ToString()); request.Headers.Add("X-CSRF-Token", csrf);
            return await client.SendAsync(request);
        }
        public void Dispose() { foreach (var value in owned) value.Dispose(); }
    }
}
