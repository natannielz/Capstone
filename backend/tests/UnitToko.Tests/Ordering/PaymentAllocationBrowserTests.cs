using System.Diagnostics;
using System.Net;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MongoDB.Bson;
using MongoDB.Driver;
using UnitToko.Platform;
using UnitToko.Platform.Identity;
using UnitToko.Tests.Authorization;
using UnitToko.Tests.Identity;
using Xunit.Abstractions;
using UnitToko.Platform.Billing;
using UnitToko.Modules.Identity;
using UnitToko.Tests.Catalog;
using B = UnitToko.Platform.Billing.PaymentAllocationBson;
using C = UnitToko.Platform.Billing.PaymentAllocationCorrectionBson;

namespace UnitToko.Tests.Ordering;
[Collection("Mongo")]
[SupportedOSPlatform("windows")]
public sealed class PaymentAllocationBrowserTests(MongoFixture fixture, ITestOutputHelper output)
{
    [WindowsPaymentBrowserFact]
    public async Task Browser_allocates_and_independently_corrects_linked_funds_recovers_lost_replies_and_preserves_original_cash() => await RunAsync(false);

    [WindowsPaymentBrowserFact]
    public async Task Browser_chooses_a_genuine_non_declaration_invoice_and_independently_corrects_its_original_allocation() => await RunAsync(true);

