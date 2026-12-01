using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Auraly.Foundation.Tests;

public sealed class ArchitectureTests
{
    [Fact]
    public void Modules_do_not_reference_other_modules_domain_or_infrastructure()
    {
        var repositoryRoot = FindRepositoryRoot();
        var projects = Directory.GetFiles(
            Path.Combine(repositoryRoot, "src", "Modules"),
            "*.csproj",
            SearchOption.AllDirectories);
        var violations = new List<string>();

        foreach (var project in projects)
        {
            var projectName = Path.GetFileNameWithoutExtension(project);
            var ownModule = projectName.Split('.').Last();
            var references = XDocument.Load(project)
                .Descendants("ProjectReference")
                .Select(element => element.Attribute("Include")?.Value)
                .Where(value => value is not null)
                .Select(value => Path.GetFileNameWithoutExtension(value!));

            foreach (var reference in references)
            {
                if (!reference.StartsWith("Auraly.Domain.", StringComparison.Ordinal) &&
                    !reference.StartsWith("Auraly.Infrastructure.", StringComparison.Ordinal))
                {
                    continue;
                }

                var referencedModule = reference.Split('.').Last();
                if (!string.Equals(ownModule, referencedModule, StringComparison.Ordinal))
                {
                    violations.Add($"{projectName} -> {reference}");
                }
            }
        }

        Assert.True(
            violations.Count == 0,
            $"Forbidden module references:{Environment.NewLine}{string.Join(Environment.NewLine, violations)}");
    }

    [Fact]
    public void Domain_projects_do_not_reference_application_or_infrastructure()
    {
        var repositoryRoot = FindRepositoryRoot();
        var projects = Directory.GetFiles(
            Path.Combine(repositoryRoot, "src"),
            "Auraly.Domain.*.csproj",
            SearchOption.AllDirectories);
        var violations = new List<string>();

        foreach (var project in projects)
        {
            var references = XDocument.Load(project)
                .Descendants("ProjectReference")
                .Select(element => element.Attribute("Include")?.Value ?? string.Empty)
                .Where(value =>
                    value.Contains("Application", StringComparison.Ordinal) ||
                    value.Contains("Infrastructure", StringComparison.Ordinal));

            violations.AddRange(references.Select(reference =>
                $"{Path.GetFileNameWithoutExtension(project)} -> {reference}"));
        }

        Assert.True(
            violations.Count == 0,
            $"Domain dependency violations:{Environment.NewLine}{string.Join(Environment.NewLine, violations)}");
    }

