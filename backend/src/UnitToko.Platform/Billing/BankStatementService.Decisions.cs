using MongoDB.Bson;
using MongoDB.Driver;
using UnitToko.Modules.Billing;
using UnitToko.Modules.Identity;
using UnitToko.Modules.Identity.Contracts;
using UnitToko.Modules.Organizations;
using UnitToko.Platform.Authorization;
using UnitToko.Platform.Mongo;
using UnitToko.Platform.Mongo.Migrations;
using B = UnitToko.Platform.Billing.BankStatementBson;
using D = UnitToko.Platform.Mongo.Migrations.BankStatementDecisionSchemas;

namespace UnitToko.Platform.Billing;

public enum BankStatementDecision { Approve, Reject }

internal static class BankStatementDecisionBson
{
    internal static string Operation(BankStatementDecision decision) => decision switch {
        BankStatementDecision.Approve => D.Approve, BankStatementDecision.Reject => D.Reject, _ => throw BankStatementParser.Invalid() };
    internal static object Body(long importId, long expectedRevision, BankStatementDecision decision) =>
        new { importId, expectedRevision, decision = decision == BankStatementDecision.Approve ? "approve" : "reject" };
    internal static BsonDocument Result(BsonDocument row) => new() { { "importId", row["importId"] }, { "operation", row["operation"] },
        { "decision", row["decision"] }, { "recordedAt", row["recordedAt"] } };
    internal static BsonDocument Audit(BsonDocument row) => new() { { "_id", row["auditId"] }, { "schemaVersion", 1 }, { "kind", row["operation"] }, { "operation", row["operation"] },
        { "actorId", row["actorId"] }, { "actorGrantVersion", row["actorGrantVersion"] }, { "requestKey", row["requestKey"] }, { "bodyHash", row["bodyHash"] },
        { "snapshotHash", row["snapshotHash"] }, { "correlationId", row["correlationId"] }, { "createdAt", row["recordedAt"] }, { "result", Result(row) } };
    internal static string SourceKey(BsonDocument row) => B.Prefix + "decision:" + row["auditId"].AsInt64;
    internal static PersistenceConflictException Decided() => new("bank_statement_already_decided", "This bank statement import already has a decision");
    internal static PersistenceConflictException NotApproved() => new("bank_statement_not_approved", "A second person must approve this bank statement import before it is used");
}

public sealed partial class BankStatementService
{
    /// <summary>The checker side of statement staging: a person other than the stager approves or rejects one staged import, once.
    /// Approval evidence names the stager as proposer, so the authorization store refuses the same account or the same person inside the
    /// command transaction; the unique import index and the import fence make one decision win when two checkers race.</summary>
    public async Task<BsonDocument> DecideAsync(ActorContext actor,long importId,long expectedRevision,BankStatementDecision decision,AuthorizationCommandMetadata metadata,CancellationToken ct=default) {
        AuthorizationStore.ValidateMetadata(metadata);
        if (importId<=0 || expectedRevision!=1 || !Enum.IsDefined(decision) || !BankStatementParser.Text(metadata.Reason,1000) || !BankStatementParser.Text(metadata.CorrelationId,128) ||
            metadata.IdempotencyKey.Length>128 || metadata.IdempotencyKey.Any(c=>!char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '.' or ':'))) throw BankStatementParser.Invalid();
        await StorageAsync(ct); var id=(await ids.NextAsync(D.Collection,ct)).Value; var auditId=(await ids.NextAsync("auditEvents",ct)).Value;
        var operation=BankStatementDecisionBson.Operation(decision); var body=BankStatementDecisionBson.Body(importId,expectedRevision,decision);
        Context? captured=null;
        return await authorization.ExecuteCommandAsync(actor,operation,metadata,body,async (authority,tx,token)=>{
            var context=new Context(actor,authority,tx,false,Decide:true); _=Require(context);
            var raw=await records.RowAsync(tx,B.Imports,importId,token); context=context with { Scope=raw["scope"].AsBsonDocument }; _=Require(context);
            var row=await records.ImportAsync(tx,importId,token); await HistoricalAccountAsync(context,row,token);
            captured=context; var resource=ReceivingAccountBson.Scope(context.Scope!); var approval=new ApprovalRequest(1,1,ProposedBy:row["actorId"].AsInt64);
            return new(ScopePolicy.Authorize(actor,authority,Permissions.BankStatementApprove,resource,clock.UtcNow,approval),ScopePolicy.RequiredNodes(resource,authority.Directory),
                Permissions.BankStatementApprove,new(resource,approval));
        },async (tx,token)=>{
            var context=captured ?? throw B.Broken();
            if (await records.Rows(D.Collection).Find(tx,new BsonDocument("importId",importId)).AnyAsync(token)) throw BankStatementDecisionBson.Decided();
            var import=await records.ImportAsync(tx,importId,token); var at=Now;
            var row=new BsonDocument { { "_id",id }, { "schemaVersion",1 }, { "importId",importId }, { "scope",context.Scope! },
                { "decision",decision==BankStatementDecision.Approve ? "approved" : "rejected" }, { "importHash",import["snapshotHash"] }, { "stagedBy",import["actorId"] },
                { "actorId",actor.UserId }, { "actorGrantVersion",actor.GrantVersion }, { "operation",operation }, { "requestKey",metadata.IdempotencyKey },
                { "bodyHash",AuthorizationStore.CommandHash(body,metadata.Reason) }, { "reason",metadata.Reason }, { "correlationId",metadata.CorrelationId },
                { "auditId",auditId }, { "recordedAt",at.UtcDateTime }, { "fence",0L } };
            row.Add("snapshotHash",B.Hash(row));
            await records.Rows(D.Collection).InsertOneAsync(tx,row,cancellationToken:token); await records.TouchAsync(tx,B.Imports,import,token);
            await records.Rows("auditEvents").InsertOneAsync(tx,BankStatementDecisionBson.Audit(row),cancellationToken:token);
            await records.Rows("outboxEvents").InsertOneAsync(tx,new BsonDocument { { "_id",ObjectId.GenerateNewId() }, { "schemaVersion",1 }, { "kind",operation },
                { "sourceKey",BankStatementDecisionBson.SourceKey(row) }, { "actorId",actor.UserId }, { "requestKey",metadata.IdempotencyKey }, { "payload",BankStatementDecisionBson.Result(row) },
                { "createdAt",at.UtcDateTime }, { "dueAt",at.UtcDateTime }, { "status","pending" }, { "attempts",0 } },cancellationToken:token);
            return BankStatementDecisionBson.Result(row);
        },ct,async (_,tx,token)=>{
            var context=captured ?? throw B.Broken();
            var import=await records.ImportAsync(tx,importId,token); var saved=await records.DecisionAsync(tx,import,token) ?? throw B.Broken();
            if (saved["actorId"].AsInt64!=actor.UserId || saved["requestKey"]!=metadata.IdempotencyKey || saved["bodyHash"]!=AuthorizationStore.CommandHash(body,metadata.Reason)) throw B.Broken();
            await records.TouchAsync(tx,B.Imports,import,token); await FenceAsync(context,token);
        },validateCurrent:()=>{ _=Require(captured ?? throw B.Broken()); });
    }
}