    private async Task RunAsync(bool useInvoiceChoice) {
        var root = Root(); var node = Environment.GetEnvironmentVariable("UNITTOKO_BROWSER_NODE"); var playwright = Environment.GetEnvironmentVariable("UNITTOKO_BROWSER_PLAYWRIGHT_PACKAGE");
        Assert.True(Path.IsPathFullyQualified(node ?? "") && File.Exists(node)); Assert.True(Path.IsPathFullyQualified(playwright ?? "") && File.Exists(playwright)); Assert.True(File.Exists(Path.Combine(root, "frontend", ".next-full", "BUILD_ID")));
        await using var data = await PaymentAllocationTests.Data.CreateAsync(fixture);
        var declarationInvoice = await data.Rows(InvoiceBson.Invoices).Find(new BsonDocument("_id", data.InvoiceId)).SingleAsync();
        var allocationInvoiceId = useInvoiceChoice ? await PaymentAllocationInvoiceChoiceTests.IssueSecondInvoiceAsync(data) : data.InvoiceId;
        var allocationInvoice = await data.Rows(InvoiceBson.Invoices).Find(new BsonDocument("_id", allocationInvoiceId)).SingleAsync();
        var allocationInvoiceNumber = FormattableString.Invariant($"{allocationInvoice["numberEntity"].AsInt64}/{allocationInvoice["numberChannel"].AsInt64}/{allocationInvoice["numberYear"].AsInt64}/{allocationInvoice["number"].AsInt64}");
        var checker = await PaymentAllocationCorrectionTests.Checker(data);
        var originalCash = await data.Rows("journalEntries").Find(new BsonDocument("source.namespace", "billing.bank-receipt")).SingleAsync();
        var duplicate = await PaymentDuplicateTests.AdditionalAsync(data.Source.Read, "browser-duplicate", data.Source.Read.Payment.Input);
        // J09 step 5: the reviewer also rejects the repeated submission, so the payment audit trail shows a rejection with its reason.
        await data.Source.Read.Catalog.Base.AddGrantAsync(data.Actor, 74610, CatalogAuthoringTestData.Shop, [Permissions.PaymentReviewManage]);
        var outside = await data.Source.Read.Catalog.ActorAsync(7490, CatalogAuthoringTestData.OtherOwner,
            [Permissions.PaymentReviewRead, Permissions.InvoiceRead, Permissions.PaymentAllocate]);
        foreach (var actor in new[] { data.Actor, checker, data.Source.Reader, outside })
            await data.Rows("accountProfiles").InsertOneAsync(new BsonDocument { { "_id", actor.UserId }, { "schemaVersion", 1 }, { "version", 1L },
                { "displayName", "Payment allocation fixture " + actor.UserId }, { "verifiedEmail", "verification-" + actor.UserId + "@example.invalid" },
                { "verifiedAt", data.Source.Read.Catalog.Clock.UtcNow.UtcDateTime }, { "updatedAt", data.Source.Read.Catalog.Clock.UtcNow.UtcDateTime } });
        using var keys = new IdentityRuntimeTests.RuntimeKeys(); var settings = IdentityRuntimeTests.Settings(keys);
        settings["Mongo:Database"] = data.Source.Read.Catalog.Database.DatabaseNamespace.DatabaseName; settings["Identity:TrustedProxies:0"] = "127.0.0.1"; settings["Logging:LogLevel:Default"] = "Warning";
        using var factory = IdentityRuntimeTests.Factory(settings).WithWebHostBuilder(web => web.UseEnvironment("Production").ConfigureTestServices(services => {
            services.RemoveAll<IClock>(); services.AddSingleton<IClock>(data.Source.Read.Catalog.Clock);
            services.RemoveAll<MongoIdentitySessionStore>(); services.AddSingleton(data.Source.Read.Catalog.Sessions);
            services.RemoveAll<InvoiceService>(); services.AddSingleton(data.Source.Read.Payment.Invoice.Service);
            services.RemoveAll<PaymentDraftService>(); services.AddSingleton(data.Source.Read.Payment.Service);
            services.RemoveAll<PaymentEvidenceService>(); services.AddSingleton(data.Source.Read.Service);
            services.RemoveAll<BankReceiptService>(); services.AddSingleton(data.Source.Bank.Service);
            services.RemoveAll<PaymentVerificationService>(); services.AddSingleton(data.Source.Service);
            services.RemoveAll<PaymentAllocationService>(); services.AddSingleton(data.Service);
        }));
        factory.UseKestrel(options => options.Listen(IPAddress.Loopback, 0)); factory.StartServer();
        var apiAddress = Assert.Single(factory.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses);
        const string origin = "https://portal.unit-toko.co.id";
        using var rsa = RSA.Create(2048); var certificate = new CertificateRequest("CN=UnitToko statement rehearsal", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder(); names.AddDnsName(new Uri(origin).Host); certificate.CertificateExtensions.Add(names.Build());
        using var tls = certificate.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddHours(1)); var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        var input = new { apiAddress, origin, pfx = Convert.ToBase64String(tls.Export(X509ContentType.Pfx, password)), password, playwrightPackage = playwright,
            reviewerToken = data.Source.Read.Catalog.Issued[data.Actor.UserId].OpaqueToken, readerToken = data.Source.Read.Catalog.Issued[data.Source.Reader.UserId].OpaqueToken,
            checkerToken = data.Source.Read.Catalog.Issued[checker.UserId].OpaqueToken,
            otherToken = data.Source.Read.Catalog.Issued[outside.UserId].OpaqueToken, otherId = outside.UserId.ToString(),
            duplicateId = duplicate.Id.ToString(), verificationId = data.VerificationId.ToString(), invoiceId = allocationInvoiceId.ToString(),
            declarationInvoiceId = data.InvoiceId.ToString(), additionalInvoiceId = useInvoiceChoice ? allocationInvoiceId.ToString() : null,
            additionalInvoiceNumber = useInvoiceChoice ? allocationInvoiceNumber : null,
            declarationId = data.Source.Read.DeclarationId.ToString(), receiptId = data.Source.ReceiptId.ToString(), imageBase64 = Convert.ToBase64String(data.Source.Read.Bytes) };
        var start = new ProcessStartInfo(node!) { WorkingDirectory = Path.Combine(root, "frontend"), UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add(Path.Combine(root, "frontend", "scripts", "verify-payment-allocation-browser.mjs")); start.Environment["NODE_ENV"] = "production"; start.Environment["NEXT_TELEMETRY_DISABLED"] = "1"; start.Environment["NEXT_PUBLIC_UNIT_TOKO_RELEASE"] = "full";
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Browser child did not start");
        try {
            var stdout = process.StandardOutput.ReadToEndAsync(); var stderr = process.StandardError.ReadToEndAsync(); await process.StandardInput.WriteAsync(JsonSerializer.Serialize(input)); process.StandardInput.Close();
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(5)); output.WriteLine(await stdout); output.WriteLine(await stderr);
            Assert.True(process.ExitCode == 0, await stdout + await stderr); Assert.Contains("REAL_PAYMENT_ALLOCATION_BROWSER_PASS", await stdout);
        } finally { if (!process.HasExited) { process.Kill(true); await process.WaitForExitAsync(); } }
        Assert.Equal(1, await data.Rows(B.Events).CountDocumentsAsync(new BsonDocument()));
        Assert.Equal(1, await data.Rows("bankReceipts").CountDocumentsAsync(new BsonDocument()));
        Assert.Equal(1, await data.Rows(C.Events).CountDocumentsAsync(new BsonDocument()));
        Assert.Equal(useInvoiceChoice ? 5 : 4, await data.Rows("journalEntries").CountDocumentsAsync(new BsonDocument()));
        Assert.Equal(originalCash, await data.Rows("journalEntries").Find(new BsonDocument("_id", originalCash["_id"])).SingleAsync());
        var original = await data.Rows(B.Events).Find(new BsonDocument()).SingleAsync();
        Assert.Equal(1000m, original["amount"].AsDecimal); Assert.Equal(1L, original["receiptVersion"].AsInt64);
        Assert.Equal(allocationInvoiceId, Assert.Single(original["lines"].AsBsonArray)["invoiceId"].AsInt64);
        var correction = await data.Rows(C.Events).Find(new BsonDocument()).SingleAsync();
        Assert.Equal(original["_id"], correction["originalAllocationId"]); Assert.Equal(original["snapshotHash"], correction["originalAllocationHash"]); Assert.Equal(400m, correction["amount"].AsDecimal);
        Assert.Equal(1, await data.Rows("auditEvents").CountDocumentsAsync(new BsonDocument("kind", C.Operation)));
        Assert.Equal(1, await data.Rows("outboxEvents").CountDocumentsAsync(new BsonDocument("kind", C.Operation)));
        Assert.Equal(1, await data.Rows("idempotencyRecords").CountDocumentsAsync(new BsonDocument("operation", C.Operation)));
        var receipt = await data.Rows(B.Receipts).Find(new BsonDocument()).SingleAsync();
        var invoice = await data.Rows(B.Invoices).Find(new BsonDocument("_id", allocationInvoiceId)).SingleAsync();
        Assert.Equal(600m, receipt["allocated"].AsDecimal); Assert.Equal(600m, invoice["paid"].AsDecimal);
        Assert.Equal(0m, receipt["reservedForRefund"].AsDecimal); Assert.Equal(0m, invoice["credited"].AsDecimal);
        Assert.Equal(2L, receipt["version"].AsInt64); Assert.Equal(2L, invoice["version"].AsInt64);
        if (useInvoiceChoice) {
            Assert.Equal(declarationInvoice, await data.Rows(InvoiceBson.Invoices).Find(new BsonDocument("_id", data.InvoiceId)).SingleAsync());
            var untouched = await data.Rows(B.Invoices).Find(new BsonDocument("_id", data.InvoiceId)).SingleOrDefaultAsync();
            if (untouched is not null) { Assert.Equal(0m, untouched["paid"].AsDecimal); Assert.Equal(0m, untouched["credited"].AsDecimal); Assert.Equal(0L, untouched["version"].AsInt64); }
        }
    }
    private static string Root() {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "frontend", "package.json")) && File.Exists(Path.Combine(directory.FullName, "backend", "UnitToko.slnx"))) return directory.FullName;
        throw new InvalidOperationException("Run from the authoritative checkout");
    }
}
