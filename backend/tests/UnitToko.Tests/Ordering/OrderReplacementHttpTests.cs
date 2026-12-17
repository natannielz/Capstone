using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Runtime.Versioning;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MongoDB.Bson;
using MongoDB.Driver;
using UnitToko.Api.Identity;
using UnitToko.Modules.Identity;
using UnitToko.Modules.Identity.Contracts;
using UnitToko.Platform;
using UnitToko.Platform.Fulfillment;
using UnitToko.Platform.Identity;
using UnitToko.Platform.Ordering;
using UnitToko.Tests.Authorization;
using UnitToko.Tests.Documents;
using UnitToko.Tests.Identity;

namespace UnitToko.Tests.Ordering;

/// <summary>J07 slice 3: the replacement endpoints through real signed sessions, CSRF, actor binding and idempotency keys, on the
/// real order, dispatch, invoice and after-sales owners. The confirmation steps need the buyer-confirmation owner (slice 2).</summary>
[Collection("Mongo")]
[SupportedOSPlatform("windows")]
public sealed class OrderReplacementHttpTests(MongoFixture fixture)
{
    private const string Origin = "https://portal.unit-toko.co.id";
    private static readonly string Hash = new('b', 64);

    [WindowsStorageFact]
    public async Task Replacement_endpoints_show_the_hash_only_to_an_independent_approver_and_bind_approval_and_buyer_confirmation_to_signed_keyed_commands() {
        using var seals = new OrderReplacementTestData.Seals();
        var flow = await OrderReplacementTestData.SetupAsync(fixture, "replacement"); await using var data = flow.Data;
        var shop = OrderReplacementTestData.Shop;
        var approver = await data.Base.AddActorAsync(790421, shop, Permissions.CaseRead, Permissions.OrderAccept);
        var reader = await data.Base.AddActorAsync(790422, shop, Permissions.CaseRead);
        // The maker may approve replacements in general, so the refusal below is about independence and not a missing permission.
        await data.Base.AddGrantAsync(flow.Maker, 790423, shop, [Permissions.OrderAccept]);
        await OrderReplacementTestData.SeedPeopleAsync(data, approver.UserId, reader.UserId);
        await OrderReplacementTestData.ConvertSecondCartonAsync(data);
        using var keys = new IdentityRuntimeTests.RuntimeKeys(); var settings = IdentityRuntimeTests.Settings(keys);
        settings["Mongo:Database"] = data.Database.DatabaseNamespace.DatabaseName; settings["Release:Profile"] = "full";
        var sessions = new MongoIdentitySessionStore(data.Database, data.Unit, data.Clock, new("https://approved.example/", "fixture", "fixture"),
            SessionPayloadProtector.FromTestProvider(new EphemeralDataProtectionProvider()));
        foreach (var actor in new[] { approver, reader, flow.Maker, data.Buyer })
            if (!await data.Rows("accountProfiles").Find(new BsonDocument("_id", actor.UserId)).AnyAsync())
                await data.Rows("accountProfiles").InsertOneAsync(new BsonDocument { { "_id", actor.UserId }, { "schemaVersion", 1 }, { "version", 1L },
                    { "displayName", "Synthetic J07 HTTP participant " + actor.UserId }, { "verifiedEmail", "j07-http-" + actor.UserId + "@example.invalid" },
                    { "verifiedAt", data.Clock.UtcNow.UtcDateTime }, { "updatedAt", data.Clock.UtcNow.UtcDateTime } });
        await data.Rows("identities").UpdateManyAsync(FilterDefinition<BsonDocument>.Empty, Builders<BsonDocument>.Update.Set("securityVersion", 1L));
        using var factory = IdentityRuntimeTests.Factory(settings).WithWebHostBuilder(web => web.ConfigureTestServices(services => {
            services.RemoveAll<IClock>(); services.AddSingleton<IClock>(data.Clock);
            services.RemoveAll<MongoIdentitySessionStore>(); services.AddSingleton(sessions);
            services.RemoveAll<AfterSalesCaseService>(); services.AddSingleton(flow.Service);
            services.RemoveAll<OrderSubmissionService>(); services.AddSingleton(data.Orders);
        }));
        async Task<Browser> Open(ActorContext actor) {
            var client = factory.CreateClient(new() { BaseAddress = new(Origin), AllowAutoRedirect = false });
            var proof = new ProviderIdentityProof(actor.ProviderIssuer, actor.ProviderSubject, "j07-http@example.invalid", true, "fixture", data.Clock.UtcNow, data.Clock.UtcNow, "otp", "fixture");
            var issued = await data.Unit.ExecuteAsync((tx, ct) => sessions.CreateAsync(tx, new(actor.UserId, 1, actor.GrantVersion, actor.ProviderIssuer, actor.ProviderSubject), proof, "synthetic", ct));
            client.DefaultRequestHeaders.Add("Cookie", OpaqueSessionCookie.Name + "=" + issued.OpaqueToken);
            var csrf = await client.GetFromJsonAsync<JsonElement>("/api/v1/identity/csrf"); return new(client, actor.UserId, csrf.GetProperty("requestToken").GetString()!);
        }
        using var asApprover = await Open(approver); using var asReader = await Open(reader); using var asMaker = await Open(flow.Maker); using var asBuyer = await Open(data.Buyer);
        var caseId = flow.CaseId.ToString(CultureInfo.InvariantCulture); var returnId = flow.ReturnId.ToString(CultureInfo.InvariantCulture);
        var path = "/api/v1/fulfillment/cases/" + caseId + "/returns/" + returnId + "/replacement";
        var read = new { purpose = "after-sales-replacement" };

        // Reads: only the independent order.accept holder gets the hash to sign; the maker is told someone else must approve.
        var forApprover = await Ok(await asApprover.Post(path + "/query", read));
        Assert.Equal("awaiting", forApprover.GetProperty("state").GetString()); Assert.True(forApprover.GetProperty("canApprove").GetBoolean());
        Assert.Equal(flow.ResolutionHash, forApprover.GetProperty("resolutionHash").GetString()); Assert.Equal(1, forApprover.GetProperty("maxPackages").GetInt32());
        var forReader = await Ok(await asReader.Post(path + "/query", read));
        Assert.False(forReader.GetProperty("canApprove").GetBoolean()); Assert.False(forReader.GetProperty("needsOtherApprover").GetBoolean()); Assert.Equal(JsonValueKind.Null, forReader.GetProperty("resolutionHash").ValueKind);
        var forMaker = await Ok(await asMaker.Post(path + "/query", read));
        Assert.False(forMaker.GetProperty("canApprove").GetBoolean()); Assert.True(forMaker.GetProperty("needsOtherApprover").GetBoolean()); Assert.Equal(JsonValueKind.Null, forMaker.GetProperty("resolutionHash").ValueKind);
        Assert.Equal(HttpStatusCode.BadRequest, (await asApprover.Post(path + "/query", new { purpose = "access-review" })).StatusCode);
        using (var noCsrf = asApprover.Request(path + "/query", read)) { noCsrf.Headers.Remove("X-CSRF-Token"); Assert.Equal(HttpStatusCode.Forbidden, (await asApprover.Client.SendAsync(noCsrf)).StatusCode); }

        // Approval: independent, keyed, exactly one decision, no stock and no money.
        var body = new { resolutionHash = flow.ResolutionHash, packages = 1, reason = "Persetujuan sintetis oleh petugas independen" };
        var refused = await asMaker.Post(path, body, "j07-http-maker"); Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.Equal("independent_actor_required", (await refused.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
        Assert.Equal(HttpStatusCode.Forbidden, (await asReader.Post(path, body, "j07-http-reader")).StatusCode);
        Assert.Equal(0, await data.Rows(OrderReplacementSchemas.Collection).CountDocumentsAsync(new BsonDocument()));
        var approved = await Ok(await asApprover.Post(path, body, "j07-http-approve"));
        Assert.Equal("approved", approved.GetProperty("state").GetString()); Assert.False(approved.GetProperty("stockReserved").GetBoolean()); Assert.Equal(1, approved.GetProperty("packages").GetInt64());
        Assert.Equal(returnId, approved.GetProperty("returnId").GetString());
        Assert.Equal(approved.ToString(), (await Ok(await asApprover.Post(path, body, "j07-http-approve"))).ToString());
        Assert.Equal(HttpStatusCode.Conflict, (await asApprover.Post(path, body, "j07-http-second-key")).StatusCode);
        var after = await Ok(await asApprover.Post(path + "/query", read));
        Assert.Equal("approved", after.GetProperty("state").GetString()); Assert.False(after.GetProperty("canApprove").GetBoolean()); Assert.Equal(JsonValueKind.Null, after.GetProperty("resolutionHash").ValueKind);

        // The buyer sees the approved goods in the order timeline; a reader of the case who is not the buyer does not.
        var timeline = "/api/v1/ordering/orders/" + data.OrderId.ToString(CultureInfo.InvariantCulture) + "/timeline/replacements/query"; var page = new { purpose = "order-timeline", beforeId = (string?)null, limit = 25 };
        var listed = await Ok(await asBuyer.Post(timeline, page)); var item = Assert.Single(listed.GetProperty("items").EnumerateArray());
        Assert.Equal("approved", item.GetProperty("state").GetString()); Assert.Equal(returnId, item.GetProperty("id").GetString()); Assert.Equal(64, item.GetProperty("recordHash").GetString()!.Length);
        Assert.False(string.IsNullOrWhiteSpace(item.GetProperty("productName").GetString())); Assert.Equal(1, item.GetProperty("packages").GetInt64());
        foreach (var hidden in new[] { "actorId", "people", "requestKey", "bodyHash", "auditId", "fence" }) Assert.False(item.TryGetProperty(hidden, out _));
        Assert.Equal(HttpStatusCode.Forbidden, (await asReader.Post(timeline, page)).StatusCode);

        // Confirmation is the buyer's own command bound to the shown record hash; staff are refused.
        var confirmPath = "/api/v1/ordering/replacements/" + returnId + "/confirm"; var recordHash = item.GetProperty("recordHash").GetString();
        Assert.Equal(HttpStatusCode.Forbidden, (await asApprover.Post(confirmPath, new { recordHash, reason = "Konfirmasi sintetis" }, "j07-http-staff-confirm")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await asBuyer.Post(confirmPath, new { recordHash = Hash, reason = "Konfirmasi sintetis" }, "j07-http-stale-confirm")).StatusCode);
        var confirmed = await Ok(await asBuyer.Post(confirmPath, new { recordHash, reason = "Konfirmasi sintetis" }, "j07-http-confirm"));
        Assert.Equal("confirmed", confirmed.GetProperty("state").GetString()); Assert.True(confirmed.GetProperty("stockReserved").GetBoolean());
        Assert.Equal(confirmed.ToString(), (await Ok(await asBuyer.Post(confirmPath, new { recordHash, reason = "Konfirmasi sintetis" }, "j07-http-confirm"))).ToString());
        Assert.Equal("confirmed", Assert.Single((await Ok(await asBuyer.Post(timeline, page))).GetProperty("items").EnumerateArray()).GetProperty("state").GetString());
        Assert.Equal("confirmed", (await Ok(await asReader.Post(path + "/query", read))).GetProperty("state").GetString());
    }
    private static async Task<JsonElement> Ok(HttpResponseMessage response) {
        using (response) { Assert.Equal(HttpStatusCode.OK, response.StatusCode); Assert.True(response.Headers.CacheControl?.NoStore); return (await response.Content.ReadFromJsonAsync<JsonElement>()).Clone(); }
    }
    private sealed class Browser(HttpClient client, long actor, string csrf) : IDisposable
    {
        internal HttpClient Client => client;
        internal HttpRequestMessage Request(string path, object body, string? key = null) {
            var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(body) };
            request.Headers.Add("Origin", Origin); request.Headers.Add("X-CSRF-Token", csrf); request.Headers.Add("X-Expected-Actor-Id", actor.ToString(CultureInfo.InvariantCulture));
            if (key is not null) request.Headers.Add("Idempotency-Key", key); return request;
        }
        internal async Task<HttpResponseMessage> Post(string path, object body, string? key = null) { using var request = Request(path, body, key); return await client.SendAsync(request); }
        public void Dispose() => client.Dispose();
    }
}
