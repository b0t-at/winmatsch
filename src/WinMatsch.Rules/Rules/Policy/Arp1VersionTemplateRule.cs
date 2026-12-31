using WinMatsch.Analysis;
using WinMatsch.Core;

namespace WinMatsch.Rules.Policy;

/// <summary>
/// ARP-1: treats AppsAndFeaturesEntries as templates on updates. Any DisplayName or
/// DisplayVersion token equal to the previous PackageVersion is replaced with the new one,
/// while declared installer and ARP identity fields are refreshed from analysis.
/// When installer analysis evidence proposes an unambiguous ARP value for the same installer,
/// that value is preferred over string templating. A value carried verbatim from the previous
/// version that still embeds some <em>other</em> version-looking token (static/unreplaceable)
/// is reported for review instead of being guessed at. Declared installer identity
/// (ProductCode/PackageFamilyName) is refreshed from analysis unconditionally, independent of
/// the version-template guard: identity carried forward by PreserveOnUpdateRule must not stay
/// stale just because the declared package version string did not change. A ProductCode is
/// refreshed wherever it is declared (installer, ARP entry or manifest root, where WM0001 hoists
/// shared values); when analysis yields none, a bounded dotted occurrence of the previous
/// version in it is templated as a fallback, but never against contradicting evidence. When
/// analysis yields none and the installer technology changed (for example NSIS to Inno Setup), the
/// carried code names a product the new installer cannot register, so it is dropped and reported.
/// </summary>
public sealed class Arp1VersionTemplateRule : IRule
{
    public string Id => RuleCatalogueIds.Arp1;

    public RuleCategory Category => RuleCategory.Policy;

    public RuleSeverity Severity => RuleSeverity.Warning;

    public string Description => "Templates old ARP version tokens and refreshes declared installer identity from analysis on updates.";

    public void Apply(ManifestContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        InstallerManifest manifest = context.Manifests.Installer;
        string? oldVersion = context.Previous?.Installer.PackageVersion?.Value;
        string? newVersion = manifest.PackageVersion?.Value;

        DropCodesOfReplacedInstallerTypes(context, manifest);

        // What each shape declared before the refresh: an ARP entry repeating that code names the
        // same product and follows it, any other entry (e.g. a wrapped MSI) does not.
        string? declaredRootCode = manifest.ProductCode;
        string?[] declaredCodes =
            [.. (manifest.Installers ?? []).Select(installer => installer.ProductCode ?? declaredRootCode)];

        // Declared installer identity (ProductCode/PackageFamilyName) is re-derived from fresh
        // analysis evidence whenever it is available, independent of whether the declared
        // package version string changed. A rebuilt installer (e.g. a re-signed MSIX) can carry
        // a new identity at the same declared version, and identity carried forward from the
        // previous version by PreserveOnUpdateRule must not be left stale just because the
        // version-template guard below returns early.
        if (manifest.Installers is { } installersForIdentity)
        {
            for (int i = 0; i < installersForIdentity.Count; i++)
            {
                Installer installer = installersForIdentity[i];
                RefreshInstallerIdentity(
                    context,
                    installer,
                    FindAnalysisInstaller(context, manifest, installer),
                    i,
                    oldVersion,
                    newVersion);
            }
        }

        RefreshRootProductCode(context, manifest, oldVersion, newVersion);

        if (oldVersion is null || newVersion is null
            || string.Equals(oldVersion, newVersion, StringComparison.Ordinal))
        {
            return;
        }

        SplitRootEntriesWithDifferentUpgradeCodes(context, manifest);
        if (manifest.AppsAndFeaturesEntries is { } rootEntries)
        {
            Installer?[] inheriting =
            [
                .. (manifest.Installers ?? [])
                    .Where(static installer => installer.AppsAndFeaturesEntries is null)
                    .Select(installer => FindAnalysisInstaller(context, manifest, installer)),
            ];
            ProcessEntries(
                context,
                rootEntries,
                oldVersion,
                newVersion,
                installerIndex: null,
                (entry, index) => AgreedAnalysisEntry(entry, index, rootEntries.Count, inheriting),
                new(declaredRootCode, manifest.ProductCode, Analyzed: null),
                previousEntries: PreviousRootEntries(context));
        }

        if (manifest.Installers is not { } installers)
        {
            return;
        }

        for (int i = 0; i < installers.Count; i++)
        {
            Installer installer = installers[i];
            Installer? analysisInstaller = FindAnalysisInstaller(context, manifest, installer);
            if (installer.AppsAndFeaturesEntries is not { } entries)
            {
                continue;
            }

            IReadOnlyList<AppsAndFeaturesEntry>? analysisEntries =
                analysisInstaller?.AppsAndFeaturesEntries;
            Installer? previousMatch = null;
            if (context.Previous is { } previous)
            {
                previousMatch = PolicyValues.FindPreviousByEntryKey(
                    manifest,
                    installer,
                    previous.Installer,
                    out bool ambiguous);
                if (ambiguous)
                {
                    context.AddFinding(
                        this,
                        RuleSeverity.Warning,
                        "Several previous installers share this entry's semantic identity; review ARP version templating because no previous entry was selected.",
                        $"Installers[{i}]");
                }
            }

            ProcessEntries(
                context,
                entries,
                oldVersion,
                newVersion,
                i,
                (entry, index) => FindAnalysisArpEntry(entry, index, entries.Count, analysisEntries),
                new(declaredCodes[i], installer.ProductCode ?? manifest.ProductCode, analysisInstaller?.ProductCode),
                previousMatch?.AppsAndFeaturesEntries);
        }
    }

