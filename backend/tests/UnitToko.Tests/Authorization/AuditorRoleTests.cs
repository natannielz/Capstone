using UnitToko.Modules.Identity;
using UnitToko.Modules.Identity.Contracts;
using UnitToko.Modules.Organizations;

namespace UnitToko.Tests.Authorization;

/// <summary>R14: the auditor template reads lists, records and reports in one shop and can do nothing else.</summary>
public sealed class AuditorRoleTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 17, 6, 0, 0, TimeSpan.Zero);
    private static readonly ActorContext Actor = new(101, "https://identity.example", "subject-101", 7, Now.AddMinutes(-1), FactorAssurance.MultiFactor);
    private static readonly GrantScope Shop = new(GrantScopeKind.FulfillmentShop, 2, ShopId: 21, ChannelId: 201);
    private static readonly ScopeDirectory Directory = new([
        new(2, ScopeNodeKind.FulfillmentOrganization, null, AuthorizationStatus.Active, 1),
        new(21, ScopeNodeKind.Shop, 2, AuthorizationStatus.Active, 1),
        new(22, ScopeNodeKind.Shop, 2, AuthorizationStatus.Active, 1),
        new(201, ScopeNodeKind.Channel, 2, AuthorizationStatus.Active, 1)
    ]);
    private static readonly ResourceScope InShop = new(null, null, null, 2, 21, null, 201, 0, []);

    internal static readonly string[] Expected = [Permissions.CatalogRead, Permissions.OrderRead, Permissions.BranchOrderRequestRead,
        Permissions.OrderCommercialPolicyRead, Permissions.StockRead, Permissions.StockSourceRead, Permissions.StockSourceReconciliationRead,
        Permissions.ShipmentRead, Permissions.CaseRead, Permissions.ProcurementRead, Permissions.ProcurementPayableRead, Permissions.ProcurementSettlementRead,
        Permissions.ProcurementStockValuationRead, Permissions.ProcurementAdvanceReturnRead, Permissions.ProcurementQualityAcceptanceRead,
        Permissions.InvoiceRead, Permissions.InvoiceReleaseRead, Permissions.AccountingBookRead, Permissions.ReportRead, Permissions.AnomalyRead];

    private static AuthorizationSnapshot Snapshot(IEnumerable<string> additions) =>
        new(Actor.UserId, Actor.GrantVersion, AuthorizationStatus.Active,
            [new(1001, Actor.UserId, 501, "auditor", 1, RoleTemplates.Materialize("auditor", [], additions).Permissions, Shop, AuthorizationStatus.Active,
                801, 802, "Reviewed read-only audit", Now.AddDays(-1))],
            [new(501, Actor.UserId, Shop, AuthorizationStatus.Active, 802, Now.AddDays(-1))], Directory);

    [Fact]
    public void Auditor_holds_only_routine_reads_and_offers_only_masked_money_reads()
    {
        var template = RoleTemplates.Templates["auditor"];
        Assert.Equal(1, template.Version);
        Assert.Equal(Expected.Order(StringComparer.Ordinal), template.Permissions.Order(StringComparer.Ordinal));
        string[] offered = [.. template.Permissions, .. RoleTemplates.Suggestions["auditor"]];
        Assert.All(offered, permission => {
            var definition = Assert.IsType<PermissionDefinition>(Permissions.Find(permission));
            Assert.EndsWith(".read", permission);
            Assert.DoesNotContain(".details.", permission); Assert.DoesNotContain(".evidence.", permission);
            Assert.Null(definition.Assurance.MaximumAge);
            Assert.Contains(GrantScopeKind.FulfillmentShop, definition.AllowedScopes);
        });
        // Originals and private payment proof stay behind their own grants (S06).
        foreach (var sensitive in new[] { Permissions.PaymentReviewRead, Permissions.BankStatementRead, Permissions.SupplierBankDetailsRead,
            Permissions.ReceivingAccountDetailsRead, Permissions.OrganizationAddressRead, Permissions.AccessAuditRead, Permissions.HistoryRead })
            Assert.DoesNotContain(sensitive, offered);
        Assert.All(MakerCheckerPairs.All, pair => { Assert.DoesNotContain(pair.Maker, offered); Assert.DoesNotContain(pair.Checker, offered); });
    }

    [Fact]
    public void Server_policy_allows_every_auditor_read_in_its_shop_and_refuses_every_other_permission()
    {
        foreach (var additions in new[] { Array.Empty<string>(), [.. RoleTemplates.Suggestions["auditor"]] }) {
            var snapshot = Snapshot(additions); var held = RoleTemplates.Materialize("auditor", [], additions).Permissions;
            foreach (var permission in held) {
                var query = ScopePolicy.Compile(Actor, snapshot, permission, Now);
                Assert.True(query.Matches(InShop), permission);
                Assert.False(query.Matches(InShop with { ShopId = 22 }), permission + " outside the shop");
                Assert.False(query.Matches(InShop with { FulfillmentOrganizationId = 3 }), permission + " in another organization");
            }
            // Every write across ordering, billing, procurement, inventory, catalog, accounting and administration.
            foreach (var permission in Permissions.Catalog.Keys.Except(held))
                Assert.False(ScopePolicy.Compile(Actor, snapshot, permission, Now).IsAllowed, permission);
        }
    }

    [Fact]
    public void The_auditor_grant_is_materialized_like_any_template_and_cannot_be_widened_by_a_finance_pack()
    {
        Assert.Throws<UnitToko.Modules.Contracts.DomainValidationException>(() => RoleTemplates.Materialize("auditor", ["approval"], []));
        Assert.Equal(Expected.Length, RoleTemplates.Materialize("auditor", [], []).Permissions.Length);
    }
}
