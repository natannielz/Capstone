using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MongoDB.Bson;
using MongoDB.Driver;
using UnitToko.Modules.Identity;
using UnitToko.Modules.Identity.Contracts;
using UnitToko.Platform;
using UnitToko.Platform.Billing;
using UnitToko.Platform.Fulfillment;
using UnitToko.Platform.Identity;
using UnitToko.Platform.Mongo;
using UnitToko.Tests.Authorization;
using UnitToko.Tests.Catalog;
using UnitToko.Tests.Identity;
using UnitToko.Tests.Inventory;
using Xunit.Abstractions;
using D = UnitToko.Platform.Fulfillment.AfterSalesDecisionRecords;

namespace UnitToko.Tests.Ordering;

// Synthetic local accounts and a genuine dispatch/receipt/invoice/case chain. The
// store rejects a case in the real CaseWorkspace; the buyer then reads it there.
[Collection("Mongo")]
public sealed class CaseRejectionBrowserTests(MongoFixture fixture, ITestOutputHelper output)
{
    [LocalStockBrowserFact]
    public async Task Browser_store_rejects_a_case_and_the_buyer_sees_only_the_public_explanation_without_stock_or_money() {
        var root = Root(); var node = Environment.GetEnvironmentVariable("UNITTOKO_BROWSER_NODE");
        var playwright = Environment.GetEnvironmentVariable("UNITTOKO_BROWSER_PLAYWRIGHT_PACKAGE");
        Assert.True(Path.IsPathFullyQualified(node ?? "") && File.Exists(node));
        Assert.True(Path.IsPathFullyQualified(playwright ?? "") && File.Exists(playwright));
        Assert.True(File.Exists(Path.Combine(root, "frontend", ".next-full", "BUILD_ID")));
        await using var data = await PaymentDraftData.CreateAsync(fixture);
        var invoice = data.Invoice; var catalog = invoice.Order.Prices.Catalog; var clock = catalog.Clock; var buyer = invoice.Order.Buyer; var reviewer = invoice.Finance;
        await catalog.Base.AddGrantAsync(buyer, 99810, CatalogAuthoringTestData.Audience, [Permissions.CaseRead, Permissions.CaseRequest, Permissions.InvoiceRead]);
        await catalog.Base.AddGrantAsync(reviewer, 99830, CatalogAuthoringTestData.Shop, [Permissions.CaseRead, Permissions.CaseManage]);
        foreach (var person in new[] { buyer.UserId, reviewer.UserId }) if (!await invoice.Rows("personRecords").Find(new BsonDocument("_id", PersonTestData.PersonId(person))).AnyAsync())
            await PersonTestData.SeedDistinctPeopleAsync(invoice.Order.Database, clock, person);
        var service = new AfterSalesCaseService(invoice.Order.Database, new(catalog.Client), new(invoice.Order.Database), clock, invoice.Service);
        var source = await service.SourceAsync(buyer, data.Issued.Id.Value); var line = source.Lines[0];
        var requested = await service.RequestAsync(buyer, new(source.InvoiceId.Value, source.Binding, "damaged", [new(line.ReceiptId.Value, line.SkuId.Value, 2)]), CatalogPriceTestData.Meta("browser-rejection-case"));
        var caseId = requested["caseId"].AsInt64;
        clock.UseSystemClock = true;
        var issued = new Dictionary<long, SessionIssue>();
        foreach (var person in new[] { reviewer, buyer }) {
            await invoice.Rows("identities").UpdateOneAsync(new BsonDocument("_id", person.UserId), Builders<BsonDocument>.Update.Set("securityVersion", 1L));
            var now = clock.UtcNow;
            var provider = new ProviderIdentityProof(person.ProviderIssuer, person.ProviderSubject, "case-rejection-" + person.UserId + "@example.invalid", true,
                "fixture-connection", now, now, "otp", "fixture-policy");
            issued[person.UserId] = await new MongoUnitOfWork(catalog.Client).ExecuteAsync((tx, ct) => catalog.Sessions.CreateAsync(tx,
                new(person.UserId, 1, person.GrantVersion, person.ProviderIssuer, person.ProviderSubject), provider, "synthetic-case-rejection-provider", ct));
            if (!await invoice.Rows("accountProfiles").Find(new BsonDocument("_id", person.UserId)).AnyAsync())
                await invoice.Rows("accountProfiles").InsertOneAsync(new BsonDocument { { "_id", person.UserId }, { "schemaVersion", 1 }, { "version", 1L },
                    { "displayName", "Synthetic case participant " + person.UserId }, { "verifiedEmail", "case-rejection-" + person.UserId + "@example.invalid" },
                    { "verifiedAt", now.UtcDateTime }, { "updatedAt", now.UtcDateTime } });
        }
        var stockBefore = await StockAndMoneyAsync(data);
        using var keys = new IdentityRuntimeTests.RuntimeKeys(); var settings = IdentityRuntimeTests.Settings(keys);
        settings["Mongo:Database"] = invoice.Order.Database.DatabaseNamespace.DatabaseName;
        settings["Identity:TrustedProxies:0"] = "127.0.0.1"; settings["Logging:LogLevel:Default"] = "Warning";
        using var factory = IdentityRuntimeTests.Factory(settings).WithWebHostBuilder(web => web.UseEnvironment("Production").ConfigureTestServices(services => {
            services.RemoveAll<IClock>(); services.AddSingleton<IClock>(clock);
            services.RemoveAll<MongoIdentitySessionStore>(); services.AddSingleton(catalog.Sessions);
            services.RemoveAll<InvoiceService>(); services.AddSingleton(invoice.Service);
            services.RemoveAll<AfterSalesCaseService>(); services.AddSingleton(service);
        }));
        factory.UseKestrel(options => options.Listen(IPAddress.Loopback, 0)); factory.StartServer();
        var apiAddress = Assert.Single(factory.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses);
        const string origin = "https://portal.unit-toko.co.id";
        using var rsa = RSA.Create(2048); var certificate = new CertificateRequest("CN=UnitToko case rejection rehearsal", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder(); names.AddDnsName(new Uri(origin).Host); certificate.CertificateExtensions.Add(names.Build());
        using var tls = certificate.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddHours(1));
        var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        var directory = Path.Combine(root, "tmp", "production", "invoice-browser-results"); Directory.CreateDirectory(directory);
        var artifact = "case-rejection-" + Guid.NewGuid().ToString("N"); var proofPath = Path.Combine(directory, artifact + "-proof.json");
        var screenshots = Path.Combine(directory, artifact); Directory.CreateDirectory(screenshots);
        const string explanation = "Foto menunjukkan segel utuh dan barang sesuai pesanan, jadi pengajuan ini ditolak";
        const string privateReason = "Catatan internal pemeriksa: kemasan tidak rusak";
        var input = new { caseRejection = true, apiAddress, origin, pfx = Convert.ToBase64String(tls.Export(X509ContentType.Pfx, password)), password,
            playwrightPackage = playwright, proofPath, screenshotDirectory = screenshots, financeToken = issued[reviewer.UserId].OpaqueToken, buyerToken = issued[buyer.UserId].OpaqueToken,
            reviewerId = reviewer.UserId.ToString(), buyerId = buyer.UserId.ToString(), caseId = caseId.ToString(), orderId = line.OrderId.Value.ToString(), publicExplanation = explanation, privateReason };
        var logPath = Path.Combine(directory, artifact + "-native-child.log"); var lines = new StringBuilder();
        var start = new ProcessStartInfo(node!) { WorkingDirectory = Path.Combine(root, "frontend"), UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add(Path.Combine(root, "frontend", "scripts", "verify-invoice-browser.mjs"));
        start.Environment["NODE_ENV"] = "production"; start.Environment["NEXT_TELEMETRY_DISABLED"] = "1"; start.Environment["NEXT_PUBLIC_UNIT_TOKO_RELEASE"] = "full";
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Case rejection browser child did not start");
        async Task CollectAsync(StreamReader stream) { while (await stream.ReadLineAsync() is { } text) lock (lines) { lines.AppendLine(text); File.AppendAllText(logPath, text + Environment.NewLine); } }
        var stdout = CollectAsync(process.StandardOutput); var stderr = CollectAsync(process.StandardError);
        try {
            await process.StandardInput.WriteAsync(JsonSerializer.Serialize(input)); process.StandardInput.Close();
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(5)); await Task.WhenAll(stdout, stderr);
            output.WriteLine(lines.ToString()); Assert.True(process.ExitCode == 0, lines.ToString()); Assert.Contains("REAL_CASE_REJECTION_BROWSER_PASS", lines.ToString());
        } finally { if (!process.HasExited) { process.Kill(true); await process.WaitForExitAsync(); } await Task.WhenAll(stdout, stderr); output.WriteLine("Actual browser child log: " + logPath); }
        using var proof = JsonDocument.Parse(await File.ReadAllTextAsync(proofPath)); var observed = proof.RootElement;
        Assert.True(observed.GetProperty("localSyntheticOnly").GetBoolean()); Assert.True(observed.GetProperty("actualBrowserApiMongo").GetBoolean());
        Assert.Equal(1, observed.GetProperty("decisionWriteCount").GetInt32());
        Assert.Equal(3, observed.GetProperty("screenshotPaths").GetArrayLength());
        foreach (var image in observed.GetProperty("screenshotPaths").EnumerateArray()) { Assert.True(Path.IsPathFullyQualified(image.GetString()!)); Assert.True(File.Exists(image.GetString())); }
        var decision = await invoice.Rows(D.Collection).Find(new BsonDocument("_id", caseId)).SingleAsync();
        Assert.Equal("rejected", decision["state"].AsString); Assert.Equal(reviewer.UserId, decision["actorId"].AsInt64);
        Assert.Equal("reject", decision["input"]["action"].AsString); Assert.Equal(explanation, decision["input"]["publicExplanation"].AsString);
        Assert.Empty(decision["input"]["lines"].AsBsonArray); Assert.Equal(privateReason, decision["reason"].AsString);
        Assert.Equal(observed.GetProperty("decisionKey").GetString(), decision["requestKey"].AsString);
        Assert.Equal(1, await invoice.Rows("outboxEvents").CountDocumentsAsync(new BsonDocument("kind", D.Operation)));
        Assert.Equal(stockBefore, await StockAndMoneyAsync(data));
    }
    private static async Task<BsonDocument> StockAndMoneyAsync(PaymentDraftData data) {
        var state = new BsonDocument();
        foreach (var name in new[] { "stockBalances", "lots", "movements", "reservations", InvoiceBson.Invoices, InvoiceBson.Allocations, "journalEntries",
            "returnQuarantineReceipts", "returnInspections", "returnResolutionRequests" }) {
            var rows = await data.Invoice.Rows(name).Find(new BsonDocument()).Sort(new BsonDocument("_id", 1)).ToListAsync();
            foreach (var row in rows) { row.Remove("fence"); row.Remove("postingFence"); }
            state[name] = new BsonArray(rows);
        }
        return state;
    }
    private static string Root() {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "frontend", "scripts", "verify-invoice-browser.mjs"))) directory = directory.Parent;
        return directory?.FullName ?? throw new InvalidOperationException("Authoritative browser source was not found");
    }
}
