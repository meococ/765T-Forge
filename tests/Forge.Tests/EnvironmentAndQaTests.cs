using Forge.Shared;

namespace Forge.Tests;

public sealed class EnvironmentAndQaTests
{
    [Fact]
    public void FromProcessRequiresTokenUnlessDevEscapeHatch()
    {
        var previousToken = Environment.GetEnvironmentVariable("FORGE_AUTOCAD_TOKEN");
        var previousMcp = Environment.GetEnvironmentVariable("MCP_AUTOCAD_TOKEN");
        var previousDev = Environment.GetEnvironmentVariable("FORGE_DEV_ALLOW_DEFAULT_TOKEN");

        try
        {
            Environment.SetEnvironmentVariable("FORGE_AUTOCAD_TOKEN", null);
            Environment.SetEnvironmentVariable("MCP_AUTOCAD_TOKEN", null);
            Environment.SetEnvironmentVariable("FORGE_DEV_ALLOW_DEFAULT_TOKEN", null);

            Assert.Throws<InvalidOperationException>(() => ForgeEnvironment.FromProcess());

            Environment.SetEnvironmentVariable("FORGE_DEV_ALLOW_DEFAULT_TOKEN", "true");
            var env = ForgeEnvironment.FromProcess();
            Assert.True(env.UsingDevDefaultToken);
            Assert.Equal(ForgeConstants.DevOnlyInsecureToken, env.Token);
        }
        finally
        {
            Environment.SetEnvironmentVariable("FORGE_AUTOCAD_TOKEN", previousToken);
            Environment.SetEnvironmentVariable("MCP_AUTOCAD_TOKEN", previousMcp);
            Environment.SetEnvironmentVariable("FORGE_DEV_ALLOW_DEFAULT_TOKEN", previousDev);
        }
    }

    [Fact]
    public void QaReportFailsOnErrorSeverity()
    {
        var report = QaReport.FromFindings("demo.dwg", new[]
        {
            new QaFinding("xref_unhealthy", "error", "missing"),
            new QaFinding("pstyle_mode", "info", "ok")
        });

        Assert.False(report.Passed);
        Assert.Equal(2, report.Findings.Count);
    }

