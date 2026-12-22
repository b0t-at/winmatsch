using WinMatsch.Core;
using Xunit;

namespace WinMatsch.Rules.Tests;

public class Wm0006NormalizeProductCodesTests
{
    private static readonly NormalizeProductCodesRule _rule = new();

    [Theory]
    [InlineData("{ab12cd34-ef56-7890-abcd-ef1234567890}", "{AB12CD34-EF56-7890-ABCD-EF1234567890}")]
    [InlineData("ab12cd34-ef56-7890-abcd-ef1234567890", "{AB12CD34-EF56-7890-ABCD-EF1234567890}")]
    [InlineData(" {AB12CD34-EF56-7890-ABCD-EF1234567890} ", "{AB12CD34-EF56-7890-ABCD-EF1234567890}")]
    [InlineData("{AB12CD34-EF56-7890-ABCD-EF1234567890}", "{AB12CD34-EF56-7890-ABCD-EF1234567890}")]
    [InlineData("MyApp_is1", "MyApp_is1")]
    [InlineData("not a guid at all", "not a guid at all")]
    public void Installer_product_codes_are_normalized_when_they_parse_as_guids(string value, string expected)
    {
        Installer a = TestManifests.CreateInstaller();
        a.ProductCode = value;
        PackageManifests manifests = TestManifests.Create(a);

        _rule.Apply(TestManifests.CreateContext(manifests));

        Assert.Equal(expected, a.ProductCode);
    }

    [Fact]
    public void Arp_product_and_upgrade_codes_are_normalized()
    {
        Installer a = TestManifests.CreateInstaller();
        a.AppsAndFeaturesEntries =
        [
            new AppsAndFeaturesEntry
            {
                ProductCode = "ab12cd34-ef56-7890-abcd-ef1234567890",
                UpgradeCode = "{ff12cd34-ef56-7890-abcd-ef1234567890}",
            },
        ];
        PackageManifests manifests = TestManifests.Create(a);

        _rule.Apply(TestManifests.CreateContext(manifests));

        AppsAndFeaturesEntry entry = a.AppsAndFeaturesEntries[0];
        Assert.Equal("{AB12CD34-EF56-7890-ABCD-EF1234567890}", entry.ProductCode);
        Assert.Equal("{FF12CD34-EF56-7890-ABCD-EF1234567890}", entry.UpgradeCode);
    }

    [Fact]
    public void Root_level_product_code_is_normalized()
    {
        PackageManifests manifests = TestManifests.Create(TestManifests.CreateInstaller());
        manifests.Installer.ProductCode = "ab12cd34-ef56-7890-abcd-ef1234567890";

        _rule.Apply(TestManifests.CreateContext(manifests));

        Assert.Equal("{AB12CD34-EF56-7890-ABCD-EF1234567890}", manifests.Installer.ProductCode);
    }

