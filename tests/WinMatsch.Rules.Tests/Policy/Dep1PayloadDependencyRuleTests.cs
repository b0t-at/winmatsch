using WinMatsch.Analysis.Dependencies;
using WinMatsch.Core;
using WinMatsch.Rules.Policy;
using Xunit;

namespace WinMatsch.Rules.Tests.Policy;

public class Dep1PayloadDependencyRuleTests
{
    private const string Url = "https://example.com/app-x64.exe";

    private static Dep1PayloadDependencyRule CreateRule(params DependencyEvidence[] evidence)
        => new(new PolicyEvidence
        {
            DependencyAnalyses = new Dictionary<string, PayloadDependencyAnalysis>(StringComparer.OrdinalIgnoreCase)
            {
                [Url] = new PayloadDependencyAnalysis(evidence),
            },
        });

    private static DependencyEvidence Evidence(
        DependencyEvidenceKind kind,
        DependencyEvidenceStatus status,
        Architecture? architecture = Architecture.X64,
        int? runtimeMajor = null,
        string[]? signals = null,
        DotNetRuntimeFamily? runtimeFamily = null,
        string path = "app.exe") => new()
        {
            PayloadPath = path,
            Kind = kind,
            Status = status,
            Architecture = architecture,
            RuntimeMajor = runtimeMajor,
            RuntimeFamily = runtimeFamily,
            Signals = signals ?? [],
        };

    private static PackageManifests CreateManifests(Architecture architecture = Architecture.X64)
        => TestManifests.Create(TestManifests.CreateInstaller(architecture, InstallerType.Exe, Url));

    [Fact]
    public void Detected_vcredist_evidence_adds_an_architecture_matched_dependency()
    {
        // Motivating regression: manual Microsoft.VCRedist.2015+.x64 additions (tealdeer #245546 et al.).
        PackageManifests manifests = CreateManifests();
        Dep1PayloadDependencyRule rule = CreateRule(
            Evidence(DependencyEvidenceKind.VisualCppRuntime, DependencyEvidenceStatus.Detected,
                signals: ["vcruntime140.dll"]));
        ManifestContext context = TestManifests.CreateContext(manifests);

        rule.Apply(context);

        PackageDependency dependency = Assert.Single(
            manifests.Installer.Installers![0].Dependencies!.PackageDependencies!);
        Assert.Equal("Microsoft.VCRedist.2015+.x64", dependency.PackageIdentifier?.Value);
    }

    [Fact]
    public void Detected_dotnet_evidence_adds_a_runtime_major_dependency()
    {
        PackageManifests manifests = CreateManifests();
        Dep1PayloadDependencyRule rule = CreateRule(
            Evidence(DependencyEvidenceKind.DotNetRuntime, DependencyEvidenceStatus.Detected, runtimeMajor: 8));
        ManifestContext context = TestManifests.CreateContext(manifests);

        rule.Apply(context);

        PackageDependency dependency = Assert.Single(
            manifests.Installer.Installers![0].Dependencies!.PackageDependencies!);
        Assert.Equal("Microsoft.DotNet.Runtime.8", dependency.PackageIdentifier?.Value);
    }

