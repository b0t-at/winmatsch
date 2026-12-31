using WinMatsch.Analysis;
using WinMatsch.Core;
using WinMatsch.Rules.Policy;
using Xunit;

namespace WinMatsch.Rules.Tests.Policy;

public class Arp1VersionTemplateRuleTests
{
    private static readonly Arp1VersionTemplateRule _rule = new();

    private static (PackageManifests Current, PackageManifests Previous) CreateUpdate(
        string previousVersion,
        string currentVersion,
        string? displayName = null,
        string? displayVersion = null)
    {
        Installer currentInstaller = TestManifests.CreateInstaller();
        if (displayName is not null || displayVersion is not null)
        {
            currentInstaller.AppsAndFeaturesEntries =
                [new AppsAndFeaturesEntry { DisplayName = displayName, DisplayVersion = displayVersion }];
        }

        PackageManifests current = TestManifests.Create(currentInstaller);
        var version = new PackageVersion(currentVersion);
        current.Installer.PackageVersion = version;
        current.DefaultLocale.PackageVersion = version;
        current.Version.PackageVersion = version;

        Installer previousInstaller = TestManifests.CreateInstaller();
        previousInstaller.AppsAndFeaturesEntries =
            [new AppsAndFeaturesEntry { DisplayName = displayName, DisplayVersion = displayVersion }];
        PackageManifests previous = PolicyTestSupport.CreatePrevious(previousVersion, previousInstaller);
        return (current, previous);
    }

    [Fact]
    public void Old_version_token_in_display_name_is_templated()
    {
        // Motivating regression: MongoDB 7.0.9 shipped "MongoDB 6.0.6" (winget-pkgs #151617).
        (PackageManifests current, PackageManifests previous) = CreateUpdate("6.0.6", "7.0.9", displayName: "MongoDB 6.0.6 (64 bit)");
        ManifestContext context = TestManifests.CreateContext(current, previous: previous);

        _rule.Apply(context);

        Assert.Equal("MongoDB 7.0.9 (64 bit)", current.Installer.Installers![0].AppsAndFeaturesEntries![0].DisplayName);
    }

    [Fact]
    public void Old_version_token_in_display_version_is_templated()
    {
        (PackageManifests current, PackageManifests previous) = CreateUpdate("3.1.0", "4.2.0", displayVersion: "3.1.0");
        ManifestContext context = TestManifests.CreateContext(current, previous: previous);

        _rule.Apply(context);

        Assert.Equal("4.2.0", current.Installer.Installers![0].AppsAndFeaturesEntries![0].DisplayVersion);
    }

    [Fact]
    public void Analyzer_evidence_is_preferred_over_templating()
    {
        (PackageManifests current, PackageManifests previous) = CreateUpdate("3.1.0", "4.2.0", displayName: "UHK Agent 3.1.0");
        var evidence = new InstallerEvidence
        {
            InstallerUrl = current.Installer.Installers![0].InstallerUrl!,
            Analysis = new InstallerAnalysis
            {
                Format = DetectedInstallerFormat.Nullsoft,
                Installers =
                [
                    new Installer
                    {
                        AppsAndFeaturesEntries = [new AppsAndFeaturesEntry { DisplayName = "UHK Agent 4.2.0-beta" }],
                    },
                ],
            },
        };
        ManifestContext context = TestManifests.CreateContext(current, previous: previous, evidence: [evidence]);

        _rule.Apply(context);

        Assert.Equal("UHK Agent 4.2.0-beta", current.Installer.Installers![0].AppsAndFeaturesEntries![0].DisplayName);
    }

