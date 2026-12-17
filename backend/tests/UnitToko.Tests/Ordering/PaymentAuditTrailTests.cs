using System.Reflection;
using System.Runtime.Versioning;
using MongoDB.Bson;
using MongoDB.Driver;
using UnitToko.Modules.Identity;
using UnitToko.Platform.Authorization;
using UnitToko.Modules.Billing;
using UnitToko.Platform.Billing;
using UnitToko.Tests.Authorization;
using UnitToko.Tests.Documents;
using UnitToko.Tests.Catalog;

namespace UnitToko.Tests.Ordering;

/// <summary>J09 step 5: the payment decisions the owners record are listed read-only, per the reader's own scope.</summary>
[Collection("Mongo")]
public sealed class PaymentAuditTrailTests(MongoFixture fixture)
{
    [Fact] public async Task The_trail_lists_recorded_payment_decisions_within_the_readers_scope_only() {
        await using var bank=await BankReceiptTestData.CreateAsync(fixture); var data=bank.Statements; var catalog=data.Accounts.Catalog;
        await bank.ConfirmAsync(await bank.PreviewAsync());
        var service=new PaymentAuditTrailService(catalog.Database,new(catalog.Client),new(catalog.Database),catalog.Clock);
        var page=await service.ListAsync(bank.Reader,null);
        var kinds=page.Items.Select(item=>item.Kind).ToArray();
        foreach(var kind in new[] { "billing.bank-statement.stage","billing.bank-statement.approve","billing.bank-receipt.confirm",
            "billing.receiving-account.propose","billing.receiving-account.observe","billing.receiving-account.approve" }) Assert.Contains(kind,kinds);
        Assert.Equal(page.Items.Select(item=>item.AuditId).OrderByDescending(id=>id),page.Items.Select(item=>item.AuditId)); // newest first
        var approval=page.Items.Single(item=>item.Kind=="billing.bank-statement.approve");
        Assert.Equal(data.Approver.UserId,approval.ActorId); Assert.Equal("Synthetic second-person statement check",approval.Reason);
        Assert.Equal(data.Maker.UserId,page.Items.Single(item=>item.Kind=="billing.bank-statement.stage").ActorId);
        Assert.Null(page.NextBeforeId);
        Assert.DoesNotContain(page.Items,item=>item.Kind==PaymentAuditTrailService.ReadKind);
        Assert.Equal(1,await bank.Rows("auditEvents").CountDocumentsAsync(new BsonDocument { { "kind",PaymentAuditTrailService.ReadKind }, { "actorId",bank.Reader.UserId } }));
        // A reader of another shop sees none of these rows; an actor with no payment read permission is refused.
        Assert.Empty((await service.ListAsync(bank.Other,null)).Items);
        var outsider=await catalog.ActorAsync(7290,CatalogAuthoringTestData.Shop,[Permissions.CatalogRead]);
        await Assert.ThrowsAsync<AuthorizationDeniedException>(()=>service.ListAsync(outsider,null));
        // A statement reader without receipt or account read sees only the statement decisions.
        var statementOnly=await catalog.ActorAsync(7291,CatalogAuthoringTestData.Shop,[Permissions.BankStatementRead]);
        Assert.All((await service.ListAsync(statementOnly,null)).Items,item=>Assert.StartsWith("billing.bank-statement.",item.Kind));
    }

