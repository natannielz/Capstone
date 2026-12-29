using System.Collections.Immutable;
using MongoDB.Bson;
using MongoDB.Driver;
using UnitToko.Modules.Billing;
using UnitToko.Modules.Contracts;
using UnitToko.Modules.Identity;
using UnitToko.Modules.Identity.Contracts;
using UnitToko.Modules.Organizations;
using UnitToko.Platform.Authorization;
using UnitToko.Platform.Identity;
using UnitToko.Platform.Mongo;
using UnitToko.Platform.Mongo.Migrations;
using RA = UnitToko.Platform.Billing.ReceivingAccountBson;

namespace UnitToko.Platform.Billing;

public sealed record PaymentAuditEntry(long AuditId, string Kind, long ActorId, string? ActorName, DateTimeOffset RecordedAt, string? Reason, string? Action = null);
public sealed record PaymentAuditPage(IReadOnlyList<PaymentAuditEntry> Items, long? NextBeforeId);

/// <summary>J09: one read-only trail of the payment decisions the owners already record. Each decision's audit event is joined to
/// the owner row that wrote it (same auditId) and shown only when the reader holds that owner's read permission over the row's scope.
/// Nothing is written except the reader's own read audit.</summary>
public sealed class PaymentAuditTrailService(IMongoDatabase database, MongoUnitOfWork unit, IdAllocator ids, IClock clock)
{
    internal const string ReadKind = "billing.payment-audit.read";
    private const int PageSize = 25, Scan = 200;
    internal static readonly ImmutableDictionary<string, (string Owner, string Permission)> Sources = new Dictionary<string, (string, string)> {
        [BankStatementBson.Operation] = (BankStatementBson.Imports, Permissions.BankStatementRead),
        [BankStatementDecisionSchemas.Approve] = (BankStatementDecisionSchemas.Collection, Permissions.BankStatementRead),
        [BankStatementDecisionSchemas.Reject] = (BankStatementDecisionSchemas.Collection, Permissions.BankStatementRead),
        [RA.Prefix + "propose"] = (RA.Proposals, Permissions.ReceivingAccountRead),
        [RA.Prefix + "observe"] = (RA.Observations, Permissions.ReceivingAccountRead),
        [RA.Prefix + "approve"] = (RA.Decisions, Permissions.ReceivingAccountRead),
        [RA.Prefix + "reject"] = (RA.Decisions, Permissions.ReceivingAccountRead),
        [RA.Prefix + "withdraw"] = (RA.Decisions, Permissions.ReceivingAccountRead),
        [BankReceiptBson.Operation] = (BankReceiptBson.Confirmations, Permissions.BankReceiptRead),
        [PaymentVerificationBson.Operation] = (PaymentVerificationBson.Decisions, Permissions.PaymentReviewRead),
        [PaymentAllocationBson.Operation] = (PaymentAllocationBson.Events, Permissions.PaymentReviewRead),
        [PaymentAllocationCorrectionBson.Operation] = (PaymentAllocationCorrectionBson.Events, Permissions.PaymentReviewRead),
        [ReturnFinancialApprovalBson.Operation] = (ReturnFinancialApprovalBson.Events, Permissions.PaymentReviewRead),
        [RefundPayoutBson.Operation] = (RefundPayoutBson.Payouts, Permissions.PaymentReviewRead),
        [RefundSettlementBson.Operation] = (RefundSettlementBson.Events, Permissions.PaymentReviewRead),
        [PaymentReviewActionRecords.Operation] = (PaymentReviewActionRecords.Versions, Permissions.PaymentReviewRead),
        [PaymentManualReviewRecords.Operation] = (PaymentManualReviewRecords.Versions, Permissions.PaymentReviewRead),
        [PaymentCorrectionBson.Operation] = (PaymentCorrectionBson.Versions, Permissions.PaymentReviewRead),
    }.ToImmutableDictionary(StringComparer.Ordinal);
    // paymentReviewHandovers write no audit event of their own: a handover only annotates the review "claim" action that
    // carries it (a work transfer under a delegation), and that claim is listed through billing.payment.review.manage.
    // These rows store no scope of their own: they are scoped by every shop of their payment declaration.
    private static readonly ImmutableHashSet<string> DeclarationScoped =
        [PaymentReviewActionRecords.Operation, PaymentManualReviewRecords.Operation, PaymentCorrectionBson.Operation,
         PaymentVerificationBson.Operation, PaymentAllocationBson.Operation, PaymentAllocationCorrectionBson.Operation];
    /// <summary>Billing audit kinds deliberately not in the trail, each with why; a guard test fails on any billing kind in neither list.</summary>
    internal static readonly ImmutableDictionary<string, string> Excluded = new Dictionary<string, string> {
        [PaymentDraftBson.Operation] = "a buyer saving a payment draft, not a decision",
        ["billing.payment.submit"] = "a buyer submitting a payment claim; the finance decisions on it are listed",
        [PaymentDraftBson.ReplacementOperation] = "a buyer sending replacement evidence after a listed replacement request",
        ["billing.payment.supplement.create"] = "a buyer adding a supplementary PDF, not a decision",
        ["billing.payment.supplement.attach"] = "a buyer attaching a supplementary PDF, not a decision",
        [RefundPayoutBson.DraftOperation] = "a payout draft; the recorded payout and its bank match are listed",
        ["billing.invoice.issue"] = "issuing an invoice is a billing document, not a payment decision",
        ["billing.invoice.release.propose"] = "invoice release decisions live on the invoice release screen, not money received or paid",
        ["billing.invoice.release.approve"] = "invoice release decisions live on the invoice release screen, not money received or paid",
        ["billing.invoice.release.reject"] = "invoice release decisions live on the invoice release screen, not money received or paid",
        ["billing.return.entitlement.request"] = "a return request; the financial approval of it is listed",
        [ReadKind] = "this trail's own read record",
    }.ToImmutableDictionary(StringComparer.Ordinal);

