using System.Text.RegularExpressions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using MongoDB.Bson;
using MongoDB.Driver;
using UnitToko.Api.Identity;
using UnitToko.Modules.Contracts;
using UnitToko.Modules.Identity;
using UnitToko.Modules.Identity.Contracts;
using UnitToko.Modules.Organizations;
using UnitToko.Platform.Authorization;
using UnitToko.Platform.Identity;
using UnitToko.Platform.Mongo;
using UnitToko.Tests.Authorization;

namespace UnitToko.Tests.Identity;

[Collection("Mongo")]
public sealed class FirstAdminBootstrapTests(MongoFixture fixture)
{
    private static readonly string[] IdentityCollections = ["identities", "memberships", "authorizationGrants", "accountInvitations",
        "authorizationHistory", "identityProviderIntents", "accountProfiles"];
    private static AuthorizationCommandMetadata Meta(string key) => new(key, "Reviewed synthetic access administrator", "first-admin-test");

    [Fact]
    public async Task Fresh_database_gets_two_approved_invitations_that_redeem_into_the_access_maker_and_checker()
    {
        await using var data = await Data.CreateAsync(fixture);
        var invitations = await data.Bootstrap("Owner@Example.test", "checker@example.test");
        Assert.Equal(["owner@example.test", "checker@example.test"], invitations.Select(invitation => invitation.Email));
        Assert.All(invitations, invitation =>
        {
            Assert.Matches(new Regex(@"\A[0-9a-f]{64}\z"), invitation.Code);
            Assert.Equal(data.Store.Clock.UtcNow.AddHours(72), invitation.ExpiresAt);
        });
        Assert.NotEqual(invitations[0].Code, invitations[1].Code);
        // The codes exist only in the operator's output: no stored row, history entry or delivery intent holds them.
        var stored = (await data.Rows("accountInvitations").Find(FilterDefinition<BsonDocument>.Empty).ToListAsync()).ToJson();
        var history = (await data.Rows("authorizationHistory").Find(FilterDefinition<BsonDocument>.Empty).ToListAsync()).ToJson();
        Assert.All(invitations, invitation => { Assert.DoesNotContain(invitation.Code, stored); Assert.DoesNotContain(invitation.Code, history); });
        Assert.DoesNotContain("secretHash", history); Assert.DoesNotContain("owner@example.test", history);
        Assert.Equal(0, await data.Rows("identityProviderIntents").CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty));

