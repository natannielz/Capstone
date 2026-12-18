using MongoDB.Bson;
using MongoDB.Driver;
using UnitToko.Modules.Identity;
using UnitToko.Modules.Identity.Contracts;
using UnitToko.Modules.Organizations;
using UnitToko.Platform.Authorization;
using UnitToko.Platform.Mongo;

namespace UnitToko.Tests.Authorization;

/// <summary>J12 step 5 and J11 step 3: moving a person, their effective access, and person lookup that stays inside the caller's scope.</summary>
[Collection("Mongo")]
public sealed class AccessPeopleTests(MongoFixture fixture)
{
    private static AuthorizationCommandMetadata Metadata(string key) => new(key, "Reviewed people change", "people-test");
    private static readonly GrantScope BranchA = new(GrantScopeKind.BuyingBranch, 10, 11), BranchB = new(GrantScopeKind.BuyingBranch, 10, 12);
    private static readonly ResourceScope InA = new(BuyingOrganizationId: 10, BranchId: 11), InB = new(BuyingOrganizationId: 10, BranchId: 12);

    private static async Task<(StoreTestData Data, ActorContext Admin, ActorContext Approver, ActorContext Person)> MoveWorldAsync(MongoFixture fixture)
    {
        var data = await StoreTestData.CreateAsync(fixture);
        var admin = await data.AddActorAsync(1000, new(GrantScopeKind.System), Permissions.MembershipPropose, Permissions.MembershipApprove,
            Permissions.AccessApprove, Permissions.AccessRevoke, Permissions.AccessAuditRead);
        var approver = await data.AddActorAsync(1002, new(GrantScopeKind.BuyingOrganization, 10), Permissions.MembershipApprove,
            Permissions.AccessApprove, Permissions.AccessRevoke);
        foreach (var id in new[] { admin.UserId, approver.UserId })
            await Rows(data, "authorizationGrants").UpdateOneAsync(new BsonDocument("_id", id),
                Builders<BsonDocument>.Update.Set("delegablePermissions", new BsonArray { Permissions.BranchPic, Permissions.OrderRead }));
        var person = await data.AddActorAsync(1001, BranchA, Permissions.BranchPic, Permissions.OrderRead);
        return (data, admin, approver, person);
    }

    [Fact]
    public async Task Move_is_one_independent_approval_that_ends_old_access_for_existing_sessions_at_once()
    {
        var (data, admin, approver, person) = await MoveWorldAsync(fixture);
        await using var _ = data;
        Assert.True(ScopePolicy.Compile(person, await data.Store.ReadCurrentAsync(person), Permissions.OrderRead, data.Clock.UtcNow).Matches(InA));
        var proposal = await data.Administration.ProposeMoveAsync(admin, new(person.UserId, 1, BranchB, data.Clock.UtcNow), Metadata("move"));

        var self = await Assert.ThrowsAsync<AuthorizationDeniedException>(() => data.Administration.ApproveMembershipAsync(admin, proposal.Id, 1, Metadata("self")));
        Assert.Equal("independent_actor_required", self.Code);
        // Approval authority only in the new branch cannot end access in the old one.
        var onlyB = await data.AddActorAsync(1003, BranchB, Permissions.MembershipApprove, Permissions.AccessApprove, Permissions.AccessRevoke);
        await Rows(data, "authorizationGrants").UpdateOneAsync(new BsonDocument("_id", onlyB.UserId),
            Builders<BsonDocument>.Update.Set("delegablePermissions", new BsonArray { Permissions.BranchPic, Permissions.OrderRead }));
        var outside = await Assert.ThrowsAsync<AuthorizationDeniedException>(() => data.Administration.ApproveMembershipAsync(onlyB, proposal.Id, 1, Metadata("outside")));
        Assert.Equal("scope_denied", outside.Code);
        var otherOrganization = await data.AddActorAsync(1004, new(GrantScopeKind.BuyingOrganization, 20), Permissions.MembershipApprove, Permissions.AccessApprove, Permissions.AccessRevoke);
        await Assert.ThrowsAsync<AuthorizationDeniedException>(() => data.Administration.ApproveMembershipAsync(otherOrganization, proposal.Id, 1, Metadata("other")));
        Assert.Contains("approve", Assert.Single(await data.Administration.ListProposalsAsync(approver, 0, 10)).AllowedActions);
        Assert.Equal(BranchA, Assert.Single(await data.Administration.ListProposalsAsync(approver, 0, 10)).MovedFrom);

        var moved = await data.Administration.ApproveMembershipAsync(approver, proposal.Id, 1, Metadata("approve"));

        Assert.Equal(2, moved.GrantVersion);
        await Assert.ThrowsAsync<AuthorizationDeniedException>(() => data.Store.ReadCurrentAsync(person)); // the old session's grant version
        var renewed = person with { GrantVersion = moved.GrantVersion };
        var query = ScopePolicy.Compile(renewed, await data.Store.ReadCurrentAsync(renewed), Permissions.OrderRead, data.Clock.UtcNow);
        Assert.True(query.Matches(InB));
        Assert.False(query.Matches(InA));
        Assert.Equal("suspended", (await Rows(data, "memberships").Find(new BsonDocument("_id", person.UserId)).SingleAsync())["status"].AsString);
        Assert.Equal("revoked", (await Rows(data, "authorizationGrants").Find(new BsonDocument("_id", person.UserId)).SingleAsync())["status"].AsString);
        var effective = (await data.Administration.ReadSubjectAsync(admin, person.UserId)).Effective;
        Assert.Equal(new[] { ("membership", BranchB), ("grant", BranchB) }, effective.Select(row => (row.Source, row.Scope)).ToArray());
        Assert.Equal(new[] { Permissions.BranchPic, Permissions.OrderRead }.Order(StringComparer.Ordinal), effective[1].Permissions);
        Assert.Contains("access.membership.moved", (await Rows(data, "authorizationHistory").Find(FilterDefinition<BsonDocument>.Empty).ToListAsync()).Select(row => row["operation"].AsString));
    }