    private readonly AuthorizationStore authorization = new(database, unit, clock);
    private IMongoCollection<BsonDocument> Rows(string name) => database.GetCollection<BsonDocument>(name);

    public async Task<PaymentAuditPage> ListAsync(ActorContext actor, long? beforeId, CancellationToken ct = default) {
        if (beforeId is <= 0) throw new DomainValidationException("invalid_payment_audit_query", "Use a positive page position");
        return await authorization.ReadAsync(actor, async (authority, tx, token) => {
            var queries = Sources.Values.Select(source => source.Permission).Distinct()
                .ToDictionary(permission => permission, permission => ScopePolicy.Compile(actor, authority, permission, clock.UtcNow));
            if (!queries.Values.Any(query => query.IsAllowed)) throw new AuthorizationDeniedException("permission_denied");
            var filter = new BsonDocument("kind", new BsonDocument("$in", new BsonArray(Sources.Keys)));
            if (beforeId is { } before) filter = new BsonDocument("$and", new BsonArray { filter, new BsonDocument("_id", new BsonDocument("$lt", before)) });
            // shortcut: scans at most 200 newest events per page and joins owners by an unindexed auditId; add auditId indexes when the trail grows past pilot volume.
            var events = await Rows("auditEvents").Find(tx, filter).Sort(new BsonDocument("_id", -1)).Limit(Scan).ToListAsync(token);
            var items = new List<PaymentAuditEntry>(); var used = new List<(AuthorizationQuery Query, ResourceScope Resource)>(); long? last = null;
            var declarations = new Dictionary<long, ResourceScope[]?>();
            foreach (var row in events) {
                last = row["_id"].AsInt64; var (owner, permission) = Sources[row["kind"].AsString]; var query = queries[permission];
                if (!query.IsAllowed) continue;
                var source = await Rows(owner).Find(tx, new BsonDocument("auditId", row["_id"])).Limit(2).ToListAsync(token);
                ResourceScope[] resources;
                if (DeclarationScoped.Contains(row["kind"].AsString)) {
                    // The review screens require review read over every scope of the declaration; anything unresolvable stays hidden.
                    if (source.Count != 1 || source[0].GetValue("declarationId", BsonNull.Value) is not { IsInt64: true } declarationId) continue;
                    if (!declarations.TryGetValue(declarationId.AsInt64, out var scopes)) {
                        var head = await Rows(PaymentDraftBson.Heads).Find(tx, new BsonDocument("_id", declarationId)).SingleOrDefaultAsync(token);
                        try { scopes = head?.GetValue("scopes", BsonNull.Value) is { IsBsonArray: true } values && values.AsBsonArray.Count > 0 ? PaymentDraftBson.Scopes(values.AsBsonArray) : null; }
                        catch (Exception error) when (error is InvalidCastException or KeyNotFoundException or ArgumentException) { scopes = null; }
                        declarations[declarationId.AsInt64] = scopes;
                    }
                    if (scopes is null) continue;
                    resources = scopes;
                } else {
                    // Refund decisions cover every shop of their invoice; bank and account decisions name one scope.
                    var entry = source.Count == 1 ? source[0] : new BsonDocument();
                    var shops = entry.Contains("scopes") ? entry["scopes"] : entry.GetValue("invoice", BsonNull.Value) is { IsBsonDocument: true } invoice ? invoice.AsBsonDocument.GetValue("scopes", BsonNull.Value) : BsonNull.Value;
                    resources = shops.IsBsonArray ? PaymentDraftBson.Scopes(shops.AsBsonArray) : entry.Contains("scope") ? [RA.Scope(entry["scope"])] : [];
                    if (resources.Length == 0) throw new PersistenceConflictException("payment_audit_unavailable", "A recorded payment decision is incomplete");
                }
                if (!resources.All(query.Matches)) continue;
                var profile = await Rows("accountProfiles").Find(tx, new BsonDocument("_id", row["actorId"])).SingleOrDefaultAsync(token);
                var reason = source[0].GetValue("reason", BsonNull.Value);
                items.Add(new(row["_id"].AsInt64, row["kind"].AsString, row["actorId"].AsInt64, profile?.GetValue("displayName", BsonNull.Value) is { IsString: true } name ? name.AsString : null,
                    new(row["createdAt"].ToUniversalTime()), reason.IsString ? reason.AsString : null,
                    source[0].GetValue("action", BsonNull.Value) is { IsString: true } action && row["kind"] == PaymentReviewActionRecords.Operation ? action.AsString : null));
                used.AddRange(resources.Select(resource => (query, resource)));
                if (items.Count == PageSize) break;
            }
            await Rows("auditEvents").InsertOneAsync(tx, new BsonDocument { { "_id", (await ids.NextAsync("auditEvents", token)).Value }, { "schemaVersion", 1 },
                { "kind", ReadKind }, { "operation", ReadKind }, { "actorId", actor.UserId }, { "actorGrantVersion", actor.GrantVersion },
                { "createdAt", DateTimeOffset.FromUnixTimeMilliseconds(clock.UtcNow.ToUnixTimeMilliseconds()).UtcDateTime } }, cancellationToken: token);
            await FenceAsync(actor, authority, tx, queries.Values.Where(query => query.IsAllowed).ToArray(), used, token);
            return new PaymentAuditPage(items, items.Count == PageSize || events.Count == Scan ? last : null);
        }, ct);
    }

