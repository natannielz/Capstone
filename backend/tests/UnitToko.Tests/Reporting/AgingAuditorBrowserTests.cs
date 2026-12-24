using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MongoDB.Bson;
using MongoDB.Driver;
using UnitToko.Api.Identity;
using UnitToko.Modules.Accounting;
using UnitToko.Modules.Identity.Contracts;
using UnitToko.Modules.Reporting;
using UnitToko.Platform;
using UnitToko.Platform.Identity;
using UnitToko.Platform.Mongo;
using UnitToko.Tests.Authorization;
using UnitToko.Tests.Billing;
using UnitToko.Tests.Catalog;
using UnitToko.Tests.Identity;
using UnitToko.Tests.Inventory;
using UnitToko.Tests.Procurement;
using Xunit.Abstractions;

namespace UnitToko.Tests.Reporting;

/// <summary>J10 steps 2-4 on the real screens: aging reports, the read-only auditor and a scoped, recorded export.</summary>
[Collection("Mongo")]
public sealed class AgingAuditorBrowserTests(MongoFixture fixture, ITestOutputHelper output)
{
    [LocalStockBrowserFact]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public async Task Auditor_reads_aging_and_every_report_read_only_and_records_only_the_scoped_export()
    {
        var root = Root(); Assert.True(File.Exists(Path.Combine(root, "frontend", ".next-full", "BUILD_ID")));
        var directory = Path.Combine(root, "tmp", "production", "aging-auditor-browser-results", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory); output.WriteLine("Browser artifacts: " + directory);

        // Phase 1: supplier payables (partial advance, no stored due date) in a warehouse of the auditor's shop.
        await using (var payables = await ProcurementSupplierPayableTestData.CreateAsync(fixture, withAdvance: true))
        {
            var recorded = AgingReportRules.Date(AccountingCalendar.BusinessDate(payables.Clock.UtcNow));
            var recognized = await payables.DecideAsync((await payables.ProposeAsync("browser-aging-recognize"))["proposalId"].AsInt64, "browser-aging-recognized");
            var applied = await payables.ProposeAsync("browser-aging-apply", payables.Apply(recognized["payableId"].AsInt64));
            await payables.DecideAsync(applied["proposalId"].AsInt64, "browser-aging-applied");
            var auditor = await payables.Base.AddAuditorAsync(9981, CatalogAuthoringTestData.Shop);
            await PersonTestData.SeedDistinctPeopleAsync(payables.Database, payables.Clock, 9981);
            var (before, after) = await BrowseAsync(root, directory, payables.Database, payables.Clock, auditor, "payables", new { from = recorded, outstanding = "7250.00" });
            Unchanged(before, after, auditor.UserId);
        }

        // Phase 2: an issued invoice and its accepted receipt in the auditor's shop, plus the shop's accounting book.
        await using var data = await InvoiceReleaseTestData.CreateAsync(fixture);
        var issueDate = AgingReportRules.Date(AccountingCalendar.BusinessDate(data.Clock.UtcNow));
        await data.DecideAsync(await data.ProposeAsync("browser-aging-release"), "browser-aging-release-approved");
        var review = await data.Invoices.PreviewAsync(data.Finance, data.Selection);
        var invoice = await data.Invoices.IssueAsync(data.Finance, data.Selection, review.Review, InvoiceReleaseTestData.Meta("browser-aging-invoice"));
        var reader = await data.Dispatch.Base.AddAuditorAsync(9982, CatalogAuthoringTestData.Shop);
        await PersonTestData.SeedDistinctPeopleAsync(data.Database, data.Clock, 9982);
        var (original, final) = await BrowseAsync(root, directory, data.Database, data.Clock, reader, "receivables",
            new { from = issueDate, outstanding = invoice.Detail.Total.Value.ToString("0.00", CultureInfo.InvariantCulture) });
        var changed = Unchanged(original, final, reader.UserId, "accountingReportReadEvents");
        Assert.Contains("accountingReportReadEvents", changed);
        var audits = await data.Database.GetCollection<BsonDocument>("accountingReportReadEvents").Find(new BsonDocument()).ToListAsync();
        var export = Assert.Single(audits, row => row["operation"] == "accounting.report.export");
        Assert.Equal(reader.UserId, export["actorId"].AsInt64);
        Assert.All(audits, row => Assert.Equal(reader.UserId, row["actorId"].AsInt64));
        foreach (var file in new[] { "step2-receivable-aging.png", "step2-payable-aging.png", "step3-auditor-read-only.png", "step4-recorded-export.png" })
            Assert.True(File.Exists(Path.Combine(directory, file)), file);
    }