    [Fact]
    public void Analyzer_refreshes_declared_identity_without_expanding_arp_shape()
    {
        (PackageManifests current, PackageManifests previous) = CreateUpdate(
            "3.1.0",
            "4.2.0",
            displayVersion: "3.1.0");
        Installer installer = current.Installer.Installers![0];
        installer.ProductCode = "OldProduct";
        installer.PackageFamilyName = "OldFamily";
        AppsAndFeaturesEntry arp = Assert.Single(installer.AppsAndFeaturesEntries!);
        arp.Publisher = "Keep Publisher";
        arp.ProductCode = "OldProduct";
        arp.UpgradeCode = "OldUpgrade";
        arp.InstallerType = InstallerType.Exe;
        var evidence = new InstallerEvidence
        {
            InstallerUrl = installer.InstallerUrl!,
            Analysis = new InstallerAnalysis
            {
                Format = DetectedInstallerFormat.InnoSetup,
                Installers =
                [
                    new Installer
                    {
                        ProductCode = "NewProduct",
                        PackageFamilyName = "NewFamily",
                        AppsAndFeaturesEntries =
                        [
                            new AppsAndFeaturesEntry
                            {
                                DisplayVersion = "4.2.0+build",
                                ProductCode = "NewProduct",
                                UpgradeCode = "NewUpgrade",
                                InstallerType = InstallerType.Inno,
                            },
                        ],
                    },
                ],
            },
        };
        ManifestContext context = TestManifests.CreateContext(current, previous: previous, evidence: [evidence]);

        _rule.Apply(context);

        Assert.Equal("NewProduct", installer.ProductCode);
        Assert.Equal("NewFamily", installer.PackageFamilyName);
        Assert.Equal("4.2.0+build", arp.DisplayVersion);
        Assert.Equal("NewProduct", arp.ProductCode);
        Assert.Equal("NewUpgrade", arp.UpgradeCode);
        Assert.Equal(InstallerType.Inno, arp.InstallerType);
        Assert.Equal("Keep Publisher", arp.Publisher);
    }

    [Fact]
    public void Analyzer_refreshes_declared_identity_even_when_the_version_string_is_unchanged()
    {
        // Regression: identity refresh used to be gated behind the same guard as ARP version
        // templating, so a rebuilt installer (e.g. a re-signed MSIX) that keeps the same
        // declared version never had its stale carried-forward PackageFamilyName/ProductCode
        // corrected (Saturneric.GpgFrontend PR #420295 - installer identity carried the
        // previous version's PackageFamilyName despite a new MSIX being analyzed).
        (PackageManifests current, PackageManifests previous) = CreateUpdate("2.2.2", "2.2.2");
        Installer installer = current.Installer.Installers![0];
        installer.ProductCode = "OldProduct";
        installer.PackageFamilyName = "com.bktus.GpgFrontend_2.1.12.0_x64__a50et950gfh2w";
        var evidence = new InstallerEvidence
        {
            InstallerUrl = installer.InstallerUrl!,
            Analysis = new InstallerAnalysis
            {
                Format = DetectedInstallerFormat.Msix,
                Installers =
                [
                    new Installer
                    {
                        ProductCode = "NewProduct",
                        PackageFamilyName = "com.bktus.GpgFrontend_2.2.2.0_x64__a50et950gfh2w",
                    },
                ],
            },
        };
        ManifestContext context = TestManifests.CreateContext(current, previous: previous, evidence: [evidence]);

        _rule.Apply(context);

        Assert.Equal("NewProduct", installer.ProductCode);
        Assert.Equal("com.bktus.GpgFrontend_2.2.2.0_x64__a50et950gfh2w", installer.PackageFamilyName);
    }

