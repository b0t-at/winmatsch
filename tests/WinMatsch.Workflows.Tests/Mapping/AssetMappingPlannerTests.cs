using System.Collections.Immutable;
using WinMatsch.Analysis;
using WinMatsch.Analysis.Dependencies;
using WinMatsch.Core;
using WinMatsch.Downloads;
using WinMatsch.Rules.OverridePacks;
using WinMatsch.Workflows.Discovery;
using WinMatsch.Workflows.Mapping;
using WinMatsch.Workflows.Versioning;
using Xunit;

namespace WinMatsch.Workflows.Tests.Mapping;

public sealed class AssetMappingPlannerTests
{
    [Theory]
    [InlineData(Architecture.X86, "tool.exe", null)]
    [InlineData(Architecture.X64, "tool.exe", "custom-tool")]
    [InlineData(Architecture.Arm64, "tool-helper.exe", null)]
    [InlineData(Architecture.Arm64, "tool-helper.exe", "helper-alias")]
    public void Portable_executable_override_replaces_an_inherited_helper_selection(
        Architecture architecture,
        string previousFileName,
        string? previousAlias)
    {
        AssetMappingRequest request = PortableOverrideRequest(architecture, previousFileName, previousAlias);

        AssetMappingPlan plan = AssetMappingPlanner.CreatePlan(request);

        Assert.True(plan.CanApply, string.Join("; ", plan.Diagnostics.Select(static item => item.Message)));
        PlannedInstaller installer = Assert.Single(plan.Decisions).Installer!;
        PlannedNestedInstallerFile nested = Assert.Single(installer.NestedInstallerFiles);
        Assert.Equal("tool-2.0.0/tool.exe", nested.RelativeFilePath);
        Assert.Equal(previousFileName == "tool.exe" ? previousAlias : "tool", nested.PortableCommandAlias);
        Assert.Equal(architecture, installer.Architecture);
        Assert.Contains(plan.Diagnostics, static item => item.Code == "NESTED_PORTABLE_OVERRIDE");
    }

    [Fact]
    public void Portable_executable_override_selects_one_payload_for_a_new_package()
    {
        AssetMappingRequest request = PortableOverrideRequest(Architecture.Arm64, "tool-helper.exe", null)
            with
        { PreviousInstallers = [] };

        AssetMappingPlan plan = AssetMappingPlanner.CreatePlan(request);

        Assert.True(plan.CanApply);
        Assert.Equal(
            "tool-2.0.0/tool.exe",
            Assert.Single(Assert.Single(plan.Decisions).Installer!.NestedInstallerFiles).RelativeFilePath);
    }