    private async Task FenceAsync(ActorContext actor, AuthorizationSnapshot authority, IClientSessionHandle tx, AuthorizationQuery[] queries,
        List<(AuthorizationQuery Query, ResourceScope Resource)> used, CancellationToken ct) {
        var clauses = queries.SelectMany(query => query.Clauses).ToArray();
        await new HistoricalAuthorizationFence(database, authorization).FenceAsync(actor,
            clauses.SelectMany(clause => clause.RequiredNodes).Concat(used.SelectMany(item => ScopePolicy.RequiredNodes(item.Resource, authority.Directory))).Distinct(), [],
            authority.Grants.Where(grant => clauses.Any(clause => clause.GrantId == grant.Id)), authority.Memberships.Where(member => clauses.Any(clause => clause.MembershipId == member.Id)), tx, ct);
        if (actor.Session is { } session) {
            var live = await Rows("identitySessions").Find(tx, SessionPersistence.LiveFilter(session, actor.UserId, actor.ProviderIssuer, actor.ProviderSubject, actor.GrantVersion, clock.UtcNow)).SingleOrDefaultAsync(ct);
            var now = clock.UtcNow.UtcDateTime;
            if (live is null || live["idleExpiresAt"].ToUniversalTime() <= now || live["absoluteExpiresAt"].ToUniversalTime() <= now) throw new AuthorizationDeniedException("stale_or_inactive_session");
        }
        // Each shown row was matched by its own permission; recheck after the awaits.
        foreach (var (query, resource) in used) if (!ScopePolicy.Compile(actor, authority, query.Permission, clock.UtcNow).Matches(resource)) throw new AuthorizationDeniedException("scope_denied");
    }
}
