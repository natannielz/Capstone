using UnitToko.Modules.Identity;
using UnitToko.Modules.Identity.Contracts;
using UnitToko.Platform.Billing;
using UnitToko.Tests.Catalog;
using UnitToko.Tests.Documents;
using A = UnitToko.Platform.Billing.ReturnFinancialApprovalBson;
using B = UnitToko.Platform.Billing.PaymentAllocationBson;
using D = UnitToko.Platform.Billing.RefundSettlementBson;

namespace UnitToko.Tests.Ordering;

public sealed partial class RefundSettlementTests
{
    /// <summary>J09 step 5: verification, allocation and refund decisions store their shops in different places; one genuine chain of
    /// them must all appear in the trail, and none of them for a reader of another shop.</summary>
    [WindowsStorageFact]
    public async Task Every_decision_from_verification_to_settled_refund_is_in_the_payment_audit_trail() {
        await using var data = await Data.CreateAsync(fixture);
        _ = await data.VerifyAsync(await data.PreviewAsync(), "settlement-audit-trail");
        var trail = new PaymentAuditTrailService(data.Database, new(data.Catalog.Client), new(data.Database), data.Clock);
        var reader = await data.Catalog.ActorAsync(987901, CatalogAuthoringTestData.Shop, [Permissions.PaymentReviewRead]);
        async Task<HashSet<string>> Kinds(ActorContext actor) {
            var kinds = new HashSet<string>(StringComparer.Ordinal); long? before = null;
            do { var page = await trail.ListAsync(actor, before); kinds.UnionWith(page.Items.Select(item => item.Kind)); before = page.NextBeforeId; } while (before is not null);
            return kinds;
        }
        var seen = await Kinds(reader);
        foreach (var kind in new[] { PaymentVerificationBson.Operation, B.Operation, A.Operation, RefundPayoutBson.Operation, D.Operation }) Assert.Contains(kind, seen);
        Assert.Empty(await Kinds(data.Bank.Other));
    }
}
