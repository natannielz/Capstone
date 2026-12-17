using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Xunit.Abstractions;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using UnitToko.Api.Identity;
using UnitToko.Modules.Identity;
using UnitToko.Platform;
using UnitToko.Platform.Catalog;
using UnitToko.Platform.Mongo;
using UnitToko.Tests.Authorization;
using UnitToko.Tests.Inventory;
using UnitToko.Tests.Identity;

namespace UnitToko.Tests.Catalog;

/// <summary>Opt-in real browser/proxy/API/Mongo rehearsal of J13 steps 1 and 2. All accounts, keys and provider responses are synthetic.</summary>
[Collection("Mongo")]
public sealed class CatalogAuthoringBrowserTests(MongoFixture fixture, ITestOutputHelper testOutput)
{
    [LocalStockBrowserFact]
    public async Task Browser_edits_product_and_kemasan_then_accepts_valid_and_rejects_invalid_codes_per_kemasan()
    {
        var root = RepositoryRoot();
        var frontend = Path.Combine(root, "frontend");
        var node = Environment.GetEnvironmentVariable("UNITTOKO_BROWSER_NODE");
        var playwright = Environment.GetEnvironmentVariable("UNITTOKO_BROWSER_PLAYWRIGHT_PACKAGE");
        Assert.True(Path.IsPathFullyQualified(node ?? "") && File.Exists(node), "Set UNITTOKO_BROWSER_NODE to the local Node 24 executable.");
        Assert.True(Path.IsPathFullyQualified(playwright ?? "") && File.Exists(playwright), "Set UNITTOKO_BROWSER_PLAYWRIGHT_PACKAGE to the local installed Playwright package.json.");
        Assert.True(File.Exists(Path.Combine(frontend, ".next-full", "BUILD_ID")), "Build the production frontend before this opt-in rehearsal.");

        await using var data = await StoreTestData.CreateAsync(fixture);
        data.Clock.UtcNow = DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        using var keys = new IdentityRuntimeTests.RuntimeKeys();
        var settings = IdentityRuntimeTests.Settings(keys);
        settings["Release:Profile"] = "full";
        settings["Mongo:Database"] = data.Database.DatabaseNamespace.DatabaseName;
        settings["Identity:TrustedProxies:0"] = "127.0.0.1";
        settings["Logging:LogLevel:Default"] = "Warning";
        var configured = new ConfigurationBuilder().AddInMemoryCollection(settings).Build().GetSection(Auth0Options.SectionName).Get<Auth0Options>()!;
        var maker = await data.AddActorAsync(48001, CatalogAuthoringTestData.Shop, Permissions.CatalogManage);
        // The signed-in clerk is a separate actor: rewriting an identity row would invalidate the seeding actor.
        var clerk = await data.AddActorAsync(48004, CatalogAuthoringTestData.Shop, Permissions.CatalogManage);
        await data.Database.GetCollection<BsonDocument>("identities").UpdateOneAsync(new BsonDocument("_id", clerk.UserId),
            Builders<BsonDocument>.Update.Set("issuer", configured.Issuer).Set("subject", "auth0|fixture-user").Set("securityVersion", 1L));
        var catalog = new CatalogAuthoringService(data.Database, new(fixture.Client), new(data.Database), data.Clock);
        var category = await catalog.SaveCategoryAsync(maker, new(CatalogAuthoringTestData.Shop, null, 0, "BROWSER", "Browser fixtures"), CatalogAuthoringTestData.Metadata("authoring-category"));
        await catalog.CreateFamilyAsync(maker, new(CatalogAuthoringTestData.Shop, category.Id, "Pensil authoring", "Deskripsi awal", []), CatalogAuthoringTestData.Metadata("authoring-family"));
        using var provider = new ProviderHandlerTests.FakeProvider(configured, new SystemClock());
        using var factory = IdentityRuntimeTests.Factory(settings).WithWebHostBuilder(web => web.UseEnvironment("Production").ConfigureTestServices(services =>
        {
            services.Configure<OpenIdConnectOptions>(Auth0Options.Scheme, options => options.Backchannel = new HttpClient(provider, disposeHandler: false));
            services.AddSingleton<IStartupFilter>(new CatalogIdentifierBrowserTests.ObserveProviderChallenge(provider, configured.Issuer));
        }));
        factory.UseKestrel(options => options.Listen(IPAddress.Loopback, 0));
        factory.StartServer();
        var apiAddress = Assert.Single(factory.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses);

        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=UnitToko browser rehearsal", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName(new Uri(configured.PublicOrigin).Host); names.AddDnsName(new Uri(configured.Issuer).Host);
        request.CertificateExtensions.Add(names.Build());
        using var tls = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddHours(1));
        var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        var input = new
        {
            apiAddress, origin = configured.PublicOrigin, issuer = configured.Issuer,
            pfx = Convert.ToBase64String(tls.Export(X509ContentType.Pfx, password)), password,
            playwrightPackage = playwright, actorId = clerk.UserId.ToString()
        };
        var start = new ProcessStartInfo(node!)
        {
            WorkingDirectory = frontend, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        start.ArgumentList.Add(Path.Combine(frontend, "scripts", "verify-catalog-authoring-browser.mjs"));
        start.Environment["NODE_ENV"] = "production";
        start.Environment["NEXT_TELEMETRY_DISABLED"] = "1"; start.Environment["NEXT_PUBLIC_UNIT_TOKO_RELEASE"] = "full";
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start browser rehearsal.");
        try
        {
            var output = process.StandardOutput.ReadToEndAsync();
            var errors = process.StandardError.ReadToEndAsync();
            // Temporary fixture credentials travel over the private child-process pipe, never command arguments or an artifact.
            await process.StandardInput.WriteAsync(JsonSerializer.Serialize(input)); process.StandardInput.Close();
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(4));
            testOutput.WriteLine(await output);
            testOutput.WriteLine(await errors);
            Assert.True(process.ExitCode == 0, $"Browser rehearsal failed: {await output}; {await errors}");
            Assert.Contains("REAL_CATALOG_AUTHORING_BROWSER_PASS", await output);
        }
        finally
        {
            if (!process.HasExited) { process.Kill(entireProcessTree: true); await process.WaitForExitAsync(); }
        }