    [Fact]
    public void ProductVersionIs030AndMoatToolsAreRegistered()
    {
        Assert.Equal("0.3.0", ForgeConstants.ProductVersion);
        var names = ForgeToolRegistry.All.Select(x => x.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.Contains("forge_qa_preflight", names);
        Assert.Contains("forge_recipe_issue_set", names);
        Assert.Contains("forge_pack_and_go", names);
        Assert.Contains("forge_batch_run", names);
        Assert.Contains("forge_system_capabilities", names);
        Assert.Contains("forge_block_campaign", names);
        Assert.Contains("forge_xref_normalize_relative", names);
        Assert.Contains("forge_registry_load", names);
        Assert.Contains("forge_pack_load", names);
        Assert.Contains("forge_viewport_list", names);
        Assert.False(ForgeToolRegistry.Get("forge_batch_run").OpenWorld);
    }

    [Fact]
    public void DefaultSecretTokenConstantIsGone()
    {
        var constants = File.ReadAllText(Path.Combine(RepoRoot(), "src", "Forge.Shared", "ForgeConstants.cs"));
        Assert.DoesNotContain("default-secret-token", constants);
    }

    [Fact]
    public void PipeConnectTimeoutIsConfigurableWithClampAndDefault()
    {
        Assert.Equal(10, ForgeEnvironmentFromProcessWith(
            ("FORGE_PLUGIN_CONNECT_TIMEOUT_SECONDS", null)).PluginConnectTimeoutSeconds);
        Assert.Equal(25, ForgeEnvironmentFromProcessWith(
            ("FORGE_PLUGIN_CONNECT_TIMEOUT_SECONDS", "25")).PluginConnectTimeoutSeconds);
        Assert.Equal(120, ForgeEnvironmentFromProcessWith(
            ("FORGE_PLUGIN_CONNECT_TIMEOUT_SECONDS", "5000")).PluginConnectTimeoutSeconds);
        Assert.Equal(1, ForgeEnvironmentFromProcessWith(
            ("FORGE_PLUGIN_CONNECT_TIMEOUT_SECONDS", "0")).PluginConnectTimeoutSeconds);
        Assert.Equal(10, ForgeEnvironmentFromProcessWith(
            ("FORGE_PLUGIN_CONNECT_TIMEOUT_SECONDS", "abc")).PluginConnectTimeoutSeconds);
    }

    [Fact]
    public void DefaultAutoCadRootReturnsInstalledOrFallbackPath()
    {
        var root = ForgeEnvironment.DefaultAutoCadRoot();
        Assert.True(Path.IsPathRooted(root));
        // Either a discovered install on this machine or the documented fallback when
        // no plain "AutoCAD 20xx" directory exists (e.g. CI without AutoCAD).
        Assert.True(
            Directory.Exists(root) || root.EndsWith(@"AutoCAD 2026", StringComparison.Ordinal),
            $"expected an installed AutoCAD root or the documented fallback, got: {root}");
    }

    [Fact]
    public void EnvironmentExpandsWindowsVariablesInPaths()
    {
        var env = ForgeEnvironmentFromProcessWith(
            ("FORGE_BACKUP_DIR", @"%LOCALAPPDATA%\765T-Forge\Backups"),
            ("FORGE_AUDIT_DIR", @"%LOCALAPPDATA%\765T-Forge\Audit"));

        Assert.DoesNotContain("%LOCALAPPDATA%", env.BackupDirectory, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("%LOCALAPPDATA%", env.AuditDirectory, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void EnvironmentHonoursPerYearAutoCadRootOverridesInPriorityOrder()
    {
        var env2021Only = ForgeEnvironmentFromProcessWith(
            ("AUTOCAD_2026_ROOT", null),
            ("AUTOCAD_2025_ROOT", null),
            ("AUTOCAD_2024_ROOT", null),
            ("AUTOCAD_2021_ROOT", @"D:\Custom\AutoCAD 2021"));
        Assert.Equal(@"D:\Custom\AutoCAD 2021", env2021Only.AutoCadRoot);

        var env2026Wins = ForgeEnvironmentFromProcessWith(
            ("AUTOCAD_2026_ROOT", @"D:\Custom\AutoCAD 2026"),
            ("AUTOCAD_2025_ROOT", null),
            ("AUTOCAD_2024_ROOT", @"D:\Custom\AutoCAD 2024"),
            ("AUTOCAD_2021_ROOT", @"D:\Custom\AutoCAD 2021"));
        Assert.Equal(@"D:\Custom\AutoCAD 2026", env2026Wins.AutoCadRoot);
    }

    [Fact]
    public void ForgeCompatHelpersGuardEdgeCases()
    {
        Assert.True(ForgeCompat.IsPathFullyQualified(@"C:\drawings\plan.dwg"));
        Assert.True(ForgeCompat.IsPathFullyQualified(@"\\server\share\plan.dwg"));
        Assert.False(ForgeCompat.IsPathFullyQualified(@"C:plan.dwg"));
        Assert.False(ForgeCompat.IsPathFullyQualified(@"\drawings\plan.dwg"));
        Assert.False(ForgeCompat.IsPathFullyQualified(@"/drawings/plan.dwg"));
        Assert.False(ForgeCompat.IsPathFullyQualified(@""));

        Assert.Throws<ArgumentException>(() => ForgeCompat.Replace("abc", "", "x", StringComparison.Ordinal));
        Assert.Equal("A-B-A", ForgeCompat.Replace("a-B-a", "a", "A", StringComparison.OrdinalIgnoreCase));
        Assert.True(ForgeCompat.TickCount64() > 0);
        Assert.True(ForgeCompat.FixedTimeEquals(new byte[] { 1, 2, 3 }, new byte[] { 1, 2, 3 }));
        Assert.False(ForgeCompat.FixedTimeEquals(new byte[] { 1, 2, 3 }, new byte[] { 1, 2, 4 }));
    }

    private static ForgeEnvironment ForgeEnvironmentFromProcessWith(params (string Name, string? Value)[] variables)
    {
        // FromProcess fails closed without a token; the dev escape hatch keeps the test
        // independent of machine configuration.
        (string Name, string? Value)[] fallbacks =
        {
            ("FORGE_AUTOCAD_TOKEN", null),
            ("MCP_AUTOCAD_TOKEN", null),
            ("FORGE_DEV_ALLOW_DEFAULT_TOKEN", "true"),
        };
        var overrides = variables.Concat(fallbacks)
            .GroupBy(x => x.Name)
            .ToDictionary(g => g.Key, g => g.First().Value);
        var previous = overrides.Keys.ToDictionary(k => k, Environment.GetEnvironmentVariable);
        try
        {
            foreach (var entry in overrides)
            {
                Environment.SetEnvironmentVariable(entry.Key, entry.Value);
            }

            return ForgeEnvironment.FromProcess();
        }
        finally
        {
            foreach (var entry in previous)
            {
                Environment.SetEnvironmentVariable(entry.Key, entry.Value);
            }
        }
    }

    private static string RepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "765T-Forge.sln")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new DirectoryNotFoundException("Could not locate repository root.");
    }
}