    [Fact]
    public void Changes_are_traced_with_paths_when_explain_is_enabled()
    {
        Installer a = TestManifests.CreateInstaller();
        a.ProductCode = "ab12cd34-ef56-7890-abcd-ef1234567890";
        PackageManifests manifests = TestManifests.Create(a);
        ManifestContext context = TestManifests.CreateContext(manifests, explain: true);

        _rule.Apply(context);

        RuleTraceEntry entry = Assert.Single(context.Trace);
        Assert.Equal(RuleIds.NormalizeProductCodes, entry.RuleId);
        Assert.Contains("Installers[0].ProductCode", entry.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Already_canonical_values_produce_no_trace()
    {
        Installer a = TestManifests.CreateInstaller();
        a.ProductCode = "{AB12CD34-EF56-7890-ABCD-EF1234567890}";
        PackageManifests manifests = TestManifests.Create(a);
        ManifestContext context = TestManifests.CreateContext(manifests, explain: true);

        _rule.Apply(context);

        Assert.Empty(context.Trace);
    }

    private const string BareGuid = "0b6dba6d-dd72-5279-b091-fcf82cfafc54";
    private const string BracedGuid = "{0B6DBA6D-DD72-5279-B091-FCF82CFAFC54}";

    [Theory]
    [InlineData(InstallerType.Msi, null, BracedGuid)]
    [InlineData(InstallerType.Wix, null, BracedGuid)]
    [InlineData(InstallerType.Burn, null, BracedGuid)]
    [InlineData(InstallerType.Zip, InstallerType.Wix, BracedGuid)]
    [InlineData(InstallerType.Nullsoft, null, BareGuid)] // electron-builder's uninstall key has no braces.
    [InlineData(InstallerType.Exe, null, BareGuid)]
    [InlineData(InstallerType.Zip, InstallerType.Nullsoft, BareGuid)]
    public void Braces_are_only_added_for_windows_installer_based_types(
        InstallerType type,
        InstallerType? nestedType,
        string expected)
    {
        // The type is declared at the root for one shape and on the installer for the other.
        Installer own = TestManifests.CreateInstaller(installerType: type);
        own.NestedInstallerType = nestedType;
        own.ProductCode = BareGuid;
        own.AppsAndFeaturesEntries = [new AppsAndFeaturesEntry { ProductCode = BareGuid }];
        PackageManifests manifests = TestManifests.Create(own);
        PackageManifests rooted = TestManifests.Create(TestManifests.CreateInstaller(installerType: null));
        rooted.Installer.InstallerType = type;
        rooted.Installer.NestedInstallerType = nestedType;
        rooted.Installer.ProductCode = BareGuid;
        rooted.Installer.AppsAndFeaturesEntries = [new AppsAndFeaturesEntry { ProductCode = BareGuid }];

        _rule.Apply(TestManifests.CreateContext(manifests));
        _rule.Apply(TestManifests.CreateContext(rooted));

        Assert.All<InstallerFieldsBase>([own, rooted.Installer], fields =>
        {
            Assert.Equal(expected, fields.ProductCode);
            Assert.Equal(expected, fields.AppsAndFeaturesEntries![0].ProductCode);
        });
    }

    [Fact]
    public void An_arp_entry_is_normalized_by_its_own_installer_type()
    {
        Installer wrapper = TestManifests.CreateInstaller(installerType: InstallerType.Nullsoft);
        wrapper.ProductCode = BareGuid;
        wrapper.AppsAndFeaturesEntries =
            [new AppsAndFeaturesEntry { ProductCode = BareGuid, UpgradeCode = BareGuid, InstallerType = InstallerType.Msi }];

        _rule.Apply(TestManifests.CreateContext(TestManifests.Create(wrapper)));

        Assert.Equal(BareGuid, wrapper.ProductCode);
        Assert.Equal(BracedGuid, wrapper.AppsAndFeaturesEntries[0].ProductCode);
        Assert.Equal(BracedGuid, wrapper.AppsAndFeaturesEntries[0].UpgradeCode);
    }

    [Theory]
    [InlineData(false, BareGuid)]
    [InlineData(true, BracedGuid)] // The NSIS installer has its own code, so only the MSI inherits.
    public void A_root_code_gets_braces_only_when_every_inheriting_installer_needs_them(bool nsisHasOwnCode, string expected)
    {
        Installer nsis = TestManifests.CreateInstaller(installerType: InstallerType.Nullsoft, url: "https://example.com/app.exe");
        nsis.ProductCode = nsisHasOwnCode ? "App" : null;
        PackageManifests manifests = TestManifests.Create(TestManifests.CreateInstaller(), nsis);
        manifests.Installer.ProductCode = BareGuid;

        _rule.Apply(TestManifests.CreateContext(manifests));

        Assert.Equal(expected, manifests.Installer.ProductCode);
    }

    [Fact]
    public void Existing_braces_are_kept_and_uppercased_for_every_type()
    {
        Installer nsis = TestManifests.CreateInstaller(installerType: InstallerType.Nullsoft);
        nsis.ProductCode = BracedGuid.ToLowerInvariant();

        _rule.Apply(TestManifests.CreateContext(TestManifests.Create(nsis)));

        Assert.Equal(BracedGuid, nsis.ProductCode);
    }
}