    [Theory]
    [InlineData(DependencyEvidenceStatus.Inferred)]
    [InlineData(DependencyEvidenceStatus.Ambiguous)]
    [InlineData(DependencyEvidenceStatus.Unavailable)]
    public void Weak_evidence_never_becomes_a_mandatory_dependency(DependencyEvidenceStatus status)
    {
        PackageManifests manifests = CreateManifests();
        Dep1PayloadDependencyRule rule = CreateRule(
            Evidence(DependencyEvidenceKind.VisualCppRuntime, status));
        ManifestContext context = TestManifests.CreateContext(manifests);

        rule.Apply(context);

        Assert.Null(manifests.Installer.Installers![0].Dependencies);
        RuleFinding finding = Assert.Single(context.Findings);
        Assert.Equal(RuleSeverity.Info, finding.Severity);
        Assert.Contains("not strong enough", finding.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Architecture_mismatched_evidence_adds_nothing()
    {
        // Motivating regression: VCRedist x64 vs needed x86 (Oracle MySQL #154168, died unmerged).
        PackageManifests manifests = CreateManifests(Architecture.X86);
        Dep1PayloadDependencyRule rule = CreateRule(
            Evidence(DependencyEvidenceKind.VisualCppRuntime, DependencyEvidenceStatus.Detected, Architecture.X64));
        ManifestContext context = TestManifests.CreateContext(manifests);

        rule.Apply(context);

        Assert.Null(manifests.Installer.Installers![0].Dependencies);
        RuleFinding finding = Assert.Single(context.Findings);
        Assert.Contains("does not match", finding.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Existing_dependency_is_not_duplicated()
    {
        PackageManifests manifests = CreateManifests();
        manifests.Installer.Installers![0].Dependencies = new Dependencies
        {
            PackageDependencies = [new PackageDependency { PackageIdentifier = new PackageIdentifier("Microsoft.VCRedist.2015+.x64") }],
        };
        Dep1PayloadDependencyRule rule = CreateRule(
            Evidence(DependencyEvidenceKind.VisualCppRuntime, DependencyEvidenceStatus.Detected));
        ManifestContext context = TestManifests.CreateContext(manifests);

        rule.Apply(context);

        Assert.Single(manifests.Installer.Installers![0].Dependencies!.PackageDependencies!);
    }

    [Fact]
    public void Root_dependencies_are_cloned_before_adding_a_per_installer_dependency()
    {
        // Creating a bare per-installer Dependencies object must not mask the manifest-root
        // defaults (WindowsFeatures etc.) that applied to this installer.
        PackageManifests manifests = CreateManifests();
        manifests.Installer.Dependencies = new Dependencies
        {
            WindowsFeatures = ["NetFx3"],
            PackageDependencies = [new PackageDependency { PackageIdentifier = new PackageIdentifier("Some.Base") }],
        };
        Dep1PayloadDependencyRule rule = CreateRule(
            Evidence(DependencyEvidenceKind.VisualCppRuntime, DependencyEvidenceStatus.Detected));
        ManifestContext context = TestManifests.CreateContext(manifests);

        rule.Apply(context);

        Dependencies dependencies = manifests.Installer.Installers![0].Dependencies!;
        Assert.Equal(["NetFx3"], dependencies.WindowsFeatures);
        Assert.Equal(2, dependencies.PackageDependencies!.Count);
        Assert.Contains(dependencies.PackageDependencies, d => d.PackageIdentifier?.Value == "Some.Base");
        Assert.Contains(dependencies.PackageDependencies, d => d.PackageIdentifier?.Value == "Microsoft.VCRedist.2015+.x64");
    }

    [Fact]
    public void Stale_same_family_dotnet_pin_is_refreshed()
    {
        // Detected .NET 8 next to a carried .NET 5 pin of the same family must replace the pin
        // in place instead of stacking a second mandatory runtime.
        PackageManifests manifests = CreateManifests();
        manifests.Installer.Installers![0].Dependencies = new Dependencies
        {
            PackageDependencies = [new PackageDependency { PackageIdentifier = new PackageIdentifier("Microsoft.DotNet.Runtime.5") }],
        };
        Dep1PayloadDependencyRule rule = CreateRule(
            Evidence(DependencyEvidenceKind.DotNetRuntime, DependencyEvidenceStatus.Detected, runtimeMajor: 8));
        ManifestContext context = TestManifests.CreateContext(manifests);

        rule.Apply(context);

        PackageDependency dependency = Assert.Single(manifests.Installer.Installers![0].Dependencies!.PackageDependencies!);
        Assert.Equal("Microsoft.DotNet.Runtime.8", dependency.PackageIdentifier?.Value);
    }

    [Fact]
    public void Stale_root_dotnet_pin_is_refreshed_at_the_root()
    {
        // A pin the installer only inherits belongs to the root; rewriting it there keeps root
        // and installer consistent instead of leaving a contradictory root value behind.
        PackageManifests manifests = CreateManifests();
        manifests.Installer.Dependencies = new Dependencies
        {
            PackageDependencies = [new PackageDependency { PackageIdentifier = new PackageIdentifier("Microsoft.DotNet.DesktopRuntime.8") }],
        };
        Dep1PayloadDependencyRule rule = CreateRule(Evidence(
            DependencyEvidenceKind.DotNetRuntime,
            DependencyEvidenceStatus.Detected,
            runtimeMajor: 10,
            runtimeFamily: DotNetRuntimeFamily.WindowsDesktop));
        ManifestContext context = TestManifests.CreateContext(manifests);

        rule.Apply(context);

        PackageDependency dependency = Assert.Single(manifests.Installer.Dependencies!.PackageDependencies!);
        Assert.Equal("Microsoft.DotNet.DesktopRuntime.10", dependency.PackageIdentifier?.Value);
        Assert.Null(manifests.Installer.Installers![0].Dependencies);
    }

    [Fact]
    public void Conflicting_dotnet_families_are_never_stacked()
    {
        // Detected base .NET 8 next to a carried desktop runtime pin must not produce two
        // mandatory runtimes; cross-family resolution needs review.
        PackageManifests manifests = CreateManifests();
        manifests.Installer.Installers![0].Dependencies = new Dependencies
        {
            PackageDependencies = [new PackageDependency { PackageIdentifier = new PackageIdentifier("Microsoft.DotNet.DesktopRuntime.5") }],
        };
        Dep1PayloadDependencyRule rule = CreateRule(
            Evidence(DependencyEvidenceKind.DotNetRuntime, DependencyEvidenceStatus.Detected, runtimeMajor: 8));
        ManifestContext context = TestManifests.CreateContext(manifests);

        rule.Apply(context);

        PackageDependency dependency = Assert.Single(manifests.Installer.Installers![0].Dependencies!.PackageDependencies!);
        Assert.Equal("Microsoft.DotNet.DesktopRuntime.5", dependency.PackageIdentifier?.Value);
        RuleFinding finding = Assert.Single(context.Findings);
        Assert.Contains("conflicts with the already-declared dependency", finding.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Previous_dotnet_major_change_is_flagged_for_verification()
    {
        // Motivating regression: FamiStudio .NET 5 -> 8 major bump (#203022).
        PackageManifests manifests = CreateManifests();
        Installer previousInstaller = TestManifests.CreateInstaller(Architecture.X64, InstallerType.Exe, "https://example.com/app-old.exe");
        previousInstaller.Dependencies = new Dependencies
        {
            PackageDependencies = [new PackageDependency { PackageIdentifier = new PackageIdentifier("Microsoft.DotNet.Runtime.5") }],
        };
        PackageManifests previous = PolicyTestSupport.CreatePrevious("1.0.0", previousInstaller);
        Dep1PayloadDependencyRule rule = CreateRule(
            Evidence(DependencyEvidenceKind.DotNetRuntime, DependencyEvidenceStatus.Detected, runtimeMajor: 8));
        ManifestContext context = TestManifests.CreateContext(manifests, previous: previous);

        rule.Apply(context);

        RuleFinding finding = Assert.Single(context.Findings);
        Assert.Contains("pinned .NET runtime major 5", finding.Message, StringComparison.Ordinal);
        Assert.Contains("major 8", finding.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Without_supplied_analysis_nothing_happens()
    {
        // Nonmatching control.
        PackageManifests manifests = CreateManifests();
        ManifestContext context = TestManifests.CreateContext(manifests);

        new Dep1PayloadDependencyRule().Apply(context);

        Assert.Null(manifests.Installer.Installers![0].Dependencies);
        Assert.Empty(context.Findings);
    }

    [Fact]
    public void Log_only_mode_proposes_without_mutating()
    {
        PackageManifests manifests = CreateManifests();
        Dep1PayloadDependencyRule rule = CreateRule(
            Evidence(DependencyEvidenceKind.VisualCppRuntime, DependencyEvidenceStatus.Detected));

        ManifestContext context = PolicyTestSupport.RunViaPipeline(rule, manifests, RuleMode.LogOnly);

        Assert.Null(manifests.Installer.Installers![0].Dependencies);
        Assert.Contains(context.Changes, c => c.Mode == RuleMode.LogOnly);
    }

    [Fact]
    public void Disabled_mode_does_nothing()
    {
        PackageManifests manifests = CreateManifests();
        Dep1PayloadDependencyRule rule = CreateRule(
            Evidence(DependencyEvidenceKind.VisualCppRuntime, DependencyEvidenceStatus.Detected));

        ManifestContext context = PolicyTestSupport.RunViaPipeline(rule, manifests, RuleMode.Disabled);

        Assert.Null(manifests.Installer.Installers![0].Dependencies);
        Assert.Empty(context.Changes);
    }

    [Fact]
    public void Zip_evidence_of_other_framework_builds_adds_nothing()
    {
        // Motivating regression: ReportGenerator 5.6.5 starts net47/ReportGenerator.exe (#104).
        PackageManifests manifests = CreateZipManifests("net47/ReportGenerator.exe");
        Dep1PayloadDependencyRule rule = CreateRule(
            DotNet("net10.0/ReportGenerator.exe", 10),
            DotNet("net8.0/ReportGenerator.exe", 8),
            Evidence(DependencyEvidenceKind.VisualCppRuntime, DependencyEvidenceStatus.Detected,
                path: "net8.0/native.dll"),
            Evidence(DependencyEvidenceKind.DotNetRuntime, DependencyEvidenceStatus.Ambiguous,
                path: "net8.0/library.dll"));
        ManifestContext context = TestManifests.CreateContext(manifests);

        rule.Apply(context);

        Assert.Null(manifests.Installer.Installers![0].Dependencies);
        Assert.Null(manifests.Installer.Dependencies);
        RuleFinding finding = Assert.Single(context.Findings);
        Assert.Equal(RuleSeverity.Info, finding.Severity);
        Assert.Contains("Ignored 3 Detected", finding.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("app/Tool.exe", "app/Tool.exe")]
    [InlineData("app/Tool.exe", "app/Tool.dll")]
    [InlineData("app\\Tool.exe", "app/Tool.exe")]
    [InlineData("./APP/tool.EXE", "app/Tool.dll")]
    [InlineData("My.Tool.exe", "My.Tool.dll")]
    public void Zip_dotnet_evidence_of_the_started_program_is_applied(string nestedPath, string payloadPath)
    {
        PackageManifests manifests = CreateZipManifests(nestedPath);
        ManifestContext context = TestManifests.CreateContext(manifests);

        CreateRule(DotNet(payloadPath, 8)).Apply(context);

        AssertDependencies(manifests, "Microsoft.DotNet.Runtime.8");
    }

    [Theory]
    [InlineData("app/Other.exe")]
    [InlineData("app/Tool.Tests.dll")]
    [InlineData("Tool.exe")]
    [InlineData("app/sub/Tool.exe")]
    public void Zip_dotnet_evidence_of_another_program_is_ignored(string payloadPath)
    {
        PackageManifests manifests = CreateZipManifests("app/Tool.exe");
        ManifestContext context = TestManifests.CreateContext(manifests);

        CreateRule(DotNet(payloadPath, 8)).Apply(context);

        Assert.Null(manifests.Installer.Installers![0].Dependencies);
    }

    [Theory]
    [InlineData("app/Tool.exe", true)]
    [InlineData("app/Native.dll", true)]
    [InlineData("app/runtimes/win-x64/native/sqlite.dll", true)]
    [InlineData("app/Other.exe", false)]
    [InlineData("application/Native.dll", false)]
    [InlineData("Native.dll", false)]
    public void Zip_vcredist_evidence_counts_for_the_program_and_dlls_at_or_below_it(string payloadPath, bool applies)
    {
        PackageManifests manifests = CreateZipManifests("app/Tool.exe");
        ManifestContext context = TestManifests.CreateContext(manifests);

        CreateRule(Evidence(
            DependencyEvidenceKind.VisualCppRuntime,
            DependencyEvidenceStatus.Detected,
            path: payloadPath)).Apply(context);

        Assert.Equal(applies, manifests.Installer.Installers![0].Dependencies is not null);
    }

    [Fact]
    public void Zip_uses_installer_level_nested_files_over_the_manifest_root()
    {
        PackageManifests manifests = CreateZipManifests("net47/Tool.exe");
        manifests.Installer.NestedInstallerFiles = manifests.Installer.Installers![0].NestedInstallerFiles;
        manifests.Installer.Installers[0].NestedInstallerFiles =
            [new NestedInstallerFile { RelativeFilePath = "net8.0/Tool.exe" }];
        ManifestContext context = TestManifests.CreateContext(manifests);

        CreateRule(DotNet("net47/Tool.exe", 9), DotNet("net8.0/Tool.exe", 8)).Apply(context);

        AssertDependencies(manifests, "Microsoft.DotNet.Runtime.8");
    }

    [Fact]
    public void Zip_uses_nested_files_and_type_of_the_manifest_root()
    {
        PackageManifests manifests = CreateZipManifests("net47/Tool.exe");
        Installer installer = manifests.Installer.Installers![0];
        manifests.Installer.InstallerType = InstallerType.Zip;
        manifests.Installer.NestedInstallerFiles = installer.NestedInstallerFiles;
        installer.InstallerType = null;
        installer.NestedInstallerFiles = null;
        ManifestContext context = TestManifests.CreateContext(manifests);

        CreateRule(DotNet("net8.0/Tool.exe", 8)).Apply(context);

        Assert.Null(installer.Dependencies);
    }

    [Fact]
    public void Zip_without_nested_files_uses_all_evidence()
    {
        PackageManifests manifests = CreateZipManifests();
        ManifestContext context = TestManifests.CreateContext(manifests);

        CreateRule(DotNet("net8.0/Tool.exe", 8)).Apply(context);

        AssertDependencies(manifests, "Microsoft.DotNet.Runtime.8");
    }

    [Fact]
    public void Zip_carried_dependency_is_neither_removed_nor_rewritten_by_other_programs()
    {
        PackageManifests manifests = CreateZipManifests("app/Tool.exe");
        manifests.Installer.Dependencies = new Dependencies
        {
            PackageDependencies =
            [
                new PackageDependency { PackageIdentifier = new PackageIdentifier("Microsoft.DotNet.Runtime.8") },
            ],
        };
        ManifestContext context = TestManifests.CreateContext(manifests);

        CreateRule(DotNet("other/Tool.exe", 10)).Apply(context);

        Assert.Null(manifests.Installer.Installers![0].Dependencies);
        Assert.Equal(
            "Microsoft.DotNet.Runtime.8",
            Assert.Single(manifests.Installer.Dependencies.PackageDependencies!).PackageIdentifier?.Value);
    }

    private static DependencyEvidence DotNet(string path, int major)
        => Evidence(
            DependencyEvidenceKind.DotNetRuntime,
            DependencyEvidenceStatus.Detected,
            runtimeMajor: major,
            path: path);

    private static PackageManifests CreateZipManifests(params string[] nestedPaths)
    {
        Installer installer = TestManifests.CreateInstaller(Architecture.X64, InstallerType.Zip, Url);
        installer.NestedInstallerType = InstallerType.Portable;
        installer.NestedInstallerFiles = nestedPaths.Length == 0
            ? null
            : [.. nestedPaths.Select(static path => new NestedInstallerFile { RelativeFilePath = path })];
        return TestManifests.Create(installer);
    }

    private static void AssertDependencies(PackageManifests manifests, params string[] expected)
        => Assert.Equal(
            expected,
            manifests.Installer.Installers![0].Dependencies!.PackageDependencies!
                .Select(static dependency => dependency.PackageIdentifier!.Value));
}