    /// <summary>
    /// Removes carried product codes that belong to another installer technology and have no
    /// analyzed replacement. Installers that inherit a root code keep it as long as one of them
    /// can still use it.
    /// </summary>
    private void DropCodesOfReplacedInstallerTypes(ManifestContext context, InstallerManifest manifest)
    {
        if (context.Previous?.Installer is not { } previous || manifest.Installers is not { Count: > 0 } installers)
        {
            return;
        }

        bool IsStale(Installer installer, string code)
            => string.IsNullOrWhiteSpace(FindAnalysisInstaller(context, manifest, installer)?.ProductCode)
                && BelongsToReplacedType(previous, EffectiveType(manifest, installer), code);

        for (int i = 0; i < installers.Count; i++)
        {
            if (installers[i].ProductCode is { } code && IsStale(installers[i], code))
            {
                Drop(installers[i], $"Installers[{i}]", $"Installers[{i}].");
            }
        }

        Installer[] inheriting = [.. installers.Where(static installer => installer.ProductCode is null)];
        if (manifest.ProductCode is { } root
            && inheriting.Length > 0
            && inheriting.All(installer => IsStale(installer, root)))
        {
            Drop(manifest, "root", string.Empty);
        }

        void Drop(InstallerFieldsBase shape, string location, string pathPrefix)
        {
            string code = shape.ProductCode!;
            shape.ProductCode = null;
            Report($"{pathPrefix}{nameof(shape.ProductCode)}");
            for (int e = 0; e < (shape.AppsAndFeaturesEntries?.Count ?? 0); e++)
            {
                AppsAndFeaturesEntry entry = shape.AppsAndFeaturesEntries![e];
                if (entry.ProductCode is { } entryCode && IsSameProductCode(entryCode, code))
                {
                    entry.ProductCode = null;
                    Report($"{pathPrefix}AppsAndFeaturesEntries[{e}].{nameof(entry.ProductCode)}");
                }
            }

            context.AddFinding(this, RuleSeverity.Warning,
                $"ProductCode '{code}' was dropped: the installer type changed and no new code could be read from the installer.",
                location);

            void Report(string fieldPath) => context.AddChangeEvidence(
                this,
                ManifestContext.GetInstallerManifestPath(context.Manifests),
                fieldPath,
                "installer type changed since the previous version",
                RuleChangeConfidence.High);
        }
    }