    [Fact]
    public void New_foundation_has_only_canonical_auraly_names()
    {
        var repositoryRoot = FindRepositoryRoot();
        var roots = new[]
        {
            Path.Combine(repositoryRoot, "src", "BuildingBlocks"),
            Path.Combine(repositoryRoot, "src", "Fiscal"),
            Path.Combine(repositoryRoot, "src", "Modules"),
            Path.Combine(repositoryRoot, "tests", "Auraly.Foundation.Tests")
        };
        var forbidden = new[]
        {
            string.Concat("Talk", "io"),
            string.Concat("Mi", "mos"),
            string.Concat("Xi", "on"),
            string.Concat("Pedidos", "OK")
        };
        var violations = new List<string>();

        foreach (var root in roots)
        {
            foreach (var file in Directory.GetFiles(root, "*", SearchOption.AllDirectories)
                         .Where(file => file.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) ||
                                        file.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)))
            {
                var relativePath = Path.GetRelativePath(repositoryRoot, file);
                var text = File.ReadAllText(file);
                foreach (var token in forbidden)
                {
                    if (relativePath.Contains(token, StringComparison.OrdinalIgnoreCase) ||
                        text.Contains(token, StringComparison.OrdinalIgnoreCase))
                    {
                        violations.Add($"{relativePath}: {token}");
                    }
                }
            }
        }

        Assert.True(
            violations.Count == 0,
            $"Legacy names found:{Environment.NewLine}{string.Join(Environment.NewLine, violations)}");
    }

    [Fact]
    public void Commerce_has_no_redundant_organization_location_level()
    {
        var root = FindRepositoryRoot();
        var scopes = new[]
        {
            Path.Combine(root, "src"),
            Path.Combine(root, "database", "Auraly.Database"),
            Path.Combine(root, "admin", "src")
        };
        var forbidden = new[]
        {
            string.Concat("Business", "Locations"),
            string.Concat("Location", "Id"),
            string.Concat("location", "Id")
        };
        var violations = scopes
            .Where(Directory.Exists)
            .SelectMany(scope => Directory.GetFiles(scope, "*", SearchOption.AllDirectories))
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"))
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}"))
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}.next{Path.DirectorySeparatorChar}"))
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}Scripts{Path.DirectorySeparatorChar}Migrations{Path.DirectorySeparatorChar}"))
            .Where(path => path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)
                || path.EndsWith(".sql", StringComparison.OrdinalIgnoreCase)
                || path.EndsWith(".sqlproj", StringComparison.OrdinalIgnoreCase)
                || path.EndsWith(".ts", StringComparison.OrdinalIgnoreCase)
                || path.EndsWith(".tsx", StringComparison.OrdinalIgnoreCase))
            .SelectMany(path => forbidden
                .Where(token => File.ReadAllText(path).Contains(token, StringComparison.Ordinal))
                .Select(token => $"{Path.GetRelativePath(root, path)}: {token}"))
            .ToArray();

        Assert.True(
            violations.Length == 0,
            $"Redundant organization location references:{Environment.NewLine}{string.Join(Environment.NewLine, violations)}");
    }

    [Fact]
    public void Admin_uses_the_Auraly_select_component_instead_of_native_selects()
    {
        var root = FindRepositoryRoot();
        var admin = Path.Combine(root, "admin", "src");
        var violations = Directory.GetFiles(admin, "*.tsx", SearchOption.AllDirectories)
            // JSX host elements are lowercase. Keep the check case-sensitive so the
            // shared <Select> component itself is not mistaken for a native element.
            .Where(path => File.ReadAllText(path).Contains("<select", StringComparison.Ordinal))
            .Select(path => Path.GetRelativePath(root, path))
            .ToArray();

        Assert.True(violations.Length == 0,
            $"Native selects bypass the Auraly overlay policy:{Environment.NewLine}{string.Join(Environment.NewLine, violations)}");
    }

    [Fact]
    public void Database_schema_does_not_use_triggers()
    {
        var repositoryRoot = FindRepositoryRoot();
        var databaseRoot = Path.Combine(repositoryRoot, "database", "Auraly.Database");
        var triggerDefinition = new Regex(@"\b(?:CREATE|ALTER)\s+TRIGGER\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        var violations = Directory.GetFiles(databaseRoot, "*.sql", SearchOption.AllDirectories)
            .Where(path => triggerDefinition.IsMatch(File.ReadAllText(path)))
            .Select(path => Path.GetRelativePath(repositoryRoot, path))
            .Order(StringComparer.Ordinal)
            .ToArray();

        Assert.True(violations.Length == 0,
            $"Los triggers de base de datos están prohibidos; usa servicios transaccionales y auditoría explícita:{Environment.NewLine}{string.Join(Environment.NewLine, violations)}");
    }

    [Fact]
    public void Product_master_does_not_duplicate_the_canonical_price()
    {
        var repositoryRoot = FindRepositoryRoot();
        var productsSchema = File.ReadAllText(Path.Combine(
            repositoryRoot, "database", "Auraly.Database", "Tables", "Products.sql"));
        var catalogWriter = File.ReadAllText(Path.Combine(
            repositoryRoot, "src", "Infrastructure", "Auraly.Infrastructure.Persistence", "SqlCatalogStore.cs"));
        var postDeployment = File.ReadAllText(Path.Combine(
            repositoryRoot, "database", "Auraly.Database", "Scripts", "PostDeployment.sql"));
        var releasePublisher = File.ReadAllText(Path.Combine(
            repositoryRoot, "infrastructure", "azure", "Publish-AuralyReleasePipeline.ps1"));

        Assert.DoesNotContain("[UnitPrice]", productsSchema, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("@InitialPrice", catalogWriter, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("20260828_RemoveProductsUnitPrice.sql", releasePublisher, StringComparison.Ordinal);
        Assert.DoesNotContain("MigrateProductsToCanonicalPrices", postDeployment, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Database_postdeployment_batches_do_not_redeclare_variables()
    {
        var repositoryRoot = FindRepositoryRoot();
        var postDeploymentPath = Path.Combine(
            repositoryRoot,
            "database",
            "Auraly.Database",
            "Scripts",
            "PostDeployment.sql");
        var scriptsRoot = Path.GetDirectoryName(postDeploymentPath)!;
        var includeDirective = new Regex(
            @"^\s*:r\s+(.+?)\s*$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        var batchSeparator = new Regex(
            @"^\s*GO\s*(?:--.*)?$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        var declaration = new Regex(
            @"\bDECLARE\s+(@[A-Za-z_][A-Za-z0-9_]*)",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        var expandedLines = File.ReadLines(postDeploymentPath).SelectMany(line =>
        {
            var include = includeDirective.Match(line);
            if (!include.Success)
                return new[] { line };

            var relativePath = include.Groups[1].Value.Trim()
                .Replace(@".\", string.Empty, StringComparison.Ordinal);
            return File.ReadLines(Path.Combine(scriptsRoot, relativePath));
        });
        var declarations = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var violations = new List<string>();
        var batchNumber = 1;

        foreach (var line in expandedLines)
        {
            if (batchSeparator.IsMatch(line))
            {
                declarations.Clear();
                batchNumber++;
                continue;
            }

            foreach (Match match in declaration.Matches(line))
            {
                var variable = match.Groups[1].Value;
                if (declarations.TryGetValue(variable, out var previousDeclaration))
                {
                    violations.Add(
                        $"Batch {batchNumber}: {variable} is declared by both '{previousDeclaration}' and '{line.Trim()}'.");
                    continue;
                }

                declarations[variable] = line.Trim();
            }
        }

        Assert.True(
            violations.Count == 0,
            $"Post-deployment SQL variables must be isolated with GO:{Environment.NewLine}{string.Join(Environment.NewLine, violations)}");
    }

    [Fact]
    public void Azure_topology_provisions_distinct_operational_accounting_and_fiscal_queues()
    {
        var root = FindRepositoryRoot();
        var bicep = File.ReadAllText(Path.Combine(root, "infrastructure", "azure", "main.bicep"));
        var readiness = File.ReadAllText(Path.Combine(root, "infrastructure", "azure", "Test-AuralyDeploymentReadiness.ps1"));
        var queues = new[]
        {
            (Name: "auraly-document-processing", Setting: "Auraly__DocumentProcessing__ServiceBus__QueueName"),
            (Name: "auraly-accounting-processing", Setting: "Auraly__Accounting__ServiceBus__QueueName"),
            (Name: "auraly-fiscal-processing", Setting: "Auraly__Fiscal__ServiceBus__QueueName")
        };

        foreach (var queue in queues)
        {
            Assert.Contains(queue.Name, bicep, StringComparison.Ordinal);
            Assert.Contains(queue.Setting, bicep, StringComparison.Ordinal);
            Assert.Contains(queue.Name, readiness, StringComparison.Ordinal);
            Assert.Contains(queue.Setting, readiness, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Accounting_only_consumes_persisted_withholding_snapshots()
    {
        var repositoryRoot = FindRepositoryRoot();
        var accountingRoot = Path.Combine(repositoryRoot, "src", "Modules", "Accounting");
        var source = string.Join(
            Environment.NewLine,
            Directory.GetFiles(accountingRoot, "*.cs", SearchOption.AllDirectories)
                .Where(path => !path.Contains(
                    $"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}",
                    StringComparison.OrdinalIgnoreCase))
                .Select(File.ReadAllText));

        Assert.Contains("DocumentWithholdingSnapshots", source, StringComparison.Ordinal);
        Assert.Contains("DocumentWithholdingLines", source, StringComparison.Ordinal);
        Assert.DoesNotContain("WithholdingEngine", source, StringComparison.Ordinal);
        Assert.DoesNotContain("WithholdingService", source, StringComparison.Ordinal);
        Assert.DoesNotContain("CalculateWithholding", source, StringComparison.Ordinal);
    }

    [Fact]
    public void Purchase_and_pos_surfaces_keep_withholding_and_net_amount_visible()
    {
        var repositoryRoot = FindRepositoryRoot();
        var goodsReceipt = File.ReadAllText(Path.Combine(
            repositoryRoot, "admin", "src", "app", "(dashboard)", "dashboard",
            "purchasing", "goods-receipts", "page.tsx"));
        var pos = File.ReadAllText(Path.Combine(
            repositoryRoot, "admin", "src", "app", "(pos)", "pos", "page.tsx"));
        var payment = File.ReadAllText(Path.Combine(
            repositoryRoot, "admin", "src", "app", "(pos)", "pos", "pos-payment-dialog.tsx"));
        var escReceipt = File.ReadAllText(Path.Combine(
            repositoryRoot, "src", "Pos", "Auraly.Pos.Edge.Infrastructure",
            "EscPosReceiptPrinter.cs"));

        Assert.Contains("Total retenciones", goodsReceipt, StringComparison.Ordinal);
        Assert.Contains("Cuentas por pagar netas", goodsReceipt, StringComparison.Ordinal);
        Assert.Contains("Neto por pagar", goodsReceipt, StringComparison.Ordinal);
        Assert.Contains("TotalRow label=\"Retenciones\"", pos, StringComparison.Ordinal);
        Assert.Contains("Neto por cobrar", pos, StringComparison.Ordinal);
        Assert.Contains("PaymentMetric label=\"Retenciones\"", payment, StringComparison.Ordinal);
        Assert.Contains("Total retenciones", escReceipt, StringComparison.Ordinal);
    }

    [Fact]
    public void Inventory_confirmations_share_the_time_bounded_document_queue_publisher()
    {
        var repositoryRoot = FindRepositoryRoot();
        var inventoryService = File.ReadAllText(Path.Combine(
            repositoryRoot, "src", "Modules", "Inventory",
            "Auraly.Application.Inventory", "InventoryOperationService.cs"));
        var serviceBusPublisher = File.ReadAllText(Path.Combine(
            repositoryRoot, "src", "Infrastructure", "Auraly.Platform.Infrastructure", "Processing",
            "ServiceBusDocumentProcessingPublisher.cs"));

        Assert.Contains("IDocumentProcessingSignalPublisher signals", inventoryService, StringComparison.Ordinal);
        Assert.Contains("ConfirmCountAsync", inventoryService, StringComparison.Ordinal);
        Assert.Contains("ConfirmAdjustmentAsync", inventoryService, StringComparison.Ordinal);
        Assert.Contains("DispatchTransferAsync", inventoryService, StringComparison.Ordinal);
        Assert.Contains("ReceiveTransferAsync", inventoryService, StringComparison.Ordinal);
        Assert.Contains("ConfirmDamageAsync", inventoryService, StringComparison.Ordinal);
        Assert.Contains("ConfirmConversionAsync", inventoryService, StringComparison.Ordinal);
        Assert.Contains("TimeSpan.FromSeconds(2)", serviceBusPublisher, StringComparison.Ordinal);
        Assert.DoesNotContain("Channel<", serviceBusPublisher, StringComparison.Ordinal);
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Directory.Build.props")))
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate the Auraly repository root.");
    }
}