    /// <summary>Every collection's documents, except the session and provider-subject rows a sign-in touches. Each authorized read bumps the
    /// concurrency `fence` counter on the actor and scope rows (AuthorizationStore.FenceAsync); that counter is not business data.</summary>
    private static async Task<Dictionary<string, string>> StateAsync(IMongoDatabase database)
    {
        var state = new Dictionary<string, string>();
        foreach (var name in (await database.ListCollectionNamesAsync()).ToList().Where(name => name is not ("identitySessions" or "identityProviderSubjects")))
            state[name] = string.Join("\n", (await database.GetCollection<BsonDocument>(name).Find(new BsonDocument()).Sort(new BsonDocument("_id", 1)).ToListAsync()).Select(row => { row.Remove("fence"); return row.ToJson(); }));
        return state;
    }
    /// <summary>Nothing changes except the records of reading itself: audit rows of this auditor's reads, the named report record, and their ids.</summary>
    private List<string> Unchanged(Dictionary<string, string> before, Dictionary<string, string> after, long auditor, params string[] recorded)
    {
        var changed = after.Keys.Union(before.Keys).Where(name => before.GetValueOrDefault(name) != after.GetValueOrDefault(name)).Order().ToList();
        output.WriteLine("Changed collections: " + string.Join(", ", changed));
        foreach (var name in changed) {
            var was = (before.GetValueOrDefault(name) ?? "").Split('\n').ToHashSet();
            foreach (var row in (after.GetValueOrDefault(name) ?? "").Split('\n').Where(row => !was.Contains(row)).Take(3))
                output.WriteLine($"  {name}: {row[..Math.Min(row.Length, 600)]}");
        }
        string[] records = ["auditEvents", .. recorded];
        Assert.Empty(changed.Except([.. records, "idCounters"]));
        string[] Added(string name) {
            var was = before.GetValueOrDefault(name, "").Split('\n').ToHashSet();
            return [.. after.GetValueOrDefault(name, "").Split('\n').Where(row => row.Length > 0 && !was.Contains(row))];
        }
        foreach (var name in records)
            Assert.Empty(before.GetValueOrDefault(name, "").Split('\n').Where(row => row.Length > 0).Except(after.GetValueOrDefault(name, "").Split('\n')));
        Assert.All(Added("auditEvents").Select(row => BsonDocument.Parse(row)), row => {
            Assert.Equal(auditor, row["actorId"].ToInt64());
            Assert.Matches(@"\.(read|list)$", row["kind"].AsString);
        });
        Assert.All(Added("idCounters"), row => Assert.Contains(records, name => row.Contains($"\"{name}\"")));
        return changed;
    }

