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
using UnitToko.Modules.Identity;
using UnitToko.Modules.Identity.Contracts;
using UnitToko.Modules.Organizations;
using UnitToko.Platform;
using UnitToko.Platform.Identity;
using UnitToko.Platform.Mongo;
using UnitToko.Tests.Identity;
using UnitToko.Tests.Inventory;
using Xunit.Abstractions;

namespace UnitToko.Tests.Authorization;

/// <summary>J12 step 5 in a real browser: join, move and leave, and the effective access list. Synthetic local sessions,
/// production Next/HTTPS, actual API/Mongo.</summary>
[Collection("Mongo")]
public sealed class AccessPeopleBrowserTests(MongoFixture fixture, ITestOutputHelper output)
{
    [LocalStockBrowserFact]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public async Task Browser_joins_moves_and_removes_a_person_and_lists_their_effective_access()
    {
        var root = Root(); var node = Environment.GetEnvironmentVariable("UNITTOKO_BROWSER_NODE");
        var playwright = Environment.GetEnvironmentVariable("UNITTOKO_BROWSER_PLAYWRIGHT_PACKAGE");
        Assert.True(Path.IsPathFullyQualified(node ?? "") && File.Exists(node));
        Assert.True(Path.IsPathFullyQualified(playwright ?? "") && File.Exists(playwright));
        Assert.True(File.Exists(Path.Combine(root, "frontend", ".next-full", "BUILD_ID")));
        await using var data = await StoreTestData.CreateAsync(fixture);
        // Seed an hour before real time, as the delegation browser test does, so seeded records and live sessions share one timeline.
        data.Clock.UtcNow = DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.AddHours(-1).ToUnixTimeMilliseconds());
        var admin = await data.AddActorAsync(7100, new(GrantScopeKind.System), Permissions.MembershipPropose, Permissions.MembershipApprove,
            Permissions.AccessApprove, Permissions.AccessRevoke, Permissions.AccessAuditRead, Permissions.AccessPropose);
        // A delegable source in Cabang Utara, so the delegation screen can look up a recipient there by work email.
        await data.AddGrantAsync(admin, 7101, new(GrantScopeKind.BuyingBranch, 10, 11), [Permissions.BranchPic, Permissions.OrderRead], [Permissions.OrderRead]);
        // System scope only matches system scope, so removing branch access and approving branch changes need a grant over the organization.
        await data.AddGrantAsync(admin, 7102, new(GrantScopeKind.BuyingOrganization, 10), [Permissions.AccessRevoke]);
        var approver = await data.AddActorAsync(7200, new(GrantScopeKind.BuyingOrganization, 10), Permissions.MembershipApprove, Permissions.AccessApprove,
            Permissions.AccessRevoke);
        foreach (var id in new[] { admin.UserId, approver.UserId })
            await Rows(data, "authorizationGrants").UpdateOneAsync(new BsonDocument("_id", id),
                Builders<BsonDocument>.Update.Set("delegablePermissions", new BsonArray { Permissions.BranchPic, Permissions.OrderRead }));
        var mover = await data.AddActorAsync(7300, new(GrantScopeKind.BuyingBranch, 10, 11), Permissions.BranchPic, Permissions.OrderRead);
        var joiner = await data.AddActorAsync(7400, new(GrantScopeKind.BuyingBranch, 10, 11), Permissions.OrderRead);
        // A person who has not joined any unit yet: an identity without membership or grant.
        await Rows(data, "memberships").DeleteOneAsync(new BsonDocument("_id", joiner.UserId));
        await Rows(data, "authorizationGrants").DeleteOneAsync(new BsonDocument("_id", joiner.UserId));
        foreach (var (id, name) in new[] { (10L, "PT Pembeli Contoh"), (11L, "Cabang Utara"), (12L, "Cabang Selatan") })
        {
            var scope = await Rows(data, "authorizationScopes").Find(new BsonDocument("_id", id)).SingleAsync();
            await Rows(data, "organizationProfiles").InsertOneAsync(new BsonDocument {
                { "_id", id }, { "schemaVersion", 1 }, { "kind", scope["kind"] }, { "parentId", scope.GetValue("parentId", BsonNull.Value) },
                { "code", "NODE-" + id }, { "normalizedCode", "NODE-" + id }, { "name", name }, { "version", 1L }, { "createdBy", 998L },
                { "updatedBy", 999L }, { "createdAt", data.Clock.UtcNow.UtcDateTime }, { "updatedAt", data.Clock.UtcNow.UtcDateTime }, { "approvedProposalId", id + 10000 } });
        }
        data.Clock.UseSystemClock = true;
        using var keys = new IdentityRuntimeTests.RuntimeKeys(); var settings = IdentityRuntimeTests.Settings(keys);
        settings["Mongo:Database"] = data.Database.DatabaseNamespace.DatabaseName; settings["Release:Profile"] = "full";
        settings["Identity:TrustedProxies:0"] = "127.0.0.1"; settings["Logging:LogLevel:Default"] = "Warning";
        var configured = new ConfigurationBuilder().AddInMemoryCollection(settings).Build().GetSection(Auth0Options.SectionName).Get<Auth0Options>()!;
        using var host = IdentityRuntimeTests.Factory(settings).WithWebHostBuilder(web => web.UseEnvironment("Production")
            .ConfigureTestServices(services => { services.RemoveAll<IClock>(); services.AddSingleton<IClock>(data.Clock); }));
        host.UseKestrel(options => options.Listen(IPAddress.Loopback, 0)); host.StartServer();
        var apiAddress = Assert.Single(host.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses);
        var tokens = new Dictionary<string, string>();
        foreach (var (actor, label, name) in new[] { (admin, "admin", "Admin Akses"), (approver, "approver", "Penyetuju Akses"), (mover, "mover", "Rina Pindah"), (joiner, "joiner", "Budi Bergabung") })
        {
            var subject = "auth0|synthetic-people-browser-" + label; var now = data.Clock.UtcNow;
            await Rows(data, "identities").UpdateOneAsync(new BsonDocument("_id", actor.UserId),
                Builders<BsonDocument>.Update.Set("issuer", configured.Issuer).Set("subject", subject).Set("securityVersion", 1L));
            await Rows(data, "accountProfiles").InsertOneAsync(new BsonDocument { { "_id", actor.UserId }, { "schemaVersion", 1 }, { "version", 1L },
                { "displayName", name }, { "verifiedEmail", label + "@example.invalid" }, { "verifiedAt", now.UtcDateTime }, { "updatedAt", now.UtcDateTime } });
            var issued = await new MongoUnitOfWork(fixture.Client).ExecuteAsync((tx, ct) => host.Services.GetRequiredService<MongoIdentitySessionStore>().CreateAsync(tx,
                new(actor.UserId, 1, actor.GrantVersion, configured.Issuer, subject),
                new ProviderIdentityProof(configured.Issuer, subject, label + "@example.invalid", true, configured.ConnectionId, now, now, "otp", configured.AssurancePolicyVersion),
                "synthetic-people-browser-provider", ct));
            tokens[label] = issued.OpaqueToken;
        }
        using var rsa = RSA.Create(2048);
        var certificate = new CertificateRequest("CN=UnitToko private synthetic people rehearsal", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder(); san.AddDnsName("portal.unit-toko.co.id"); certificate.CertificateExtensions.Add(san.Build());
        using var leaf = certificate.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddMinutes(15));
        var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        var directory = Path.Combine(root, "tmp", "production", "access-people-browser-results", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var config = new { apiAddress, origin = "https://portal.unit-toko.co.id", pfx = Convert.ToBase64String(leaf.Export(X509ContentType.Pfx, password)),
            password, spki = Convert.ToBase64String(SHA256.HashData(rsa.ExportSubjectPublicKeyInfo())), playwright, directory, tokens,
            evidence = Environment.GetEnvironmentVariable("UNITTOKO_ACCESS_PEOPLE_EVIDENCE"), evidenceJ11 = Environment.GetEnvironmentVariable("UNITTOKO_ACCESS_PEOPLE_EVIDENCE_J11"),
            delegationSourceId = "7101", adminId = Id(admin.UserId), approverId = Id(approver.UserId), moverId = Id(mover.UserId), joinerId = Id(joiner.UserId) };
        var start = new ProcessStartInfo(node!) { WorkingDirectory = Path.Combine(root, "frontend"), UseShellExecute = false,
            CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add(Path.Combine(root, "frontend", "scripts", "verify-access-people-browser.mjs"));
        start.Environment["NODE_ENV"] = "production"; start.Environment["NEXT_PUBLIC_UNIT_TOKO_RELEASE"] = "full";
        start.Environment["NEXT_TELEMETRY_DISABLED"] = "1";
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Access people browser did not start");
        var stdout = process.StandardOutput.ReadToEndAsync(); var stderr = process.StandardError.ReadToEndAsync();
        await process.StandardInput.WriteAsync(JsonSerializer.Serialize(config)); process.StandardInput.Close();
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        try { await process.WaitForExitAsync(deadline.Token); }
        catch { if (!process.HasExited) { process.Kill(true); await process.WaitForExitAsync(); } throw; }
        finally { output.WriteLine("Synthetic browser artifacts: " + directory); }
        var log = await stdout + await stderr; await File.WriteAllTextAsync(Path.Combine(directory, "browser.log"), log); output.WriteLine(log);
        Assert.True(process.ExitCode == 0, log); Assert.Contains("REAL_ACCESS_PEOPLE_BROWSER_PASS", log);

        // The stored outcome matches what the screens showed: one move, old membership and grant ended, new ones active.
        var memberships = await Rows(data, "memberships").Find(new BsonDocument("userId", mover.UserId)).ToListAsync();
        Assert.Equal(new[] { ("suspended", 11L), ("suspended", 12L) }, memberships.Select(row => (row["status"].AsString, row["scope"]["branchId"].AsInt64)).OrderBy(row => row.Item2).ToArray());
        var grants = await Rows(data, "authorizationGrants").Find(new BsonDocument("userId", mover.UserId)).ToListAsync();
        Assert.Equal(new[] { ("revoked", 11L), ("active", 12L) }, grants.Select(row => (row["status"].AsString, row["scope"]["branchId"].AsInt64)).OrderBy(row => row.Item2).ToArray());
        Assert.Equal("active", (await Rows(data, "memberships").Find(new BsonDocument("userId", joiner.UserId)).SingleAsync())["status"].AsString);
        Assert.Single(await Rows(data, "authorizationHistory").Find(new BsonDocument("operation", "access.membership.moved")).ToListAsync());
    }

    private static string Id(long id) => id.ToString(CultureInfo.InvariantCulture);
    private static IMongoCollection<BsonDocument> Rows(StoreTestData data, string name) => data.Database.GetCollection<BsonDocument>(name);
    private static string Root()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "frontend", "package.json")) &&
                File.Exists(Path.Combine(directory.FullName, "backend", "UnitToko.slnx"))) return directory.FullName;
        throw new InvalidOperationException("Run from the authoritative checkout");
    }
}
