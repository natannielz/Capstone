using System.Collections.Immutable;
using MongoDB.Bson;
using MongoDB.Driver;
using UnitToko.Modules.Contracts;
using UnitToko.Modules.Identity;
using UnitToko.Modules.Identity.Contracts;
using UnitToko.Modules.Organizations;
using UnitToko.Platform.Mongo;

namespace UnitToko.Platform.Authorization;

/// <summary>People and access review: effective access, unit names, and moving a person between units of the same kind.</summary>
public sealed partial class AccessAdministrationService
{
    /// <summary>What the person's stored authority allows now, line by line, from <see cref="ScopePolicy.EffectiveClauses"/>, the
    /// same calculation sign-in authorization uses. Only lines inside the reader's own authority are returned.</summary>
    private ImmutableArray<EffectiveAccessSummary> Effective(AuthorizationSnapshot person, bool all, ImmutableArray<GrantScope> authorities)
    {
        var now = clock.UtcNow;
        bool Visible(GrantScope scope) => all || authorities.Any(authority => ScopePolicy.ContainsScope(authority, scope));
        var memberships = person.Memberships.Where(membership => ScopePolicy.IsMembershipEffective(membership, person, now) && Visible(membership.Scope))
            .OrderBy(membership => membership.Id).Select(membership => new EffectiveAccessSummary("membership", null, membership.Scope, "", [], membership.ExpiresAt));
        var grants = Permissions.Catalog.Keys
            .SelectMany(permission => ScopePolicy.EffectiveClauses(person, permission, now).Select(clause => (clause.GrantId, Permission: permission)))
            .GroupBy(row => row.GrantId).OrderBy(group => group.Key).Select(group =>
            {
                var grant = person.Grants.Single(value => value.Id == group.Key);
                var bound = person.Memberships.Single(value => value.Id == grant.MembershipId).ExpiresAt;
                return new EffectiveAccessSummary(grant.TemplateId == TemporaryDelegationPolicy.TemplateId ? "temporaryDelegation" : "grant",
                    grant.TemplateId, grant.Scope, "", [.. group.Select(row => row.Permission).Distinct().Order(StringComparer.Ordinal)],
                    new[] { grant.ExpiresAt, bound }.Where(end => end.HasValue).Min());
            }).Where(row => Visible(row.Scope));
        return [.. memberships, .. grants];
    }

    /// <summary>Approved unit names for scopes, most general unit first. A unit without an approved profile is never shown by number.</summary>
    internal static async Task<Func<GrantScope, string>> ScopeNamesAsync(IMongoDatabase database, IEnumerable<GrantScope> scopes, IClientSessionHandle session, CancellationToken token)
    {
        static IEnumerable<long> Nodes(GrantScope scope) => new[] { scope.OrganizationId, scope.BranchId, scope.DivisionId, scope.ShopId,
            scope.WarehouseId, scope.ChannelId }.Where(id => id.HasValue).Select(id => id!.Value);
        var names = await NodeNamesAsync(database, scopes.SelectMany(Nodes), session, token);
        return scope => scope.Kind == GrantScopeKind.System ? "Seluruh sistem" : string.Join(" · ", Nodes(scope).Select(id => names.GetValueOrDefault(id, UnnamedUnit)));
    }
    private const string UnnamedUnit = "Unit belum bernama";
    private static async Task<Dictionary<long, string>> NodeNamesAsync(IMongoDatabase database, IEnumerable<long> nodeIds, IClientSessionHandle session, CancellationToken token)
    {
        var ids = nodeIds.Distinct().ToArray();
        if (ids.Length == 0) return [];
        var profiles = await database.GetCollection<BsonDocument>("organizationProfiles").Find(session, F.In("_id", ids))
            .Project<BsonDocument>(new BsonDocument { { "_id", 1 }, { "name", 1 } }).ToListAsync(token);
        return profiles.Where(profile => profile["_id"].IsInt64 && profile.GetValue("name", BsonNull.Value).IsString)
            .ToDictionary(profile => profile["_id"].AsInt64, profile => profile["name"].AsString);
    }
    private async Task<Dictionary<long, string>> PersonNamesAsync(IEnumerable<long> userIds, IClientSessionHandle session, CancellationToken token)
    {
        var ids = userIds.Distinct().ToArray();
        if (ids.Length == 0) return [];
        var profiles = await Collection("accountProfiles").Find(session, F.In("_id", ids))
            .Project<BsonDocument>(new BsonDocument { { "_id", 1 }, { "displayName", 1 } }).ToListAsync(token);
        return profiles.Where(profile => profile.GetValue("displayName", BsonNull.Value).IsString)
            .ToDictionary(profile => profile["_id"].AsInt64, profile => profile["displayName"].AsString);
    }