    /// <summary>Whether the previous version used the code, and only for incompatible installer types.</summary>
    private static bool BelongsToReplacedType(InstallerManifest previous, InstallerType? type, string code)
    {
        if (type is not { } currentType)
        {
            return false;
        }

        InstallerType?[] owners =
        [
            .. (previous.Installers ?? [])
                .Where(installer => (installer.ProductCode ?? previous.ProductCode) is { } owned && IsSameProductCode(owned, code))
                .Select(installer => EffectiveType(previous, installer)),
        ];
        return owners.Length > 0
            && owners.All(owner => owner is { } ownerType
                && !TypesCompatible(currentType, ownerType)
                && !TypesCompatible(ownerType, currentType));
    }

    private static InstallerType? EffectiveType(InstallerManifest manifest, Installer installer)
        => EffectiveInstallerValues.GetInstallerType(manifest, installer) is InstallerType.Zip
            ? EffectiveInstallerValues.GetNestedInstallerType(manifest, installer)
            : EffectiveInstallerValues.GetInstallerType(manifest, installer);

    /// <summary>
    /// Root entries describe every installer without own entries. When their evidence names
    /// different UpgradeCodes, no root value could be right for all of them, so each gets its own
    /// copy, which is then refreshed like any other installer entry.
    /// </summary>
    private void SplitRootEntriesWithDifferentUpgradeCodes(ManifestContext context, InstallerManifest manifest)
    {
        if (manifest.AppsAndFeaturesEntries is not { Count: > 0 } entries)
        {
            return;
        }

        Installer[] inheriting =
            [.. (manifest.Installers ?? []).Where(static installer => installer.AppsAndFeaturesEntries is null)];
        bool HasDifferentCodes(AppsAndFeaturesEntry entry, int index)
        {
            if (entry.UpgradeCode is not { } current)
            {
                return false;
            }

            string[] codes =
            [
                .. inheriting.Select(installer => FindAnalysisArpEntry(
                    entry,
                    index,
                    entries.Count,
                    FindAnalysisInstaller(context, manifest, installer)?.AppsAndFeaturesEntries)?.UpgradeCode is { } analyzed
                    && !string.IsNullOrWhiteSpace(analyzed) ? analyzed : current),
            ];
            return codes.Any(code => !IsSameProductCode(code, codes[0]));
        }

        if (!entries.Where(HasDifferentCodes).Any())
        {
            return;
        }

        foreach (Installer installer in inheriting)
        {
            installer.AppsAndFeaturesEntries = [.. entries.Select(ManifestValues.CloneAppsAndFeaturesEntry)];
        }

        manifest.AppsAndFeaturesEntries = null;
        AddIdentityEvidence(context, "root", nameof(manifest.AppsAndFeaturesEntries));
    }

    /// <summary>
    /// The analyzed values that all installers inheriting a root entry share; a value on which
    /// they differ, or that one of them lacks, stays null.
    /// DisplayName is left out: for Inno Setup the analysis has the application name, but Windows
    /// shows "App version 1.2.3" by default, so the version in the declared name is templated.
    /// </summary>
    private static AppsAndFeaturesEntry? AgreedAnalysisEntry(
        AppsAndFeaturesEntry entry,
        int index,
        int entryCount,
        Installer?[] analyzedInstallers)
    {
        AppsAndFeaturesEntry?[] matches =
            [.. analyzedInstallers.Select(installer => FindAnalysisArpEntry(entry, index, entryCount, installer?.AppsAndFeaturesEntries))];
        if (matches is not [{ } first, ..] || matches.Contains(null))
        {
            return null;
        }

        T? Agreed<T>(Func<AppsAndFeaturesEntry, T?> select)
            => matches.All(match => EqualityComparer<T?>.Default.Equals(select(match!), select(first))) ? select(first) : default;

        return new AppsAndFeaturesEntry
        {
            DisplayVersion = Agreed(static item => item.DisplayVersion),
            ProductCode = Agreed(static item => item.ProductCode),
            UpgradeCode = Agreed(static item => item.UpgradeCode),
            InstallerType = Agreed(static item => item.InstallerType),
        };
    }

