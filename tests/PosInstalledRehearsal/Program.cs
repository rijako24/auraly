using System.Text.Json;
using Auraly.BuildingBlocks.Infrastructure.Identifiers;
using Auraly.Contracts.Authorization;
using Auraly.Contracts.Catalog;
using Auraly.Contracts.Organization;
using Auraly.Pos.Edge.Host;
using Auraly.Pos.Edge.Infrastructure;

if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true" ||
    Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") != "github-hosted" ||
    args.Length != 1)
    throw new InvalidOperationException("Run only on the disposable GitHub Windows runner.");

var root = Path.Combine(
    Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Auraly", "PosEdge");
var database = Path.Combine(root, "auraly-pos.db");
var keys = Path.Combine(root, "keys");
var enrollment = Path.Combine(root, "enrollment.protected");
if (File.Exists(enrollment) || !File.Exists(Path.Combine(root, "environment.txt")))
    throw new InvalidOperationException("Expected a fresh installation with a bound environment.");

var now = DateTimeOffset.UtcNow;
var center = Guid.NewGuid();
var user = Guid.NewGuid();
var device = Guid.NewGuid();
await PosStorageBootstrap.InitializeAsync(database);
var connection = $"Data Source={database}";
var catalog = new PosCatalogStore(connection);
await catalog.InitializeAsync();
var product = new PosCatalogItem(Guid.NewGuid(), "QA-1", "QA", "Producto QA", "EA", "VAT19",
    19m, 100m, "COP", true, null, ["770123"], []);
var bootstrap = Guid.NewGuid();
await catalog.BeginBootstrapAsync(new CatalogSyncSessionResponse(bootstrap, 0, 1, now.AddHours(1)));
await catalog.ApplyBootstrapPageAsync(new(bootstrap, 0, null, false,
    CatalogBootstrapIntegrity.Compute([product]), [product]));
await catalog.PromoteBootstrapAsync();

var identities = new PosLocalIdentityStore(connection, keys, new Uuid7AuralyIdGenerator(TimeProvider.System),
    TimeProvider.System);
await identities.InitializeAsync();
await identities.ApplySnapshotAsync(new PosOfflineIdentitySnapshot("qa", now, now.AddDays(1),
    [new(user, "cashier", "Cajero QA", ["sales.create"], PosOfflinePasswordHasher.Hash("Qa-Local-Cashier-42", now))]));
new PosEdgeEnrollmentStore(enrollment, keys, database).Save(new PosEnrollmentPackage(
    device, "qa-fake-device", Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "Caja QA", "VEN", "Bodega", true,
    user, "Cajero QA", new(Guid.NewGuid(), "SalesInvoice", "VTA", "07", 8, 1, 100), null,
    new(Guid.NewGuid(), "SalesReceipt", "CVI", "07", 8, 1, 100), null, now,
    ReusesDevice: false, InitialWorkSessions: [], CostCenterId: center, CostCenterName: "PRINCIPAL"));
await File.WriteAllTextAsync(args[0], JsonSerializer.Serialize(new { device, center }));