    private async Task<ImmutableArray<AccessHistoryEntry>> NameHistoryAsync(ImmutableArray<AccessHistoryEntry> entries, IClientSessionHandle session, CancellationToken token)
    {
        static bool UnitSubject(string operation) => operation.StartsWith("access.scope.", StringComparison.Ordinal) || operation.StartsWith("organization.", StringComparison.Ordinal);
        var people = await PersonNamesAsync(entries.Select(entry => entry.ActorId).Concat(entries.Where(entry => !UnitSubject(entry.Operation)).Select(entry => entry.SubjectId)), session, token);
        var units = await NodeNamesAsync(database, entries.Where(entry => UnitSubject(entry.Operation)).Select(entry => entry.SubjectId), session, token);
        var scopes = await ScopeNamesAsync(database, entries.Where(entry => entry.Scope is not null).Select(entry => entry.Scope!), session, token);
        return [.. entries.Select(entry => entry with
        {
            ActorName = people.GetValueOrDefault(entry.ActorId, "Akun tanpa nama"),
            SubjectName = UnitSubject(entry.Operation) ? units.GetValueOrDefault(entry.SubjectId, UnnamedUnit) : people.GetValueOrDefault(entry.SubjectId, "Akun tanpa nama"),
            ScopeName = entry.Scope is null ? null : scopes(entry.Scope)
        })];
    }

    /// <summary>Active units with their approved names, for staff who propose memberships and moves (administrative membership.propose).</summary>
    // shortcut: returns every active unit in one list; page it when a directory passes a few thousand units.
    // Unit names are organization data, not personal data, so this read is not a privileged read event (whose operations are a fixed list).
    public Task<IReadOnlyList<ScopeChoice>> ListScopeChoicesAsync(ActorContext actor, CancellationToken cancellationToken = default) =>
        store.ReadAsync<IReadOnlyList<ScopeChoice>>(actor, async (snapshot, session, token) =>
        {
            DemandAdministrative(actor, snapshot, Permissions.MembershipPropose);
            var nodes = snapshot.Directory.Nodes.Where(node => node.Status == AuthorizationStatus.Active).OrderBy(node => node.Id).ToArray();
            var names = await NodeNamesAsync(database, nodes.Select(node => node.Id), session, token);
            return [.. nodes.Select(node => new ScopeChoice(node.Id, node.Kind, node.ParentId, names.GetValueOrDefault(node.Id, UnnamedUnit)))];
        }, cancellationToken);