    private static List<AppsAndFeaturesEntry>? PreviousRootEntries(ManifestContext context)
        => context.Previous?.Installer.AppsAndFeaturesEntries;

    private static Installer? FindAnalysisInstaller(
        ManifestContext context,
        InstallerManifest manifest,
        Installer current)
    {
        InstallerAnalysis? analysis = context.FindEvidence(current.InstallerUrl)?.Analysis;
        if (analysis is null)
        {
            return null;
        }

        if (analysis.Installers.Count == 1)
        {
            return analysis.Installers[0];
        }

        InstallerType? currentType = current.InstallerType ?? manifest.InstallerType;
        Scope? currentScope = current.Scope ?? manifest.Scope;
        LanguageTag? currentLocale = current.InstallerLocale ?? manifest.InstallerLocale;
        Installer[] matches =
        [
            .. analysis.Installers.Where(candidate =>
                (candidate.Architecture is null || candidate.Architecture == current.Architecture)
                && (candidate.InstallerType is null
                    || currentType is null
                    || TypesCompatible(currentType.Value, candidate.InstallerType.Value))
                && (candidate.Scope is null || currentScope is null || candidate.Scope == currentScope)
                && (candidate.InstallerLocale is null
                    || currentLocale is null
                    || candidate.InstallerLocale == currentLocale)),
        ];
        return matches.Length == 1 ? matches[0] : null;
    }

    private void ProcessEntries(
        ManifestContext context,
        List<AppsAndFeaturesEntry> entries,
        string oldVersion,
        string newVersion,
        int? installerIndex,
        Func<AppsAndFeaturesEntry, int, AppsAndFeaturesEntry?> findAnalysisEntry,
        ProductCodeRefresh productCode,
        List<AppsAndFeaturesEntry>? previousEntries)
    {
        string location = installerIndex is { } index ? $"Installers[{index}]" : "root";
        string fieldPrefix = installerIndex is { } idx ? $"Installers[{idx}]." : string.Empty;
        for (int e = 0; e < entries.Count; e++)
        {
            AppsAndFeaturesEntry entry = entries[e];
            AppsAndFeaturesEntry? analysisEntry = findAnalysisEntry(entry, e);
            entry.DisplayName = Template(
                context, entry.DisplayName, analysisEntry?.DisplayName, oldVersion, newVersion,
                location, $"{fieldPrefix}AppsAndFeaturesEntries[{e}].DisplayName",
                preferAnalysisWithoutOldVersionToken: false);
            entry.DisplayVersion = Template(
                context, entry.DisplayVersion, analysisEntry?.DisplayVersion, oldVersion, newVersion,
                location, $"{fieldPrefix}AppsAndFeaturesEntries[{e}].DisplayVersion",
                preferAnalysisWithoutOldVersionToken: true);
            entry.ProductCode = RefreshProductCode(
                context,
                entry.ProductCode,
                analysisEntry?.ProductCode
                    ?? InstallerProductCodeFor(entry, entries.Count, productCode, oldVersion, newVersion),
                oldVersion,
                newVersion,
                location,
                $"{fieldPrefix}AppsAndFeaturesEntries[{e}].ProductCode");
            entry.UpgradeCode = RefreshDeclaredIdentity(
                context,
                entry.UpgradeCode,
                analysisEntry?.UpgradeCode,
                location,
                $"{fieldPrefix}AppsAndFeaturesEntries[{e}].UpgradeCode");
            entry.InstallerType = RefreshDeclaredIdentity(
                context,
                entry.InstallerType,
                analysisEntry?.InstallerType,
                location,
                $"{fieldPrefix}AppsAndFeaturesEntries[{e}].InstallerType");

            ReviewStaticValue(context, entry.DisplayName, previousEntries, oldVersion, newVersion, location, "DisplayName", static p => p.DisplayName);
            ReviewStaticValue(context, entry.DisplayVersion, previousEntries, oldVersion, newVersion, location, "DisplayVersion", static p => p.DisplayVersion);
        }
    }