    [Fact]
    public async Task Move_refuses_a_membership_that_changed_after_the_proposal()
    {
        var (data, admin, approver, person) = await MoveWorldAsync(fixture);
        await using var _ = data;
        var proposal = await data.Administration.ProposeMoveAsync(admin, new(person.UserId, 1, BranchB, data.Clock.UtcNow), Metadata("move"));
        // Any change to a carried grant after the proposal (here its version moves on) must stop the move as a whole.
        await Rows(data, "authorizationGrants").UpdateOneAsync(new BsonDocument("_id", person.UserId), Builders<BsonDocument>.Update.Inc("version", 1L));
        var changed = await Assert.ThrowsAsync<PersistenceConflictException>(() => data.Administration.ApproveMembershipAsync(approver, proposal.Id, 1, Metadata("approve")));
        Assert.Equal("membership_move_changed", changed.Code);
        Assert.Equal(1, await Rows(data, "memberships").CountDocumentsAsync(new BsonDocument("userId", person.UserId)));
    }

    [Fact]
    public async Task Effective_access_lists_exactly_what_the_server_authorizes_for_every_permission()
    {
        await using var data = await StoreTestData.CreateAsync(fixture);
        var reviewer = await data.AddActorAsync(1000, new(GrantScopeKind.System), Permissions.AccessAuditRead);
        var person = await data.AddActorAsync(1001, BranchA, Permissions.BranchPic, Permissions.OrderRead);
        await data.AddGrantAsync(person, 1002, BranchB, [Permissions.OrderRead]); // branch scope without the PIC marker: not effective
        await data.AddGrantAsync(person, 1003, new(GrantScopeKind.BuyerOwned, 20, 21), [Permissions.OrderRead]);
        await data.AddGrantAsync(person, 1004, new(GrantScopeKind.FulfillmentShop, 100, ShopId: 101, ChannelId: 103), [Permissions.StockRead, Permissions.CatalogRead]);
        await Rows(data, "authorizationGrants").UpdateOneAsync(new BsonDocument("_id", 1003L), Builders<BsonDocument>.Update.Set("expiresAt", data.Clock.UtcNow.AddDays(-1).UtcDateTime)
            .Set("effectiveAt", data.Clock.UtcNow.AddDays(-2).UtcDateTime));
        await data.Administration.SuspendScopeAsync(await data.AddActorAsync(1005, new(GrantScopeKind.System), Permissions.AccessRevoke), 21, 1, Metadata("scope-off"));
        await NameUnitAsync(data, 10, "Organisasi Contoh"); await NameUnitAsync(data, 11, "Cabang Utara");

        var summary = await data.Administration.ReadSubjectAsync(reviewer, person.UserId);

        var current = await data.Store.ReadCurrentAsync(person);
        var allowed = Permissions.Catalog.Keys.SelectMany(permission => ScopePolicy.Compile(person, current, permission, data.Clock.UtcNow).Clauses
            .Select(clause => (permission, clause.Scope))).ToHashSet();
        var listed = summary.Effective.Where(row => row.Source != "membership").SelectMany(row => row.Permissions.Select(permission => (permission, row.Scope))).ToHashSet();
        Assert.NotEmpty(allowed);
        Assert.Equal(allowed.OrderBy(row => row.ToString()), listed.OrderBy(row => row.ToString()));
        Assert.Equal("Organisasi Contoh · Cabang Utara", summary.Effective.First(row => row.Scope == BranchA).ScopeName);
        // Units without an approved profile are named generically, never by their number.
        Assert.DoesNotContain(summary.Effective, row => row.ScopeName.Any(char.IsDigit));

        await data.Administration.SuspendIdentityAsync(await data.AddActorAsync(1006, new(GrantScopeKind.System), Permissions.AccessRevoke), person.UserId, 1, Metadata("leave"));
        Assert.Empty((await data.Administration.ReadSubjectAsync(reviewer, person.UserId)).Effective);
    }