        // Step 1: the browser edits changed the product, its kemasan and the base-unit content in Mongo.
        var db = data.Database;
        var family = await db.GetCollection<BsonDocument>("productFamilies").Find(new BsonDocument()).SingleAsync();
        Assert.Equal("Deskripsi diperbarui di browser", family["description"].AsString);
        var skus = await db.GetCollection<BsonDocument>("skus").Find(new BsonDocument()).ToListAsync();
        Assert.Equal(3, skus.Count);
        var definitions = db.GetCollection<BsonDocument>("variantDefinitions");
        async Task<BsonDocument> Definition(BsonDocument sku) => await definitions.Find(new BsonDocument("_id", sku["currentDefinitionId"])).SingleAsync();
        var first = Assert.Single(skus, row => row["sku"] == "AUTH-12"); var second = Assert.Single(skus, row => row["sku"] == "AUTH-24");
        var replacement = Assert.Single(skus, row => row["sku"] == "AUTH-20");
        var firstDefinition = await Definition(first);
        Assert.Equal("Dus besar", firstDefinition["packageLabel"].AsString); Assert.Equal(12, firstDefinition["baseUnitsPerPackage"].AsInt32);
        Assert.Equal(2, firstDefinition["minimumOrderPackages"].AsInt32); Assert.Equal(2, firstDefinition["orderIncrementPackages"].AsInt32);
        Assert.Equal(24, (await Definition(second))["baseUnitsPerPackage"].AsInt32);
        Assert.Equal(20, (await Definition(replacement))["baseUnitsPerPackage"].AsInt32);
        Assert.Equal(second["_id"], replacement["predecessorSkuId"]);

        // Step 2: each kemasan holds exactly its own accepted GTIN; the check-digit and duplicate attempts left nothing behind.
        var gtins = await db.GetCollection<BsonDocument>(CatalogIdentifierRecords.Collection).Find(new BsonDocument("kind", "gtin")).ToListAsync();
        Assert.Equal(2, gtins.Count);
        Assert.Equal("04006381333931", Assert.Single(gtins, row => row["skuId"] == first["_id"])["canonicalValue"].AsString);
        Assert.Equal("00000096385074", Assert.Single(gtins, row => row["skuId"] == second["_id"])["canonicalValue"].AsString);
        Assert.Equal(2L, await db.GetCollection<BsonDocument>("auditEvents").CountDocumentsAsync(new BsonDocument("operation", "catalog.identifier.assign")));
    }

    private static string RepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "frontend", "package.json")) &&
                File.Exists(Path.Combine(directory.FullName, "backend", "tests", "UnitToko.Tests", "UnitToko.Tests.csproj"))) return directory.FullName;
        throw new InvalidOperationException("Browser rehearsal must run from the repository checkout.");
    }
}