    /// <summary>
    /// The installer-level code an ARP entry should carry, or null when it names another product.
    /// An entry that repeated the declared code keeps repeating it. A sole entry embedding the
    /// previous version takes the analyzed code, which beats templating the version into it.
    /// </summary>
    private static string? InstallerProductCodeFor(
        AppsAndFeaturesEntry entry,
        int entryCount,
        ProductCodeRefresh productCode,
        string oldVersion,
        string newVersion)
    {
        if (entry.ProductCode is not { } current)
        {
            return null;
        }

        string templated = TemplateProductCode(current, oldVersion, newVersion);
        bool embedsOldVersion = !string.Equals(templated, current, StringComparison.Ordinal);
        if (productCode.Declared is { } declared
            && IsSameProductCode(current, declared)
            && !(embedsOldVersion && string.Equals(productCode.Refreshed, templated, StringComparison.Ordinal)))
        {
            return productCode.Refreshed;
        }

        // Without evidence the caller templates the entry itself, which records it as such.
        return entryCount == 1 && embedsOldVersion ? productCode.Analyzed : null;
    }

    /// <summary>
    /// Whether two spellings name one product: registry key names ignore case, and WM0006
    /// braces GUIDs that some installers (electron-builder) register without braces.
    /// </summary>
    private static bool IsSameProductCode(string left, string right)
        => string.Equals(left, right, StringComparison.OrdinalIgnoreCase)
            || (Guid.TryParse(left, out Guid leftGuid) && Guid.TryParse(right, out Guid rightGuid) && leftGuid == rightGuid);

    private static AppsAndFeaturesEntry? FindAnalysisArpEntry(
        AppsAndFeaturesEntry current,
        int index,
        int currentCount,
        IReadOnlyList<AppsAndFeaturesEntry>? analyzed)
    {
        if (analyzed is null || analyzed.Count == 0)
        {
            return null;
        }

        AppsAndFeaturesEntry[] identityMatches =
        [
            .. analyzed.Where(candidate =>
                MatchesDeclaredIdentity(current.ProductCode, candidate.ProductCode)
                || MatchesDeclaredIdentity(current.UpgradeCode, candidate.UpgradeCode)
                || MatchesDeclaredIdentity(current.DisplayName, candidate.DisplayName)),
        ];
        if (identityMatches.Length == 1)
        {
            return identityMatches[0];
        }

        return analyzed.Count == currentCount ? analyzed[index] : null;
    }

    private static bool MatchesDeclaredIdentity(string? current, string? analyzed)
        => !string.IsNullOrWhiteSpace(current)
            && !string.IsNullOrWhiteSpace(analyzed)
            && string.Equals(current, analyzed, StringComparison.Ordinal);

    private void RefreshInstallerIdentity(
        ManifestContext context,
        Installer installer,
        Installer? analysisInstaller,
        int installerIndex,
        string? oldVersion,
        string? newVersion)
    {
        string location = $"Installers[{installerIndex}]";
        installer.ProductCode = RefreshProductCode(
            context,
            installer.ProductCode,
            analysisInstaller?.ProductCode,
            oldVersion,
            newVersion,
            location,
            $"{location}.ProductCode");
        installer.PackageFamilyName = RefreshDeclaredIdentity(
            context,
            installer.PackageFamilyName,
            analysisInstaller?.PackageFamilyName,
            location,
            $"{location}.PackageFamilyName");
    }