    private async Task<(Dictionary<string, string> Before, Dictionary<string, string> After)> BrowseAsync(string root, string directory, IMongoDatabase database, MutableAuthorizationClock clock, ActorContext auditor, string phase, object facts)
    {
        var node = Environment.GetEnvironmentVariable("UNITTOKO_BROWSER_NODE"); var playwright = Environment.GetEnvironmentVariable("UNITTOKO_BROWSER_PLAYWRIGHT_PACKAGE");
        Assert.True(Path.IsPathFullyQualified(node ?? "") && File.Exists(node)); Assert.True(Path.IsPathFullyQualified(playwright ?? "") && File.Exists(playwright));
        // Fixture setup advances its own clock; records stamped ahead of real time read as not yet valid, so wait for real time to pass them.
        var lead = clock.UtcNow - DateTimeOffset.UtcNow; output.WriteLine($"{phase}: fixture clock lead {lead}");
        Assert.True(lead < TimeSpan.FromMinutes(10), "fixture clock is too far ahead of real time");
        if (lead > TimeSpan.Zero) await Task.Delay(lead + TimeSpan.FromSeconds(2));
        clock.UseSystemClock = true;
        using var keys = new IdentityRuntimeTests.RuntimeKeys(); var settings = IdentityRuntimeTests.Settings(keys);
        settings["Mongo:Database"] = database.DatabaseNamespace.DatabaseName; settings["Release:Profile"] = "full";
        settings["Identity:TrustedProxies:0"] = "127.0.0.1"; settings["Logging:LogLevel:Default"] = "Warning";
        var configured = new ConfigurationBuilder().AddInMemoryCollection(settings).Build().GetSection(Auth0Options.SectionName).Get<Auth0Options>()!;
        using var host = IdentityRuntimeTests.Factory(settings).WithWebHostBuilder(web => web.UseEnvironment("Production")
            .ConfigureTestServices(services => { services.RemoveAll<IClock>(); services.AddSingleton<IClock>(clock); }));
        host.UseKestrel(options => options.Listen(IPAddress.Loopback, 0)); host.StartServer();
        var apiAddress = Assert.Single(host.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses);
        var subject = "auth0|synthetic-aging-auditor-" + phase; var now = clock.UtcNow;
        await database.GetCollection<BsonDocument>("identities").UpdateOneAsync(new BsonDocument("_id", auditor.UserId),
            Builders<BsonDocument>.Update.Set("issuer", configured.Issuer).Set("subject", subject).Set("securityVersion", 1L));
        await database.GetCollection<BsonDocument>("accountProfiles").InsertOneAsync(new BsonDocument { { "_id", auditor.UserId }, { "schemaVersion", 1 }, { "version", 1L },
            { "displayName", "Auditor SINTETIS " + phase }, { "verifiedEmail", "auditor-" + phase + "@example.invalid" }, { "verifiedAt", now.UtcDateTime }, { "updatedAt", now.UtcDateTime } });
        var proof = new ProviderIdentityProof(configured.Issuer, subject, "auditor-" + phase + "@example.invalid", true, configured.ConnectionId, now, now, "otp", configured.AssurancePolicyVersion);
        var sessions = host.Services.GetRequiredService<MongoIdentitySessionStore>();
        var issued = await new MongoUnitOfWork(fixture.Client).ExecuteAsync((tx, ct) => sessions.CreateAsync(tx,
            new(auditor.UserId, 1, auditor.GrantVersion, configured.Issuer, subject), proof, "synthetic-aging-browser-provider", ct));
        var before = await StateAsync(database);
        using var rsa = RSA.Create(2048);
        var certificate = new CertificateRequest("CN=UnitToko private aging and audit rehearsal", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder(); san.AddDnsName("portal.unit-toko.co.id"); certificate.CertificateExtensions.Add(san.Build());
        using var leaf = certificate.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddMinutes(15));
        var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        var config = new { apiAddress, origin = "https://portal.unit-toko.co.id", pfx = Convert.ToBase64String(leaf.Export(X509ContentType.Pfx, password)),
            password, spki = Convert.ToBase64String(SHA256.HashData(rsa.ExportSubjectPublicKeyInfo())), playwright, directory, token = issued.OpaqueToken,
            actorId = auditor.UserId.ToString(CultureInfo.InvariantCulture), phase, to = AgingReportRules.Date(AccountingCalendar.BusinessDate(DateTimeOffset.UtcNow)), facts };
        var start = new ProcessStartInfo(node!) { WorkingDirectory = Path.Combine(root, "frontend"), UseShellExecute = false,
            CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add(Path.Combine(root, "frontend", "scripts", "verify-aging-auditor-browser.mjs"));
        start.Environment["NODE_ENV"] = "production"; start.Environment["NEXT_PUBLIC_UNIT_TOKO_RELEASE"] = "full"; start.Environment["NEXT_TELEMETRY_DISABLED"] = "1";
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Aging browser did not start");
        var stdout = process.StandardOutput.ReadToEndAsync(); var stderr = process.StandardError.ReadToEndAsync();
        await process.StandardInput.WriteAsync(JsonSerializer.Serialize(config)); process.StandardInput.Close();
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(20));
        try { await process.WaitForExitAsync(deadline.Token); }
        catch { if (!process.HasExited) { process.Kill(true); await process.WaitForExitAsync(); }
            File.WriteAllText(Path.Combine(directory, phase + "-browser.log"), await stdout + await stderr); throw; }
        var log = await stdout + await stderr; File.WriteAllText(Path.Combine(directory, phase + "-browser.log"), log); output.WriteLine(log);
        Assert.True(process.ExitCode == 0, log); Assert.Contains("REAL_AGING_AUDITOR_BROWSER_PASS " + phase, log);
        clock.UseSystemClock = false;
        return (before, await StateAsync(database));
    }

    private static string Root()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "frontend", "package.json")) &&
                Directory.Exists(Path.Combine(directory.FullName, "backend", "tests"))) return directory.FullName;
        throw new InvalidOperationException("Authoritative repository root was not found");
    }
}