    /// <summary>Proposes moving one active membership, with its role grants, to another unit of the same kind. Approval ends the old
    /// membership and grants and starts the new ones in one transaction (<see cref="ApproveMoveAsync"/>).</summary>
    public async Task<AccessProposalResult> ProposeMoveAsync(ActorContext actor, MembershipMoveRequest request, AuthorizationCommandMetadata metadata, CancellationToken cancellationToken = default)
    {
        ValidateVersion(request.MembershipId, request.ExpectedVersion);
        if (request.Scope is null || request.EffectiveAt == default) throw new DomainValidationException("invalid_membership_move", "A target unit and start time are required");
        var proposalId = (await ids.NextAsync("authorizationProposals", cancellationToken)).Value;
        var historyId = (await ids.NextAsync("authorizationHistory", cancellationToken)).Value;
        Membership? from = null; BsonDocument? payload = null;
        var result = await store.ExecuteCommandAsync(actor, "access.membership.propose", metadata, request,
            async (snapshot, session, token) =>
            {
                var decision = DemandAdministrative(actor, snapshot, Permissions.MembershipPropose);
                from = AuthorizationBson.Membership(await FindAsync("memberships", request.MembershipId, session, token));
                if (from.Version != request.ExpectedVersion || from.Status != AuthorizationStatus.Active)
                    throw new PersistenceConflictException("version_conflict", "Membership changed; refresh and try again");
                if (request.Scope.Kind != from.Scope.Kind || request.Scope == from.Scope)
                    throw new DomainValidationException("invalid_membership_move", "Choose another unit of the same kind");
                ValidateEffective(from.UserId, request.EffectiveAt, from.ExpiresAt);
                await RequireActiveIdentityAsync(from.UserId, session, token);
                if (!ScopePolicy.IsScopeActive(request.Scope, snapshot.Directory)) throw new AuthorizationDeniedException("scope_unavailable");
                var grants = await MovableGrantsAsync(from, session, token);
                payload = new BsonDocument { { "userId", from.UserId }, { "scope", AuthorizationBson.Scope(request.Scope) }, { "effectiveAt", request.EffectiveAt.UtcDateTime },
                    { "moveFrom", new BsonDocument { { "membershipId", from.Id }, { "version", from.Version }, { "scope", AuthorizationBson.Scope(from.Scope) },
                        { "grants", new BsonArray(grants.Select(grant => new BsonDocument { { "id", grant.Id }, { "version", grant.Version } })) } } } };
                if (from.ExpiresAt is { } expires) payload.Add("expiresAt", expires.UtcDateTime);
                return new(decision, ScopePolicy.RequiredNodes(request.Scope, snapshot.Directory).Concat(ScopePolicy.RequiredNodes(from.Scope, snapshot.Directory)).Distinct().ToImmutableArray());
            }, async (session, token) =>
            {
                var proposal = Proposal(proposalId, "membership", from!.UserId, request.Scope, actor.UserId, metadata.Reason, payload!);
                await Collection("authorizationProposals").InsertOneAsync(session, proposal, cancellationToken: token);
                await AuditAsync(historyId, actor, from.UserId, "access.membership.move.proposed", metadata, new(), proposal, session, token);
                return ProposalResult(proposal);
            }, cancellationToken);
        return ParseProposalResult(result);
    }

    /// <summary>Role grants carried by a move. Temporary delegations stay with their delegation record and stop with the old membership.</summary>
    // shortcut: a grant narrower than its membership or a historical read grant blocks the move; revoke it first, or map it once moves need it.
    private async Task<PermissionGrant[]> MovableGrantsAsync(Membership from, IClientSessionHandle session, CancellationToken token)
    {
        var grants = (await Collection("authorizationGrants").Find(session, F.Eq("membershipId", from.Id) & F.Eq("status", "active")).ToListAsync(token))
            .Select(AuthorizationBson.Grant).Where(grant => grant.RevokedAt is null && grant.TemplateId != TemporaryDelegationPolicy.TemplateId)
            .OrderBy(grant => grant.Id).ToArray();
        if (grants.Any(grant => grant.UserId != from.UserId || grant.Scope != from.Scope || grant.TemplateId == HistoricalReadPolicy.TemplateId))
            throw new DomainValidationException("membership_move_unsupported", "Revoke grants that differ from the membership's unit before moving it");
        return grants;
    }

