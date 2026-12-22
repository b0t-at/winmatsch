using System.Globalization;
using WinMatsch.Core;

namespace WinMatsch.Rules;

/// <summary>
/// WM0006: normalizes ProductCode and UpgradeCode values that parse as GUIDs to the canonical
/// MSI form: uppercase hexadecimal wrapped in braces, <c>{XXXXXXXX-XXXX-...}</c>. Values that
/// are not GUIDs (Inno Setup ProductCodes like <c>MyApp_is1</c>) are left untouched. Applies to
/// the root and per-installer <c>ProductCode</c> and to both codes in every
/// AppsAndFeaturesEntry. Braces are only added to the ProductCode of MSI-based and Burn
/// installers. For any other type the code is a verbatim uninstall key name, and
/// electron-builder's NSIS installers register a GUID without braces.
/// </summary>
public sealed class NormalizeProductCodesRule : IRule
{
    public string Id => RuleIds.NormalizeProductCodes;

    public RuleCategory Category => RuleCategory.Normalization;

    public RuleSeverity Severity => RuleSeverity.Info;

    public string Description => "Normalizes GUID product and upgrade codes to uppercase-in-braces form.";

    public void Apply(ManifestContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        InstallerManifest manifest = context.Manifests.Installer;
        NormalizeFields(
            context,
            manifest,
            string.Empty,
            InheritorsUseBraces(manifest, static installer => installer.ProductCode is null),
            InheritorsUseBraces(manifest, static installer => installer.AppsAndFeaturesEntries is null));
        if (manifest.Installers is { } installers)
        {
            for (int i = 0; i < installers.Count; i++)
            {
                bool usesBraces = UsesBraces(EffectiveType(manifest, installers[i]));
                NormalizeFields(context, installers[i], $"Installers[{i}].", usesBraces, usesBraces);
            }
        }
    }

    /// <summary>
    /// Returns the canonical form when the value is a GUID in braces, or any GUID when braces
    /// may be added; otherwise the value unchanged.
    /// </summary>
    private static string? Normalize(string? value, bool addBraces)
    {
        if (value is null)
        {
            return null;
        }

        string trimmed = value.Trim();
        return Guid.TryParseExact(trimmed, "B", out Guid guid) || (addBraces && Guid.TryParse(trimmed, out guid))
            ? guid.ToString("B", CultureInfo.InvariantCulture).ToUpperInvariant()
            : value;
    }

    /// <summary>Whether every installer that takes a value from the root uses braced codes.</summary>
    private static bool InheritorsUseBraces(InstallerManifest manifest, Func<Installer, bool> inherits)
    {
        Installer[] inheritors = [.. (manifest.Installers ?? []).Where(inherits)];
        return inheritors.Length == 0
            ? UsesBraces(EffectiveType(manifest, new Installer()))
            : inheritors.All(installer => UsesBraces(EffectiveType(manifest, installer)));
    }

    private static InstallerType? EffectiveType(InstallerManifest manifest, Installer installer)
        => EffectiveInstallerValues.GetInstallerType(manifest, installer) is InstallerType.Zip
            ? EffectiveInstallerValues.GetNestedInstallerType(manifest, installer)
            : EffectiveInstallerValues.GetInstallerType(manifest, installer);

    private static bool UsesBraces(InstallerType? type)
        => type is InstallerType.Msi or InstallerType.Wix or InstallerType.Burn;

    private void NormalizeFields(ManifestContext context, InstallerFieldsBase fields, string pathPrefix, bool addBraces, bool addArpBraces)
    {
        fields.ProductCode = NormalizeAndTrace(context, fields.ProductCode, $"{pathPrefix}ProductCode", addBraces);
        if (fields.AppsAndFeaturesEntries is { } entries)
        {
            for (int i = 0; i < entries.Count; i++)
            {
                AppsAndFeaturesEntry entry = entries[i];
                entry.ProductCode = NormalizeAndTrace(
                    context,
                    entry.ProductCode,
                    $"{pathPrefix}AppsAndFeaturesEntries[{i}].ProductCode",
                    entry.InstallerType is null ? addArpBraces : UsesBraces(entry.InstallerType));

                // Only Windows Installer and Burn have upgrade codes, which are always braced.
                entry.UpgradeCode = NormalizeAndTrace(context, entry.UpgradeCode, $"{pathPrefix}AppsAndFeaturesEntries[{i}].UpgradeCode", addBraces: true);
            }
        }
    }

    private string? NormalizeAndTrace(ManifestContext context, string? value, string path, bool addBraces)
    {
        string? normalized = Normalize(value, addBraces);
        if (!string.Equals(normalized, value, StringComparison.Ordinal))
        {
            context.AddTrace(this, $"{path}: normalized '{value}' to '{normalized}'.");
        }

        return normalized;
    }
}
