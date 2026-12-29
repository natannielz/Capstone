using MongoDB.Bson;
using MongoDB.Driver;
using UnitToko.Modules.Identity;
using UnitToko.Platform;
using UnitToko.Platform.Authorization;
using UnitToko.Platform.Billing;
using UnitToko.Platform.Mongo;
using UnitToko.Tests.Authorization;
using UnitToko.Tests.Catalog;
using B = UnitToko.Platform.Billing.BankStatementBson;

namespace UnitToko.Tests.Ordering;

/// <summary>J09 step 1: a staged statement needs a second person's approval before it can be the source of a receipt or bank match.</summary>
[Collection("Mongo")]
public sealed class BankStatementApprovalTests(MongoFixture fixture)
{
    private const string Decisions = "bankStatementDecisions";

    [Fact] public async Task The_stager_cannot_approve_their_own_import_and_a_second_person_approves_once() {
        await using var data=await BankStatementTestData.CreateAsync(fixture); var catalog=data.Accounts.Catalog;
        // One account holding both sides is still refused by the server for its own import.
        var both=await catalog.ActorAsync(7150,CatalogAuthoringTestData.Shop,[Permissions.BankStatementRead,Permissions.ReceivingAccountRead,Permissions.ReceivingAccountDetailsRead,
            Permissions.BankStatementStage,Permissions.BankStatementApprove]);
        var bytes=BankStatementTestData.Original(); var preview=await data.Service.PreviewAsync(both,data.Selection,bytes);
        var own=(await data.Service.StageAsync(both,data.Selection,bytes,"own.csv",preview.Binding,"synthetic-private-statement-reference",true,BankStatementTestData.Meta("own")))["importId"].AsInt64;
        await data.SeedPeopleAsync(both.UserId,data.Maker.UserId,data.Approver.UserId);
        var self=await Assert.ThrowsAsync<AuthorizationDeniedException>(()=>data.Service.DecideAsync(both,own,1,BankStatementDecision.Approve,Meta("self")));
        Assert.Equal("independent_actor_required",self.Code);
        // A second account of the same person is refused too.
        var staged=(await data.StageAsync())["importId"].AsInt64;
        await PersonTestData.SetEquivalenceAsync(new MongoUnitOfWork(catalog.Client),catalog.Database,data.Maker.UserId,data.Approver.UserId,true);
        var samePerson=await Assert.ThrowsAsync<AuthorizationDeniedException>(()=>data.ApproveAsync(staged,"same-person"));
        Assert.Equal("independent_person_required",samePerson.Code);
        await PersonTestData.SetEquivalenceAsync(new MongoUnitOfWork(catalog.Client),catalog.Database,data.Maker.UserId,data.Approver.UserId,false);
        // A reader without the approve permission is refused; nothing was written by any refusal.
        await Assert.ThrowsAsync<AuthorizationDeniedException>(()=>data.Service.DecideAsync(data.Reader,staged,1,BankStatementDecision.Approve,Meta("reader")));
        Assert.Equal(0,await data.Rows(Decisions).CountDocumentsAsync(new BsonDocument()));
        Assert.Equal("staged",(await data.Service.ReadAsync(data.Reader,staged))["state"]);

        var approved=await data.ApproveAsync(staged); Assert.Equal("approved",approved["decision"]);
        Assert.Equal(approved,await data.ApproveAsync(staged)); // same key replays the recorded result
        var again=await Assert.ThrowsAsync<PersistenceConflictException>(()=>data.ApproveAsync(staged,"approve-again"));
        Assert.Equal("bank_statement_already_decided",again.Code);
        var detail=await data.Service.ReadAsync(data.Reader,staged); Assert.Equal("approved",detail["state"]); Assert.Equal(data.Approver.UserId,detail["decision"]["actorId"].AsInt64);
        Assert.Equal("approved",(await data.Service.ListImportsAsync(data.Reader)).Single(row=>row["importId"]==staged)["state"]);
        var row=await data.Rows(Decisions).Find(new BsonDocument("importId",staged)).SingleAsync();
        Assert.Equal(data.Maker.UserId,row["stagedBy"].AsInt64); Assert.Equal(data.Approver.UserId,row["actorId"].AsInt64);
        Assert.Single(await data.Rows("auditEvents").Find(new BsonDocument("kind","billing.bank-statement.approve")).ToListAsync());
        // Storage itself refuses a row whose decider is the stager.
        var forged=row.DeepClone().AsBsonDocument; forged["_id"]=999L; forged["importId"]=own; forged["requestKey"]="forged"; forged["actorId"]=forged["stagedBy"];
        await Assert.ThrowsAsync<MongoWriteException>(()=>data.Rows(Decisions).InsertOneAsync(forged));
    }

