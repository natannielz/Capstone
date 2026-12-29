using System.Collections.Immutable;
using System.Security.Cryptography;
using MongoDB.Bson;
using MongoDB.Driver;
using UnitToko.Modules.Identity;
using UnitToko.Modules.Organizations;
using UnitToko.Platform.Authorization;
using UnitToko.Platform.Mongo;

namespace UnitToko.Platform.Identity;

/// <summary>One printed line for the operator: the code exists nowhere else (only its hash is stored).</summary>
public sealed record FirstAdministratorInvitation(string Email, long InvitationId, string Code, DateTimeOffset ExpiresAt);

public sealed partial class IdentityOnboardingService
{
    /// <summary>Issuer of the two bootstrap authorities. A validated <see cref="Modules.Identity.Contracts.SessionPolicy"/> only trusts an
    /// HTTPS issuer, so admission rejects these identities: they exist only to have proposed and approved the first two invitations.</summary>
    public const string BootstrapIssuer = "urn:unit-toko:bootstrap";
    private static readonly TimeSpan BootstrapLifetime = TimeSpan.FromHours(72);
    private static readonly string[] IdentityCollections = ["identities", "memberships", "authorizationGrants", "accountInvitations"];
    private static readonly GrantScope SystemScope = new(GrantScopeKind.System);
    // Every power a system-scope grant can hold: what the first access checker may approve for others (system access only; a business
    // scope needs its own checker there, ScopePolicy.ContainsScope).
    private static readonly ImmutableArray<string> SystemPowers = [.. Permissions.Catalog.Values
        .Where(definition => definition.AllowedScopes.Contains(GrantScopeKind.System)).Select(definition => definition.Name).Order(StringComparer.Ordinal)];