    private static bool IsMove(BsonDocument proposal) => proposal["request"].AsBsonDocument.Contains("moveFrom");
    private static GrantScope? MovedFrom(BsonDocument proposal) =>
        IsMove(proposal) ? AuthorizationBson.Scope(proposal["request"]["moveFrom"]["scope"].AsBsonDocument) : null;

    private sealed record MovePlan(Membership Target, Membership From, BsonDocument FromDocument, PermissionGrant[] OldGrants,
        BsonDocument[] OldDocuments, PermissionGrant[] NewGrants);

    /// <summary>The approver must independently approve the new membership and every carried grant in the new unit, and be able to
    /// revoke in the old unit. Any change to the old membership or its grants since the proposal is a conflict, never a partial move.</summary>
    private async Task<(CommandAuthorization Authorization, MovePlan Plan)> AuthorizeMoveAsync(ActorContext actor, AuthorizationSnapshot snapshot,
        BsonDocument proposal, Membership target, long[] newGrantIds, IClientSessionHandle session, CancellationToken token)
    {
        var move = proposal["request"]["moveFrom"].AsBsonDocument;
        var fromDocument = await FindAsync("memberships", move["membershipId"].AsInt64, session, token);
        var from = AuthorizationBson.Membership(fromDocument);
        var listed = move["grants"].AsBsonArray.Select(value => (Id: value["id"].AsInt64, Version: value["version"].AsInt64)).ToArray();
        var current = await MovableGrantsAsync(from, session, token);
        if (from.UserId != target.UserId || from.Status != AuthorizationStatus.Active || from.Version != move["version"].AsInt64 ||
            !current.Select(grant => (grant.Id, grant.Version)).SequenceEqual(listed))
            throw new PersistenceConflictException("membership_move_changed", "The membership or its grants changed; propose the move again");
        if (newGrantIds.Length != current.Length) throw new PersistenceConflictException("membership_move_changed", "The membership or its grants changed; propose the move again");
        var requestedBy = proposal["requestedBy"].AsInt64;
        var newGrants = current.Select((grant, index) => grant with
        {
            Id = newGrantIds[index], MembershipId = target.Id, Scope = target.Scope, Status = AuthorizationStatus.Active, RequestedBy = requestedBy,
            ApprovedBy = actor.UserId, Reason = proposal["reason"].AsString, EffectiveAt = target.EffectiveAt, RevokedAt = null, Version = 1
        }).ToArray();
        var now = clock.UtcNow;
        var join = AccessGrantPolicy.CanApproveMembership(actor, snapshot, target, requestedBy, now);
        if (!join.Allowed) return (new(join, []), null!);
        var leave = AuthorizeScope(actor, snapshot, Permissions.AccessRevoke, from.Scope).Decision;
        if (!leave.Allowed) return (new(leave, []), null!);
        var grantIds = join.GrantIds.Concat(leave.GrantIds).ToList();
        foreach (var grant in newGrants)
        {
            var decision = AccessGrantPolicy.CanApprove(actor, snapshot, grant, now);
            if (!decision.Allowed) return (new(decision, []), null!);
            grantIds.AddRange(decision.GrantIds);
        }
        var oldDocuments = await Collection("authorizationGrants").Find(session, F.In("_id", current.Select(grant => grant.Id))).Sort(new BsonDocument("_id", 1)).ToListAsync(token);
        return (new(new(true, "allowed", [.. grantIds.Distinct()]), ScopePolicy.RequiredNodes(target.Scope, snapshot.Directory)
                .Concat(ScopePolicy.RequiredNodes(from.Scope, snapshot.Directory)).Distinct().ToImmutableArray()),
            new(target, from, fromDocument, current, [.. oldDocuments], newGrants));
    }