        var owner = await data.Redeem(invitations[0], "owner-subject");
        var approver = await data.Redeem(invitations[1], "approver-subject");
        var ownerGrant = await data.Rows("authorizationGrants").Find(new BsonDocument("userId", owner)).SingleAsync();
        var approverGrant = await data.Rows("authorizationGrants").Find(new BsonDocument("userId", approver)).SingleAsync();
        Assert.Equal(Sorted(RoleTemplates.Materialize("system-admin", [], [Permissions.PersonReviewRead]).Permissions), Sorted(Strings(ownerGrant, "permissions")));
        Assert.Equal(Sorted(RoleTemplates.Materialize("system-admin", [], [Permissions.AccessApprove, Permissions.AccessRevoke, Permissions.MembershipApprove,
            Permissions.OrganizationApprove, Permissions.PersonReviewRead]).Permissions.Except([Permissions.AccessPropose, Permissions.MembershipPropose,
            Permissions.InviteManage, Permissions.RecoveryInitiate, Permissions.TechnicalConfigure])), Sorted(Strings(approverGrant, "permissions")));
        // The checker can approve any system access the maker proposes; the maker delegates nothing.
        Assert.Contains(Permissions.InviteManage, Strings(approverGrant, "delegablePermissions"));
        Assert.Empty(Strings(ownerGrant, "delegablePermissions"));
        Assert.Equal("system", ownerGrant["scope"]["kind"].AsString);
    }

    [Fact]
    public async Task Maker_checker_still_holds_and_the_owner_signs_in_after_the_bootstrap_authority_lapses()
    {
        await using var data = await Data.CreateAsync(fixture);
        var invitations = await data.Bootstrap("owner@example.test", "checker@example.test");
        var owner = await data.Redeem(invitations[0], "owner-subject");
        var approver = await data.Redeem(invitations[1], "approver-subject");
        data.Store.Clock.UtcNow = data.Store.Clock.UtcNow.AddHours(73);
        Assert.Empty(await data.Rows("authorizationGrants").Find(new BsonDocument("expiresAt", new BsonDocument("$gt", data.Store.Clock.UtcNow.UtcDateTime))).ToListAsync());
        // Existing-identity sign-in: no invitation, and the expired bootstrap people are no longer needed.
        Assert.Equal(owner, (await data.Admit(data.Proof("owner-subject", "owner@example.test"), null)).Session.UserId);

        var ownerActor = new ActorContext(owner, data.Policy.TrustedIssuer, "owner-subject", 1, data.Store.Clock.UtcNow, FactorAssurance.MultiFactor);
        var approverActor = new ActorContext(approver, data.Policy.TrustedIssuer, "approver-subject", 1, data.Store.Clock.UtcNow, FactorAssurance.MultiFactor);
        var pending = await data.Service.ProposeAsync(ownerActor, new InvitationRequest("third@example.test", new(GrantScopeKind.System),
            data.Store.Clock.UtcNow.AddDays(1), new("system-admin", [], [Permissions.PersonReviewRead], [])), Meta("third-propose"));
        await Assert.ThrowsAsync<AuthorizationDeniedException>(() => data.Service.ApproveAsync(ownerActor, pending.Id, 1, Meta("third-self-approve")));
        await Assert.ThrowsAsync<AuthorizationDeniedException>(() => data.Service.ProposeAsync(approverActor, new InvitationRequest("fourth@example.test",
            new(GrantScopeKind.System), data.Store.Clock.UtcNow.AddDays(1)), Meta("checker-cannot-propose")));
        Assert.Equal("approved", (await data.Service.ApproveAsync(approverActor, pending.Id, 1, Meta("third-approve"))).Status);
    }

    [Fact]
    public async Task Refusals_write_nothing()
    {
        await using var data = await Data.CreateAsync(fixture);
        var before = await data.Snapshot();
        await Assert.ThrowsAsync<DomainValidationException>(() => data.Bootstrap("same@example.test", " SAME@example.test"));
        await Assert.ThrowsAsync<DomainValidationException>(() => data.Bootstrap("not an email", "checker@example.test"));
        var insecure = new IdentityOnboardingService(data.Store.Database, data.Store.Store, new(data.Store.Database), data.Protector,
            new("http://approved.example/", "approved-db", "v1"), data.Store.Clock);
        await Assert.ThrowsAsync<ArgumentException>(() => insecure.BootstrapFirstAdministratorsAsync(data.Unit, "owner@example.test", "checker@example.test"));
        Assert.Equal(before, await data.Snapshot());

        // Auth0 disabled: the operator command refuses before it touches the database.
        var disabled = new StringWriter(); var output = new StringWriter();
        Assert.NotEqual(0, await FirstAdminBootstrapCommand.RunAsync(data.CommandConfiguration(new() { ["Identity:Auth0:Enabled"] = "false" }),
            ["--owner-email", "owner@example.test", "--approver-email", "checker@example.test"], output, disabled));
        Assert.Contains("Auth0", disabled.ToString()); Assert.Empty(output.ToString());
        Assert.Equal(before, await data.Snapshot());

        // Anyone already in the identity collections means this is not a first start.
        await data.Store.AddActorAsync(1000, new(GrantScopeKind.System), Permissions.InviteManage);
        var existing = await data.Snapshot();
        await Assert.ThrowsAsync<InvalidOperationException>(() => data.Bootstrap("owner@example.test", "checker@example.test"));
        Assert.Equal(existing, await data.Snapshot());
    }

    [Fact]
    public async Task Bootstrap_identities_can_never_sign_in()
    {
        await using var data = await Data.CreateAsync(fixture);
        await data.Bootstrap("owner@example.test", "checker@example.test");
        var bootstrap = await data.Rows("identities").Find(FilterDefinition<BsonDocument>.Empty).ToListAsync();
        Assert.Equal(2, bootstrap.Count);
        foreach (var identity in bootstrap)
        {
            Assert.Equal(IdentityOnboardingService.BootstrapIssuer, identity["issuer"].AsString);
            await Assert.ThrowsAsync<AuthorizationDeniedException>(() => data.Admit(data.Proof(identity["subject"].AsString, "x@example.test") with
                { Issuer = IdentityOnboardingService.BootstrapIssuer }, null));
            await Assert.ThrowsAsync<AuthorizationDeniedException>(() => data.Admit(data.Proof(identity["subject"].AsString, "x@example.test"), null));
        }
        Assert.Equal(0, await data.Rows("identitySessions").CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty));
    }

    [Fact]
    public async Task Concurrent_runs_have_one_winner_and_a_later_run_is_refused()
    {
        await using var data = await Data.CreateAsync(fixture);
        async Task<bool> Run(string prefix)
        {
            try { await data.Bootstrap(prefix + "-owner@example.test", prefix + "-checker@example.test"); return true; }
            catch (Exception exception) when (exception is InvalidOperationException or PersistenceConflictException or MongoException) { return false; }
        }
        var results = await Task.WhenAll(Run("a"), Run("b"));
        Assert.Equal(1, results.Count(value => value));
        Assert.Equal(2, await data.Rows("accountInvitations").CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty));
        Assert.Equal(2, await data.Rows("identities").CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty));
        Assert.False(await Run("c"));
    }

    [Fact]
    public async Task Operator_command_prints_only_each_person_and_code_once_and_refuses_a_second_run()
    {
        await using var data = await Data.CreateAsync(fixture);
        using var keys = new IdentityRuntimeTests.RuntimeKeys();
        var configuration = data.CommandConfiguration(IdentityRuntimeTests.Settings(keys));
        string[] args = ["--owner-email", "owner@example.test", "--approver-email", "checker@example.test"];
        var output = new StringWriter(); var error = new StringWriter();
        Assert.Equal(0, await FirstAdminBootstrapCommand.RunAsync(configuration, args, output, error));
        Assert.Empty(error.ToString());
        var lines = output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Assert.Equal(2, lines.Length);
        var invitations = await data.Rows("accountInvitations").Find(FilterDefinition<BsonDocument>.Empty).Sort(new BsonDocument("_id", 1)).ToListAsync();
        foreach (var (line, invitation) in lines.Zip(invitations))
        {
            Assert.Contains(invitation["intendedEmail"].AsString, line);
            Assert.Contains("nomor undangan " + invitation["_id"].AsInt64, line);
            Assert.Matches(new Regex(@"kode undangan [0-9a-f]{64}\b"), line);
            Assert.Equal("https://login.unit-toko.co.id/", invitation["providerIssuer"].AsString);
            Assert.Equal("con_synthetic", invitation["providerConnectionId"].AsString);
        }
        var second = new StringWriter(); var refused = new StringWriter();
        Assert.NotEqual(0, await FirstAdminBootstrapCommand.RunAsync(configuration, args, second, refused));
        Assert.Empty(second.ToString()); Assert.NotEmpty(refused.ToString());
        Assert.Equal(2, await data.Rows("accountInvitations").CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty));
    }

    private static string[] Strings(BsonDocument document, string field) => [.. document[field].AsBsonArray.Select(value => value.AsString)];
    private static string[] Sorted(IEnumerable<string> values) => [.. values.Order(StringComparer.Ordinal)];

    private sealed class Data : IAsyncDisposable
    {
        public required StoreTestData Store { get; init; }
        public required MongoUnitOfWork Unit { get; init; }
        public required IdentityOnboardingService Service { get; init; }
        public required MongoIdentitySessionStore Sessions { get; init; }
        public required SessionPayloadProtector Protector { get; init; }
        public required SessionPolicy Policy { get; init; }
        public IMongoCollection<BsonDocument> Rows(string name) => Store.Database.GetCollection<BsonDocument>(name);
        public Task<System.Collections.Immutable.ImmutableArray<FirstAdministratorInvitation>> Bootstrap(string owner, string approver) =>
            Service.BootstrapFirstAdministratorsAsync(Unit, owner, approver);
        public ProviderIdentityProof Proof(string subject, string email) => new(Policy.TrustedIssuer, subject, email, true,
            Policy.TrustedConnectionId, Store.Clock.UtcNow, Store.Clock.UtcNow, "otp", Policy.AssurancePolicyVersion, "synthetic-challenge-" + subject, DisplayName: "Synthetic " + subject);
        public Task<SessionIssue> Admit(ProviderIdentityProof proof, InvitationRedemptionBinding? binding) => Unit.ExecuteAsync(async (tx, token) =>
            await Sessions.CreateAsync(tx, await Service.AdmitAsync(tx, proof, binding, token), proof, "{}", token));
        public async Task<long> Redeem(FirstAdministratorInvitation invitation, string subject) =>
            (await Admit(Proof(subject, invitation.Email), await Service.BindInvitationAsync(invitation.InvitationId, invitation.Code))).Session.UserId;
        /// <summary>Every identity collection and the id counters, so a refusal can be shown to have written nothing.</summary>
        public async Task<string> Snapshot()
        {
            var rows = new BsonDocument();
            foreach (var name in IdentityCollections.Append("idCounters"))
                rows[name] = new BsonArray(await Rows(name).Find(FilterDefinition<BsonDocument>.Empty).Sort(new BsonDocument("_id", 1)).ToListAsync());
            return rows.ToJson();
        }
        public IConfiguration CommandConfiguration(Dictionary<string, string?> settings)
        {
            settings["Mongo:Uri"] = Environment.GetEnvironmentVariable("UNITTOKO_TEST_MONGO_URI") ?? "mongodb://127.0.0.1:27028/?replicaSet=rs0";
            settings["Mongo:Database"] = Store.Database.DatabaseNamespace.DatabaseName;
            return new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        }
        public static async Task<Data> CreateAsync(MongoFixture fixture)
        {
            var store = await StoreTestData.CreateAsync(fixture);
            store.Clock.UtcNow = DateTimeOffset.FromUnixTimeMilliseconds(Math.Max(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), store.Clock.UtcNow.ToUnixTimeMilliseconds()));
            var unit = new MongoUnitOfWork(fixture.Client);
            var protector = SessionPayloadProtector.FromTestProvider(new EphemeralDataProtectionProvider());
            var policy = new SessionPolicy("https://approved.example/", "approved-db", "v1");
            return new() { Store = store, Unit = unit, Protector = protector, Policy = policy,
                Sessions = new(store.Database, unit, store.Clock, policy, protector), Service = new(store.Database, store.Store, new(store.Database), protector, policy, store.Clock) };
        }
        public ValueTask DisposeAsync() => Store.DisposeAsync();
    }
}