    [Fact]
    public void Singleton_analysis_entry_is_not_broadcast_across_multiple_arp_entries()
    {
        (PackageManifests current, PackageManifests previous) = CreateUpdate(
            "3.1.0",
            "4.2.0",
            displayVersion: "3.1.0");
        Installer installer = current.Installer.Installers![0];
        List<AppsAndFeaturesEntry> entries = Assert.IsType<List<AppsAndFeaturesEntry>>(
            installer.AppsAndFeaturesEntries);
        AppsAndFeaturesEntry primary = Assert.Single(entries);
        primary.ProductCode = "Primary";
        var component = new AppsAndFeaturesEntry
        {
            DisplayName = "Component",
            DisplayVersion = "9.9.9",
            ProductCode = "Component",
        };
        entries.Add(component);
        var evidence = new InstallerEvidence
        {
            InstallerUrl = installer.InstallerUrl!,
            Analysis = new InstallerAnalysis
            {
                Format = DetectedInstallerFormat.InnoSetup,
                Installers =
                [
                    new Installer
                    {
                        AppsAndFeaturesEntries =
                        [
                            new AppsAndFeaturesEntry
                            {
                                DisplayVersion = "4.2.0+build",
                                ProductCode = "Primary",
                            },
                        ],
                    },
                ],
            },
        };
        ManifestContext context = TestManifests.CreateContext(current, previous: previous, evidence: [evidence]);

        _rule.Apply(context);

        Assert.Equal("4.2.0+build", primary.DisplayVersion);
        Assert.Equal("Primary", primary.ProductCode);
        Assert.Equal("9.9.9", component.DisplayVersion);
        Assert.Equal("Component", component.ProductCode);
    }

    [Fact]
    public void Root_level_entries_are_templated()
    {
        (PackageManifests current, PackageManifests previous) = CreateUpdate("1.0.0", "2.0.0");
        current.Installer.AppsAndFeaturesEntries = [new AppsAndFeaturesEntry { DisplayName = "App 1.0.0" }];
        ManifestContext context = TestManifests.CreateContext(current, previous: previous);

        _rule.Apply(context);

        Assert.Equal("App 2.0.0", current.Installer.AppsAndFeaturesEntries[0].DisplayName);
    }

