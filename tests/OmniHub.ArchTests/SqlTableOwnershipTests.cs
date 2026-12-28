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
                            ? $@"\b{Regex.Escape(token)}"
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
