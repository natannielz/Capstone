using System.Diagnostics;
using System.Net;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MongoDB.Bson;
using MongoDB.Driver;
using UnitToko.Modules.Billing;
using UnitToko.Modules.Identity;
using UnitToko.Modules.Identity.Contracts;
using UnitToko.Platform;
using UnitToko.Platform.Billing;
using UnitToko.Platform.Fulfillment;
using UnitToko.Platform.Identity;
using UnitToko.Platform.Mongo;
using UnitToko.Platform.Ordering;
using UnitToko.Tests.Authorization;
using UnitToko.Tests.Identity;
using UnitToko.Tests.Inventory;
using Xunit.Abstractions;

namespace UnitToko.Tests.Ordering;

// Synthetic local accounts on the genuine order, dispatch, receipt, invoice and after-sales chain. The store approver approves in the real
// CaseWorkspace and the buyer confirms in the real order timeline. Needs the buyer-confirmation owner (slice 2). No provider acceptance claimed.
[Collection("Mongo")]
[SupportedOSPlatform("windows")]
public sealed class OrderReplacementBrowserTests(MongoFixture fixture, ITestOutputHelper output)
{
    [LocalStockBrowserFact]
    public async Task Browser_store_approves_a_replacement_and_the_buyer_confirms_it_without_any_invoice_credit_or_payment() {
        using var seals = new OrderReplacementTestData.Seals();
        var root = Root(); var node = Environment.GetEnvironmentVariable("UNITTOKO_BROWSER_NODE");
        var playwright = Environment.GetEnvironmentVariable("UNITTOKO_BROWSER_PLAYWRIGHT_PACKAGE");
        Assert.True(Path.IsPathFullyQualified(node ?? "") && File.Exists(node));
        Assert.True(Path.IsPathFullyQualified(playwright ?? "") && File.Exists(playwright));
        Assert.True(File.Exists(Path.Combine(root, "frontend", ".next-full", "BUILD_ID")));
        var flow = await OrderReplacementTestData.SetupAsync(fixture, "replacement"); await using var data = flow.Data;
        var approver = await data.Base.AddActorAsync(790431, OrderReplacementTestData.Shop, Permissions.CaseRead, Permissions.CaseManage, Permissions.OrderAccept);
        await OrderReplacementTestData.SeedPeopleAsync(data, approver.UserId);
        // Put finite stock on the shelf first; the buyer's confirmation reserves it.
        await OrderReplacementTestData.ConvertSecondCartonAsync(data);
        data.Clock.UseSystemClock = true;
        var sessions = new MongoIdentitySessionStore(data.Database, data.Unit, data.Clock, new("https://approved.example/", "fixture-connection", "fixture-policy"),
            SessionPayloadProtector.FromTestProvider(new EphemeralDataProtectionProvider()));
        var issued = new Dictionary<long, SessionIssue>();
        foreach (var person in new[] { approver, data.Buyer }) {
            await data.Rows("identities").UpdateOneAsync(new BsonDocument("_id", person.UserId), Builders<BsonDocument>.Update.Set("securityVersion", 1L));
            var now = data.Clock.UtcNow;
            var provider = new ProviderIdentityProof(person.ProviderIssuer, person.ProviderSubject, "replacement-" + person.UserId + "@example.invalid", true,
                "fixture-connection", now, now, "otp", "fixture-policy");
            issued[person.UserId] = await data.Unit.ExecuteAsync((tx, ct) => sessions.CreateAsync(tx,
                new(person.UserId, 1, person.GrantVersion, person.ProviderIssuer, person.ProviderSubject), provider, "synthetic-replacement-provider", ct));
            if (!await data.Rows("accountProfiles").Find(new BsonDocument("_id", person.UserId)).AnyAsync())
                await data.Rows("accountProfiles").InsertOneAsync(new BsonDocument { { "_id", person.UserId }, { "schemaVersion", 1 }, { "version", 1L },
                    { "displayName", "Synthetic replacement participant " + person.UserId }, { "verifiedEmail", "replacement-" + person.UserId + "@example.invalid" },
                    { "verifiedAt", now.UtcDateTime }, { "updatedAt", now.UtcDateTime } });
        }
        var moneyBefore = await MoneyAsync(data);
        using var keys = new IdentityRuntimeTests.RuntimeKeys(); var settings = IdentityRuntimeTests.Settings(keys);
        settings["Mongo:Database"] = data.Database.DatabaseNamespace.DatabaseName;
        settings["Identity:TrustedProxies:0"] = "127.0.0.1"; settings["Logging:LogLevel:Default"] = "Warning";
        using var factory = IdentityRuntimeTests.Factory(settings).WithWebHostBuilder(web => web.UseEnvironment("Production").ConfigureTestServices(services => {
            services.RemoveAll<IClock>(); services.AddSingleton<IClock>(data.Clock);
            services.RemoveAll<MongoIdentitySessionStore>(); services.AddSingleton(sessions);
            services.RemoveAll<AfterSalesCaseService>(); services.AddSingleton(flow.Service);
            services.RemoveAll<OrderSubmissionService>(); services.AddSingleton(data.Orders);
        }));
        factory.UseKestrel(options => options.Listen(IPAddress.Loopback, 0)); factory.StartServer();
        var apiAddress = Assert.Single(factory.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses);
        const string origin = "https://portal.unit-toko.co.id";
        using var rsa = RSA.Create(2048); var certificate = new CertificateRequest("CN=UnitToko replacement rehearsal", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder(); names.AddDnsName(new Uri(origin).Host); certificate.CertificateExtensions.Add(names.Build());
        using var tls = certificate.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddHours(1));
        var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        var directory = Path.Combine(root, "tmp", "production", "invoice-browser-results"); Directory.CreateDirectory(directory);
        var evidence = Path.Combine(root, "tmp", "evidence", "J07"); Directory.CreateDirectory(evidence);
        var artifact = "replacement-" + Guid.NewGuid().ToString("N"); var proofPath = Path.Combine(directory, artifact + "-proof.json");
        const string approvalNote = "Catatan persetujuan internal sintetis";
        var line = (await flow.Service.ReadAsync(flow.Maker, flow.CaseId)).Source.Lines.Single(item => item.SkuId.Value == data.SkuId);
        var input = new { replacement = true, apiAddress, origin, pfx = Convert.ToBase64String(tls.Export(X509ContentType.Pfx, password)), password,
            playwrightPackage = playwright, proofPath, evidenceDirectory = evidence, financeToken = issued[approver.UserId].OpaqueToken, buyerToken = issued[data.Buyer.UserId].OpaqueToken,
            approverId = approver.UserId.ToString(), buyerId = data.Buyer.UserId.ToString(), caseId = flow.CaseId.ToString(), returnId = flow.ReturnId.ToString(),
            orderId = data.OrderId.ToString(), productName = line.ProductName, approvalNote };
        var logPath = Path.Combine(directory, artifact + "-native-child.log"); var lines = new StringBuilder();
        var start = new ProcessStartInfo(node!) { WorkingDirectory = Path.Combine(root, "frontend"), UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add(Path.Combine(root, "frontend", "scripts", "verify-invoice-browser.mjs"));
        start.Environment["NODE_ENV"] = "production"; start.Environment["NEXT_TELEMETRY_DISABLED"] = "1"; start.Environment["NEXT_PUBLIC_UNIT_TOKO_RELEASE"] = "full";
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Replacement browser child did not start");
        async Task CollectAsync(StreamReader stream) { while (await stream.ReadLineAsync() is { } text) lock (lines) { lines.AppendLine(text); File.AppendAllText(logPath, text + Environment.NewLine); } }
        var stdout = CollectAsync(process.StandardOutput); var stderr = CollectAsync(process.StandardError);
        try {
            await process.StandardInput.WriteAsync(JsonSerializer.Serialize(input)); process.StandardInput.Close();
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(5)); await Task.WhenAll(stdout, stderr);
            output.WriteLine(lines.ToString()); Assert.True(process.ExitCode == 0, lines.ToString()); Assert.Contains("REAL_REPLACEMENT_BROWSER_PASS", lines.ToString());
        } finally { if (!process.HasExited) { process.Kill(true); await process.WaitForExitAsync(); } await Task.WhenAll(stdout, stderr); output.WriteLine("Actual browser child log: " + logPath); }
        using var proof = JsonDocument.Parse(await File.ReadAllTextAsync(proofPath)); var observed = proof.RootElement;
        Assert.True(observed.GetProperty("localSyntheticOnly").GetBoolean()); Assert.True(observed.GetProperty("actualBrowserApiMongo").GetBoolean());
        Assert.Equal(5, observed.GetProperty("screenshotPaths").GetArrayLength());
        foreach (var name in new[] { "replacement-approved", "replacement-confirm", "replacement-delivery", "replacement-buyer", "replacement-buyer-390" })
            Assert.True(File.Exists(Path.Combine(evidence, name + ".png")), name);
        var row = await data.Rows(OrderReplacementSchemas.Collection).Find(new BsonDocument("_id", flow.ReturnId)).SingleAsync();
        Assert.Equal("confirmed", row["state"].AsString); Assert.Equal(approver.UserId, row["actorId"].AsInt64);
        Assert.Equal(observed.GetProperty("approvalKey").GetString(), row["requestKey"].AsString); Assert.Equal(approvalNote, row["reason"].AsString);
        Assert.Equal(moneyBefore, await MoneyAsync(data));
    }
    private static async Task<BsonDocument> MoneyAsync(GenuineFiniteDispatchTestData data) {
        var state = new BsonDocument();
        foreach (var name in new[] { InvoiceBson.Invoices, InvoiceBson.Allocations, "journalEntries", "paymentDrafts", "payments" }) {
            var rows = await data.Rows(name).Find(new BsonDocument()).Sort(new BsonDocument("_id", 1)).ToListAsync();
            foreach (var found in rows) { found.Remove("fence"); found.Remove("postingFence"); }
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