    [Fact] public async Task A_rejected_import_keeps_its_reason_and_never_becomes_a_receipt_source() {
        await using var bank=await BankReceiptTestData.CreateAsync(fixture); var data=bank.Statements;
        var staged=(await data.StageAsync("to-reject",BankStatementTestData.Original("0002")))["importId"].AsInt64;
        await data.SeedPeopleAsync(data.Maker.UserId,data.Approver.UserId);
        var rejected=await data.Service.DecideAsync(data.Approver,staged,1,BankStatementDecision.Reject,
            new("reject","Saldo akhir tidak cocok dengan rekening koran","synthetic-bank-statement-decision"));
        Assert.Equal("rejected",rejected["decision"]);
        var detail=await data.Service.ReadAsync(data.Reader,staged);
        Assert.Equal("rejected",detail["state"]); Assert.Equal("Saldo akhir tidak cocok dengan rekening koran",detail["decision"]["reason"]);
        var before=await bank.StateAsync();
        var refused=await Assert.ThrowsAsync<PersistenceConflictException>(()=>bank.PreviewAsync(staged)); Assert.Equal("bank_statement_not_approved",refused.Code);
        await Assert.ThrowsAsync<PersistenceConflictException>(()=>data.ApproveAsync(staged,"approve-after-reject"));
        Assert.Equal(before,await bank.StateAsync());
        // Rejecting needs a reason like every command; a blank one is refused before anything is read.
        await Assert.ThrowsAnyAsync<Exception>(()=>data.Service.DecideAsync(data.Approver,staged,1,BankStatementDecision.Reject,new("blank"," ","synthetic-bank-statement-decision")));
    }

    [Fact] public async Task An_unapproved_import_is_refused_as_a_receipt_source_until_a_second_person_approves() {
        await using var bank=await BankReceiptTestData.CreateAsync(fixture); var data=bank.Statements;
        var pending=(await data.StageAsync("pending",BankStatementTestData.Original("0002")))["importId"].AsInt64;
        var before=await bank.StateAsync();
        var refused=await Assert.ThrowsAsync<PersistenceConflictException>(()=>bank.PreviewAsync(pending)); Assert.Equal("bank_statement_not_approved",refused.Code);
        Assert.Equal(before,await bank.StateAsync());
        await data.ApproveAsync(pending,"approve-pending");
        var preview=await bank.PreviewAsync(pending);
        var confirmed=await bank.ConfirmAsync(preview,"confirm-pending",BankReceiptTestData.Observation("0002"));
        Assert.True(confirmed["createdReceipt"].AsBoolean);
    }

    [Fact] public async Task Two_checkers_racing_record_exactly_one_decision() {
        await using var data=await BankStatementTestData.CreateAsync(fixture); var catalog=data.Accounts.Catalog;
        var second=await catalog.ActorAsync(7160,CatalogAuthoringTestData.Shop,[Permissions.BankStatementRead,Permissions.ReceivingAccountRead,Permissions.ReceivingAccountDetailsRead,Permissions.BankStatementApprove]);
        var staged=(await data.StageAsync())["importId"].AsInt64; await data.SeedPeopleAsync(data.Maker.UserId,data.Approver.UserId,second.UserId);
        var results=await Task.WhenAll(
            Record.ExceptionAsync(()=>data.NewService().DecideAsync(data.Approver,staged,1,BankStatementDecision.Approve,Meta("race-a"))),
            Record.ExceptionAsync(()=>data.NewService().DecideAsync(second,staged,1,BankStatementDecision.Reject,Meta("race-b"))));
        Assert.Single(results,error=>error is null);
        Assert.Equal(1,await data.Rows(Decisions).CountDocumentsAsync(new BsonDocument("importId",staged)));
        Assert.Single(await data.Rows("auditEvents").Find(new BsonDocument("kind",new BsonDocument("$in",new BsonArray { "billing.bank-statement.approve","billing.bank-statement.reject" }))).ToListAsync());
    }

    [Fact] public async Task Migration_124_keeps_imports_staged_before_it_unchanged_and_awaiting_a_second_person() {
        await using var bank=await BankReceiptTestData.CreateAsync(fixture); var data=bank.Statements; var catalog=data.Accounts.Catalog;
        var old=(await data.StageAsync("before-124",BankStatementTestData.Original("0003")))["importId"].AsInt64;
        // Rewind to version 123: drop the decision storage and the history rows from 124 on, as a database staged before this release.
        await catalog.Database.DropCollectionAsync(Decisions);
        await data.Rows("schemaMigrations").DeleteManyAsync(new BsonDocument("_id",new BsonDocument("$gte",124)));
        var decided=new BsonDocument("$in",new BsonArray { "billing.bank-statement.approve","billing.bank-statement.reject" });
        await data.Rows("auditEvents").DeleteManyAsync(new BsonDocument("kind",decided)); await data.Rows("outboxEvents").DeleteManyAsync(new BsonDocument("kind",decided));
        await data.Rows("idempotencyRecords").DeleteManyAsync(new BsonDocument("operation",decided));
        var imports=await data.Rows(B.Imports).Find(new BsonDocument()).Sort(new BsonDocument("_id",1)).ToListAsync();
        await new CollectionMigrations(catalog.Database,new SystemClock()).ApplyAsync();
        Assert.True(await new CollectionMigrations(catalog.Database,new SystemClock()).IsCurrentAsync());
        Assert.Equal(0,await data.Rows(Decisions).CountDocumentsAsync(new BsonDocument()));
        Assert.Equal(imports,await data.Rows(B.Imports).Find(new BsonDocument()).Sort(new BsonDocument("_id",1)).ToListAsync());
        Assert.Equal("staged",(await data.Service.ReadAsync(data.Reader,old))["state"]);
        var refused=await Assert.ThrowsAsync<PersistenceConflictException>(()=>bank.PreviewAsync(old)); Assert.Equal("bank_statement_not_approved",refused.Code);
        await data.ApproveAsync(old,"approve-before-124");
        Assert.Equal(old,(await bank.PreviewAsync(old))["importId"].AsInt64);
    }

    private static AuthorizationCommandMetadata Meta(string key)=>new(key,"Synthetic second-person statement check","synthetic-bank-statement-decision");
}