    [Fact]
    public void Static_carried_value_with_foreign_version_token_is_reported_for_review()
    {
        (PackageManifests current, PackageManifests previous) = CreateUpdate("1.0.0", "2.0.0", displayVersion: "9.9.9");
        ManifestContext context = TestManifests.CreateContext(current, previous: previous);

        _rule.Apply(context);

        Assert.Equal("9.9.9", current.Installer.Installers![0].AppsAndFeaturesEntries![0].DisplayVersion);
        RuleFinding finding = Assert.Single(context.Findings);
        Assert.Equal(RuleCatalogueIds.Arp1, finding.RuleId);
        Assert.Contains("carried verbatim", finding.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Old_version_matching_inside_a_larger_token_is_not_templated()
    {
        // Token-boundary guard: old version 1.2 must not rewrite inside 11.2.0 or 1.2.3.
        (PackageManifests current, PackageManifests previous) = CreateUpdate("1.2", "1.3", displayName: "App 11.2.0");
        ManifestContext context = TestManifests.CreateContext(current, previous: previous);

        _rule.Apply(context);

        Assert.Equal("App 11.2.0", current.Installer.Installers![0].AppsAndFeaturesEntries![0].DisplayName);
    }

    [Fact]
    public void Values_without_the_old_version_are_untouched()
    {
        // Nonmatching control.
        (PackageManifests current, PackageManifests previous) = CreateUpdate("1.0.0", "2.0.0", displayName: "My App");
        ManifestContext context = TestManifests.CreateContext(current, previous: previous);

        _rule.Apply(context);

        Assert.Equal("My App", current.Installer.Installers![0].AppsAndFeaturesEntries![0].DisplayName);
        Assert.Empty(context.Findings);
    }

    [Fact]
    public void New_packages_without_previous_are_skipped()
    {
        PackageManifests manifests = TestManifests.Create(TestManifests.CreateInstaller());
        manifests.Installer.AppsAndFeaturesEntries = [new AppsAndFeaturesEntry { DisplayName = "App 0.9" }];
        ManifestContext context = TestManifests.CreateContext(manifests);

        _rule.Apply(context);

        Assert.Equal("App 0.9", manifests.Installer.AppsAndFeaturesEntries[0].DisplayName);
        Assert.Empty(context.Findings);
    }

    [Fact]
    public void Log_only_mode_records_the_proposal_without_mutating()
    {
        (PackageManifests current, PackageManifests previous) = CreateUpdate("1.0.0", "2.0.0", displayName: "App 1.0.0");

        ManifestContext context = PolicyTestSupport.RunViaPipeline(_rule, current, RuleMode.LogOnly, previous);

        Assert.Equal("App 1.0.0", current.Installer.Installers![0].AppsAndFeaturesEntries![0].DisplayName);
        RuleChange change = Assert.Single(context.Changes);
        Assert.Equal(RuleMode.LogOnly, change.Mode);
    }

    [Fact]
    public void Disabled_mode_does_nothing()
    {
        (PackageManifests current, PackageManifests previous) = CreateUpdate("1.0.0", "2.0.0", displayName: "App 1.0.0");

        ManifestContext context = PolicyTestSupport.RunViaPipeline(_rule, current, RuleMode.Disabled, previous);

        Assert.Equal("App 1.0.0", current.Installer.Installers![0].AppsAndFeaturesEntries![0].DisplayName);
        Assert.Empty(context.Changes);
        Assert.Empty(context.Findings);
    }

    private static InstallerEvidence ProductCodeEvidence(Installer installer, string? productCode)
        => new()
        {
            InstallerUrl = installer.InstallerUrl!,
            Analysis = new InstallerAnalysis
            {
                Format = DetectedInstallerFormat.Nullsoft,
                Installers = [new Installer { ProductCode = productCode }],
            },
        };

    private static (PackageManifests Current, PackageManifests Previous) CreateRootProductCodeUpdate(
        string productCode,
        string previousVersion = "12.3.2",
        string currentVersion = "12.4.2",
        int installerCount = 1)
    {
        (PackageManifests current, PackageManifests previous) = CreateUpdate(previousVersion, currentVersion);
        current.Installer.ProductCode = productCode;
        previous.Installer.ProductCode = productCode;
        if (installerCount == 2)
        {
            current.Installer.Installers!.Add(
                TestManifests.CreateInstaller(Architecture.X86, url: "https://example.com/app-x86.msi"));
        }

        return (current, previous);
    }

    [Fact]
    public void Root_product_code_is_refreshed_from_analysis()
    {
        // Motivating regression: QPDF.QPDF 12.4.x shipped "qpdf 12.3.2" (issue #89). A value
        // shared by all installers lives at the root by the time ARP-1 runs.
        (PackageManifests current, PackageManifests previous) = CreateRootProductCodeUpdate("qpdf 12.3.2");
        InstallerEvidence evidence = ProductCodeEvidence(current.Installer.Installers![0], "qpdf 12.4.2-1");

        ManifestContext context = PolicyTestSupport.RunViaPipeline(_rule, current, RuleMode.Apply, previous, [evidence]);

        Assert.Equal("qpdf 12.4.2-1", current.Installer.ProductCode);
        Assert.Null(current.Installer.Installers[0].ProductCode);
        RuleChange change = Assert.Single(context.Changes);
        Assert.Equal("ProductCode", change.FieldPath);
        Assert.Equal(RuleChangeConfidence.High, change.Confidence);
    }

    [Fact]
    public void Root_product_code_without_evidence_is_version_templated()
    {
        (PackageManifests current, PackageManifests previous) = CreateRootProductCodeUpdate("qpdf 12.3.2");

        ManifestContext context = PolicyTestSupport.RunViaPipeline(_rule, current, RuleMode.Apply, previous);

        Assert.Equal("qpdf 12.4.2", current.Installer.ProductCode);
        Assert.Equal(RuleChangeConfidence.Medium, Assert.Single(context.Changes).Confidence);
    }

    [Fact]
    public void Analysis_confirming_the_carried_product_code_prevents_templating()
    {
        // The installer itself still registers the old-looking key: evidence beats guessing.
        (PackageManifests current, PackageManifests previous) = CreateRootProductCodeUpdate("qpdf 12.3.2");
        InstallerEvidence evidence = ProductCodeEvidence(current.Installer.Installers![0], "qpdf 12.3.2");
        ManifestContext context = TestManifests.CreateContext(current, previous: previous, evidence: [evidence]);

        _rule.Apply(context);

        Assert.Equal("qpdf 12.3.2", current.Installer.ProductCode);
        Assert.Empty(context.Findings);
    }

    [Fact]
    public void Root_product_code_is_split_when_installers_register_different_codes()
    {
        (PackageManifests current, PackageManifests previous) = CreateRootProductCodeUpdate("App 12.3.2", installerCount: 2);
        List<Installer> installers = current.Installer.Installers!;
        ManifestContext context = TestManifests.CreateContext(
            current,
            previous: previous,
            evidence: [ProductCodeEvidence(installers[0], "App x64 12.4.2")]);

        _rule.Apply(context);

        Assert.Null(current.Installer.ProductCode);
        Assert.Equal("App x64 12.4.2", installers[0].ProductCode);
        Assert.Equal("App 12.4.2", installers[1].ProductCode);
    }

    [Fact]
    public void Root_product_code_keeps_its_place_when_evidence_and_template_agree()
    {
        (PackageManifests current, PackageManifests previous) = CreateRootProductCodeUpdate("App 12.3.2", installerCount: 2);
        List<Installer> installers = current.Installer.Installers!;
        ManifestContext context = TestManifests.CreateContext(
            current,
            previous: previous,
            evidence: [ProductCodeEvidence(installers[0], "App 12.4.2")]);

        _rule.Apply(context);

        Assert.Equal("App 12.4.2", current.Installer.ProductCode);
        Assert.All(installers, static installer => Assert.Null(installer.ProductCode));
    }

    [Fact]
    public void Installer_and_arp_entry_product_codes_are_version_templated()
    {
        (PackageManifests current, PackageManifests previous) = CreateUpdate("1.2.0", "1.3.0", displayName: "App");
        Installer installer = current.Installer.Installers![0];
        installer.ProductCode = "App v1.2.0";
        installer.AppsAndFeaturesEntries![0].ProductCode = "App v1.2.0";
        current.Installer.AppsAndFeaturesEntries = [new AppsAndFeaturesEntry { ProductCode = "Root 1.2.0" }];
        ManifestContext context = TestManifests.CreateContext(current, previous: previous);

        _rule.Apply(context);

        Assert.Equal("App v1.3.0", installer.ProductCode);
        Assert.Equal("App v1.3.0", installer.AppsAndFeaturesEntries[0].ProductCode);
        Assert.Equal("Root 1.3.0", current.Installer.AppsAndFeaturesEntries[0].ProductCode);
    }

    [Fact]
    public void A_sole_arp_entry_uses_the_installer_level_product_code_evidence()
    {
        // CPack installers yield a key name but no readable ARP values.
        (PackageManifests current, PackageManifests previous) = CreateUpdate("1.2.0", "1.3.0", displayName: "App");
        Installer installer = current.Installer.Installers![0];
        installer.AppsAndFeaturesEntries![0].ProductCode = "App 1.2.0";
        ManifestContext context = TestManifests.CreateContext(
            current,
            previous: previous,
            evidence: [ProductCodeEvidence(installer, "App 1.3.0.7")]);

        _rule.Apply(context);

        Assert.Equal("App 1.3.0.7", installer.AppsAndFeaturesEntries[0].ProductCode);
    }

    [Theory]
    [InlineData("App_is1", "1", "2")] // Inno suffix, not a version.
    [InlineData("App 7", "7", "8")] // A bare number is too weak to rewrite identity.
    [InlineData("App 11.2.0", "1.2", "1.3")] // Inside a larger version.
    [InlineData("{AC76BA86-1033-1033-7760-BC15014EA700}", "1033", "1034")]
    [InlineData("App", "1.2.0", "1.3.0")]
    public void Product_codes_without_a_bounded_dotted_version_are_untouched(string productCode, string oldVersion, string newVersion)
    {
        (PackageManifests current, PackageManifests previous) = CreateRootProductCodeUpdate(productCode, oldVersion, newVersion);
        ManifestContext context = TestManifests.CreateContext(current, previous: previous);

        _rule.Apply(context);

        Assert.Equal(productCode, current.Installer.ProductCode);
    }

    [Fact]
    public void Carried_product_code_with_a_foreign_version_is_reported_for_review()
    {
        (PackageManifests current, PackageManifests previous) = CreateRootProductCodeUpdate("App 9.9.9");
        ManifestContext context = TestManifests.CreateContext(current, previous: previous);

        _rule.Apply(context);

        Assert.Equal("App 9.9.9", current.Installer.ProductCode);
        RuleFinding finding = Assert.Single(context.Findings);
        Assert.Contains("ProductCode 'App 9.9.9' was carried verbatim", finding.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(InstallerType.Wix, DetectedInstallerFormat.Burn, "{33333333-3333-3333-3333-333333333333}")]
    [InlineData(InstallerType.Msi, DetectedInstallerFormat.Nullsoft, "Wrapper")]
    public void An_arp_entry_for_an_inner_msi_does_not_take_the_wrapper_product_code(
        InstallerType innerType,
        DetectedInstallerFormat format,
        string wrapperCode)
    {
        const string innerCode = "{AAAAAAAA-AAAA-AAAA-AAAA-AAAAAAAAAAAA}";
        (PackageManifests current, PackageManifests previous) = CreateUpdate("1.2.0", "1.3.0");
        Installer installer = current.Installer.Installers![0];
        installer.ProductCode = "{11111111-1111-1111-1111-111111111111}";
        installer.AppsAndFeaturesEntries =
            [new AppsAndFeaturesEntry { ProductCode = innerCode, InstallerType = innerType }];
        InstallerEvidence evidence = ProductCodeEvidence(installer, wrapperCode);
        evidence = new InstallerEvidence
        {
            InstallerUrl = evidence.InstallerUrl,
            Analysis = new InstallerAnalysis { Format = format, Installers = evidence.Analysis!.Installers },
        };
        ManifestContext context = TestManifests.CreateContext(current, previous: previous, evidence: [evidence]);

        _rule.Apply(context);

        Assert.Equal(wrapperCode, installer.ProductCode);
        Assert.Equal(innerCode, installer.AppsAndFeaturesEntries[0].ProductCode);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void An_arp_entry_that_mirrored_the_product_code_follows_its_refresh(bool atRoot)
    {
        (PackageManifests current, PackageManifests previous) = CreateUpdate("1.2.0", "1.3.0");
        Installer installer = current.Installer.Installers![0];
        InstallerFieldsBase declaring = atRoot ? current.Installer : installer;
        declaring.ProductCode = "OldKey";
        declaring.AppsAndFeaturesEntries = [new AppsAndFeaturesEntry { ProductCode = "OldKey" }];
        ManifestContext context = TestManifests.CreateContext(
            current,
            previous: previous,
            evidence: [ProductCodeEvidence(installer, "NewKey")]);

        _rule.Apply(context);

        Assert.Equal("NewKey", declaring.ProductCode);
        Assert.Equal("NewKey", declaring.AppsAndFeaturesEntries[0].ProductCode);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_foreign_version_shared_with_the_arp_entry_is_reported_once(bool atRoot)
    {
        (PackageManifests current, PackageManifests previous) = CreateUpdate("1.2.0", "1.3.0");
        InstallerFieldsBase declaring = atRoot ? current.Installer : current.Installer.Installers![0];
        declaring.ProductCode = "App 9.9.9";
        declaring.AppsAndFeaturesEntries = [new AppsAndFeaturesEntry { ProductCode = "App 9.9.9" }];
        previous.Installer.ProductCode = "App 9.9.9";
        ManifestContext context = TestManifests.CreateContext(current, previous: previous);

        _rule.Apply(context);

        Assert.Single(context.Findings);
    }

    [Theory]
    [InlineData("notepad++", "Notepad++", "NOTEPAD++")] // Registry key names ignore case.
    [InlineData("{0B6DBA6D-DD72-5279-B091-FCF82CFAFC54}", "0b6dba6d-dd72-5279-b091-fcf82cfafc54", null)] // WM0006 braces.
    public void Spelling_differences_of_one_product_code_do_not_split_the_root(string root, string first, string? second)
    {
        (PackageManifests current, PackageManifests previous) = CreateRootProductCodeUpdate(root, installerCount: 2);
        List<Installer> installers = current.Installer.Installers!;
        ManifestContext context = TestManifests.CreateContext(
            current,
            previous: previous,
            evidence: [ProductCodeEvidence(installers[0], first), ProductCodeEvidence(installers[1], second)]);

        _rule.Apply(context);

        Assert.Equal(first, current.Installer.ProductCode);
        Assert.All(installers, static installer => Assert.Null(installer.ProductCode));
    }

    [Fact]
    public void A_mirrored_arp_entry_templated_without_evidence_is_not_recorded_as_analysis()
    {
        (PackageManifests current, PackageManifests previous) = CreateRootProductCodeUpdate("qpdf 12.3.2");
        current.Installer.AppsAndFeaturesEntries = [new AppsAndFeaturesEntry { ProductCode = "qpdf 12.3.2" }];

        ManifestContext context = PolicyTestSupport.RunViaPipeline(_rule, current, RuleMode.Apply, previous);

        Assert.Equal("qpdf 12.4.2", current.Installer.AppsAndFeaturesEntries[0].ProductCode);
        Assert.Equal(2, context.Changes.Count);
        Assert.All(context.Changes, static change => Assert.Equal(RuleChangeConfidence.Medium, change.Confidence));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_code_of_a_replaced_installer_type_is_dropped_without_evidence(bool atRoot)
    {
        (PackageManifests current, PackageManifests previous) = CreateTypeChange(
            InstallerType.Nullsoft, InstallerType.Inno, atRoot);

        ManifestContext context = PolicyTestSupport.RunViaPipeline(_rule, current, RuleMode.Apply, previous);

        InstallerFieldsBase declaring = atRoot ? current.Installer : current.Installer.Installers![0];
        Assert.Null(current.Installer.ProductCode);
        Assert.Null(current.Installer.Installers![0].ProductCode);
        Assert.Null(declaring.AppsAndFeaturesEntries![0].ProductCode);
        Assert.Contains("was dropped", Assert.Single(context.Findings).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_code_of_a_replaced_installer_type_is_refreshed_with_evidence()
    {
        // Benbuck.Finestray 0.6 moved from NSIS to Inno Setup (issue #98).
        (PackageManifests current, PackageManifests previous) = CreateTypeChange(
            InstallerType.Nullsoft, InstallerType.Inno, atRoot: true);
        ManifestContext context = TestManifests.CreateContext(
            current,
            previous: previous,
            evidence: [ProductCodeEvidence(current.Installer.Installers![0], "New_is1")]);

        _rule.Apply(context);

        Assert.Equal("New_is1", current.Installer.ProductCode);
        Assert.Equal("New_is1", current.Installer.AppsAndFeaturesEntries![0].ProductCode);
        Assert.Empty(context.Findings);
    }

    [Theory]
    [InlineData(InstallerType.Msi, InstallerType.Wix)]
    [InlineData(InstallerType.Exe, InstallerType.Inno)]
    [InlineData(InstallerType.Nullsoft, InstallerType.Nullsoft)]
    public void A_code_is_kept_when_the_installer_types_are_compatible(InstallerType before, InstallerType after)
    {
        (PackageManifests current, PackageManifests previous) = CreateTypeChange(before, after, atRoot: true);
        ManifestContext context = TestManifests.CreateContext(current, previous: previous);

        _rule.Apply(context);

        Assert.Equal("OldKey", current.Installer.ProductCode);
        Assert.Empty(context.Findings);
    }

    [Fact]
    public void A_root_arp_entry_takes_the_values_that_all_installers_share()
    {
        // ZugferdCommunity.QubaViewer 2.1.0 changed its UpgradeCode, declared in a root entry (issue #115).
        (PackageManifests current, ManifestContext context) = CreateRootEntryUpdate("Upgrade-New", "Upgrade-New");

        _rule.Apply(context);

        AppsAndFeaturesEntry entry = Assert.Single(current.Installer.AppsAndFeaturesEntries!);
        Assert.Equal("Upgrade-New", entry.UpgradeCode);
        Assert.Equal("1.3.0.7", entry.DisplayVersion);
        Assert.Equal("App version 1.3.0", entry.DisplayName);
        Assert.All(current.Installer.Installers!, static installer => Assert.Null(installer.AppsAndFeaturesEntries));
    }

    [Theory]
    [InlineData("Upgrade-X64", "Upgrade-Arm64", "Upgrade-Arm64")]
    [InlineData("Upgrade-X64", null, "Upgrade-Old")]
    public void A_root_arp_entry_is_split_when_the_upgrade_codes_differ(string x64, string? arm64, string expectedArm64)
    {
        (PackageManifests current, ManifestContext context) = CreateRootEntryUpdate(x64, arm64);

        _rule.Apply(context);

        Assert.Null(current.Installer.AppsAndFeaturesEntries);
        Assert.Equal(
            [x64, expectedArm64],
            current.Installer.Installers!.Select(static installer => Assert.Single(installer.AppsAndFeaturesEntries!).UpgradeCode));
    }

    private static (PackageManifests Current, ManifestContext Context) CreateRootEntryUpdate(string x64Code, string? arm64Code)
    {
        (PackageManifests current, PackageManifests previous) = CreateUpdate("1.2.0", "1.3.0");
        Installer x64 = current.Installer.Installers![0];
        x64.Architecture = Architecture.X64;
        var arm64 = new Installer
        {
            Architecture = Architecture.Arm64,
            InstallerType = x64.InstallerType,
            InstallerUrl = "https://example.test/arm64.msi",
        };
        current.Installer.Installers.Add(arm64);
        current.Installer.AppsAndFeaturesEntries =
            [new AppsAndFeaturesEntry { DisplayName = "App version 1.2.0", DisplayVersion = "1.2.0", UpgradeCode = "Upgrade-Old" }];
        InstallerEvidence[] evidence =
        [
            .. new[] { (Installer: x64, Code: (string?)x64Code), (Installer: arm64, Code: arm64Code) }
                .Select(static item => new InstallerEvidence
                {
                    InstallerUrl = item.Installer.InstallerUrl!,
                    Analysis = new InstallerAnalysis
                    {
                        Format = DetectedInstallerFormat.Msi,
                        Installers =
                        [
                            new Installer
                            {
                                AppsAndFeaturesEntries =
                                    [new AppsAndFeaturesEntry { DisplayName = "App", DisplayVersion = "1.3.0.7", UpgradeCode = item.Code }],
                            },
                        ],
                    },
                }),
        ];
        return (current, TestManifests.CreateContext(current, previous: previous, evidence: evidence));
    }

    private static (PackageManifests Current, PackageManifests Previous) CreateTypeChange(
        InstallerType before,
        InstallerType after,
        bool atRoot)
    {
        (PackageManifests current, PackageManifests previous) = CreateUpdate("1.2.0", "1.3.0");
        current.Installer.Installers![0].InstallerType = after;
        previous.Installer.Installers![0].InstallerType = before;
        previous.Installer.ProductCode = "OldKey";
        InstallerFieldsBase declaring = atRoot ? current.Installer : current.Installer.Installers[0];
        declaring.ProductCode = "OldKey";
        declaring.AppsAndFeaturesEntries = [new AppsAndFeaturesEntry { ProductCode = "OldKey" }];
        return (current, previous);
    }
}