    private async Task<AccessChangeResult> ApproveMoveAsync(ActorContext actor, long proposalId, long expectedVersion, int grantCount,
        AuthorizationCommandMetadata metadata, CancellationToken cancellationToken)
    {
        var membershipId = (await ids.NextAsync("memberships", cancellationToken)).Value;
        var grantIds = new long[grantCount];
        for (var index = 0; index < grantCount; index++) grantIds[index] = (await ids.NextAsync("authorizationGrants", cancellationToken)).Value;
        var historyIds = new long[2 + 2 * grantCount];
        for (var index = 0; index < historyIds.Length; index++) historyIds[index] = (await ids.NextAsync("authorizationHistory", cancellationToken)).Value;
        BsonDocument? proposal = null; MovePlan? plan = null;
        var result = await store.ExecuteCommandAsync(actor, "access.membership.approve", metadata, new { proposalId, expectedVersion },
            async (snapshot, session, token) =>
            {
                proposal = await FindProposalAsync(proposalId, "membership", session, token);
                if (!IsMove(proposal)) throw new PersistenceConflictException("version_conflict", "Proposal changed; refresh and try again");
                var target = DraftMembership(proposal, membershipId, actor.UserId);
                await RequireActiveIdentityAsync(target.UserId, session, token);
                ValidateEffective(target.UserId, target.EffectiveAt, target.ExpiresAt);
                (var authorization, plan) = await AuthorizeMoveAsync(actor, snapshot, proposal, target, grantIds, session, token);
                return authorization;
            }, async (session, token) =>
            {
                EnsurePending(proposal!, expectedVersion);
                var move = plan!; var now = clock.UtcNow;
                var targetDocument = AuthorizationBson.Membership(move.Target);
                await Collection("memberships").InsertOneAsync(session, targetDocument, cancellationToken: token);
                await MongoUnitOfWork.RequireVersionAsync(Collection("memberships"), session, F.Eq("_id", move.From.Id) & F.Eq("status", "active"), move.From.Version,
                    Builders<BsonDocument>.Update.Set("status", "suspended"), token);
                foreach (var grant in move.OldGrants)
                    await MongoUnitOfWork.RequireVersionAsync(Collection("authorizationGrants"), session, F.Eq("_id", grant.Id) & F.Eq("status", "active"), grant.Version,
                        Builders<BsonDocument>.Update.Set("status", "revoked").Set("revokedAt", now.UtcDateTime), token);
                var newDocuments = move.NewGrants.Select(grant => AuthorizationBson.Grant(grant)).ToArray();
                if (newDocuments.Length > 0) await Collection("authorizationGrants").InsertManyAsync(session, newDocuments, cancellationToken: token);
                // One identity bump ends every session that still carries the old membership or grants (grant-version fence).
                var grantVersion = await BumpIdentityAsync(move.Target.UserId, session, token);
                await ApproveProposalAsync(proposal!, expectedVersion, actor.UserId, membershipId, session, token);
                var userId = move.Target.UserId; var history = 0;
                await AuditAsync(historyIds[history++], actor, userId, "access.membership.suspended", metadata, move.FromDocument,
                    AuthorizationBson.Membership(move.From with { Status = AuthorizationStatus.Suspended, Version = checked(move.From.Version + 1) }), session, token);
                for (var index = 0; index < move.OldGrants.Length; index++)
                    await AuditAsync(historyIds[history++], actor, userId, "access.grant.revoked", metadata, move.OldDocuments[index],
                        AuthorizationBson.Grant(move.OldGrants[index] with { Status = AuthorizationStatus.Revoked, RevokedAt = now, Version = checked(move.OldGrants[index].Version + 1) }), session, token);
                await AuditAsync(historyIds[history++], actor, userId, "access.membership.moved", metadata, proposal!, targetDocument, session, token);
                foreach (var document in newDocuments)
                    await AuditAsync(historyIds[history++], actor, userId, "access.grant.approved", metadata, proposal!, document, session, token);
                return ChangeResult(membershipId, userId, 1, grantVersion, "active");
            }, cancellationToken);
        return ParseChangeResult(result);
    }
}