    /// <summary>J09 step 5: payment rejections and manual reviews carry no scope of their own; they are shown only to a reader holding
    /// review read over every shop of their declaration.</summary>
    [WindowsStorageFact] [SupportedOSPlatform("windows")]
    public async Task Rejections_and_manual_reviews_are_listed_only_for_readers_of_every_declaration_scope() {
        await using var data = await PaymentVerificationTestData.CreateAsync(fixture, "ocr_unavailable"); await PaymentManualReviewTests.Policy(data);
        var catalog = data.Read.Catalog;
        var shown = await data.Service.PreviewManualReviewAsync(data.Reviewer, data.Read.DeclarationId);
        await data.Service.RecordManualReviewAsync(data.Reviewer, data.Read.DeclarationId, 0, new(shown.Binding, true, PaymentManualReviewTests.Fields()),
            new("trail-manual", "Bukti dibaca manual karena OCR mati", "synthetic-payment-verification"));
        await PaymentReviewActionTests.Grant(data);
        var view = await data.Service.ReadReviewActionsAsync(data.Reviewer, data.Read.DeclarationId);
        await data.Service.RecordReviewActionAsync(data.Reviewer, data.Read.DeclarationId, 0, new PaymentReviewActionInput(view.Binding, "reject"),
            new("trail-reject", "Nominal pada bukti tidak sama dengan tagihan", "synthetic-payment-verification"));
        var service = new PaymentAuditTrailService(catalog.Database, new(catalog.Client), new(catalog.Database), catalog.Clock);
        var review = new[] { PaymentReviewActionRecords.Operation, PaymentManualReviewRecords.Operation };

        var items = (await service.ListAsync(data.Reader, null)).Items;
        var rejection = items.Single(item => item.Kind == PaymentReviewActionRecords.Operation);
        Assert.Equal("reject", rejection.Action); Assert.Equal("Nominal pada bukti tidak sama dengan tagihan", rejection.Reason); Assert.Equal(data.Reviewer.UserId, rejection.ActorId);
        var manual = items.Single(item => item.Kind == PaymentManualReviewRecords.Operation);
        Assert.Null(manual.Action); Assert.Equal("Bukti dibaca manual karena OCR mati", manual.Reason);

        var otherShop = await catalog.ActorAsync(7581, Catalog.CatalogAuthoringTestData.OtherOwner, [Permissions.PaymentReviewRead]);
        Assert.DoesNotContain((await service.ListAsync(otherShop, null)).Items, item => review.Contains(item.Kind));

        // The declaration now spans a second shop: a reader of only the first shop no longer sees its review decisions.
        var head = await data.Rows(PaymentDraftBson.Heads).Find(new BsonDocument("_id", data.Read.DeclarationId)).SingleAsync();
        var second = head["scopes"][0].DeepClone().AsBsonDocument; second["shopId"] = 201L; second["channelId"] = 203L;
        await data.Rows(PaymentDraftBson.Heads).UpdateOneAsync(new BsonDocument("_id", data.Read.DeclarationId), Builders<BsonDocument>.Update.Push("scopes", second));
        Assert.DoesNotContain((await service.ListAsync(data.Reader, null)).Items, item => review.Contains(item.Kind));
        var both = await catalog.ActorAsync(7582, Catalog.CatalogAuthoringTestData.Shop, [Permissions.PaymentReviewRead]);
        await catalog.Base.AddGrantAsync(both, 75820, Catalog.CatalogAuthoringTestData.OtherOwner, [Permissions.PaymentReviewRead]);
        Assert.Equal(2, (await service.ListAsync(both, null)).Items.Count(item => review.Contains(item.Kind)));
        // A declaration that cannot be resolved hides its rows rather than widening access.
        await data.Rows(PaymentDraftBson.Heads).UpdateOneAsync(new BsonDocument("_id", data.Read.DeclarationId), Builders<BsonDocument>.Update.Set("scopes", new BsonArray()),
            new UpdateOptions { BypassDocumentValidation = true });
        Assert.DoesNotContain((await service.ListAsync(both, null)).Items, item => review.Contains(item.Kind));
    }

    /// <summary>Guard: every billing audit kind the code declares is either in the trail or deliberately excluded with a reason.</summary>
    [Fact]
    public void Every_billing_decision_kind_is_in_the_trail_or_excluded_with_a_reason() {
        var declared = typeof(PaymentAuditTrailService).Assembly.GetTypes().Where(type => !type.ContainsGenericParameters)
            .SelectMany(type => type.GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
            .Where(field => field.FieldType == typeof(string) && (field.IsLiteral || field.IsInitOnly))
            .Select(field => field.GetValue(null) as string).OfType<string>()
            .Where(value => value.StartsWith("billing.", StringComparison.Ordinal) && !value.EndsWith('.')).ToHashSet();
        // Kinds composed at runtime from a prefix and the recorded action.
        foreach (var action in new[] { "propose", "observe", "approve", "reject", "withdraw" }) declared.Add(ReceivingAccountBson.Prefix + action);
        foreach (var action in new[] { "propose", "approve", "reject" }) declared.Add(InvoiceReleaseBson.Prefix + action);
        Assert.Contains(PaymentReviewActionRecords.Operation, declared); Assert.Contains(PaymentManualReviewRecords.Operation, declared);
        Assert.Empty(PaymentAuditTrailService.Sources.Keys.Intersect(PaymentAuditTrailService.Excluded.Keys));
        Assert.All(PaymentAuditTrailService.Excluded.Values, reason => Assert.False(string.IsNullOrWhiteSpace(reason)));
        Assert.DoesNotContain(declared, kind => !PaymentAuditTrailService.Sources.ContainsKey(kind) && !PaymentAuditTrailService.Excluded.ContainsKey(kind));
    }
}
