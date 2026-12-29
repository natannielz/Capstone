using MongoDB.Driver;
using UnitToko.Modules.Contracts;
using UnitToko.Modules.Identity.Contracts;
using UnitToko.Platform;
using UnitToko.Platform.Authorization;
using UnitToko.Platform.Identity;
using UnitToko.Platform.Mongo;

namespace UnitToko.Api.Identity;

/// <summary>Operator command <c>bootstrap-access-admins --owner-email &lt;a&gt; --approver-email &lt;b&gt;</c>: on a fresh database, creates the
/// first two access administrators' approved invitations (see <see cref="IdentityOnboardingService.BootstrapFirstAdministratorsAsync"/>)
/// with the same configuration the API reads, prints each person's invitation number and code once, and exits. Anything else is refused
/// with a non-zero exit and nothing written.</summary>
public static class FirstAdminBootstrapCommand
{
    public const string Name = "bootstrap-access-admins";

    public static async Task<int> RunAsync(IConfiguration configuration, IReadOnlyList<string> args, TextWriter output, TextWriter error,
        CancellationToken cancellationToken = default)
    {
        string? owner = null, approver = null;
        for (var index = 0; index < args.Count; index += 2)
        {
            var value = index + 1 < args.Count ? args[index + 1] : null;
            if (args[index] == "--owner-email" && owner is null) owner = value;
            else if (args[index] == "--approver-email" && approver is null) approver = value;
            else return Refuse(error, "Usage: " + Name + " --owner-email <owner> --approver-email <second person>");
        }
        if (owner is null || approver is null) return Refuse(error, "Usage: " + Name + " --owner-email <owner> --approver-email <second person>");
        var settings = configuration.GetSection(Auth0Options.SectionName).Get<Auth0Options>() ?? new();
        if (!settings.Enabled || new Auth0OptionsValidator().Validate(null, settings).Failed)
            return Refuse(error, "Auth0 sign-in must be enabled with valid Identity:Auth0 settings before the first administrators are invited.");
        try
        {
            var policy = new SessionPolicy(settings.Issuer, settings.ConnectionId, settings.AssurancePolicyVersion).Validate();
            using var keys = new IdentityKeyMaterial(configuration);
            var mongo = new MongoConnection(configuration["Mongo:Uri"] ?? "", configuration["Mongo:Database"] ?? "");
            var clock = new SystemClock(); var unit = new MongoUnitOfWork(mongo.Client);
            var service = new IdentityOnboardingService(mongo.Database, new AuthorizationStore(mongo.Database, unit, clock), new IdAllocator(mongo.Database),
                keys.Protector, policy, clock);
            var invitations = await service.BootstrapFirstAdministratorsAsync(unit, owner, approver, cancellationToken);
            // The only place the codes ever appear: hand each one over in person.
            foreach (var invitation in invitations)
                output.WriteLine(invitation.Email + "  nomor undangan " + invitation.InvitationId + "  kode undangan " + invitation.Code +
                    "  berlaku sampai " + invitation.ExpiresAt.UtcDateTime.ToString("yyyy-MM-dd HH:mm") + " UTC");
            return 0;
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or DomainValidationException or
            AuthorizationDeniedException or PersistenceConflictException or MongoException or TimeoutException)
        {
            return Refuse(error, exception.Message);
        }
    }

    private static int Refuse(TextWriter error, string message)
    {
        error.WriteLine("Refused: " + message);
        return 1;
    }
}