    /// <summary>
    /// Refreshes a root ProductCode for the installers that inherit it. It stays at the root
    /// while they agree on one value; when their evidence differs, no root value could be right
    /// for all of them, so each gets its own.
    /// </summary>
    private void RefreshRootProductCode(
        ManifestContext context,
        InstallerManifest manifest,
        string? oldVersion,
        string? newVersion)
    {
        if (manifest.ProductCode is not { } root)
        {
            return;
        }

        (int Index, Installer Installer, string? Analyzed)[] inheriting =
        [
            .. (manifest.Installers ?? [])
                .Select((installer, index) => (index, installer, FindAnalysisInstaller(context, manifest, installer)?.ProductCode))
                .Where(static item => item.installer.ProductCode is null),
        ];
        string[] analyzed =
        [
            .. inheriting
                .Select(static item => item.Analyzed)
                .OfType<string>()
                .Where(static code => !string.IsNullOrWhiteSpace(code)),
        ];
        bool agree = analyzed.All(code => IsSameProductCode(code, analyzed[0]))
            && (analyzed.Length == 0
                || analyzed.Length == inheriting.Length
                || IsSameProductCode(analyzed[0], TemplateProductCode(root, oldVersion, newVersion)));
        if (agree)
        {
            manifest.ProductCode = RefreshProductCode(
                context,
                root,
                analyzed.FirstOrDefault(),
                oldVersion,
                newVersion,
                "root",
                nameof(manifest.ProductCode));
            return;
        }

        foreach ((int index, Installer installer, string? code) in inheriting)
        {
            string location = $"Installers[{index}]";
            installer.ProductCode = RefreshProductCode(
                context,
                root,
                code,
                oldVersion,
                newVersion,
                location,
                $"{location}.ProductCode");
        }

        manifest.ProductCode = null;
        AddIdentityEvidence(context, "root", nameof(manifest.ProductCode));
    }

    /// <summary>
    /// The analyzed ProductCode when there is one. Otherwise the current value with the previous
    /// version templated, or a review finding when it embeds some other version.
    /// </summary>
    private string? RefreshProductCode(
        ManifestContext context,
        string? current,
        string? analyzed,
        string? oldVersion,
        string? newVersion,
        string location,
        string fieldPath)
    {
        if (current is null || !string.IsNullOrWhiteSpace(analyzed))
        {
            return RefreshDeclaredIdentity(context, current, analyzed, location, fieldPath);
        }

        string templated = TemplateProductCode(current, oldVersion, newVersion);
        if (!string.Equals(templated, current, StringComparison.Ordinal))
        {
            string source = $"templated previous version token '{oldVersion}' to '{newVersion}'";
            context.AddChangeEvidence(
                this,
                ManifestContext.GetInstallerManifestPath(context.Manifests),
                fieldPath,
                source,
                RuleChangeConfidence.Medium);
            context.AddTrace(this, $"{location}: {fieldPath} updated ({source}).");
        }
        else if (oldVersion is not null
            && newVersion is not null
            && !string.Equals(oldVersion, newVersion, StringComparison.Ordinal)
            && !PolicyValues.ContainsVersionToken(current, newVersion)
            && PolicyValues.ContainsVersionLikeToken(current)
            && PreviousProductCodes(context).Contains(current, StringComparer.Ordinal))
        {
            AddCarriedVerbatimFinding(context, nameof(Installer.ProductCode), current, location);
        }

        return templated;
    }

    /// <summary>
    /// Replaces the previous version in a ProductCode. Only a dotted version is distinctive
    /// enough to rewrite identity: a bare number also matches suffixes such as Inno's
    /// <c>_is1</c>. GUIDs never embed a version.
    /// </summary>
    private static string TemplateProductCode(string value, string? oldVersion, string? newVersion)
        => oldVersion is null
            || newVersion is null
            || !oldVersion.Contains('.')
            || Guid.TryParse(value, out _)
                ? value
                : PolicyValues.ReplaceVersionToken(value, oldVersion, newVersion);

    private static IEnumerable<string?> PreviousProductCodes(ManifestContext context)
    {
        if (context.Previous?.Installer is not { } previous)
        {
            return [];
        }

        IEnumerable<InstallerFieldsBase> shapes = [previous, .. previous.Installers ?? []];
        return shapes.SelectMany(static shape =>
            (shape.AppsAndFeaturesEntries ?? []).Select(static entry => entry.ProductCode).Prepend(shape.ProductCode));
    }

    private string? RefreshDeclaredIdentity(
        ManifestContext context,
        string? current,
        string? analyzed,
        string location,
        string fieldPath)
    {
        if (current is null
            || string.IsNullOrWhiteSpace(analyzed)
            || string.Equals(current, analyzed, StringComparison.Ordinal))
        {
            return current;
        }

        AddIdentityEvidence(context, location, fieldPath);
        return analyzed;
    }