    [Fact]
    public async Task Scoped_reviewer_sees_only_effective_access_inside_their_own_scope()
    {
        await using var data = await StoreTestData.CreateAsync(fixture);
        var reviewer = await data.AddActorAsync(1000, BranchA, Permissions.AccessRevoke);
        var person = await data.AddActorAsync(1001, BranchA, Permissions.BranchPic, Permissions.OrderRead);
        await data.AddGrantAsync(person, 1002, new(GrantScopeKind.BuyingBranch, 20, 21), [Permissions.BranchPic, Permissions.OrderRead]);
        var effective = (await data.Administration.ReadSubjectAsync(reviewer, person.UserId)).Effective;
        Assert.NotEmpty(effective);
        Assert.All(effective, row => Assert.Equal(BranchA, row.Scope));
        var outsider = await data.AddActorAsync(1003, new(GrantScopeKind.BuyingBranch, 20, 21), Permissions.OrderRead);
        Assert.Equal("resource_unavailable", (await Assert.ThrowsAsync<AuthorizationDeniedException>(() => data.Administration.ReadSubjectAsync(reviewer, outsider.UserId))).Code);
    }

    [Fact]
    public async Task Delegation_recipient_lookup_gives_one_answer_for_unknown_outside_and_self()
    {
        await using var data = await StoreTestData.CreateAsync(fixture);
        var shop = new GrantScope(GrantScopeKind.FulfillmentShop, 100, ShopId: 101, ChannelId: 103);
        var giver = await data.AddActorAsync(5100, new(GrantScopeKind.System), Permissions.AccessPropose);
        await data.AddGrantAsync(giver, 5101, shop, [Permissions.StockRead], [Permissions.StockRead]);
        var recipient = await data.AddActorAsync(5200, shop, Permissions.CatalogRead);
        var outsider = await data.AddActorAsync(5300, BranchA, Permissions.OrderRead);
        var plain = await data.AddActorAsync(5400, shop, Permissions.CatalogRead);
        foreach (var actor in new[] { giver, recipient, outsider, plain })
            await Rows(data, "accountProfiles").InsertOneAsync(new BsonDocument { { "_id", actor.UserId }, { "schemaVersion", 1 }, { "version", 1L },
                { "displayName", "Orang " + actor.UserId }, { "verifiedEmail", "orang" + actor.UserId + "@example.test" },
                { "verifiedAt", data.Clock.UtcNow.UtcDateTime }, { "updatedAt", data.Clock.UtcNow.UtcDateTime } });
        var service = new TemporaryDelegationService(data.Database, new MongoUnitOfWork((MongoClient)data.Database.Client), new(data.Database), data.Clock);

        var found = await service.FindRecipientAsync(giver, 5101, "orang5200@example.test");

        Assert.NotNull(found);
        Assert.Equal(("Orang 5200", "o***@example.test"), (found.DisplayName, found.MaskedEmail));
        Assert.Equal(shop, Assert.Single(found.Memberships).Scope);
        Assert.Null(await service.FindRecipientAsync(giver, 5101, "orang5300@example.test")); // a person outside the source unit
        Assert.Null(await service.FindRecipientAsync(giver, 5101, "nobody@example.test"));
        Assert.Null(await service.FindRecipientAsync(giver, 5101, "orang5100@example.test")); // the sender
        Assert.Null(await service.FindRecipientAsync(giver, 5101, "orang5200"));               // never a partial match
        Assert.Null(await service.FindRecipientAsync(giver, 5200, "orang5200@example.test"));  // a source the sender does not hold
        await Assert.ThrowsAsync<AuthorizationDeniedException>(() => service.FindRecipientAsync(plain, 5101, "orang5200@example.test"));
    }

    private static async Task NameUnitAsync(StoreTestData data, long id, string name)
    {
        var scope = await Rows(data, "authorizationScopes").Find(new BsonDocument("_id", id)).SingleAsync();
        await Rows(data, "organizationProfiles").InsertOneAsync(new BsonDocument {
            { "_id", id }, { "schemaVersion", 1 }, { "kind", scope["kind"] }, { "parentId", scope.GetValue("parentId", BsonNull.Value) },
            { "code", "NODE-" + id }, { "normalizedCode", "NODE-" + id }, { "name", name }, { "version", 1L }, { "createdBy", 998L },
            { "updatedBy", 999L }, { "createdAt", data.Clock.UtcNow.UtcDateTime }, { "updatedAt", data.Clock.UtcNow.UtcDateTime }, { "approvedProposalId", id + 10000 } });
    }

    private static IMongoCollection<BsonDocument> Rows(StoreTestData data, string name) => data.Database.GetCollection<BsonDocument>(name);
}