    [Fact]
    public void Portable_executable_override_on_the_same_artifact_is_an_update()
    {
        AssetMappingRequest request = PortableOverrideRequest(Architecture.Arm64, "tool-helper.exe", null);
        DiscoveredAsset asset = request.Assets[0];
        PreviousInstallerEntry previous = request.PreviousInstallers[0] with
        {
            PackageVersion = new("2.0.0"),
            Url = asset.DownloadUri,
            Sha256 = asset.Content!.Identity.Sha256,
            NestedInstallerFiles = [new("tool-2.0.0/tool-helper.exe", null)],
        };

        AssetMappingPlan plan = AssetMappingPlanner.CreatePlan(request with { PreviousInstallers = [previous] });

        Assert.True(plan.CanApply);
        AssetMappingDecision decision = Assert.Single(plan.Decisions);
        Assert.Equal(AssetMappingDecisionKind.Updated, decision.Kind);
        Assert.Equal("tool-2.0.0/tool.exe", Assert.Single(decision.Installer!.NestedInstallerFiles).RelativeFilePath);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Portable_executable_override_requires_exactly_one_analyzed_match(bool ambiguous)
    {
        AssetMappingRequest request = PortableOverrideRequest(Architecture.Arm64, "tool-helper.exe", null);
        DiscoveredAsset asset = request.Assets[0];
        AssetAnalysisEvidence analysis = asset.Analysis!;
        AnalyzedInstallerShape shape = analysis.InstallerShapes[0] with
        {
            NestedInstallerFiles = ambiguous
                ? [new("first/tool.exe", null), new("second/tool.exe", null)]
                : [new("tool-2.0.0/tool-helper.exe", null)],
        };
        asset = asset with
        {
            Analysis = analysis with
            {
                InstallerShapes = [shape],
                ArchiveEntries = [.. analysis.ArchiveEntries, "first/tool.exe", "second/tool.exe"],
            },
        };

        AssetMappingPlan plan = AssetMappingPlanner.CreatePlan(request with { Assets = [asset] });

        Assert.False(plan.CanApply);
        Assert.Contains(plan.UnresolvedQuestions, static item => item.Code == "NESTED_PORTABLE_OVERRIDE_UNRESOLVED");
        Assert.Empty(Assert.Single(plan.Decisions).Installer!.NestedInstallerFiles);
    }

    [Fact]
    public void Without_the_override_a_pinned_nested_selection_is_carried_forward()
    {
        AssetMappingRequest request = PortableOverrideRequest(Architecture.Arm64, "tool-helper.exe", "manual-command")
            with
        { OverridePacks = OverridePackSet.Empty };

        AssetMappingPlan plan = AssetMappingPlanner.CreatePlan(request);

        Assert.True(plan.CanApply);
        PlannedNestedInstallerFile nested = Assert.Single(Assert.Single(plan.Decisions).Installer!.NestedInstallerFiles);
        Assert.Equal("tool-2.0.0/tool-helper.exe", nested.RelativeFilePath);
        Assert.Equal("manual-command", nested.PortableCommandAlias);
        Assert.DoesNotContain(plan.Diagnostics, static item => item.Code == "NESTED_PORTABLE_OVERRIDE");
    }

    private static AssetMappingRequest PortableOverrideRequest(
        Architecture architecture,
        string previousFileName,
        string? previousAlias)
    {
        string token = architecture.ToString().ToLowerInvariant();
        DiscoveredAsset asset = AtUrl(
            Asset($"tool-2.0.0-{token}.zip", InstallerType.Zip, architecture),
            $"https://example.test/2.0.0/tool-2.0.0-{token}.zip");
        ImmutableArray<string> paths =
        [
            .. ((string[])["tool-completions.exe", "tool-helper.exe", "tool.exe"]).Select(static name => $"tool-2.0.0/{name}"),
        ];
        asset = asset with
        {
            Analysis = asset.Analysis! with
            {
                InstallerShapes =
                [
                    new()
                    {
                        Architecture = architecture,
                        InstallerType = InstallerType.Zip,
                        NestedInstallerType = InstallerType.Portable,
                        NestedInstallerFiles =
                        [
                            .. paths.Select(static path => new PlannedNestedInstallerFile(path, Path.GetFileNameWithoutExtension(path))),
                        ],
                    },
                ],
                ArchiveEntries = paths,
                NestedInstallerCandidates = paths,
            },
        };
        PreviousInstallerEntry previous = Previous(
            0,
            $"https://example.test/1.0.0/tool-1.0.0-{token}.zip",
            architecture,
            InstallerType.Zip) with
        {
            PackageVersion = new("1.0.0"),
            NestedInstallerType = InstallerType.Portable,
            NestedInstallerFiles = [new($"tool-1.0.0/{previousFileName}", previousAlias)],
        };
        return Request([asset], [previous]) with
        {
            OverridePacks = new OverridePackSet(
            [
                new OverridePack
                {
                    PackageIdentifier = new("Vendor.Product"),
                    PortableExecutableFileName = "tool.exe",
                },
            ]),
        };
    }

    [Fact]
    public void Setup_and_portable_assets_remain_distinct()
    {
        ImmutableArray<DiscoveredAsset> assets =
        [
            Asset("tool-x64.exe", InstallerType.Nullsoft, Architecture.X64),
            Asset("tool-x64-portable.exe", InstallerType.Portable, Architecture.X64),
        ];

        AssetMappingPlan plan = AssetMappingPlanner.CreatePlan(Request(assets));

        Assert.True(plan.CanApply);
        Assert.Equal(2, plan.Decisions.Count(static decision => decision.Kind == AssetMappingDecisionKind.Proposed));
        Assert.Equal(
            [InstallerType.Nullsoft, InstallerType.Portable],
            plan.Decisions.Select(static decision => decision.Installer?.InstallerType).Order());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Portable_nsis_wrapper_stays_portable_beside_its_installer(bool allowStructuralRewrite)
    {
        ImmutableArray<PreviousInstallerEntry> previous =
        [
            Previous(0, "https://example.test/1.0.0/Tool-Portable-1.0.0.exe", Architecture.X64, InstallerType.Portable),
            Previous(1, "https://example.test/1.0.0/Tool-Installer-1.0.0.exe", Architecture.X64, InstallerType.Nullsoft),
        ];
        ImmutableArray<DiscoveredAsset> assets =
        [
            NsisAsset("Tool-Portable-2.0.0.exe"),
            NsisAsset("Tool-Installer-2.0.0.exe"),
        ];

        AssetMappingPlan plan = AssetMappingPlanner.CreatePlan(Request(assets, previous) with
        {
            AllowStructuralRewrite = allowStructuralRewrite,
        });

        Assert.True(plan.CanApply);
        Assert.Equal(2, plan.Decisions.Length);
        Assert.Equal(InstallerType.Portable, plan.Decisions[0].Installer!.InstallerType);
        Assert.Equal(assets[0].DownloadUri, plan.Decisions[0].Installer!.Url);
        Assert.Equal(InstallerType.Nullsoft, plan.Decisions[1].Installer!.InstallerType);
        Assert.Equal(assets[1].DownloadUri, plan.Decisions[1].Installer!.Url);
    }

    [Theory]
    [InlineData("Tool-Portable-1.0.0.exe", InstallerType.Nullsoft, "Tool-Portable-2.0.0.exe")]
    [InlineData("Tool-1.0.0.exe", InstallerType.Portable, "Tool-2.0.0.exe")]
    [InlineData("Tool-1.0.0.exe", InstallerType.Portable, "Tool-Portable-2.0.0.exe")]
    [InlineData("Other-Portable-1.0.0.exe", InstallerType.Portable, "Tool-Portable-2.0.0.exe")]
    public void Nsis_executable_without_matching_portable_history_keeps_its_analyzed_type(
        string previousName,
        InstallerType previousType,
        string assetName)
    {
        AssetMappingPlan plan = AssetMappingPlanner.CreatePlan(Request(
            [NsisAsset(assetName)],
            [Previous(0, $"https://example.test/1.0.0/{previousName}", Architecture.X64, previousType)]));

        if (previousType == InstallerType.Nullsoft)
        {
            Assert.Equal(InstallerType.Nullsoft, Assert.Single(plan.Decisions).Installer!.InstallerType);
        }
        else
        {
            Assert.False(plan.CanApply);
            Assert.Contains(plan.Diagnostics, static diagnostic => diagnostic.Code == "MAP_STRUCTURAL_REWRITE");
        }
    }

    [Fact]
    public void Duplicate_compatible_candidates_block_unattended_mapping()
    {
        PreviousInstallerEntry previous = Previous(
            0,
            "https://old.test/tool-x64.exe",
            Architecture.X64,
            InstallerType.Exe);
        ImmutableArray<DiscoveredAsset> assets =
        [
            Asset("tool-a-x64.exe", InstallerType.Exe, Architecture.X64),
            Asset("tool-b-x64.exe", InstallerType.Exe, Architecture.X64),
        ];

        AssetMappingPlan plan = AssetMappingPlanner.CreatePlan(Request(assets, [previous]));

        Assert.False(plan.CanApply);
        Assert.Contains(plan.UnresolvedQuestions, static question => question.Code == "MAP_AMBIGUOUS");
    }

    [Fact]
    public void Input_reordering_produces_identical_plan()
    {
        ImmutableArray<DiscoveredAsset> ordered =
        [
            Asset("tool-x86.zip", InstallerType.Zip, Architecture.X86),
            Asset("tool-x64.zip", InstallerType.Zip, Architecture.X64),
            Asset("tool-arm64.zip", InstallerType.Zip, Architecture.Arm64),
        ];

        AssetMappingPlan first = AssetMappingPlanner.CreatePlan(Request(ordered));
        AssetMappingPlan second = AssetMappingPlanner.CreatePlan(Request([.. ordered.Reverse()]));

        Assert.Equal(first.DeterministicKey, second.DeterministicKey);
    }

    [Fact]
    public void Packaging_change_without_analysis_blocks_apply()
    {
        PreviousInstallerEntry previous = Previous(
            0,
            "https://old.test/tool-x64.exe",
            Architecture.X64,
            InstallerType.Exe);
        DiscoveredAsset candidate = Asset(
            "tool-x64.zip",
            InstallerType.Zip,
            Architecture.X64) with
        {
            Analysis = null,
        };

        AssetMappingPlan plan = AssetMappingPlanner.CreatePlan(Request([candidate], [previous]));

        Assert.False(plan.CanApply);
        Assert.Contains(plan.Diagnostics, static diagnostic => diagnostic.Code == "MAP_PACKAGING_REANALYSIS_REQUIRED");
    }

    [Fact]
    public void Failed_content_analysis_blocks_apply_with_a_manual_analysis_question()
    {
        DiscoveredAsset candidate = Asset("tool-x64.exe", InstallerType.Exe, Architecture.X64);
        candidate = candidate with
        {
            Analysis = candidate.Analysis! with
            {
                Origin = AnalysisEvidenceOrigin.FailedContentAnalysis,
                Diagnostics =
                [
                    "ANALYSIS001:Installer analysis failed and requires a manual decision: "
                        + "Portable archive paths produce duplicate command alias 'tool'.",
                ],
            },
        };

        AssetMappingPlan plan = AssetMappingPlanner.CreatePlan(Request([candidate]));

        Assert.False(plan.CanApply);
        AssetMappingDiagnostic diagnostic = Assert.Single(
            plan.Diagnostics,
            static diagnostic => diagnostic.Code == "ANALYSIS_MANUAL_REQUIRED");
        Assert.Contains("duplicate command alias 'tool'", diagnostic.Message, StringComparison.Ordinal);
        Assert.Contains(plan.UnresolvedQuestions, static question => question.Code == "ANALYSIS_MANUAL_REQUIRED");
    }

    [Fact]
    public void Nested_paths_are_rederived_from_bounded_contents_and_version_templated()
    {
        PreviousInstallerEntry previous = Previous(
            0,
            "https://old.test/tool-1.0.0-x64.zip",
            Architecture.X64,
            InstallerType.Zip) with
        {
            PackageVersion = new("1.0.0"),
            NestedInstallerFiles = [new("tool-1.0.0/bin/tool.exe", "tool")],
        };
        DiscoveredAsset candidate = Asset(
            "tool-2.0.0-x64.zip",
            InstallerType.Zip,
            Architecture.X64);
        candidate = candidate with
        {
            Analysis = BoundAnalysis(
                candidate,
                DetectedInstallerFormat.Zip,
                InstallerType.Zip,
                Architecture.X64,
                archiveEntries: ["tool-2.0.0/bin/tool.exe"],
                nestedCandidates: ["tool-2.0.0/bin/tool.exe"],
                archiveBinariesDependOnPath: true),
        };

        AssetMappingPlan plan = AssetMappingPlanner.CreatePlan(Request(
            [candidate],
            [previous],
            version: "2.0.0"));

        PlannedInstaller installer = Assert.Single(plan.Decisions).Installer!;
        Assert.Equal("tool-2.0.0/bin/tool.exe", Assert.Single(installer.NestedInstallerFiles).RelativeFilePath);
        Assert.True(installer.ArchiveBinariesDependOnPath);
    }

    [Fact]
    public void Nested_paths_rederive_v_prefixed_version_directories()
    {
        PreviousInstallerEntry previous = Previous(
            0,
            "https://old.test/tool-v1.0.0-x64.zip",
            Architecture.X64,
            InstallerType.Zip) with
        {
            PackageVersion = new("1.0.0"),
            NestedInstallerFiles = [new("tool-v1.0.0-x64/tool.exe", "tool")],
        };
        DiscoveredAsset candidate = Asset(
            "tool-v2.0.0-x64.zip",
            InstallerType.Zip,
            Architecture.X64);
        candidate = candidate with
        {
            Analysis = BoundAnalysis(
                candidate,
                DetectedInstallerFormat.Zip,
                InstallerType.Zip,
                Architecture.X64,
                archiveEntries: ["tool-v2.0.0-x64/tool.exe"],
                nestedCandidates: ["tool-v2.0.0-x64/tool.exe"],
                archiveBinariesDependOnPath: true),
        };

        AssetMappingPlan plan = AssetMappingPlanner.CreatePlan(Request(
            [candidate],
            [previous],
            version: "2.0.0"));

        Assert.True(plan.CanApply);
        PlannedInstaller installer = Assert.Single(plan.Decisions).Installer!;
        Assert.Equal("tool-v2.0.0-x64/tool.exe", Assert.Single(installer.NestedInstallerFiles).RelativeFilePath);
    }

    [Fact]
    public void Nested_paths_follow_a_unique_analyzer_selected_parent_directory_move()
    {
        PreviousInstallerEntry previous = Previous(
            0,
            "https://old.test/tool.zip",
            Architecture.X64,
            InstallerType.Zip) with
        {
            NestedInstallerType = InstallerType.Portable,
            NestedInstallerFiles = [new("tool.exe", "tool")],
        };
        DiscoveredAsset candidate = Asset(
            "tool.zip",
            InstallerType.Zip,
            Architecture.X64);
        candidate = candidate with
        {
            Analysis = BoundAnalysis(
                candidate,
                DetectedInstallerFormat.Zip,
                InstallerType.Zip,
                Architecture.X64,
                archiveEntries: ["tool/tool.exe"],
                nestedCandidates: ["tool/tool.exe"],
                archiveBinariesDependOnPath: true) with
            {
                InstallerShapes =
                [
                    new()
                    {
                        Architecture = Architecture.X64,
                        InstallerType = InstallerType.Zip,
                        NestedInstallerType = InstallerType.Portable,
                        NestedInstallerFiles = [new("tool/tool.exe", "tool")],
                        ArchiveBinariesDependOnPath = true,
                    },
                ],
            },
        };

        AssetMappingPlan plan = AssetMappingPlanner.CreatePlan(Request([candidate], [previous]));

        Assert.True(plan.CanApply);
        PlannedNestedInstallerFile nested = Assert.Single(Assert.Single(plan.Decisions).Installer!.NestedInstallerFiles);
        Assert.Equal("tool/tool.exe", nested.RelativeFilePath);
        Assert.Equal("tool", nested.PortableCommandAlias);
    }

    [Fact]
    public void Url_override_parser_accepts_documented_syntax_and_rejects_invalid_values()
    {
        UrlOverride result = UrlOverride.Parse("https://example.test/tool.exe|arm64|machine|2.0-preview");

        Assert.Equal(Architecture.Arm64, result.Architecture);
        Assert.Equal(Scope.Machine, result.Scope);
        Assert.Equal("2.0-preview", result.DisplayVersion);
        Assert.Null(UrlOverride.Parse("https://example.test/tool.exe").Architecture);
        Assert.Equal(
            Architecture.X64,
            UrlOverride.Parse("https://example.test/tool.exe|x64").Architecture);
        Assert.Equal(
            Scope.User,
            UrlOverride.Parse("https://example.test/tool.exe|x86|user").Scope);
        Assert.False(UrlOverride.TryParse("https://example.test/tool.exe|x64|invalid|2.0", out _, out _));
        Assert.False(UrlOverride.TryParse("https://example.test/tool.exe||user", out _, out _));
        UrlOverride emptyScope = UrlOverride.Parse("https://example.test/tool.exe|x64||2.0");
        Assert.Null(emptyScope.Scope);
        Assert.Equal("2.0", emptyScope.DisplayVersion);
        Assert.Null(UrlOverride.Parse("https://example.test/tool.exe|x64|user|").DisplayVersion);
    }

    [Fact]
    public void Missing_content_identity_blocks_unattended_apply()
    {
        DiscoveredAsset asset = Asset("tool-x64.exe", InstallerType.Exe, Architecture.X64) with
        {
            Content = null,
        };

        AssetMappingPlan plan = AssetMappingPlanner.CreatePlan(Request([asset]));

        Assert.False(plan.CanApply);
        Assert.Contains(plan.Diagnostics, static diagnostic => diagnostic.Code == "CONTENT_IDENTITY_MISSING");
    }

    [Fact]
    public void Hostile_archive_paths_block_unattended_apply()
    {
        DiscoveredAsset asset = Asset("tool-x64.zip", InstallerType.Zip, Architecture.X64);
        asset = asset with
        {
            Analysis = BoundAnalysis(
                asset,
                DetectedInstallerFormat.Zip,
                InstallerType.Zip,
                Architecture.X64,
                archiveEntries: ["../escape/tool.exe"],
                nestedCandidates: ["../escape/tool.exe"]),
        };

        AssetMappingPlan plan = AssetMappingPlanner.CreatePlan(Request([asset]));

        Assert.False(plan.CanApply);
        Assert.Contains(plan.Diagnostics, static diagnostic => diagnostic.Code == "ANALYSIS_EVIDENCE_INVALID");
    }

    [Fact]
    public void Removed_previous_asset_is_flagged_and_blocks_apply()
    {
        PreviousInstallerEntry previous = Previous(
            0,
            "https://old.test/tool-x64.exe",
            Architecture.X64,
            InstallerType.Exe);

        AssetMappingPlan plan = AssetMappingPlanner.CreatePlan(Request([], [previous]));

        Assert.False(plan.CanApply);
        Assert.Equal(AssetMappingDecisionKind.Removed, Assert.Single(plan.Decisions).Kind);
        Assert.Contains(plan.Diagnostics, static diagnostic => diagnostic.Code == "MAP_REMOVED");
    }

    [Fact]
    public void Release_asset_continuity_completes_unique_same_repository_siblings()
    {
        ImmutableArray<PreviousInstallerEntry> previous =
        [
            GitHubPrevious(0, "VCMI-Windows-x64.exe", Architecture.X64),
            GitHubPrevious(1, "VCMI-Windows-x86.exe", Architecture.X86),
            GitHubPrevious(2, "VCMI-Windows-arm64.exe", Architecture.Arm64),
        ];
        DiscoveredAsset selected = GitHubAsset("vcmi", "vcmi", "1.7.4", "VCMI-Windows-x64.exe");
        ImmutableArray<DiscoveredAsset> candidates =
        [
            GitHubAsset("vcmi", "vcmi", "1.7.4", "VCMI-Windows-x86.exe"),
            GitHubAsset("vcmi", "vcmi", "1.7.4", "VCMI-Windows-arm64.exe"),
        ];

        AssetMappingContinuityPlan continuity =
            AssetMappingPlanner.CompleteReleaseAssetContinuity(
                [selected],
                candidates,
                previous,
                new PackageVersion("1.7.4"));

        ImmutableArray<AssetMappingCompletion> completions = continuity.Completions;
        Assert.Equal([1, 2], completions.Select(static item => item.PreviousPosition));
        Assert.All(
            completions,
            static item => Assert.Equal("release-asset continuity", item.Provenance));
    }

    [Fact]
    public void Ambiguous_release_asset_continuity_preserves_removed_question()
    {
        PreviousInstallerEntry previous = GitHubPrevious(
            0,
            "tool-1.0.0-x86.exe",
            Architecture.X86) with
        {
            PackageVersion = new("1.0.0"),
        };
        DiscoveredAsset first = GitHubAsset(
            "vcmi",
            "vcmi",
            "2.0.0",
            "tool-2.0.0-x86.exe");
        DiscoveredAsset second = GitHubAsset(
            "vcmi",
            "vcmi",
            "2.0.0",
            "tool-v2.0.0-x86.exe");

        AssetMappingContinuityPlan continuity =
            AssetMappingPlanner.CompleteReleaseAssetContinuity(
                [],
                [first, second],
                [previous],
                new PackageVersion("2.0.0"));
        AssetMappingPlan plan = AssetMappingPlanner.CreatePlan(Request([], [previous]));

        Assert.Empty(continuity.Completions);
        Assert.Contains(plan.UnresolvedQuestions, static question => question.Code == "MAP_REMOVED");
    }

    [Fact]
    public void Missing_release_asset_continuity_preserves_removed_question()
    {
        PreviousInstallerEntry previous = GitHubPrevious(
            0,
            "tool-x86.exe",
            Architecture.X86);

        AssetMappingContinuityPlan continuity =
            AssetMappingPlanner.CompleteReleaseAssetContinuity(
                [],
                [],
                [previous],
                new PackageVersion("2.0.0"));
        AssetMappingPlan plan = AssetMappingPlanner.CreatePlan(Request([], [previous]));

        Assert.Empty(continuity.Completions);
        Assert.Contains(plan.UnresolvedQuestions, static question => question.Code == "MAP_REMOVED");
    }

    [Fact]
    public void Cross_repository_release_asset_is_not_adopted()
    {
        PreviousInstallerEntry previous = GitHubPrevious(
            0,
            "tool-x86.exe",
            Architecture.X86);
        DiscoveredAsset crossRepository = GitHubAsset(
            "other",
            "tool",
            "2.0.0",
            "tool-x86.exe");

        AssetMappingContinuityPlan continuity =
            AssetMappingPlanner.CompleteReleaseAssetContinuity(
                [],
                [crossRepository],
                [previous],
                new PackageVersion("2.0.0"));

        Assert.Empty(continuity.Completions);
    }

    [Fact]
    public void Completed_mappings_bind_structurally_similar_assets_to_positions()
    {
        PreviousInstallerEntry firstPrevious = Previous(
            0,
            "https://old.test/tool-one-x64.exe",
            Architecture.X64,
            InstallerType.Exe) with
        {
            InstallerLocale = new("en-US"),
        };
        PreviousInstallerEntry secondPrevious = Previous(
            1,
            "https://old.test/tool-second-long-x64.exe",
            Architecture.X64,
            InstallerType.Exe) with
        {
            InstallerLocale = new("fr-FR"),
        };
        DiscoveredAsset first = Asset("tool-one-x64.exe", InstallerType.Exe, Architecture.X64);
        DiscoveredAsset second = Asset(
            "tool-second-long-x64.exe",
            InstallerType.Exe,
            Architecture.X64);

        AssetMappingPlan plan = AssetMappingPlanner.CreatePlan(
            Request([first, second], [firstPrevious, secondPrevious]) with
            {
                AssetBindings =
                [
                    new(0, first.DownloadUri),
                    new(1, second.DownloadUri),
                ],
            });

        Assert.True(plan.CanApply, plan.DeterministicKey);
        Assert.Equal(
            [first.DownloadUri, second.DownloadUri],
            plan.Decisions
                .OrderBy(static decision => decision.PreviousPosition)
                .Select(static decision => decision.Installer!.Url));
    }

    [Fact]
    public void Selected_asset_covers_only_its_compatible_previous_url()
    {
        PreviousInstallerEntry firstPrevious = GitHubPrevious(
            0,
            "tool-en-x64.exe",
            Architecture.X64) with
        {
            InstallerLocale = new("en-US"),
        };
        PreviousInstallerEntry secondPrevious = GitHubPrevious(
            1,
            "tool-fr-x64.exe",
            Architecture.X64) with
        {
            InstallerLocale = new("fr-FR"),
        };
        DiscoveredAsset selected = GitHubAsset(
            "vcmi",
            "vcmi",
            "1.7.4",
            "tool-fr-x64.exe");
        DiscoveredAsset candidate = GitHubAsset(
            "vcmi",
            "vcmi",
            "1.7.4",
            "tool-en-x64.exe");

        AssetMappingContinuityPlan continuity =
            AssetMappingPlanner.CompleteReleaseAssetContinuity(
                [selected],
                [candidate],
                [firstPrevious, secondPrevious],
                new PackageVersion("1.7.4"));

        Assert.Equal(0, Assert.Single(continuity.Completions).PreviousPosition);
        Assert.Equal(
            [(0, candidate.DownloadUri), (1, selected.DownloadUri)],
            continuity.Bindings.Select(
                static binding => (binding.PreviousPosition, binding.AssetUrl)));
    }

    [Fact]
    public void Duplicate_nested_aliases_block_apply()
    {
        PreviousInstallerEntry previous = Previous(
            0,
            "https://old.test/tool-1.0.0-x64.zip",
            Architecture.X64,
            InstallerType.Zip) with
        {
            NestedInstallerFiles =
            [
                new("a/tool.exe", "tool"),
                new("b/tool.exe", "tool"),
            ],
        };
        DiscoveredAsset candidate = Asset("tool-2.0.0-x64.zip", InstallerType.Zip, Architecture.X64);
        candidate = candidate with
        {
            Analysis = BoundAnalysis(
                candidate,
                DetectedInstallerFormat.Zip,
                InstallerType.Zip,
                Architecture.X64,
                archiveEntries: ["a/tool.exe", "b/tool.exe"],
                nestedCandidates: ["a/tool.exe", "b/tool.exe"]),
        };

        AssetMappingPlan plan = AssetMappingPlanner.CreatePlan(Request([candidate], [previous]));

        Assert.False(plan.CanApply);
        Assert.Contains(plan.Diagnostics, static diagnostic => diagnostic.Code == "NESTED_DUPLICATE");
    }

    [Fact]
    public void Unresolved_version_blocks_existing_mapping_without_throwing()
    {
        DiscoveredAsset asset = Asset("tool-x64.exe", InstallerType.Exe, Architecture.X64);
        PreviousInstallerEntry previous = Previous(
            0,
            asset.DownloadUri.AbsoluteUri,
            Architecture.X64,
            InstallerType.Exe);
        AssetMappingRequest request = Request([asset], [previous]) with
        {
            Version = new(null, null, EvidenceConfidence.Low, false, [], ["VERSION_UNRESOLVED"]),
        };

        AssetMappingPlan plan = AssetMappingPlanner.CreatePlan(request);

        Assert.False(plan.CanApply);
        Assert.Equal(AssetMappingDecisionKind.Unresolved, Assert.Single(plan.Decisions).Kind);
        Assert.Contains(plan.Diagnostics, static diagnostic => diagnostic.Code == "VERSION_BLOCKS_MAPPING");
    }

    [Fact]
    public void Analysis_must_be_bound_to_downloaded_content_identity()
    {
        DiscoveredAsset asset = Asset("tool-x64.exe", InstallerType.Exe, Architecture.X64);
        asset = asset with
        {
            Analysis = asset.Analysis! with
            {
                AnalyzedContentIdentity = new DownloadContentIdentity(Hash(999), 1),
            },
        };

        AssetMappingPlan plan = AssetMappingPlanner.CreatePlan(Request([asset]));

        Assert.False(plan.CanApply);
        Assert.Contains(plan.Diagnostics, static diagnostic => diagnostic.Code == "ANALYSIS_IDENTITY_MISMATCH");
    }

    [Fact]
    public void Tokenless_new_asset_is_not_assigned_from_sibling_coverage()
    {
        DiscoveredAsset x64 = Asset("tool-x64.exe", InstallerType.Exe, Architecture.X64);
        DiscoveredAsset tokenless = Asset("tool-setup.exe", InstallerType.Exe, Architecture.X86);
        tokenless = tokenless with
        {
            Analysis = BoundAnalysis(
                tokenless,
                DetectedInstallerFormat.GenericInstallerExe,
                InstallerType.Exe,
                architecture: null),
        };

        AssetMappingPlan plan = AssetMappingPlanner.CreatePlan(Request([x64, tokenless]));

        Assert.False(plan.CanApply);
        Assert.Contains(
            plan.UnresolvedQuestions,
            question => question.AssetUrl == tokenless.DownloadUri.AbsoluteUri);
    }

    [Fact]
    public void Correlated_analyzer_shapes_fan_out_scope_variants()
    {
        DiscoveredAsset asset = Asset("tool-x64.msi", InstallerType.Msi, Architecture.X64);
        asset = asset with
        {
            Analysis = asset.Analysis! with
            {
                InstallerShapes =
                [
                    new()
                    {
                        Architecture = Architecture.X64,
                        InstallerType = InstallerType.Msi,
                        Scope = Scope.User,
                    },
                    new()
                    {
                        Architecture = Architecture.X64,
                        InstallerType = InstallerType.Msi,
                        Scope = Scope.Machine,
                    },
                ],
            },
        };

        AssetMappingPlan plan = AssetMappingPlanner.CreatePlan(Request([asset]));

        Assert.True(plan.CanApply);
        Assert.Equal(
            [Scope.User, Scope.Machine],
            plan.Decisions.Select(static decision => decision.Installer!.Scope).Order());
    }

    [Fact]
    public void Correlated_multi_architecture_shapes_do_not_conflict_with_each_other()
    {
        DiscoveredAsset asset = Asset("tool.msixbundle", InstallerType.Msix, Architecture.X64);
        asset = asset with
        {
            Analysis = asset.Analysis! with
            {
                InstallerShapes =
                [
                    new()
                    {
                        Architecture = Architecture.X86,
                        InstallerType = InstallerType.Msix,
                    },
                    new()
                    {
                        Architecture = Architecture.X64,
                        InstallerType = InstallerType.Msix,
                    },
                ],
            },
        };

        AssetMappingPlan plan = AssetMappingPlanner.CreatePlan(Request([asset]));

        Assert.True(plan.CanApply);
        Assert.Collection(
            plan.Decisions.Select(static decision => decision.Installer!.Architecture).Order(),
            architecture => Assert.Equal(Architecture.X86, architecture),
            architecture => Assert.Equal(Architecture.X64, architecture));
    }

    [Fact]
    public void Forced_architecture_does_not_authorize_unrelated_type_rewrite()
    {
        PackageIdentifier package = new("Vendor.Product");
        PreviousInstallerEntry previous = Previous(
            0,
            "https://old.test/tool.exe",
            Architecture.X64,
            InstallerType.Exe);
        DiscoveredAsset asset = Asset("tool-x64-portable.exe", InstallerType.Portable, Architecture.X64);
        var packs = new OverridePackSet(
        [
            new OverridePack
            {
                PackageIdentifier = package,
                ForcedArchitectures =
                [
                    new()
                    {
                        AssetPattern = "*",
                        Architecture = Architecture.X64,
                        SourceEvidence = "test",
                    },
                ],
            },
        ]);
        AssetMappingRequest request = Request([asset], [previous]) with
        {
            PackageIdentifier = package,
            OverridePacks = packs,
        };

        AssetMappingPlan plan = AssetMappingPlanner.CreatePlan(request);

        Assert.False(plan.CanApply);
        Assert.Contains(plan.Diagnostics, static diagnostic => diagnostic.Code == "MAP_STRUCTURAL_REWRITE");
    }

    [Fact]
    public void Fresh_scope_and_locale_evidence_can_fill_unspecified_previous_values()
    {
        PreviousInstallerEntry previous = Previous(
            0,
            "https://old.test/tool-x64.msi",
            Architecture.X64,
            InstallerType.Msi);
        DiscoveredAsset asset = Asset("tool-x64.msi", InstallerType.Msi, Architecture.X64);
        asset = asset with
        {
            Analysis = asset.Analysis! with
            {
                InstallerShapes =
                [
                    new()
                    {
                        Architecture = Architecture.X64,
                        InstallerType = InstallerType.Msi,
                        Scope = Scope.User,
                        InstallerLocale = new LanguageTag("en-US"),
                    },
                ],
            },
        };

        AssetMappingPlan plan = AssetMappingPlanner.CreatePlan(Request([asset], [previous]));

        Assert.True(plan.CanApply);
        PlannedInstaller installer = Assert.Single(plan.Decisions).Installer!;
        Assert.Equal(Scope.User, installer.Scope);
        Assert.Equal(new LanguageTag("en-US"), installer.InstallerLocale);
    }

    [Fact]
    public void Fresh_scope_evidence_cannot_replace_an_explicit_previous_scope_without_approval()
    {
        PreviousInstallerEntry previous = Previous(
            0,
            "https://old.test/tool-x64.msi",
            Architecture.X64,
            InstallerType.Msi) with
        {
            Scope = Scope.Machine,
        };
        DiscoveredAsset asset = Asset("tool-x64.msi", InstallerType.Msi, Architecture.X64);
        asset = asset with
        {
            Analysis = asset.Analysis! with
            {
                InstallerShapes =
                [
                    new()
                    {
                        Architecture = Architecture.X64,
                        InstallerType = InstallerType.Msi,
                        Scope = Scope.User,
                    },
                ],
            },
        };

        AssetMappingPlan plan = AssetMappingPlanner.CreatePlan(Request([asset], [previous]));

        Assert.False(plan.CanApply);
        Assert.Contains(plan.Diagnostics, static diagnostic => diagnostic.Code == "MAP_STRUCTURAL_REWRITE");
    }

    [Fact]
    public void Fresh_direct_executable_analysis_requires_approval_to_clear_declared_nested_state()
    {
        PreviousInstallerEntry previous = Previous(
            0,
            "https://old.test/tool.exe",
            Architecture.X64,
            InstallerType.Portable) with
        {
            NestedInstallerType = InstallerType.Portable,
            NestedInstallerFiles = [new("tool.exe", "tool")],
        };
        DiscoveredAsset asset = Asset("tool.exe", InstallerType.Portable, Architecture.X64);

        AssetMappingPlan plan = AssetMappingPlanner.CreatePlan(Request([asset], [previous]));

        Assert.False(plan.CanApply);
        Assert.Contains(plan.Diagnostics, static diagnostic => diagnostic.Code == "MAP_STRUCTURAL_REWRITE");
        Assert.Contains(plan.UnresolvedQuestions, static question => question.Code == "MAP_STRUCTURAL_REWRITE");
    }

    [Fact]
    public void Fresh_direct_executable_analysis_still_requires_approval_to_replace_a_zip_layout()
    {
        PreviousInstallerEntry previous = Previous(
            0,
            "https://old.test/tool.zip",
            Architecture.X64,
            InstallerType.Zip) with
        {
            NestedInstallerType = InstallerType.Portable,
            NestedInstallerFiles = [new("tool.exe", "tool")],
        };
        DiscoveredAsset asset = Asset("tool.exe", InstallerType.Portable, Architecture.X64);

        AssetMappingPlan plan = AssetMappingPlanner.CreatePlan(Request([asset], [previous]));

        Assert.False(plan.CanApply);
        Assert.Contains(plan.Diagnostics, static diagnostic => diagnostic.Code == "MAP_STRUCTURAL_REWRITE");
    }

    [Fact]
    public void Analyzer_selected_multiple_nested_files_are_preserved()
    {
        DiscoveredAsset asset = Asset("tool-x64.zip", InstallerType.Zip, Architecture.X64);
        asset = asset with
        {
            Analysis = asset.Analysis! with
            {
                InstallerShapes =
                [
                    new()
                    {
                        Architecture = Architecture.X64,
                        InstallerType = InstallerType.Zip,
                        NestedInstallerType = InstallerType.Portable,
                        NestedInstallerFiles =
                        [
                            new("bin/tool.exe", "tool"),
                            new("bin/helper.exe", "tool-helper"),
                        ],
                    },
                ],
                ArchiveEntries = ["bin/tool.exe", "bin/helper.exe"],
                NestedInstallerCandidates = ["bin/tool.exe", "bin/helper.exe"],
            },
        };

        AssetMappingPlan plan = AssetMappingPlanner.CreatePlan(Request([asset]));

        PlannedInstaller installer = Assert.Single(plan.Decisions).Installer!;
        Assert.True(plan.CanApply);
        Assert.Equal(InstallerType.Portable, installer.NestedInstallerType);
        Assert.Equal(2, installer.NestedInstallerFiles.Length);
    }

    [Fact]
    public void Changed_hash_at_stable_url_requires_explicit_approval()
    {
        DiscoveredAsset asset = Asset("tool-x64.exe", InstallerType.Exe, Architecture.X64);
        PreviousInstallerEntry previous = Previous(
            0,
            asset.DownloadUri.AbsoluteUri,
            Architecture.X64,
            InstallerType.Exe);

        AssetMappingPlan blocked = AssetMappingPlanner.CreatePlan(Request([asset], [previous]));
        AssetMappingPlan approved = AssetMappingPlanner.CreatePlan(Request([asset], [previous]) with
        {
            AllowStableUrlContentChange = true,
        });

        Assert.False(blocked.CanApply);
        Assert.Contains(blocked.Diagnostics, static diagnostic => diagnostic.Code == "CONTENT_CHANGED_AT_STABLE_URL");
        Assert.True(approved.CanApply);
    }

    [Fact]
    public void Same_extension_changed_url_requires_fresh_analysis()
    {
        PreviousInstallerEntry previous = Previous(
            0,
            "https://old.test/1.0.0/tool-x64.exe",
            Architecture.X64,
            InstallerType.Exe);
        DiscoveredAsset asset = Asset("tool-x64.exe", InstallerType.Exe, Architecture.X64) with
        {
            Analysis = null,
        };

        AssetMappingPlan plan = AssetMappingPlanner.CreatePlan(Request([asset], [previous]));

        Assert.False(plan.CanApply);
        Assert.Contains(plan.Diagnostics, static diagnostic => diagnostic.Code == "MAP_REANALYSIS_REQUIRED");
    }

    [Fact]
    public void Nested_installer_type_rewrite_requires_structural_approval()
    {
        PreviousInstallerEntry previous = Previous(
            0,
            "https://old.test/1.0.0/tool-x64.zip",
            Architecture.X64,
            InstallerType.Zip) with
        {
            NestedInstallerType = InstallerType.Portable,
            NestedInstallerFiles = [new("tool.exe", "tool")],
        };
        DiscoveredAsset asset = Asset("tool-x64.zip", InstallerType.Zip, Architecture.X64);
        asset = asset with
        {
            Analysis = asset.Analysis! with
            {
                InstallerShapes =
                [
                    new()
                    {
                        Architecture = Architecture.X64,
                        InstallerType = InstallerType.Zip,
                        NestedInstallerType = InstallerType.Exe,
                        NestedInstallerFiles = [new("tool.exe", null)],
                    },
                ],
                ArchiveEntries = ["tool.exe"],
                NestedInstallerCandidates = ["tool.exe"],
            },
        };

        AssetMappingPlan plan = AssetMappingPlanner.CreatePlan(Request([asset], [previous]));

        Assert.False(plan.CanApply);
        Assert.Contains(plan.Diagnostics, static diagnostic => diagnostic.Code == "MAP_STRUCTURAL_REWRITE");
    }

    [Fact]
    public void Archive_path_dependency_rewrite_requires_structural_approval()
    {
        PreviousInstallerEntry previous = Previous(
            0,
            "https://old.test/1.0.0/tool-x64.zip",
            Architecture.X64,
            InstallerType.Zip) with
        {
            NestedInstallerType = InstallerType.Portable,
            NestedInstallerFiles = [new("tool.exe", "tool")],
            ArchiveBinariesDependOnPath = true,
        };
        DiscoveredAsset asset = Asset("tool-x64.zip", InstallerType.Zip, Architecture.X64);
        asset = asset with
        {
            Analysis = asset.Analysis! with
            {
                InstallerShapes =
                [
                    new()
                    {
                        Architecture = Architecture.X64,
                        InstallerType = InstallerType.Zip,
                        NestedInstallerType = InstallerType.Portable,
                        NestedInstallerFiles = [new("tool.exe", "tool")],
                        ArchiveBinariesDependOnPath = false,
                    },
                ],
                ArchiveEntries = ["tool.exe"],
                NestedInstallerCandidates = ["tool.exe"],
                ArchiveBinariesDependOnPath = false,
            },
        };

        AssetMappingPlan plan = AssetMappingPlanner.CreatePlan(Request([asset], [previous]));

        Assert.False(plan.CanApply);
        Assert.Contains(plan.Diagnostics, static diagnostic => diagnostic.Code == "MAP_STRUCTURAL_REWRITE");
    }

    [Fact]
    public void New_asset_with_mismatched_filename_version_blocks_apply()
    {
        DiscoveredAsset asset = Asset("tool-1.5.0-x64.exe", InstallerType.Exe, Architecture.X64);

        AssetMappingPlan plan = AssetMappingPlanner.CreatePlan(Request([asset], version: "2.0.0"));

        Assert.False(plan.CanApply);
        Assert.Contains(plan.Diagnostics, static diagnostic => diagnostic.Code == "MAP_VERSION_DISCONTINUITY");
    }

    [Theory]
    [InlineData("26.7.0-0", "v26.7.0-0")]
    [InlineData("1.2.3-beta.1", "V1_2_3-BETA_1")]
    [InlineData("1.2.3-rc2", "v1.2.3-rc2")]
    [InlineData("1.2.3+build.5", "v1.2.3%2Bbuild.5")]
    [InlineData("1.2.3-dev.4", "v1.2.3-dev.4")]
    [InlineData("1.2.3-dev", "v1.2.3-dev_x64")]
    public void Exact_suffixed_target_version_in_release_path_does_not_report_discontinuity(
        string version,
        string urlToken)
    {
        DiscoveredAsset asset = AtUrl(
            Asset("Hoppscotch_win_x64.msi", InstallerType.Msi, Architecture.X64),
            $"https://github.com/hoppscotch/releases/releases/download/{urlToken}/Hoppscotch_win_x64.msi");

        AssetMappingPlan plan = AssetMappingPlanner.CreatePlan(Request([asset], version: version));

        Assert.DoesNotContain(
            plan.Diagnostics,
            static diagnostic => diagnostic.Code == "MAP_VERSION_DISCONTINUITY");
    }

    [Theory]
    [InlineData("1.2.3-rc1", "v1.2.3-rc1-qt6")]
    [InlineData("1.2.3-beta", "v1.2.3-beta-gtk3")]
    [InlineData("1.2.3-5", "v1.2.3-5-signed")]
    public void Prerelease_artifact_qualifier_does_not_report_discontinuity(
        string version,
        string urlToken)
    {
        DiscoveredAsset asset = AtUrl(
            Asset("tool-x64.exe", InstallerType.Exe, Architecture.X64),
            $"https://example.test/download/{urlToken}/tool-x64.exe");

        AssetMappingPlan plan = AssetMappingPlanner.CreatePlan(Request([asset], version: version));

        Assert.DoesNotContain(
            plan.Diagnostics,
            static diagnostic => diagnostic.Code == "MAP_VERSION_DISCONTINUITY");
    }

    [Theory]
    [InlineData("v2026.12.07.0d730cb/RobloxStudioModManager.exe")]
    [InlineData("v2026.12.07.0d730cb/RobloxStudioModManager-2026.12.07.0d730cb-x64.exe")]
    [InlineData("latest/RobloxStudioModManager_2026_12_07_0d730cb.exe")]
    public void Exact_target_version_with_dotted_hash_does_not_report_discontinuity(string path)
    {
        DiscoveredAsset asset = AtUrl(
            Asset("RobloxStudioModManager.exe", InstallerType.Portable, Architecture.X64),
            $"https://example.test/download/{path}");

        AssetMappingPlan plan = AssetMappingPlanner.CreatePlan(Request([asset], version: "2026.12.07.0d730cb"));

        Assert.True(plan.CanApply);
        Assert.DoesNotContain(
            plan.Diagnostics,
            static diagnostic => diagnostic.Code == "MAP_VERSION_DISCONTINUITY");
    }

    [Theory]
    [InlineData("v2026.12.07/tool.exe")]
    [InlineData("v2026.12.07.1a2b3c4/tool.exe")]
    [InlineData("v2026.12.07.0d730cbf/tool.exe")]
    [InlineData("v2026.12.07.0d730cb.5/tool.exe")]
    [InlineData("v2026.12.07.0d730cb-beta/tool.exe")]
    [InlineData("v2026.12.07.0d730cb/tool-2026.12.07.exe")]
    [InlineData("v2026.12.07.0d730cb/tool-2026.12.exe")]
    public void Different_or_shorter_version_than_dotted_hash_target_still_reports_discontinuity(string path)
    {
        DiscoveredAsset asset = AtUrl(
            Asset("tool.exe", InstallerType.Portable, Architecture.X64),
            $"https://example.test/download/{path}");

        AssetMappingPlan plan = AssetMappingPlanner.CreatePlan(Request([asset], version: "2026.12.07.0d730cb"));

        Assert.False(plan.CanApply);
        Assert.Contains(
            plan.Diagnostics,
            static diagnostic => diagnostic.Code == "MAP_VERSION_DISCONTINUITY");
    }

    [Fact]
    public void Different_release_path_version_still_reports_discontinuity()
    {
        DiscoveredAsset asset = AtUrl(
            Asset("MRA.Installer.msi", InstallerType.Msi, Architecture.X64),
            "https://github.com/jadquir/MRA/releases/download/0.111/MRA.Installer.msi");

        AssetMappingPlan plan = AssetMappingPlanner.CreatePlan(Request([asset], version: "0.2"));

        Assert.Contains(
            plan.Diagnostics,
            static diagnostic => diagnostic.Code == "MAP_VERSION_DISCONTINUITY"
                && diagnostic.Message.Contains("'0.111'", StringComparison.Ordinal)
                && diagnostic.Message.Contains("'0.2'", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("Converseen-0.15.2.7-1-win64-setup.msi", "0.15.2.7")]
    [InlineData("meson-1.12.0-64.msi", "1.12.0")]
    public void Vendor_revision_suffix_on_the_url_side_does_not_report_discontinuity(
        string fileName,
        string version)
    {
        DiscoveredAsset asset = Asset(fileName, InstallerType.Msi, Architecture.X64);

        AssetMappingPlan plan = AssetMappingPlanner.CreatePlan(Request([asset], version: version));

        Assert.DoesNotContain(
            plan.Diagnostics,
            static diagnostic => diagnostic.Code is "MAP_VERSION_DISCONTINUITY" or "MAP_VERSION_AMBIGUOUS");
    }

    [Fact]
    public void Zero_padded_release_path_version_is_equivalent_for_continuity()
    {
        PreviousInstallerEntry previous = Previous(
            0,
            "https://github.com/urlscan/urlscan-cli/releases/download/v2026.08.17/urlscan-cli_Windows_x86_64.zip",
            Architecture.X64,
            InstallerType.Zip) with
        {
            PackageVersion = new("2026.8.17"),
        };
        DiscoveredAsset candidate = Asset("urlscan-cli_Windows_x86_64.zip", InstallerType.Zip, Architecture.X64);
        candidate = AtUrl(
            candidate,
            "https://github.com/urlscan/urlscan-cli/releases/download/v2026.08.18/urlscan-cli_Windows_x86_64.zip");

        AssetMappingPlan plan = AssetMappingPlanner.CreatePlan(Request(
            [candidate],
            [previous],
            version: "2026.8.18"));

        Assert.DoesNotContain(
            plan.Diagnostics,
            static diagnostic => diagnostic.Code is "MAP_VERSION_DISCONTINUITY" or "MAP_VERSION_AMBIGUOUS");
    }

    [Fact]
    public void Glued_product_name_version_matches_release_path_version()
    {
        DiscoveredAsset asset = AtUrl(
            Asset("AlbayanV6.2.0.exe", InstallerType.Exe, Architecture.X64),
            "https://example.test/download/6.2.0/AlbayanV6.2.0.exe");

        AssetMappingPlan plan = AssetMappingPlanner.CreatePlan(Request([asset], version: "6.2.0"));

        Assert.DoesNotContain(
            plan.Diagnostics,
            static diagnostic => diagnostic.Code is "MAP_VERSION_DISCONTINUITY" or "MAP_VERSION_AMBIGUOUS");
    }

    [Theory]
    [InlineData("v1.2.3-dev.4")]
    [InlineData("v1.2.3-dev-4")]
    public void Shorter_target_suffix_does_not_match_longer_url_suffix(string urlToken)
    {
        DiscoveredAsset asset = AtUrl(
            Asset("tool-x64.exe", InstallerType.Exe, Architecture.X64),
            $"https://example.test/download/{urlToken}/tool-x64.exe");

        AssetMappingPlan plan = AssetMappingPlanner.CreatePlan(Request([asset], version: "1.2.3-dev"));

        Assert.Contains(
            plan.Diagnostics,
            static diagnostic => diagnostic.Code == "MAP_VERSION_DISCONTINUITY");
    }

    [Theory]
    [InlineData("2.0.0")]
    [InlineData("2.0.0-beta.1")]
    public void Filename_version_mismatch_is_not_masked_by_release_path(string version)
    {
        DiscoveredAsset asset = Asset("tool-1.5.0-x64.exe", InstallerType.Exe, Architecture.X64);
        string url = $"https://example.test/download/{version}/tool-1.5.0-x64.exe";
        asset = asset with
        {
            DownloadUri = new(url),
            Content = asset.Content! with
            {
                InitialUrl = url,
                FinalUrl = url,
            },
        };
        asset = asset with
        {
            Analysis = asset.Analysis! with
            {
                AnalyzedUrl = asset.Content!.FinalUrl,
            },
        };

        AssetMappingPlan plan = AssetMappingPlanner.CreatePlan(Request([asset], version: version));

        Assert.False(plan.CanApply);
        Assert.Contains(plan.Diagnostics, static diagnostic => diagnostic.Code == "MAP_VERSION_DISCONTINUITY");
    }

    [Fact]
    public void Asset_mapping_override_resolves_architecture_conflict()
    {
        PackageIdentifier package = new("Vendor.Product");
        DiscoveredAsset asset = Asset(
            "tool-x64-arm64.exe",
            InstallerType.Exe,
            Architecture.X64);
        var packs = new OverridePackSet(
        [
            new OverridePack
            {
                PackageIdentifier = package,
                AssetMappings =
                [
                    new()
                    {
                        AssetPattern = "*",
                        Entry = "installer",
                        Architecture = Architecture.Arm64,
                        InstallerType = InstallerType.Exe,
                    },
                ],
            },
        ]);

        AssetMappingPlan plan = AssetMappingPlanner.CreatePlan(Request([asset]) with
        {
            PackageIdentifier = package,
            OverridePacks = packs,
        });

        Assert.True(plan.CanApply);
        Assert.Equal(Architecture.Arm64, Assert.Single(plan.Decisions).Installer?.Architecture);
        Assert.Contains(
            plan.Diagnostics,
            static diagnostic => diagnostic.Code == "ARCH_CONFLICT"
                && diagnostic.Severity == AssetMappingDiagnosticSeverity.Warning);
    }

    [Fact]
    public void Duplicate_effective_installer_keys_block_apply()
    {
        DiscoveredAsset first = Asset("tool-one-x64.exe", InstallerType.Exe, Architecture.X64);
        DiscoveredAsset second = Asset("tool-two-long-x64.exe", InstallerType.Exe, Architecture.X64);

        AssetMappingPlan plan = AssetMappingPlanner.CreatePlan(Request([first, second]));

        Assert.False(plan.CanApply);
        Assert.Contains(plan.Diagnostics, static diagnostic => diagnostic.Code == "MAP_DUPLICATE_INSTALLER_KEY");
    }

    [Fact]
    public void Distinct_previous_urls_cannot_collapse_to_one_bundle_without_approval()
    {
        PreviousInstallerEntry x86 = Previous(
            0,
            "https://old.test/tool-x86.msix",
            Architecture.X86,
            InstallerType.Msix);
        PreviousInstallerEntry x64 = Previous(
            1,
            "https://old.test/tool-x64.msix",
            Architecture.X64,
            InstallerType.Msix);
        DiscoveredAsset bundle = Asset("tool.msixbundle", InstallerType.Msix, Architecture.X64);
        bundle = bundle with
        {
            Analysis = bundle.Analysis! with
            {
                InstallerShapes =
                [
                    new() { Architecture = Architecture.X86, InstallerType = InstallerType.Msix },
                    new() { Architecture = Architecture.X64, InstallerType = InstallerType.Msix },
                ],
            },
        };

        AssetMappingPlan plan = AssetMappingPlanner.CreatePlan(Request([bundle], [x86, x64]));

        Assert.False(plan.CanApply);
        Assert.Contains(plan.Diagnostics, static diagnostic => diagnostic.Code == "MAP_DUPLICATE_ASSET");
    }

    [Fact]
    public void Explicit_rewrite_can_replace_preserved_same_url_layout()
    {
        Uri shared = new("https://example.test/2.0.0/tool-x64.exe");
        ImmutableArray<PreviousInstallerEntry> previous =
        [
            Previous(0, shared.AbsoluteUri, Architecture.X86, InstallerType.Exe),
            Previous(1, shared.AbsoluteUri, Architecture.X64, InstallerType.Exe),
        ];
        DiscoveredAsset asset = Asset("tool-x64.exe", InstallerType.Exe, Architecture.X64);

        AssetMappingPlan plan = AssetMappingPlanner.CreatePlan(Request([asset], previous) with
        {
            AllowStructuralRewrite = true,
            AllowStableUrlContentChange = true,
        });

        Assert.True(plan.CanApply);
        Assert.Single(plan.Decisions, static decision => decision.Kind == AssetMappingDecisionKind.Removed);
        Assert.Equal(
            Architecture.X64,
            Assert.Single(plan.Decisions, static decision => decision.Installer is not null).Installer!.Architecture);
    }

    [Fact]
    public void Shared_url_architecture_layout_is_preserved_across_versioned_url_change()
    {
        Uri oldShared = new("https://example.test/1.0.0/tool-x64.exe");
        ImmutableArray<PreviousInstallerEntry> previous =
        [
            Previous(0, oldShared.AbsoluteUri, Architecture.X86, InstallerType.Exe),
            Previous(1, oldShared.AbsoluteUri, Architecture.X64, InstallerType.Exe),
        ];
        DiscoveredAsset asset = Asset("tool-x64.exe", InstallerType.Exe, Architecture.X64);

        AssetMappingPlan plan = AssetMappingPlanner.CreatePlan(Request([asset], previous));

        Assert.True(plan.CanApply);
        Assert.Collection(
            plan.Decisions.Select(static decision => decision.Installer!.Architecture).Order(),
            architecture => Assert.Equal(Architecture.X86, architecture),
            architecture => Assert.Equal(Architecture.X64, architecture));
        Assert.All(
            plan.Decisions,
            decision => Assert.Equal(asset.DownloadUri, decision.Installer!.Url));
    }

    [Fact]
    public void Distinct_same_url_scope_overrides_map_to_matching_previous_entries()
    {
        Uri oldShared = new("https://example.test/1.0.0/zero-install.exe");
        ImmutableArray<PreviousInstallerEntry> previous =
        [
            Previous(0, oldShared.AbsoluteUri, Architecture.X86, InstallerType.Portable) with
            {
                Scope = Scope.User,
            },
            Previous(1, oldShared.AbsoluteUri, Architecture.X86, InstallerType.Portable) with
            {
                Scope = Scope.Machine,
            },
        ];
        DiscoveredAsset asset = Asset("zero-install.exe", InstallerType.Portable, Architecture.X86);

        AssetMappingPlan plan = AssetMappingPlanner.CreatePlan(Request([asset], previous) with
        {
            UrlOverrides =
            [
                new(asset.DownloadUri, Architecture.X86, Scope.User, null),
                new(asset.DownloadUri, Architecture.X86, Scope.Machine, null),
            ],
        });

        Assert.True(plan.CanApply);
        Assert.Collection(
            plan.Decisions.OrderBy(static decision => decision.PreviousPosition),
            decision =>
            {
                Assert.Equal(0, decision.PreviousPosition);
                Assert.Equal(Scope.User, decision.Installer!.Scope);
                Assert.Equal(asset.DownloadUri, decision.Installer.Url);
            },
            decision =>
            {
                Assert.Equal(1, decision.PreviousPosition);
                Assert.Equal(Scope.Machine, decision.Installer!.Scope);
                Assert.Equal(asset.DownloadUri, decision.Installer.Url);
            });
    }

    [Fact]
    public void Shared_url_scope_layout_is_inherited_from_one_plain_asset()
    {
        Uri oldShared = new("https://example.test/1.0.0/zero-install.exe");
        ImmutableArray<PreviousInstallerEntry> previous =
        [
            Previous(0, oldShared.AbsoluteUri, Architecture.X86, InstallerType.Portable) with
            {
                Scope = Scope.User,
            },
            Previous(1, oldShared.AbsoluteUri, Architecture.X86, InstallerType.Portable) with
            {
                Scope = Scope.Machine,
            },
        ];
        DiscoveredAsset asset = Asset("zero-install.exe", InstallerType.Portable, Architecture.X86);

        AssetMappingPlan plan = AssetMappingPlanner.CreatePlan(Request([asset], previous));

        Assert.True(plan.CanApply);
        Assert.Equal(
            [Scope.User, Scope.Machine],
            plan.Decisions.Select(static decision => decision.Installer!.Scope).Order());
        Assert.All(plan.Decisions, decision => Assert.Equal(asset.DownloadUri, decision.Installer!.Url));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Distinct_same_url_architecture_overrides_map_to_matching_previous_entries(
        bool allowStructuralRewrite)
    {
        DiscoveredAsset asset = UniversalInstaller("tool-setup.exe", Architecture.X64, Architecture.Arm64);

        AssetMappingPlan plan = AssetMappingPlanner.CreatePlan(
            Request([asset], SharedArchitectures(Architecture.X64, Architecture.X86, Architecture.Arm64)) with
            {
                AllowStructuralRewrite = allowStructuralRewrite,
                UrlOverrides =
                [
                    new(asset.DownloadUri, Architecture.Arm64, null, null),
                    new(asset.DownloadUri, Architecture.X64, null, null),
                    new(asset.DownloadUri, Architecture.X86, null, null),
                ],
            });

        Assert.True(plan.CanApply);
        Assert.Equal(
            [(0, Architecture.X64), (1, Architecture.X86), (2, Architecture.Arm64)],
            plan.Decisions.Select(static decision =>
                (decision.PreviousPosition!.Value, decision.Installer!.Architecture)));
        Assert.All(plan.Decisions, decision => Assert.Equal(asset.DownloadUri, decision.Installer!.Url));
    }

    [Fact]
    public void Same_url_architecture_overrides_select_the_archive_payload_of_their_architecture()
    {
        DiscoveredAsset asset = F95CheckerAsset();

        AssetMappingPlan plan = AssetMappingPlanner.CreatePlan(Request([asset]) with
        {
            UrlOverrides =
            [
                new(asset.DownloadUri, Architecture.X64, null, null),
                new(asset.DownloadUri, Architecture.Arm64, null, null),
            ],
        });

        Assert.Equal(2, plan.Decisions.Length);
        PlannedInstaller arm64 = Assert.Single(
            plan.Decisions,
            static decision => decision.Installer?.Architecture == Architecture.Arm64).Installer!;
        Assert.Equal(
            "lib/QtWebEngineProcess.exe",
            Assert.Single(arm64.NestedInstallerFiles).RelativeFilePath);
        PlannedInstaller x64 = Assert.Single(
            plan.Decisions,
            static decision => decision.Installer?.Architecture == Architecture.X64).Installer!;
        Assert.DoesNotContain(
            x64.NestedInstallerFiles,
            static file => file.RelativeFilePath == "lib/QtWebEngineProcess.exe");
    }

    [Fact]
    public void Neutral_and_concrete_same_url_overrides_remain_ambiguous()
    {
        DiscoveredAsset asset = UniversalInstaller("tool-setup.exe", Architecture.X64, Architecture.Arm64);

        AssetMappingPlan plan = AssetMappingPlanner.CreatePlan(Request([asset]) with
        {
            UrlOverrides =
            [
                new(asset.DownloadUri, Architecture.Neutral, null, null),
                new(asset.DownloadUri, Architecture.X64, null, null),
            ],
        });

        Assert.False(plan.CanApply);
        Assert.Contains(plan.Diagnostics, static diagnostic => diagnostic.Code == "URL_OVERRIDE_AMBIGUOUS");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Shared_architecture_layout_is_inherited_when_payloads_confirm_it(bool allowStructuralRewrite)
    {
        DiscoveredAsset asset = UniversalInstaller(
            "tool-universal-setup.exe",
            Architecture.X64,
            Architecture.X86,
            Architecture.Arm64);

        AssetMappingPlan plan = AssetMappingPlanner.CreatePlan(
            Request([asset], SharedArchitectures(Architecture.X64, Architecture.X86, Architecture.Arm64)) with
            {
                AllowStructuralRewrite = allowStructuralRewrite,
            });

        Assert.True(plan.CanApply);
        Assert.Empty(plan.UnresolvedQuestions);
        Assert.Contains(plan.Diagnostics, static diagnostic => diagnostic.Code == "ARCH_LAYOUT_INHERITED");
        Assert.Equal(
            [Architecture.X64, Architecture.X86, Architecture.Arm64],
            plan.Decisions.Select(static decision => decision.Installer!.Architecture));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Shared_architecture_layout_is_inherited_from_a_bundle_named_after_it(bool allowStructuralRewrite)
    {
        AssetMappingPlan plan = AssetMappingPlanner.CreatePlan(
            Request(
                [Bundle("Tool_x64_ARM64.msixbundle", Architecture.X64, Architecture.Arm64)],
                SharedArchitectures(InstallerType.Msix, Architecture.X64, Architecture.Arm64)) with
            {
                AllowStructuralRewrite = allowStructuralRewrite,
            });

        Assert.True(plan.CanApply);
        Assert.Equal(
            [Architecture.X64, Architecture.Arm64],
            plan.Decisions.Select(static decision => decision.Installer!.Architecture));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Shared_architecture_layout_stops_when_an_architecture_is_gone_or_new(bool allowStructuralRewrite)
    {
        DiscoveredAsset[] assets =
        [
            // x86 exists only in the outer stub, which is not evidence for an x86 application.
            UniversalInstaller("tool-setup.exe", Architecture.X64, Architecture.Arm64),
            UniversalInstaller("tool-setup.exe", Architecture.X64, Architecture.X86, Architecture.Arm64, Architecture.Arm),
            UniversalInstaller("tool-x64-arm64-setup.exe", Architecture.X64, Architecture.X86, Architecture.Arm64),
            Bundle("Tool_x64_x86_ARM64.msixbundle", Architecture.X64, Architecture.Arm64),
        ];
        foreach (DiscoveredAsset asset in assets)
        {
            InstallerType type = asset.Analysis!.InstallerShapes[0].InstallerType!.Value;
            AssetMappingPlan plan = AssetMappingPlanner.CreatePlan(
                Request([asset], SharedArchitectures(type, Architecture.X64, Architecture.X86, Architecture.Arm64)) with
                {
                    AllowStructuralRewrite = allowStructuralRewrite,
                });

            Assert.False(plan.CanApply);
            Assert.Contains(plan.UnresolvedQuestions, static question => question.Code == "ARCH_CONFLICT");
            Assert.DoesNotContain(plan.Diagnostics, static diagnostic => diagnostic.Code == "ARCH_LAYOUT_INHERITED");
        }
    }

    [Fact]
    public void Bundle_without_a_previous_architecture_asks_to_confirm_its_removal()
    {
        AssetMappingPlan plan = AssetMappingPlanner.CreatePlan(Request(
            [Bundle("Tool_x64.msixbundle", Architecture.X64)],
            SharedArchitectures(InstallerType.Msix, Architecture.X64, Architecture.Arm64)));

        Assert.False(plan.CanApply);
        AssetMappingQuestion question = Assert.Single(plan.UnresolvedQuestions);
        Assert.Equal("MAP_REMOVED", question.Code);
        Assert.Equal(1, question.PreviousPosition);
    }

    [Fact]
    public void Shared_architecture_layout_is_not_inherited_with_a_second_asset()
    {
        AssetMappingPlan plan = AssetMappingPlanner.CreatePlan(Request(
            [
                UniversalInstaller("tool-setup.exe", Architecture.X64, Architecture.Arm64),
                UniversalInstaller("tool-other-setup.exe", Architecture.X64, Architecture.Arm64),
            ],
            SharedArchitectures(Architecture.X64, Architecture.Arm64)));

        Assert.False(plan.CanApply);
        Assert.Contains(plan.UnresolvedQuestions, static question => question.Code == "ARCH_CONFLICT");
    }

    [Fact]
    public void Duplicate_or_conflicting_same_url_override_tuples_remain_ambiguous()
    {
        DiscoveredAsset asset = Asset("zero-install.exe", InstallerType.Portable, Architecture.X86);
        var x86User = new UrlOverride(asset.DownloadUri, Architecture.X86, Scope.User, null);
        AssetMappingPlan duplicate = AssetMappingPlanner.CreatePlan(Request([asset]) with
        {
            UrlOverrides = [x86User, x86User],
        });
        AssetMappingPlan conflict = AssetMappingPlanner.CreatePlan(Request([asset]) with
        {
            UrlOverrides =
            [
                x86User,
                new(asset.DownloadUri, null, Scope.User, null),
            ],
        });
        AssetMappingPlan conflictingMetadata = AssetMappingPlanner.CreatePlan(Request([asset]) with
        {
            UrlOverrides =
            [
                x86User,
                new(asset.DownloadUri, Architecture.X86, Scope.User, "2.0.0"),
            ],
        });

        Assert.False(duplicate.CanApply);
        Assert.Contains(
            duplicate.Diagnostics,
            static diagnostic => diagnostic.Code == "URL_OVERRIDE_AMBIGUOUS");
        Assert.DoesNotContain(
            duplicate.Diagnostics,
            static diagnostic => diagnostic.Code == "URL_OVERRIDE_MISSING_EVIDENCE");
        Assert.False(conflict.CanApply);
        Assert.Contains(
            conflict.Diagnostics,
            static diagnostic => diagnostic.Code == "URL_OVERRIDE_AMBIGUOUS");
        Assert.False(conflictingMetadata.CanApply);
        Assert.Contains(
            conflictingMetadata.Diagnostics,
            static diagnostic => diagnostic.Code == "URL_OVERRIDE_AMBIGUOUS");
    }

    [Fact]
    public void Qualified_override_absorbs_duplicate_inferred_shapes_for_plain_asset()
    {
        PreviousInstallerEntry previous = Previous(
            0,
            "https://example.test/1.0.0/F95Checker-Windows.zip",
            Architecture.Neutral,
            InstallerType.Zip) with
        {
            NestedInstallerType = InstallerType.Portable,
            NestedInstallerFiles = [new("F95Checker.exe", null)],
        };
        DiscoveredAsset asset = Asset(
            "F95Checker-Windows.zip",
            InstallerType.Zip,
            Architecture.X64);
        asset = asset with
        {
            Analysis = asset.Analysis! with
            {
                Format = DetectedInstallerFormat.Zip,
                InstallerShapes =
                [
                    new()
                    {
                        Architecture = Architecture.X64,
                        InstallerType = InstallerType.Zip,
                        NestedInstallerType = InstallerType.Portable,
                        NestedInstallerFiles = [new("F95Checker.exe", null)],
                    },
                    new()
                    {
                        Architecture = Architecture.X64,
                        InstallerType = InstallerType.Zip,
                        NestedInstallerType = InstallerType.Portable,
                        NestedInstallerFiles = [new("helper.exe", null)],
                    },
                ],
                ArchiveEntries = ["F95Checker.exe", "helper.exe"],
                NestedInstallerCandidates = ["F95Checker.exe", "helper.exe"],
            },
        };

        AssetMappingPlan plan = AssetMappingPlanner.CreatePlan(Request([asset], [previous]) with
        {
            UrlOverrides = [new(asset.DownloadUri, Architecture.Neutral, null, null)],
        });

        Assert.True(plan.CanApply);
        AssetMappingDecision decision = Assert.Single(plan.Decisions);
        Assert.Equal(Architecture.Neutral, decision.Installer!.Architecture);
        Assert.Equal([new PlannedNestedInstallerFile("F95Checker.exe", null)], decision.Installer.NestedInstallerFiles);
        Assert.DoesNotContain(
            plan.Diagnostics,
            static diagnostic => diagnostic.Code == "MAP_DUPLICATE_INSTALLER_KEY");
    }

    [Fact]
    public void Neutral_override_collapses_multi_architecture_zip_to_one_previous_layout_entry()
    {
        PreviousInstallerEntry previous = Previous(
            0,
            "https://example.test/1.0.0/F95Checker-Windows.zip",
            Architecture.Neutral,
            InstallerType.Zip) with
        {
            NestedInstallerType = InstallerType.Portable,
            NestedInstallerFiles = [new("F95Checker.exe", null)],
        };
        DiscoveredAsset asset = F95CheckerAsset();

        AssetMappingPlan plan = AssetMappingPlanner.CreatePlan(Request([asset], [previous]) with
        {
            UrlOverrides = [new(asset.DownloadUri, Architecture.Neutral, null, null)],
        });

        Assert.True(plan.CanApply);
        AssetMappingDecision decision = Assert.Single(plan.Decisions);
        Assert.Equal(Architecture.Neutral, decision.Installer!.Architecture);
        Assert.Equal(
            [new PlannedNestedInstallerFile("F95Checker.exe", null)],
            decision.Installer.NestedInstallerFiles);
        Assert.DoesNotContain(
            plan.Diagnostics,
            static diagnostic => diagnostic.Code is "MAP_AMBIGUOUS" or "MAP_DUPLICATE_INSTALLER_KEY");
    }

    [Fact]
    public void Unique_multi_architecture_zip_inherits_previous_single_neutral_layout()
    {
        PreviousInstallerEntry previous = Previous(
            0,
            "https://example.test/1.0.0/F95Checker-Windows.zip",
            Architecture.Neutral,
            InstallerType.Zip) with
        {
            NestedInstallerType = InstallerType.Portable,
            NestedInstallerFiles = [new("F95Checker.exe", null)],
        };
        DiscoveredAsset asset = F95CheckerAsset();

        AssetMappingPlan plan = AssetMappingPlanner.CreatePlan(Request([asset], [previous]));

        Assert.True(plan.CanApply);
        AssetMappingDecision decision = Assert.Single(plan.Decisions);
        Assert.Equal(Architecture.Neutral, decision.Installer!.Architecture);
        Assert.Equal(
            [new PlannedNestedInstallerFile("F95Checker.exe", null)],
            decision.Installer.NestedInstallerFiles);
        Assert.DoesNotContain(
            plan.Diagnostics,
            static diagnostic => diagnostic.Code is "MAP_REMOVED" or "MAP_DUPLICATE_INSTALLER_KEY");
    }

    [Fact]
    public void Distinct_neutral_overrides_that_force_one_effective_key_remain_rejected()
    {
        DiscoveredAsset first = Asset(
            "F95Checker-Windows.zip",
            InstallerType.Zip,
            Architecture.X64);
        DiscoveredAsset second = Asset(
            "F95Checker-Portable-Windows.zip",
            InstallerType.Zip,
            Architecture.Arm64);

        AssetMappingPlan plan = AssetMappingPlanner.CreatePlan(Request([first, second]) with
        {
            UrlOverrides =
            [
                new(first.DownloadUri, Architecture.Neutral, null, null),
                new(second.DownloadUri, Architecture.Neutral, null, null),
            ],
        });

        Assert.False(plan.CanApply);
        Assert.Contains(
            plan.Diagnostics,
            static diagnostic => diagnostic.Code == "MAP_DUPLICATE_INSTALLER_KEY");
    }

    [Fact]
    public void Shared_url_layout_does_not_mask_incompatible_concrete_architecture()
    {
        Uri oldShared = new("https://example.test/1.0.0/zero-install.exe");
        ImmutableArray<PreviousInstallerEntry> previous =
        [
            Previous(0, oldShared.AbsoluteUri, Architecture.X86, InstallerType.Portable) with
            {
                Scope = Scope.User,
            },
            Previous(1, oldShared.AbsoluteUri, Architecture.X86, InstallerType.Portable) with
            {
                Scope = Scope.Machine,
            },
        ];
        DiscoveredAsset asset = Asset(
            "zero-install.exe",
            InstallerType.Portable,
            Architecture.Arm64);

        AssetMappingPlan plan = AssetMappingPlanner.CreatePlan(Request([asset], previous));

        Assert.False(plan.CanApply);
        Assert.All(
            plan.Decisions.Where(static decision => decision.PreviousPosition is not null),
            static decision => Assert.Null(decision.Installer));
        Assert.Contains(plan.Diagnostics, static diagnostic => diagnostic.Code == "MAP_REMOVED");
    }

    [Fact]
    public void Entry_targeted_override_retires_other_shared_url_entry()
    {
        PackageIdentifier package = new("Vendor.Product");
        Uri shared = new("https://example.test/1.0.0/tool-x64.exe");
        ImmutableArray<PreviousInstallerEntry> previous =
        [
            Previous(0, shared.AbsoluteUri, Architecture.X86, InstallerType.Exe),
            Previous(1, shared.AbsoluteUri, Architecture.X64, InstallerType.Exe),
        ];
        DiscoveredAsset asset = Asset("tool-x64.exe", InstallerType.Exe, Architecture.X64);
        var packs = new OverridePackSet(
        [
            new OverridePack
            {
                PackageIdentifier = package,
                AssetMappings =
                [
                    new()
                    {
                        AssetPattern = "*",
                        Entry = "x64",
                        Architecture = Architecture.X64,
                        InstallerType = InstallerType.Exe,
                    },
                ],
            },
        ]);

        AssetMappingPlan plan = AssetMappingPlanner.CreatePlan(Request([asset], previous) with
        {
            PackageIdentifier = package,
            OverridePacks = packs,
        });

        Assert.True(plan.CanApply);
        Assert.Single(plan.Decisions, static decision => decision.Kind == AssetMappingDecisionKind.Removed);
        Assert.Equal(
            Architecture.X64,
            Assert.Single(plan.Decisions, static decision => decision.Installer is not null).Installer!.Architecture);
    }

    [Fact]
    public void Entry_targeted_retirement_does_not_approve_unrelated_removal()
    {
        PackageIdentifier package = new("Vendor.Product");
        Uri shared = new("https://example.test/1.0.0/tool-x64.exe");
        ImmutableArray<PreviousInstallerEntry> previous =
        [
            Previous(0, shared.AbsoluteUri, Architecture.X86, InstallerType.Exe),
            Previous(1, shared.AbsoluteUri, Architecture.X64, InstallerType.Exe),
            Previous(
                2,
                "https://example.test/1.0.0/tool-arm64.exe",
                Architecture.Arm64,
                InstallerType.Exe),
        ];
        DiscoveredAsset asset = Asset("tool-x64.exe", InstallerType.Exe, Architecture.X64);
        var packs = new OverridePackSet(
        [
            new OverridePack
            {
                PackageIdentifier = package,
                AssetMappings =
                [
                    new()
                    {
                        AssetPattern = "*",
                        Entry = "x64",
                        Architecture = Architecture.X64,
                        InstallerType = InstallerType.Exe,
                    },
                ],
            },
        ]);

        AssetMappingPlan plan = AssetMappingPlanner.CreatePlan(Request([asset], previous) with
        {
            PackageIdentifier = package,
            OverridePacks = packs,
        });

        Assert.False(plan.CanApply);
        Assert.DoesNotContain(
            plan.UnresolvedQuestions,
            static question => question.PreviousPosition == 0);
        Assert.Contains(
            plan.UnresolvedQuestions,
            static question => question.Code == "MAP_REMOVED"
                && question.PreviousPosition == 2);
    }

    [Fact]
    public void Entry_targeted_retirement_requires_unique_shared_group_assignment()
    {
        PackageIdentifier package = new("Vendor.Product");
        Uri firstShared = new("https://example.test/1.0.0/first-x64.exe");
        Uri secondShared = new("https://example.test/1.0.0/second-x64.exe");
        ImmutableArray<PreviousInstallerEntry> previous =
        [
            Previous(0, firstShared.AbsoluteUri, Architecture.X86, InstallerType.Exe),
            Previous(1, firstShared.AbsoluteUri, Architecture.X64, InstallerType.Exe),
            Previous(2, secondShared.AbsoluteUri, Architecture.X86, InstallerType.Exe),
            Previous(3, secondShared.AbsoluteUri, Architecture.X64, InstallerType.Exe),
        ];
        DiscoveredAsset asset = Asset("tool-x64.exe", InstallerType.Exe, Architecture.X64);
        var packs = new OverridePackSet(
        [
            new OverridePack
            {
                PackageIdentifier = package,
                AssetMappings =
                [
                    new()
                    {
                        AssetPattern = "*",
                        Entry = "x64",
                        Architecture = Architecture.X64,
                        InstallerType = InstallerType.Exe,
                    },
                ],
            },
        ]);

        AssetMappingPlan plan = AssetMappingPlanner.CreatePlan(Request([asset], previous) with
        {
            PackageIdentifier = package,
            OverridePacks = packs,
        });

        Assert.False(plan.CanApply);
        Assert.Contains(
            plan.UnresolvedQuestions,
            static question => question.Code == "MAP_REMOVED"
                && question.PreviousPosition == 0);
        Assert.Contains(
            plan.UnresolvedQuestions,
            static question => question.Code == "MAP_REMOVED"
                && question.PreviousPosition == 2);
    }

    [Fact]
    public void Approved_zip_to_exe_transition_clears_nested_state()
    {
        PreviousInstallerEntry previous = Previous(
            0,
            "https://old.test/1.0.0/tool-x64.zip",
            Architecture.X64,
            InstallerType.Zip) with
        {
            NestedInstallerType = InstallerType.Portable,
            NestedInstallerFiles = [new("bin/tool.exe", "tool")],
            ArchiveBinariesDependOnPath = true,
        };
        DiscoveredAsset asset = Asset("tool-x64.exe", InstallerType.Exe, Architecture.X64);

        AssetMappingPlan plan = AssetMappingPlanner.CreatePlan(Request([asset], [previous]) with
        {
            AllowStructuralRewrite = true,
        });

        PlannedInstaller installer = Assert.Single(plan.Decisions).Installer!;
        Assert.True(plan.CanApply);
        Assert.Null(installer.NestedInstallerType);
        Assert.Empty(installer.NestedInstallerFiles);
        Assert.Null(installer.ArchiveBinariesDependOnPath);
    }

    [Fact]
    public void Explicit_arp_shape_contradiction_requires_structural_approval()
    {
        PreviousInstallerEntry previous = Previous(
            0,
            "https://old.test/1.0.0/tool-x64.exe",
            Architecture.X64,
            InstallerType.Exe) with
        {
            AppsAndFeaturesEntries =
            [
                new("Tool", "Example", "1.0.0", "Tool_is1", null, null),
            ],
        };
        DiscoveredAsset asset = Asset("tool-x64.exe", InstallerType.Exe, Architecture.X64);
        asset = asset with
        {
            Analysis = asset.Analysis! with
            {
                InstallerShapes =
                [
                    new()
                    {
                        Architecture = Architecture.X64,
                        InstallerType = InstallerType.Exe,
                        AppsAndFeaturesEntries = [],
                    },
                ],
            },
        };

        AssetMappingPlan plan = AssetMappingPlanner.CreatePlan(Request([asset], [previous]));

        Assert.False(plan.CanApply);
        Assert.Contains(
            plan.Diagnostics,
            static diagnostic => diagnostic.Code == "MAP_STRUCTURAL_REWRITE");
        Assert.Contains(
            plan.UnresolvedQuestions,
            static question => question.Code == "MAP_STRUCTURAL_REWRITE");
    }

    [Fact]
    public void Distinct_urls_with_identical_content_require_approval()
    {
        DiscoveredAsset first = Asset("tool-x86.exe", InstallerType.Exe, Architecture.X86);
        DiscoveredAsset second = Asset("tool-x64.exe", InstallerType.Exe, Architecture.X64);
        second = second with
        {
            Content = first.Content! with
            {
                InitialUrl = second.DownloadUri.AbsoluteUri,
                FinalUrl = second.DownloadUri.AbsoluteUri,
            },
        };
        second = second with
        {
            Analysis = second.Analysis! with
            {
                AnalyzedContentIdentity = second.Content!.Identity,
                AnalyzedUrl = second.Content.FinalUrl,
            },
        };

        AssetMappingPlan plan = AssetMappingPlanner.CreatePlan(Request([first, second]));

        Assert.False(plan.CanApply);
        Assert.Contains(plan.Diagnostics, static diagnostic => diagnostic.Code == "CONTENT_SHARED_ACROSS_URLS");
    }

    [Fact]
    public void Case_colliding_archive_paths_are_rejected()
    {
        DiscoveredAsset asset = Asset("tool-x64.zip", InstallerType.Zip, Architecture.X64);
        asset = asset with
        {
            Analysis = asset.Analysis! with
            {
                ArchiveEntries = ["Bin/tool.exe", "bin/tool.exe"],
                NestedInstallerCandidates = ["bin/tool.exe"],
            },
        };

        AssetMappingPlan plan = AssetMappingPlanner.CreatePlan(Request([asset]));

        Assert.False(plan.CanApply);
        Assert.Contains(plan.Diagnostics, static diagnostic => diagnostic.Code == "ANALYSIS_EVIDENCE_INVALID");
    }

    [Fact]
    public void Nested_version_templating_does_not_replace_embedded_dependency_version()
    {
        PreviousInstallerEntry previous = Previous(
            0,
            "https://old.test/2.0/tool-x64.zip",
            Architecture.X64,
            InstallerType.Zip) with
        {
            PackageVersion = new("2.0"),
            NestedInstallerType = InstallerType.Portable,
            NestedInstallerFiles = [new("package-2.0/runtime-12.0/tool-2.0.exe", "tool")],
        };
        DiscoveredAsset asset = Asset("tool-3.0-x64.zip", InstallerType.Zip, Architecture.X64);
        asset = asset with
        {
            Analysis = asset.Analysis! with
            {
                InstallerShapes =
                [
                    new()
                    {
                        Architecture = Architecture.X64,
                        InstallerType = InstallerType.Zip,
                        NestedInstallerType = InstallerType.Portable,
                    },
                ],
                ArchiveEntries = ["package-3.0/runtime-12.0/tool-3.0.exe"],
                NestedInstallerCandidates = ["package-3.0/runtime-12.0/tool-3.0.exe"],
            },
        };

        AssetMappingPlan plan = AssetMappingPlanner.CreatePlan(Request([asset], [previous], "3.0"));

        Assert.Equal(
            "package-3.0/runtime-12.0/tool-3.0.exe",
            Assert.Single(Assert.Single(plan.Decisions).Installer!.NestedInstallerFiles).RelativeFilePath);
    }

    [Fact]
    public void Correlated_shape_reordering_produces_identical_plan()
    {
        DiscoveredAsset asset = Asset("tool.msixbundle", InstallerType.Msix, Architecture.X64);
        AnalyzedInstallerShape x86 = new()
        {
            Architecture = Architecture.X86,
            InstallerType = InstallerType.Msix,
        };
        AnalyzedInstallerShape x64 = new()
        {
            Architecture = Architecture.X64,
            InstallerType = InstallerType.Msix,
        };
        DiscoveredAsset forward = asset with
        {
            Analysis = asset.Analysis! with { InstallerShapes = [x86, x64] },
        };
        DiscoveredAsset reversed = asset with
        {
            Analysis = asset.Analysis! with { InstallerShapes = [x64, x86] },
        };

        AssetMappingPlan first = AssetMappingPlanner.CreatePlan(Request([forward]));
        AssetMappingPlan second = AssetMappingPlanner.CreatePlan(Request([reversed]));

        Assert.Equal(first.DeterministicKey, second.DeterministicKey);
    }

    [Fact]
    public void Operating_system_conflict_blocks_apply()
    {
        DiscoveredAsset asset = Asset("tool-windows-linux-x64.zip", InstallerType.Zip, Architecture.X64) with
        {
            HasOperatingSystemConflict = true,
        };

        AssetMappingPlan plan = AssetMappingPlanner.CreatePlan(Request([asset]));

        Assert.False(plan.CanApply);
        Assert.Contains(plan.Diagnostics, static diagnostic => diagnostic.Code == "ASSET_OS_CONFLICT");
    }

    [Fact]
    public void Aggregate_analysis_evidence_is_bounded()
    {
        DiscoveredAsset asset = Asset("tool-x64.zip", InstallerType.Zip, Architecture.X64);
        asset = asset with
        {
            Analysis = asset.Analysis! with
            {
                InstallerShapes =
                [
                    new()
                    {
                        Architecture = Architecture.X64,
                        InstallerType = InstallerType.Zip,
                        NestedInstallerFiles =
                        [
                            .. Enumerable.Range(0, AssetAnalysisEvidence.MaximumEvidenceItems + 1)
                                .Select(index => new PlannedNestedInstallerFile($"bin/tool-{index}.exe", null)),
                        ],
                    },
                ],
            },
        };

        AssetMappingPlan plan = AssetMappingPlanner.CreatePlan(Request([asset]));

        Assert.False(plan.CanApply);
        Assert.Contains(plan.Diagnostics, static diagnostic => diagnostic.Code == "ANALYSIS_EVIDENCE_INVALID");
    }

    [Fact]
    public void Same_url_with_incompatible_types_is_rejected()
    {
        Uri shared = new("https://example.test/tool.exe");
        ImmutableArray<PreviousInstallerEntry> previous =
        [
            Previous(0, shared.AbsoluteUri, Architecture.X64, InstallerType.Exe),
            Previous(1, shared.AbsoluteUri, Architecture.X64, InstallerType.Portable),
        ];
        DiscoveredAsset asset = Asset("tool-x64.exe", InstallerType.Exe, Architecture.X64) with
        {
            DownloadUri = shared,
        };

        AssetMappingPlan plan = AssetMappingPlanner.CreatePlan(Request([asset], previous));

        Assert.False(plan.CanApply);
        Assert.Contains(
            plan.Diagnostics,
            static diagnostic => diagnostic.Code == "MAP_SAME_URL_INCOMPATIBLE_TYPE");
    }

    private static AssetMappingRequest Request(
        ImmutableArray<DiscoveredAsset> assets,
        ImmutableArray<PreviousInstallerEntry> previous = default,
        string version = "2.0.0")
        => new()
        {
            PackageIdentifier = new("Vendor.Product"),
            Version = new(
                new PackageVersion(version),
                PackageVersionSource.PackageOverride,
                EvidenceConfidence.Explicit,
                false,
                [],
                []),
            Assets = assets,
            PreviousInstallers = previous.IsDefault ? [] : previous,
        };

    private static PreviousInstallerEntry Previous(
        int position,
        string url,
        Architecture architecture,
        InstallerType type)
        => new()
        {
            Position = position,
            Url = new(url),
            Sha256 = Hash(position + 1),
            Architecture = architecture,
            InstallerType = type,
            PackageVersion = new("1.0.0"),
        };

    private static DiscoveredAsset NsisAsset(string name)
    {
        DiscoveredAsset asset = Asset(name, InstallerType.Nullsoft, Architecture.X64);
        return asset with
        {
            Analysis = asset.Analysis! with
            {
                Format = DetectedInstallerFormat.Nullsoft,
            },
        };
    }

    private static PreviousInstallerEntry GitHubPrevious(
        int position,
        string assetName,
        Architecture architecture)
        => Previous(
            position,
            $"https://github.com/vcmi/vcmi/releases/download/1.7.3/{assetName}",
            architecture,
            InstallerType.Exe) with
        {
            PackageVersion = new("1.7.3"),
        };

    private static DiscoveredAsset GitHubAsset(
        string owner,
        string repository,
        string version,
        string assetName)
    {
        Uri url = new(
            $"https://github.com/{owner}/{repository}/releases/download/{version}/{assetName}");
        return new()
        {
            ReleaseId = 42,
            ReleaseTag = version,
            ReleaseName = version,
            ReleaseUri = new(
                $"https://github.com/{owner}/{repository}/releases/tag/{version}"),
            IsPrerelease = false,
            AssetId = assetName.GetHashCode(StringComparison.Ordinal),
            AssetName = assetName,
            DownloadUri = url,
            DeclaredContentType = "application/octet-stream",
            DeclaredSize = 0,
            AssetCreatedAt = DateTimeOffset.UnixEpoch,
        };
    }

    private static DiscoveredAsset Asset(
        string name,
        InstallerType type,
        Architecture architecture)
    {
        Uri url = new($"https://example.test/2.0.0/{name}");
        var identity = new DownloadContentIdentity(Hash(name.Length), 1);
        var content = new AssetContentEvidence(
            identity,
            url.AbsoluteUri,
            url.AbsoluteUri,
            "application/octet-stream",
            DateTimeOffset.UnixEpoch);
        return new()
        {
            ReleaseId = 1,
            ReleaseTag = "v2.0.0",
            ReleaseName = "2.0.0",
            ReleaseUri = new("https://example.test/releases/1"),
            IsPrerelease = false,
            ReleasePublishedAt = DateTimeOffset.UnixEpoch,
            AssetId = name.GetHashCode(StringComparison.Ordinal),
            AssetName = name,
            DownloadUri = url,
            DeclaredContentType = "application/octet-stream",
            DeclaredSize = 1,
            AssetCreatedAt = DateTimeOffset.UnixEpoch,
            Content = content,
            Analysis = new AssetAnalysisEvidence
            {
                Format = type switch
                {
                    InstallerType.Zip => DetectedInstallerFormat.Zip,
                    InstallerType.Portable => DetectedInstallerFormat.PortableExe,
                    _ => DetectedInstallerFormat.GenericInstallerExe,
                },
                AnalyzedContentIdentity = identity,
                AnalyzedUrl = url.AbsoluteUri,
                InstallerShapes =
                [
                    new()
                    {
                        Architecture = architecture,
                        InstallerType = type,
                    },
                ],
            },
        };
    }

    private static ImmutableArray<PreviousInstallerEntry> SharedArchitectures(params Architecture[] architectures)
        => SharedArchitectures(InstallerType.Inno, architectures);

    private static ImmutableArray<PreviousInstallerEntry> SharedArchitectures(
        InstallerType type,
        params Architecture[] architectures)
        =>
        [
            .. architectures.Select((architecture, index) =>
                Previous(index, "https://example.test/1.0.0/tool-shared.exe", architecture, type)),
        ];

    private static DiscoveredAsset UniversalInstaller(string name, params Architecture[] payloads)
    {
        DiscoveredAsset asset = Asset(name, InstallerType.Inno, Architecture.X86);
        return asset with
        {
            Analysis = asset.Analysis! with
            {
                Format = DetectedInstallerFormat.InnoSetup,
                InstallerShapes = [new() { InstallerType = InstallerType.Inno }],
                PayloadEvidence =
                [
                    new(name, Architecture.X86, DependencyEvidenceStatus.Ambiguous, ["outer-stub-only:InnoSetup"]),
                    .. payloads.Select(static (architecture, index) => new PayloadPathEvidence(
                        $"inno-payload/{index}.exe",
                        architecture,
                        DependencyEvidenceStatus.Absent,
                        ["inno:embedded-pe"])),
                ],
            },
        };
    }

    private static DiscoveredAsset Bundle(string name, params Architecture[] architectures)
    {
        DiscoveredAsset asset = Asset(name, InstallerType.Msix, Architecture.X64);
        return asset with
        {
            Analysis = asset.Analysis! with
            {
                Format = DetectedInstallerFormat.MsixBundle,
                InstallerShapes =
                [
                    .. architectures.Select(static architecture => new AnalyzedInstallerShape
                    {
                        Architecture = architecture,
                        InstallerType = InstallerType.Msix,
                    }),
                ],
            },
        };
    }

    private static DiscoveredAsset F95CheckerAsset()
    {
        DiscoveredAsset asset = Asset(
            "F95Checker-Windows.zip",
            InstallerType.Zip,
            Architecture.X64);
        return asset with
        {
            Analysis = asset.Analysis! with
            {
                Format = DetectedInstallerFormat.Zip,
                InstallerShapes =
                [
                    new()
                    {
                        Architecture = Architecture.X64,
                        InstallerType = InstallerType.Zip,
                        NestedInstallerType = InstallerType.Portable,
                        NestedInstallerFiles =
                        [
                            new("F95Checker-Debug.exe", null),
                            new("F95Checker.exe", null),
                        ],
                    },
                    new()
                    {
                        Architecture = Architecture.Arm64,
                        InstallerType = InstallerType.Zip,
                        NestedInstallerType = InstallerType.Portable,
                        NestedInstallerFiles = [new("lib/QtWebEngineProcess.exe", null)],
                    },
                ],
                ArchiveEntries =
                [
                    "F95Checker-Debug.exe",
                    "F95Checker.exe",
                    "lib/QtWebEngineProcess.exe",
                ],
                NestedInstallerCandidates =
                [
                    "F95Checker-Debug.exe",
                    "F95Checker.exe",
                    "lib/QtWebEngineProcess.exe",
                ],
            },
        };
    }

    private static DiscoveredAsset AtUrl(DiscoveredAsset asset, string url)
    {
        Uri uri = new(url);
        return asset with
        {
            DownloadUri = uri,
            Content = asset.Content! with
            {
                InitialUrl = uri.AbsoluteUri,
                FinalUrl = uri.AbsoluteUri,
            },
            Analysis = asset.Analysis! with { AnalyzedUrl = uri.AbsoluteUri },
        };
    }

    private static AssetAnalysisEvidence BoundAnalysis(
        DiscoveredAsset asset,
        DetectedInstallerFormat format,
        InstallerType type,
        Architecture? architecture,
        ImmutableArray<string> archiveEntries = default,
        ImmutableArray<string> nestedCandidates = default,
        bool? archiveBinariesDependOnPath = null)
        => new()
        {
            Format = format,
            AnalyzedContentIdentity = asset.Content!.Identity,
            AnalyzedUrl = asset.Content.FinalUrl,
            InstallerShapes =
            [
                new()
                {
                    Architecture = architecture,
                    InstallerType = type,
                    ArchiveBinariesDependOnPath = archiveBinariesDependOnPath,
                },
            ],
            ArchiveEntries = archiveEntries.IsDefault ? [] : archiveEntries,
            NestedInstallerCandidates = nestedCandidates.IsDefault ? [] : nestedCandidates,
            ArchiveBinariesDependOnPath = archiveBinariesDependOnPath,
        };

    private static Sha256Hash Hash(int seed) => new(seed.ToString("X64"));
}