    /// <summary>On a database where nobody exists yet, creates two approved invitations: <paramref name="ownerEmail"/> as the access maker
    /// (the local pilot's admin-akses) and <paramref name="approverEmail"/> as the access checker (penyetuju-akses). Two non-loginable bootstrap
    /// authorities propose and approve them, each approved by the other, and lapse with the invitations. Everything is one transaction that
    /// rechecks the database is still empty, so concurrent runs cannot both succeed. Refuses, writing nothing, otherwise.</summary>
    public async Task<ImmutableArray<FirstAdministratorInvitation>> BootstrapFirstAdministratorsAsync(MongoUnitOfWork unit, string ownerEmail, string approverEmail,
        CancellationToken cancellationToken = default)
    {
        policy.Validate();
        var emails = new[] { OnboardingPolicy.NormalizeEmail(ownerEmail), OnboardingPolicy.NormalizeEmail(approverEmail) };
        if (emails[0] == emails[1]) throw new Modules.Contracts.DomainValidationException("independent_actor_required", "The owner and the approver must be two different people");
        var roles = new[] { OwnerRole(), ApproverRole() };
        await RequireNoIdentitiesAsync(null, cancellationToken);

        // Allocation is outside the transaction (IdAllocator); every check that can refuse has already run.
        async Task<long> Next(string entity) => (await ids.NextAsync(entity, cancellationToken)).Value;
        long makerId = await Next("identities"), checkerId = await Next("identities");
        long makerMembership = await Next("memberships"), checkerMembership = await Next("memberships");
        long makerGrant = await Next("authorizationGrants"), checkerGrant = await Next("authorizationGrants");
        var people = new List<(long Invitation, long User, long Membership, long Grant, long Intent, long Proposed, long Approved, string Secret)>();
        foreach (var _ in emails)
            people.Add((await Next("accountInvitations"), await Next("identities"), await Next("memberships"), await Next("authorizationGrants"),
                await Next("identityProviderIntents"), await Next("authorizationHistory"), await Next("authorizationHistory"),
                Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant()));
        long makerHistory = await Next("authorizationHistory"), checkerHistory = await Next("authorizationHistory");

        var now = clock.UtcNow; var expiresAt = now + BootstrapLifetime;
        var metadata = new AuthorizationCommandMetadata("first-admin-bootstrap-" + makerId,
            "First access administrators of a new installation, created by the operator bootstrap", "first-admin-bootstrap-" + makerId);
        await unit.ExecuteAsync(async (session, token) =>
        {
            await RequireNoIdentitiesAsync(session, token);
            // Fixed subjects: the unique issuer+subject index also makes a concurrent second run fail here.
            foreach (var (id, subject) in new[] { (makerId, "first-access-maker"), (checkerId, "first-access-checker") })
                await Collection("identities").InsertOneAsync(session, new BsonDocument
                {
                    { "_id", id }, { "schemaVersion", 1 }, { "issuer", BootstrapIssuer }, { "subject", subject },
                    { "status", "active" }, { "grantVersion", 1L }, { "securityVersion", 1L }, { "fence", 0L }
                }, cancellationToken: token);
            // Approved by each other, as IsGrantActive and the membership rules require; holding only their side of the pair.
            var authority = new[]
            {
                (Grant: new PermissionGrant(makerGrant, makerId, makerMembership, "system-admin", RoleTemplates.CurrentVersion,
                    [Permissions.InviteManage, Permissions.MembershipPropose, Permissions.AccessPropose], SystemScope, AuthorizationStatus.Active,
                    makerId, checkerId, metadata.Reason, now, expiresAt, DelegablePermissions: []), History: makerHistory),
                (Grant: new PermissionGrant(checkerGrant, checkerId, checkerMembership, "system-admin", RoleTemplates.CurrentVersion,
                    [Permissions.MembershipApprove, Permissions.AccessApprove], SystemScope, AuthorizationStatus.Active,
                    checkerId, makerId, metadata.Reason, now, expiresAt, DelegablePermissions: SystemPowers), History: checkerHistory)
            };
            foreach (var (grant, history) in authority)
            {
                await Collection("memberships").InsertOneAsync(session, AuthorizationBson.Membership(new Membership(grant.MembershipId, grant.UserId,
                    SystemScope, AuthorizationStatus.Active, grant.ApprovedBy, now, expiresAt)), cancellationToken: token);
                var document = AuthorizationBson.Grant(grant);
                await Collection("authorizationGrants").InsertOneAsync(session, document, cancellationToken: token);
                await AuditAsync(history, grant.ApprovedBy, grant.UserId, "identity.bootstrap.authority", metadata, SystemScope, new(), document, session, token);
            }
            // The same recheck redemption runs (AdmitAsync), so a bootstrap that could not be redeemed fails now.
            var requester = await AuthoritySnapshotAsync(makerId, 1, 1, session, token);
            var approver = await AuthoritySnapshotAsync(checkerId, 1, 1, session, token);
            if (OnboardingPolicy.RevalidateRequester(requester, true, now).IsEmpty) throw new InvalidOperationException("The bootstrap access maker would not be accepted at redemption.");
            for (var index = 0; index < emails.Length; index++)
            {
                var person = people[index];
                var grantIds = OnboardingPolicy.RevalidateApproval(approver, makerId, person.User, SystemScope, roles[index], [checkerGrant], now);
                if (grantIds.IsEmpty) throw new InvalidOperationException("The bootstrap access checker would not be accepted at redemption.");
                var pending = new BsonDocument
                {
                    { "_id", person.Invitation }, { "schemaVersion", 1 }, { "userId", person.User }, { "membershipId", person.Membership }, { "grantId", person.Grant },
                    { "intendedEmail", emails[index] }, { "scope", AuthorizationBson.Scope(SystemScope) }, { "role", RoleDocument(roles[index]) },
                    { "providerIssuer", policy.TrustedIssuer }, { "providerConnectionId", policy.TrustedConnectionId },
                    { "requestedBy", makerId }, { "requesterGrantVersion", 1L }, { "requesterSecurityVersion", 1L },
                    { "reason", metadata.Reason }, { "createdAt", now.UtcDateTime }, { "expiresAt", expiresAt.UtcDateTime },
                    { "accessExpiresAt", BsonNull.Value }, { "status", "pending" }, { "version", 1L }
                };
                // approvedFactorAt is the bootstrap's own time: the operator's shell access is the authority here, not a provider factor.
                // providerIntentId is reserved and never written: the code is handed over in person, so no delivery intent holds it.
                var approved = pending.DeepClone().AsBsonDocument;
                approved.Set("status", "approved").Set("version", 2L).Set("approvedBy", checkerId).Set("approvedAt", now.UtcDateTime)
                    .Set("approvedFactorAt", now.UtcDateTime).Set("approverGrantVersion", 1L).Set("approverSecurityVersion", 1L)
                    .Set("authorityGrantIds", new BsonArray(grantIds)).Set("secretHash", SecretHash(person.Secret)).Set("providerIntentId", person.Intent);
                await Collection("accountInvitations").InsertOneAsync(session, approved, cancellationToken: token);
                // AuditState keeps only AuditFields: neither the email nor the hash reaches history.
                await AuditAsync(person.Proposed, makerId, person.User, "identity.invitation.proposed", metadata, SystemScope, new(), pending, session, token);
                await AuditAsync(person.Approved, checkerId, person.User, "identity.invitation.approved", metadata, SystemScope, pending, approved, session, token);
            }
            return true;
        }, cancellationToken);
        return [.. emails.Select((email, index) => new FirstAdministratorInvitation(email, people[index].Invitation, people[index].Secret, expiresAt))];
    }

    private async Task RequireNoIdentitiesAsync(IClientSessionHandle? session, CancellationToken token)
    {
        foreach (var name in IdentityCollections)
            if (await (session is null ? Collection(name).Find(F.Empty) : Collection(name).Find(session, F.Empty)).AnyAsync(token))
                throw new InvalidOperationException("This database already has identities or invitations; the first administrators exist. Invite others from the access screens.");
    }

    // The local pilot's admin-akses persona: the system-admin template plus person.review.read.
    private static InvitationRoleSnapshot OwnerRole() =>
        OnboardingPolicy.Materialize(new("system-admin", [], [Permissions.PersonReviewRead], []), SystemScope)!;

    // The local pilot's penyetuju-akses persona: system-admin without its proposing side, plus the approvals; it may approve any system power.
    private static InvitationRoleSnapshot ApproverRole()
    {
        var role = OnboardingPolicy.Materialize(new("system-admin", [], [Permissions.AccessApprove, Permissions.AccessRevoke, Permissions.MembershipApprove,
            Permissions.OrganizationApprove, Permissions.PersonReviewRead], SystemPowers), SystemScope)!;
        string[] proposing = [Permissions.AccessPropose, Permissions.MembershipPropose, Permissions.InviteManage, Permissions.RecoveryInitiate, Permissions.TechnicalConfigure];
        return role with { Permissions = [.. role.Permissions.Except(proposing, StringComparer.Ordinal)] };
    }
}