    private InstallerType? RefreshDeclaredIdentity(
        ManifestContext context,
        InstallerType? current,
        InstallerType? analyzed,
        string location,
        string fieldPath)
    {
        if (current is null || analyzed is null || current == analyzed)
        {
            return current;
        }

        AddIdentityEvidence(context, location, fieldPath);
        return analyzed;
    }

    private void AddIdentityEvidence(
        ManifestContext context,
        string location,
        string fieldPath)
    {
        context.AddChangeEvidence(
            this,
            ManifestContext.GetInstallerManifestPath(context.Manifests),
            fieldPath,
            "installer analysis identity evidence",
            RuleChangeConfidence.High);
        context.AddTrace(this, $"{location}: {fieldPath} refreshed from installer analysis identity evidence.");
    }

    private static bool TypesCompatible(InstallerType current, InstallerType analyzed)
        => current == analyzed
            || (current is InstallerType.Msi or InstallerType.Wix
                && analyzed is InstallerType.Msi or InstallerType.Wix)
            || (current == InstallerType.Exe
                && analyzed is InstallerType.Inno or InstallerType.Nullsoft or InstallerType.Wix or InstallerType.Burn);

    private string? Template(
        ManifestContext context,
        string? value,
        string? analysisValue,
        string oldVersion,
        string newVersion,
        string location,
        string fieldPath,
        bool preferAnalysisWithoutOldVersionToken)
    {
        if (value is null)
        {
            return value;
        }

        string replacement;
        string source;
        RuleChangeConfidence confidence;
        if (!string.IsNullOrWhiteSpace(analysisValue)
            && (preferAnalysisWithoutOldVersionToken
                || PolicyValues.ContainsVersionToken(value, oldVersion)))
        {
            replacement = analysisValue;
            source = "installer analysis ARP evidence";
            confidence = RuleChangeConfidence.High;
        }
        else if (!PolicyValues.ContainsVersionToken(value, oldVersion))
        {
            return value;
        }
        else
        {
            replacement = PolicyValues.ReplaceVersionToken(value, oldVersion, newVersion);
            source = $"templated previous version token '{oldVersion}' to '{newVersion}'";
            confidence = RuleChangeConfidence.Medium;
        }

        if (string.Equals(replacement, value, StringComparison.Ordinal))
        {
            return value;
        }

        context.AddChangeEvidence(
            this,
            ManifestContext.GetInstallerManifestPath(context.Manifests),
            fieldPath,
            source,
            confidence);
        context.AddTrace(this, $"{location}: {fieldPath} updated ({source}).");
        return replacement;
    }

    private void ReviewStaticValue(
        ManifestContext context,
        string? value,
        List<AppsAndFeaturesEntry>? previousEntries,
        string oldVersion,
        string newVersion,
        string location,
        string fieldName,
        Func<AppsAndFeaturesEntry, string?> selector)
    {
        if (value is null
            || PolicyValues.ContainsVersionToken(value, newVersion)
            || PolicyValues.ContainsVersionToken(value, oldVersion)
            || !PolicyValues.ContainsVersionLikeToken(value))
        {
            return;
        }

        bool carriedVerbatim = previousEntries is not null
            && previousEntries.Any(p => string.Equals(selector(p), value, StringComparison.Ordinal));
        if (carriedVerbatim)
        {
            AddCarriedVerbatimFinding(context, $"ARP {fieldName}", value, location);
        }
    }

    private void AddCarriedVerbatimFinding(ManifestContext context, string field, string value, string location)
        => context.AddFinding(this, RuleSeverity.Warning,
            $"{field} '{value}' was carried verbatim from the previous version and embeds a version-looking token that could not be templated; review whether it is static or stale.",
            location);

    /// <summary>An installer's (or the root's) effective ProductCode before and after the refresh, and its evidence.</summary>
    private readonly record struct ProductCodeRefresh(string? Declared, string? Refreshed, string? Analyzed);
}
