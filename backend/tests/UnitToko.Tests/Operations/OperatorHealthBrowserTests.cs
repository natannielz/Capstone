using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MongoDB.Bson;
using UnitToko.Api.Identity;
using UnitToko.Modules.Identity;
using UnitToko.Modules.Organizations;
using UnitToko.Platform;
using UnitToko.Platform.Identity;
using UnitToko.Tests.Catalog;
using UnitToko.Tests.Identity;
using UnitToko.Tests.Inventory;
using Xunit.Abstractions;

namespace UnitToko.Tests.Operations;

// J15: the operator health page through the real API and real probes shows a mix of working (sign-in provider over a stub
// back channel, session keys), failing (a missing evidence root, a scanner port nobody listens on), not configured (video,
// OCR) and unknown (an idle worker) dependencies, and refuses an account without technical.configure.
[Collection("Mongo")]
public sealed class OperatorHealthBrowserTests(MongoFixture fixture, ITestOutputHelper output)
{
    [LocalStockBrowserFact]
    public async Task Browser_health_page_shows_every_dependency_state_and_refuses_without_permission()
    {
        var root = Root(); var node = Environment.GetEnvironmentVariable("UNITTOKO_BROWSER_NODE");
        var playwright = Environment.GetEnvironmentVariable("UNITTOKO_BROWSER_PLAYWRIGHT_PACKAGE");
        Assert.True(Path.IsPathFullyQualified(node ?? "") && File.Exists(node)); Assert.True(Path.IsPathFullyQualified(playwright ?? "") && File.Exists(playwright));
        Assert.True(File.Exists(Path.Combine(root, "frontend", ".next-full", "BUILD_ID")));
        await using var catalog = await CatalogAuthoringTestData.CreateAsync(fixture);
        var operatorActor = await catalog.ActorAsync(7950, new(GrantScopeKind.System), Permissions.TechnicalConfigure);
        var denied = catalog.Maker;
        foreach (var actor in new[] { operatorActor, denied }) await catalog.Database.GetCollection<BsonDocument>("accountProfiles").InsertOneAsync(new BsonDocument {
            { "_id", actor.UserId }, { "schemaVersion", 1 }, { "version", 1L }, { "displayName", "Petugas teknis sintetis" },
            { "verifiedEmail", "health-" + actor.UserId + "@example.invalid" }, { "verifiedAt", catalog.Clock.UtcNow.UtcDateTime }, { "updatedAt", catalog.Clock.UtcNow.UtcDateTime } });
        var closed = new TcpListener(IPAddress.Loopback, 0); closed.Start(); var port = ((IPEndPoint)closed.LocalEndpoint).Port; closed.Stop();
        const string missingRoot = "unit-toko-health-missing-root";
        using var keys = new IdentityRuntimeTests.RuntimeKeys(); var settings = IdentityRuntimeTests.Settings(keys);
        settings["Mongo:Database"] = catalog.Database.DatabaseNamespace.DatabaseName; settings["Identity:TrustedProxies:0"] = "127.0.0.1";
        settings["Logging:LogLevel:Default"] = "Warning";
        settings["Evidence:PrivateWindows:Root"] = Path.Combine(Path.GetTempPath(), missingRoot + "-" + Guid.NewGuid().ToString("N"));
        settings["Evidence:PrivateWindows:StoreId"] = "healthprobe";
        foreach (var (key, value) in new Dictionary<string, string> { ["Port"] = port.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["EngineVersion"] = "1.4.3", ["MinimumSignatureVersion"] = "1", ["MaximumSignatureAge"] = "1.00:00:00", ["MaximumBytes"] = "1048576", ["Timeout"] = "00:00:02" })
            settings["Evidence:Validation:Scanner:" + key] = value;
        using var factory = IdentityRuntimeTests.Factory(settings).WithWebHostBuilder(web => web.UseEnvironment("Production").ConfigureTestServices(services => {
            services.RemoveAll<IClock>(); services.AddSingleton<IClock>(catalog.Clock);
            services.RemoveAll<MongoIdentitySessionStore>(); services.AddSingleton(catalog.Sessions);
            services.Configure<OpenIdConnectOptions>(Auth0Options.Scheme, options => options.Backchannel = new HttpClient(new DiscoveryStub()));
        }));
        factory.UseKestrel(options => options.Listen(IPAddress.Loopback, 0)); factory.StartServer();
        var apiAddress = Assert.Single(factory.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses);
        const string origin = "https://portal.unit-toko.co.id";
        using var rsa = RSA.Create(2048); var certificate = new CertificateRequest("CN=UnitToko health rehearsal", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder(); names.AddDnsName(new Uri(origin).Host); certificate.CertificateExtensions.Add(names.Build());
        using var tls = certificate.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddHours(1));
        var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        var evidence = Path.Combine(root, "tmp", "evidence", "J15"); Directory.CreateDirectory(evidence);
        var input = new { operatorHealth = true, evidenceDirectory = evidence, apiAddress, origin, pfx = Convert.ToBase64String(tls.Export(X509ContentType.Pfx, password)), password,
            playwrightPackage = playwright, financeToken = catalog.Issued[operatorActor.UserId].OpaqueToken, operatorId = operatorActor.UserId.ToString(),
            deniedToken = catalog.Issued[denied.UserId].OpaqueToken, deniedId = denied.UserId.ToString(),
            expectedStates = new Dictionary<string, string> {
                ["Penyedia masuk"] = "Berjalan", ["Kunci sesi"] = "Berjalan",
                ["Penyimpanan foto dan dokumen"] = "Gagal", ["Pemindai virus"] = "Gagal",
                ["Penyimpanan video"] = "Belum diatur", ["Mesin OCR"] = "Belum diatur", ["Proses worker"] = "Tidak diketahui" },
            forbidden = new[] { missingRoot, "healthprobe", "1.4.3", "Exception", "mongodb://", settings["Identity:Keys:Directory"]!,
                settings["Identity:Keys:CertificatePassword"]!, "login.unit-toko.co.id" } };

        var directory = Path.Combine(root, "tmp", "production", "invoice-browser-results"); Directory.CreateDirectory(directory);
        var logPath = Path.Combine(directory, "operator-health-" + Guid.NewGuid().ToString("N") + "-native-child.log"); var lines = new StringBuilder();
        var start = new ProcessStartInfo(node!, "scripts/verify-invoice-browser.mjs") { WorkingDirectory = Path.Combine(root, "frontend"),
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        start.Environment["NEXT_PUBLIC_UNIT_TOKO_RELEASE"] = "full";
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Health browser child did not start");
        async Task ReadAsync(StreamReader stream) { while (await stream.ReadLineAsync() is { } line) { lock (lines) { lines.AppendLine(line); File.AppendAllText(logPath, line + Environment.NewLine); } } }
        var stdout = ReadAsync(process.StandardOutput); var stderr = ReadAsync(process.StandardError);
        try {
            await process.StandardInput.WriteAsync(JsonSerializer.Serialize(input)); process.StandardInput.Close();
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(6)); await Task.WhenAll(stdout, stderr);
            output.WriteLine(lines.ToString()); Assert.True(process.ExitCode == 0, lines.ToString()); Assert.Contains("REAL_OPERATOR_HEALTH_BROWSER_PASS", lines.ToString());
        } finally { if (!process.HasExited) { process.Kill(true); await process.WaitForExitAsync(); } await Task.WhenAll(stdout, stderr); output.WriteLine("Browser log: " + logPath); }
    }

    // The provider's discovery document only; the probe needs a 2xx answer and reads nothing else.
    private sealed class DiscoveryStub : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(request.RequestUri?.AbsolutePath == "/.well-known/openid-configuration" ? HttpStatusCode.OK : HttpStatusCode.NotFound)
                { Content = new StringContent("{}", Encoding.UTF8, "application/json") });
    }

    private static string Root() {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "frontend", "package.json")) && File.Exists(Path.Combine(directory.FullName, "backend", "UnitToko.slnx"))) return directory.FullName;
        throw new InvalidOperationException("Run from the authoritative checkout");
    }
}
