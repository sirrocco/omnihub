using System.Text.RegularExpressions;
using Xunit;

namespace OmniHub.ArchTests;

public sealed partial class SqlTableOwnershipTests
{
    private static readonly IReadOnlyDictionary<string, string[]> OwnedTablesByModule =
        new Dictionary<string, string[]>(StringComparer.Ordinal)
        {
            ["Automation"] =
            [
                "automation_custom_statuses",
                "automation_rules",
                "automation_execution_log",
            ],
            ["Catalog"] =
            [
                "catalog_skus",
                "catalog_bundle_components",
                "catalog_channel_listings",
            ],
            ["ControlPlane"] = ["control_plane."],
            ["Integrations"] =
            [
                "channel_accounts",
                "integration_sync_jobs",
            ],
            ["Inventory"] =
            [
                "inventory_balances",
                "inventory_reservations",
                "inventory_cost_layers",
                "inventory_ledger",
            ],
            ["Invoicing"] =
            [
                "invoicing_counters",
                "invoicing_invoices",
            ],
            ["Orders"] =
            [
                "orders.",
                "order_lines",
                "order_resolved_lines",
            ],
            ["Shipping"] =
            [
                "shipments",
                "shipment_parcels",
            ],
        };

    [Fact]
    public void Modules_Must_Not_Reference_Sql_Tables_Owned_By_Other_Modules()
    {
        var repoRoot = FindRepoRoot();
        var modulesRoot = Path.Combine(repoRoot, "src", "Modules");
        Assert.True(Directory.Exists(modulesRoot), $"Expected modules directory at {modulesRoot}");

        var violations = new List<string>();

        foreach (var moduleDir in Directory.EnumerateDirectories(modulesRoot))
        {
            var moduleName = Path.GetFileName(moduleDir);
            var sourceFiles = Directory.EnumerateFiles(moduleDir, "*.*", SearchOption.AllDirectories)
                .Where(path =>
                    (path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) ||
                     path.EndsWith(".sql", StringComparison.OrdinalIgnoreCase)) &&
                    !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal) &&
                    !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal));

            foreach (var file in sourceFiles)
            {
                var content = File.ReadAllText(file);

                foreach (var (ownerModule, ownedTokens) in OwnedTablesByModule)
                {
                    if (string.Equals(ownerModule, moduleName, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    foreach (var token in ownedTokens)
                    {
                        var pattern = token.EndsWith('.')
                            ? $@"(?<!OmniHub\.)\b{Regex.Escape(token)}"
                            : $@"\b{Regex.Escape(token)}\b";

                        if (Regex.IsMatch(content, pattern, RegexOptions.IgnoreCase))
                        {
                            var relativePath = Path.GetRelativePath(repoRoot, file);
                            violations.Add($"{relativePath} (module '{moduleName}') references '{token}' owned by '{ownerModule}'");
                        }
                    }
                }
            }
        }

        Assert.True(violations.Count == 0, "Cross-module SQL table ownership violations detected:\n" + string.Join('\n', violations));
    }

    [Fact]
    public void Host_Projects_Must_Not_Contain_Sql_Migrations()
    {
        var repoRoot = FindRepoRoot();
        var hostRoot = Path.Combine(repoRoot, "src", "Host");
        Assert.True(Directory.Exists(hostRoot), $"Expected host directory at {hostRoot}");

        var sqlFiles = Directory.EnumerateFiles(hostRoot, "*.sql", SearchOption.AllDirectories)
            .Where(path =>
                !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal) &&
                !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Select(path => Path.GetRelativePath(repoRoot, path))
            .ToArray();

        Assert.True(
            sqlFiles.Length == 0,
            "Host projects must not own SQL migrations (promote to a *.Module under src/Modules/):\n" + string.Join('\n', sqlFiles));
    }

    [Fact]
    public void Every_DataPlane_Table_Must_Include_Direct_TenantId_Column()
    {
        var repoRoot = FindRepoRoot();
        var modulesRoot = Path.Combine(repoRoot, "src", "Modules");
        Assert.True(Directory.Exists(modulesRoot), $"Expected modules directory at {modulesRoot}");

        var violations = new List<string>();

        foreach (var moduleDir in Directory.EnumerateDirectories(modulesRoot))
        {
            var moduleName = Path.GetFileName(moduleDir);
            if (string.Equals(moduleName, "ControlPlane", StringComparison.Ordinal))
            {
                continue;
            }

            var sqlFiles = Directory.EnumerateFiles(moduleDir, "*.sql", SearchOption.AllDirectories)
                .Where(path =>
                    !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal) &&
                    !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal));

            foreach (var file in sqlFiles)
            {
                var content = File.ReadAllText(file);
                foreach (Match match in CreateTablePattern().Matches(content))
                {
                    var tableName = match.Groups["table"].Value;
                    var statement = match.Value;

                    // Ignore partition child declarations (CREATE TABLE ... PARTITION OF ...) which inherit parent columns.
                    if (statement.Contains("PARTITION OF", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (!Regex.IsMatch(statement, @"\btenant_id\b", RegexOptions.IgnoreCase))
                    {
                        var relativePath = Path.GetRelativePath(repoRoot, file);
                        violations.Add($"{relativePath}: table '{tableName}' is missing a direct 'tenant_id' column (ADR-005).");
                    }
                }
            }
        }

        Assert.True(violations.Count == 0, "Cell-readiness SQL violations detected:\n" + string.Join('\n', violations));
    }

    [GeneratedRegex(@"CREATE\s+TABLE\s+(?:IF\s+NOT\s+EXISTS\s+)?(?<table>[\w.]+)\s*[^;]*;", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex CreateTablePattern();

    private static string FindRepoRoot()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null)
        {
            if (File.Exists(Path.Combine(current.FullName, "OmniHub.slnx")))
            {
                return current.FullName;
            }

            current = current.Parent;
        }

        throw new InvalidOperationException("Could not locate repository root containing OmniHub.slnx.");
    }
}
