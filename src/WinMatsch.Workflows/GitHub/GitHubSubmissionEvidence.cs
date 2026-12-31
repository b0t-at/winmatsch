using System.Buffers.Binary;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using WinMatsch.Core;
using WinMatsch.Core.Yaml;
using WinMatsch.GitHub;
using WinMatsch.Workflows.Operations;
using YamlDotNet.Core;

namespace WinMatsch.Workflows.GitHub;

public sealed class EmptyRepositorySubmissionEvidenceProvider : IRepositorySubmissionEvidenceProvider
{
    public static EmptyRepositorySubmissionEvidenceProvider Instance { get; } = new();

    private EmptyRepositorySubmissionEvidenceProvider()
    {
    }

    public Task<RepositorySubmissionEvidence> GetEvidenceAsync(
        GitHubSubmissionRequest request,
        string upstreamHeadSha,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(RepositorySubmissionEvidence.Empty);
    }
}

public sealed partial class GitHubRepositorySubmissionEvidenceProvider(
    IGitHubRepositoryClient gitHub) : IRepositorySubmissionEvidenceProvider
{
    public const string PolicyPath = ".github/winmatsch/submission-evidence.json";
    private const int MaximumSiblingDirectories = 128;
    private const int MaximumInstallerFiles = 512;
    private const int MaximumPolicyItems = 1_024;
    private const long MaximumEvidenceFileBytes = 1_048_576;
    private const int MaximumMovedIdentifierPullRequests = 30;
    private const int MaximumMovedIdentifierCandidates = 8;
    private readonly IGitHubRepositoryClient _gitHub =
        gitHub ?? throw new ArgumentNullException(nameof(gitHub));

    public async Task<RepositorySubmissionEvidence> GetEvidenceAsync(
        GitHubSubmissionRequest request,
        string upstreamHeadSha,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(upstreamHeadSha);
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            RepositoryEvidencePolicy policy = await ReadPolicyAsync(
                request.UpstreamRepository,
                upstreamHeadSha,
                cancellationToken).ConfigureAwait(false);
            ImmutableArray<RepositoryInstallerEvidence> installerEvidence =
                await ReadSiblingInstallerEvidenceAsync(
                    request.UpstreamRepository,
                    upstreamHeadSha,
                    request.LocalPlan.PackageIdentifier,
                    policy.RetiredIdentifiers,
                    cancellationToken).ConfigureAwait(false);
            var evidence = installerEvidence.ToBuilder();
            foreach (PackageIdentifier retired in policy.RetiredIdentifiers
                         .OrderBy(static identifier => identifier.Value, StringComparer.OrdinalIgnoreCase))
            {
                if (!evidence.Any(item =>
                        item.RetiredIdentifier
                        && item.PackageIdentifier == retired))
                {
                    evidence.Add(new(
                        retired,
                        new PackageVersion("0"),
                        "",
                        PolicyPath,
                        RetiredIdentifier: true));
                }
            }

            var notes = ImmutableArray.CreateBuilder<string>();
            foreach (RepositoryInstallerEvidence item in await SearchInstallerHashEvidenceAsync(
                         request,
                         upstreamHeadSha,
                         installerEvidence,
                         notes,
                         cancellationToken).ConfigureAwait(false))
            {
                if (!evidence.Any(existing =>
                        string.Equals(existing.ManifestPath, item.ManifestPath, StringComparison.Ordinal)
                        && string.Equals(existing.InstallerSha256, item.InstallerSha256, StringComparison.OrdinalIgnoreCase)))
                {
                    evidence.Add(item);
                }
            }

            policy.VanityAnnotations.TryGetValue(
                request.LocalPlan.PackageIdentifier.Value,
                out ImmutableArray<string> vanityAnnotations);
            return new()
            {
                Notes = notes.ToImmutable(),
                InstallerEvidence =
                [
                    .. evidence
                        .OrderBy(static item => item.PackageIdentifier.Value, StringComparer.OrdinalIgnoreCase)
                        .ThenBy(static item => item.PackageVersion.Value, StringComparer.OrdinalIgnoreCase)
                        .ThenBy(static item => item.ManifestPath, StringComparer.Ordinal)
                        .ThenBy(static item => item.InstallerSha256, StringComparer.OrdinalIgnoreCase),
                ],
                DuplicateHashes = new()
                {
                    DeniedSha256 = policy.DeniedSha256,
                    AllowedSha256 = policy.AllowedSha256,
                    OverrideAnnotation = policy.OverrideAnnotation,
                },
                VanityUrlAnnotations = vanityAnnotations.IsDefault ? [] : vanityAnnotations,
            };
        }
        catch (GitHubApiException exception)
            when (exception.ErrorKind == GitHubApiErrorKind.TreeTruncated)
        {
            throw new RepositorySubmissionEvidenceException(
                "Pinned repository submission evidence tree was truncated and cannot be trusted.",
                exception);
        }
        catch (Exception exception) when (
            exception is InvalidDataException
                or JsonException
                or YamlException
                or ArgumentException)
        {
            throw new RepositorySubmissionEvidenceException(
                "Pinned repository submission evidence is malformed or exceeds a safety limit.",
                exception);
        }
    }

    /// <summary>
    /// Finds manifests under other identifiers that already carry one of the planned installer
    /// hashes, so a package that moved (HiroSystems.Clarinet → StacksLabs.Clarinet,
    /// PatrickHener.Goshs → GoshsLabs.Goshs, Grandpied33.STH → STH.STH) trips GH1011 here
    /// instead of a Possible-Duplicate removal upstream. The sibling scan only sees the same
    /// publisher directory. Two best-effort sources are combined; a failure adds a note only:
    /// <list type="bullet">
    /// <item>GitHub code search, first probed with a hash already published for this package —
    /// code search does not index every repository (microsoft/winget-pkgs returns nothing), and
    /// an empty answer from a blind index must not read as "no duplicate".</item>
    /// <item>Pull requests whose title names another identifier with the same final segment and
    /// the same version; the manifest at the pinned commit is read and its hashes compared.</item>
    /// </list>
    /// </summary>
    private async Task<ImmutableArray<RepositoryInstallerEvidence>> SearchInstallerHashEvidenceAsync(
        GitHubSubmissionRequest request,
        string upstreamHeadSha,
        ImmutableArray<RepositoryInstallerEvidence> siblingEvidence,
        ImmutableArray<string>.Builder notes,
        CancellationToken cancellationToken)
    {
        var results = ImmutableArray.CreateBuilder<RepositoryInstallerEvidence>();
        string[] hashes =
        [
            .. request.LocalPlan.Preflight.InstallerArtifacts
                .Select(static artifact => artifact.Download.Sha256.Value)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Order(StringComparer.OrdinalIgnoreCase),
        ];
        if (hashes.Length == 0)
        {
            return [];
        }

        if (await IsCodeSearchEffectiveAsync(request, siblingEvidence, notes, cancellationToken)
                .ConfigureAwait(false))
        {
            await SearchCodeForHashesAsync(request, hashes, results, notes, cancellationToken)
                .ConfigureAwait(false);
        }

        await SearchMovedIdentifierManifestsAsync(
            request,
            upstreamHeadSha,
            hashes,
            results,
            notes,
            cancellationToken).ConfigureAwait(false);
        return results.ToImmutable();
    }

    private async Task<bool> IsCodeSearchEffectiveAsync(
        GitHubSubmissionRequest request,
        ImmutableArray<RepositoryInstallerEvidence> siblingEvidence,
        ImmutableArray<string>.Builder notes,
        CancellationToken cancellationToken)
    {
        RepositoryInstallerEvidence? published = siblingEvidence
            .Where(item => !item.RetiredIdentifier
                && !string.IsNullOrWhiteSpace(item.InstallerSha256)
                && string.Equals(
                    item.PackageIdentifier.Value,
                    request.LocalPlan.PackageIdentifier.Value,
                    StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(static item => item.PackageVersion)
            .FirstOrDefault();
        if (published is null)
        {
            // A new package has nothing to probe with; an unverified search is still better than none.
            return true;
        }

        IReadOnlyList<CodeSearchMatch> matches;
        try
        {
            matches = await _gitHub.SearchCodeAsync(
                request.UpstreamRepository,
                new CodeSearch(published.InstallerSha256),
                cancellationToken).ConfigureAwait(false);
        }
        catch (NotSupportedException)
        {
            notes.Add("Cross-identifier installer-hash search is not supported by this GitHub client.");
            return false;
        }
        catch (Exception exception) when (exception is GitHubApiException or HttpRequestException)
        {
            notes.Add($"Cross-identifier installer-hash search was unavailable: {exception.Message}");
            return false;
        }

        if (matches.Any(match => string.Equals(match.Path, published.ManifestPath, StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        notes.Add(
            $"Cross-identifier installer-hash code search does not index {request.UpstreamRepository}: "
            + $"the published hash in '{published.ManifestPath}' was not found, so code search was skipped.");
        return false;
    }

    private async Task SearchCodeForHashesAsync(
        GitHubSubmissionRequest request,
        string[] hashes,
        ImmutableArray<RepositoryInstallerEvidence>.Builder results,
        ImmutableArray<string>.Builder notes,
        CancellationToken cancellationToken)
    {
        foreach (string hash in hashes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            IReadOnlyList<CodeSearchMatch> matches;
            try
            {
                matches = await _gitHub.SearchCodeAsync(
                    request.UpstreamRepository,
                    new CodeSearch(hash),
                    cancellationToken).ConfigureAwait(false);
            }
            catch (NotSupportedException)
            {
                notes.Add("Cross-identifier installer-hash search is not supported by this GitHub client.");
                break;
            }
            catch (GitHubApiException exception)
            {
                notes.Add($"Cross-identifier installer-hash search was unavailable: {exception.Message}");
                break;
            }
            catch (HttpRequestException exception)
            {
                notes.Add($"Cross-identifier installer-hash search failed: {exception.Message}");
                break;
            }

            foreach (CodeSearchMatch match in matches.OrderBy(static match => match.Path, StringComparer.Ordinal))
            {
                if (TryParseInstallerManifestPath(match.Path, out PackageIdentifier? identifier, out PackageVersion? version)
                    && !string.Equals(
                        identifier!.Value,
                        request.LocalPlan.PackageIdentifier.Value,
                        StringComparison.OrdinalIgnoreCase))
                {
                    results.Add(new(identifier, version!, hash, match.Path));
                }
            }
        }
    }

    private async Task SearchMovedIdentifierManifestsAsync(
        GitHubSubmissionRequest request,
        string upstreamHeadSha,
        string[] hashes,
        ImmutableArray<RepositoryInstallerEvidence>.Builder results,
        ImmutableArray<string>.Builder notes,
        CancellationToken cancellationToken)
    {
        PackageIdentifier ours = request.LocalPlan.PackageIdentifier;
        PackageVersion version = request.LocalPlan.PackageVersion;
        string name = ours.Value[(ours.Value.LastIndexOf('.') + 1)..];
        if (name.Length == 0 || name.Length > 64 || version.Value.Length > 64)
        {
            return;
        }

        IReadOnlyList<PullRequestInfo> pullRequests;
        try
        {
            pullRequests = await _gitHub.SearchPullRequestsByTextAsync(
                request.UpstreamRepository,
                new PullRequestTextSearch([name, version.Value], PullRequestState.All)
                {
                    MaximumResults = MaximumMovedIdentifierPullRequests,
                },
                cancellationToken).ConfigureAwait(false);
        }
        catch (NotSupportedException)
        {
            return;
        }
        catch (Exception exception) when (exception is GitHubApiException or HttpRequestException)
        {
            notes.Add($"Moved-identifier pull-request search was unavailable: {exception.Message}");
            return;
        }

        string suffix = "." + name;
        PackageIdentifier[] candidates =
        [
            .. pullRequests
                .SelectMany(static pullRequest => IdentifierToken().Matches(pullRequest.Title))
                .Select(static match => match.Value)
                .Where(value => value.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(value, ours.Value, StringComparison.OrdinalIgnoreCase))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Order(StringComparer.OrdinalIgnoreCase)
                .Take(MaximumMovedIdentifierCandidates)
                .Select(static value => PackageIdentifier.TryCreate(value, out PackageIdentifier? identifier)
                    ? identifier
                    : null)
                .OfType<PackageIdentifier>(),
        ];
        foreach (PackageIdentifier candidate in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string path = ManifestPaths.GetVersionDirectory(candidate, version)
                + "/" + ManifestPaths.GetInstallerFileName(candidate);
            RepositoryContent content;
            try
            {
                content = await _gitHub.GetContentAsync(
                    request.UpstreamRepository,
                    path,
                    upstreamHeadSha,
                    cancellationToken).ConfigureAwait(false);
            }
            catch (GitHubApiException exception) when (exception.StatusCode == HttpStatusCode.NotFound)
            {
                continue;
            }
            catch (Exception exception) when (exception is GitHubApiException or HttpRequestException)
            {
                notes.Add($"Moved-identifier manifest '{path}' could not be read: {exception.Message}");
                continue;
            }

            if (content.Bytes.Length > MaximumEvidenceFileBytes)
            {
                continue;
            }

            InstallerManifest manifest;
            try
            {
                manifest = ManifestYamlReader.ReadInstaller(
                    ManifestYamlText.RepairForReading(content.GetText(), out _));
            }
            catch (Exception exception) when (
                exception is InvalidDataException or FormatException or ArgumentException or YamlException)
            {
                continue;
            }

            foreach (string hash in (manifest.Installers ?? [])
                         .Select(static installer => installer.InstallerSha256?.Value)
                         .OfType<string>()
                         .Where(value => hashes.Contains(value, StringComparer.OrdinalIgnoreCase))
                         .Distinct(StringComparer.OrdinalIgnoreCase))
            {
                results.Add(new(candidate, version, hash, path));
            }
        }
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"[A-Za-z0-9][A-Za-z0-9_+\-]*(?:\.[A-Za-z0-9_+\-]+)+")]
    private static partial System.Text.RegularExpressions.Regex IdentifierToken();

    private static bool TryParseInstallerManifestPath(
        string path,
        out PackageIdentifier? identifier,
        out PackageVersion? version)
    {
        identifier = null;
        version = null;
        const string suffix = ".installer.yaml";
        if (!path.StartsWith("manifests/", StringComparison.Ordinal)
            || !path.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string[] segments = path.Split('/');
        if (segments.Length < 5)
        {
            return false;
        }

        return PackageIdentifier.TryCreate(segments[^1][..^suffix.Length], out identifier)
            && PackageVersion.TryCreate(segments[^2], out version);
    }

    private async Task<ImmutableArray<RepositoryInstallerEvidence>> ReadSiblingInstallerEvidenceAsync(
        RepositoryCoordinates repository,
        string pinnedSha,
        PackageIdentifier packageIdentifier,
        ImmutableHashSet<PackageIdentifier> retiredIdentifiers,
        CancellationToken cancellationToken)
    {
        string[] identifierSegments = packageIdentifier.Value.Split('.');
        if (identifierSegments.Length < 2)
        {
            return [];
        }

        string[] parentSegments =
        [
            "manifests",
            char.ToLowerInvariant(packageIdentifier.Value[0]).ToString(),
            .. identifierSegments[..^1],
        ];
        string treeish = pinnedSha;
        var resolvedParentSegments = new List<string>(parentSegments.Length);
        foreach (string segment in parentSegments)
        {
            cancellationToken.ThrowIfCancellationRequested();
            IReadOnlyList<RepositoryTreeEntry> entries = await _gitHub.GetTreeAsync(
                repository,
                treeish,
                recursive: false,
                cancellationToken).ConfigureAwait(false);
            RepositoryTreeEntry? next = FindTreeEntry(entries, segment);
            if (next is null)
            {
                return [];
            }

            treeish = next.Sha;
            resolvedParentSegments.Add(next.Path);
        }

        IReadOnlyList<RepositoryTreeEntry> siblings = await _gitHub.GetTreeAsync(
            repository,
            treeish,
            recursive: false,
            cancellationToken).ConfigureAwait(false);
        RepositoryTreeEntry[] siblingDirectories =
        [
            .. siblings
                .Where(static entry => entry.Type == RepositoryTreeEntryType.Tree)
                .OrderBy(static entry => entry.Path, StringComparer.Ordinal),
        ];
        if (siblingDirectories.Length > MaximumSiblingDirectories)
        {
            throw new InvalidDataException(
                $"Repository evidence sibling count exceeds {MaximumSiblingDirectories} at pinned commit {pinnedSha}.");
        }

        if (siblingDirectories
                .Select(static entry => entry.Path)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Count() != siblingDirectories.Length)
        {
            throw new InvalidDataException(
                "Pinned repository evidence contains case-colliding sibling directories.");
        }

        var installerFiles = new List<(string Path, string Sha)>();
        string parentPath = string.Join('/', resolvedParentSegments);
        foreach (RepositoryTreeEntry sibling in siblingDirectories)
        {
            IReadOnlyList<RepositoryTreeEntry> tree = await _gitHub.GetTreeAsync(
                repository,
                sibling.Sha,
                recursive: true,
                cancellationToken).ConfigureAwait(false);
            installerFiles.AddRange(tree
                .Where(static entry =>
                    entry.Type == RepositoryTreeEntryType.Blob
                    && entry.Path.EndsWith(".installer.yaml", StringComparison.OrdinalIgnoreCase))
                .Select(entry => (
                    $"{parentPath}/{sibling.Path}/{entry.Path}",
                    entry.Sha)));
            if (installerFiles.Count > MaximumInstallerFiles)
            {
                throw new InvalidDataException(
                    $"Repository evidence installer-file count exceeds {MaximumInstallerFiles} at pinned commit {pinnedSha}.");
            }
        }

        var evidence = ImmutableArray.CreateBuilder<RepositoryInstallerEvidence>();
        foreach ((string path, _) in installerFiles.OrderBy(static item => item.Path, StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            RepositoryContent content = await _gitHub.GetContentAsync(
                repository,
                path,
                pinnedSha,
                cancellationToken).ConfigureAwait(false);
            if (content.Size > MaximumEvidenceFileBytes
                || content.Bytes.Length > MaximumEvidenceFileBytes)
            {
                throw new InvalidDataException(
                    $"Repository evidence manifest '{path}' exceeds {MaximumEvidenceFileBytes} bytes.");
            }

            string yaml = new UTF8Encoding(false, true).GetString(content.Bytes.Span);
            InstallerManifest manifest = ManifestYamlReader.ReadInstaller(yaml);
            PackageIdentifier identifier = manifest.PackageIdentifier
                ?? throw new InvalidDataException($"Repository evidence manifest '{path}' has no package identifier.");
            PackageVersion version = manifest.PackageVersion
                ?? throw new InvalidDataException($"Repository evidence manifest '{path}' has no package version.");
            bool retired = retiredIdentifiers.Contains(identifier);
            foreach (Installer installer in manifest.Installers ?? [])
            {
                if (installer.InstallerSha256 is null)
                {
                    continue;
                }

                evidence.Add(new(
                    identifier,
                    version,
                    installer.InstallerSha256.Value,
                    path,
                    retired));
            }
        }

        return evidence.ToImmutable();
    }

    private static RepositoryTreeEntry? FindTreeEntry(
        IReadOnlyList<RepositoryTreeEntry> entries,
        string segment)
    {
        RepositoryTreeEntry[] matches =
        [
            .. entries.Where(entry =>
                entry.Type == RepositoryTreeEntryType.Tree
                && string.Equals(entry.Path, segment, StringComparison.OrdinalIgnoreCase)),
        ];
        return matches.Length switch
        {
            0 => null,
            1 => matches[0],
            _ => throw new InvalidDataException(
                $"Pinned repository evidence contains case-colliding path segment '{segment}'."),
        };
    }

    private async Task<RepositoryEvidencePolicy> ReadPolicyAsync(
        RepositoryCoordinates repository,
        string pinnedSha,
        CancellationToken cancellationToken)
    {
        RepositoryContent content;
        try
        {
            content = await _gitHub.GetContentAsync(
                repository,
                PolicyPath,
                pinnedSha,
                cancellationToken).ConfigureAwait(false);
        }
        catch (GitHubApiException exception) when (exception.StatusCode == HttpStatusCode.NotFound)
        {
            return RepositoryEvidencePolicy.Empty;
        }

        if (content.Size > MaximumEvidenceFileBytes
            || content.Bytes.Length > MaximumEvidenceFileBytes)
        {
            throw new InvalidDataException(
                $"Repository evidence policy exceeds {MaximumEvidenceFileBytes} bytes.");
        }

        using JsonDocument document = JsonDocument.Parse(content.Bytes);
        JsonElement root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidDataException("Repository evidence policy must be a JSON object.");
        }

        ImmutableHashSet<PackageIdentifier> retired = ReadIdentifiers(root, "retiredIdentifiers");
        ImmutableHashSet<string> denied = ImmutableHashSet<string>.Empty.WithComparer(
            StringComparer.OrdinalIgnoreCase);
        ImmutableHashSet<string> allowed = ImmutableHashSet<string>.Empty.WithComparer(
            StringComparer.OrdinalIgnoreCase);
        string? annotation = null;
        if (root.TryGetProperty("duplicateHashes", out JsonElement duplicateHashes))
        {
            if (duplicateHashes.ValueKind != JsonValueKind.Object)
            {
                throw new InvalidDataException("duplicateHashes must be a JSON object.");
            }

            denied = ReadHashes(duplicateHashes, "deniedSha256");
            allowed = ReadHashes(duplicateHashes, "allowedSha256");
            annotation = ReadOptionalString(duplicateHashes, "overrideAnnotation");
        }

        ImmutableDictionary<string, ImmutableArray<string>> vanity =
            ReadVanityAnnotations(root);
        return new(retired, denied, allowed, annotation, vanity);
    }

    private static ImmutableHashSet<PackageIdentifier> ReadIdentifiers(
        JsonElement root,
        string property)
        => ReadStrings(root, property)
            .Select(static value => new PackageIdentifier(value))
            .ToImmutableHashSet();

    private static ImmutableHashSet<string> ReadHashes(
        JsonElement root,
        string property)
        => ReadStrings(root, property)
            .Select(static value => new Sha256Hash(value).Normalized)
            .ToImmutableHashSet(StringComparer.OrdinalIgnoreCase);

    private static ImmutableArray<string> ReadStrings(
        JsonElement root,
        string property)
    {
        if (!root.TryGetProperty(property, out JsonElement values))
        {
            return [];
        }

        return ReadStringArray(values, property);
    }

    private static ImmutableArray<string> ReadStringArray(
        JsonElement values,
        string property)
    {
        if (values.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidDataException($"{property} must be a JSON array.");
        }

        string[] result =
        [
            .. values.EnumerateArray().Select(item =>
                item.ValueKind == JsonValueKind.String
                    && !string.IsNullOrWhiteSpace(item.GetString())
                    ? item.GetString()!.Trim()
                    : throw new InvalidDataException($"{property} entries must be non-empty strings.")),
        ];
        if (result.Length > MaximumPolicyItems)
        {
            throw new InvalidDataException(
                $"{property} exceeds the {MaximumPolicyItems}-item repository evidence limit.");
        }

        return
        [
            .. result.Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase),
        ];
    }

    private static string? ReadOptionalString(JsonElement root, string property)
    {
        if (!root.TryGetProperty(property, out JsonElement value)
            || value.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (value.ValueKind != JsonValueKind.String
            || string.IsNullOrWhiteSpace(value.GetString()))
        {
            throw new InvalidDataException($"{property} must be a non-empty string when present.");
        }

        return value.GetString()!.Trim();
    }

    private static ImmutableDictionary<string, ImmutableArray<string>> ReadVanityAnnotations(
        JsonElement root)
    {
        if (!root.TryGetProperty("vanityUrlAnnotations", out JsonElement annotations))
        {
            return ImmutableDictionary<string, ImmutableArray<string>>.Empty
                .WithComparers(StringComparer.OrdinalIgnoreCase);
        }

        if (annotations.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidDataException("vanityUrlAnnotations must be a JSON object.");
        }

        var builder = ImmutableDictionary.CreateBuilder<string, ImmutableArray<string>>(
            StringComparer.OrdinalIgnoreCase);
        int count = 0;
        foreach (JsonProperty entry in annotations.EnumerateObject())
        {
            PackageIdentifier identifier = new(entry.Name);
            ImmutableArray<string> values = ReadStringArray(
                entry.Value,
                $"vanityUrlAnnotations.{entry.Name}");
            count += values.Length + 1;
            if (count > MaximumPolicyItems)
            {
                throw new InvalidDataException(
                    $"vanityUrlAnnotations exceeds the {MaximumPolicyItems}-item repository evidence limit.");
            }

            builder.Add(identifier.Value, values);
        }

        return builder.ToImmutable();
    }

    private sealed record RepositoryEvidencePolicy(
        ImmutableHashSet<PackageIdentifier> RetiredIdentifiers,
        ImmutableHashSet<string> DeniedSha256,
        ImmutableHashSet<string> AllowedSha256,
        string? OverrideAnnotation,
        ImmutableDictionary<string, ImmutableArray<string>> VanityAnnotations)
    {
        public static RepositoryEvidencePolicy Empty { get; } = new(
            ImmutableHashSet<PackageIdentifier>.Empty,
            ImmutableHashSet<string>.Empty.WithComparer(StringComparer.OrdinalIgnoreCase),
            ImmutableHashSet<string>.Empty.WithComparer(StringComparer.OrdinalIgnoreCase),
            null,
            ImmutableDictionary<string, ImmutableArray<string>>.Empty
                .WithComparers(StringComparer.OrdinalIgnoreCase));
    }
}

public sealed class GitHubPullRequestManifestEvidenceProvider(IGitHubRepositoryClient gitHub)
    : IPullRequestManifestEvidenceProvider
{
    private readonly IGitHubRepositoryClient _gitHub =
        gitHub ?? throw new ArgumentNullException(nameof(gitHub));
    private readonly ConcurrentDictionary<EvidenceCacheKey, PullRequestManifestEvidence> _cache = [];
    private readonly ConcurrentDictionary<ChangedFilesCacheKey, ChangedFilesCacheEntry>
        _changedFilesCache = [];
    private readonly ConcurrentDictionary<PullRequestSnapshotKey, PullRequestInfo>
        _pullRequestSnapshots = [];
    private readonly ConcurrentDictionary<ChangedFilesCacheKey, byte>
        _contentFallbackCandidates = [];

    public async Task<IReadOnlyList<PullRequestInfo>> GetCandidatesAsync(
        GitHubSubmissionPlan plan,
        IReadOnlyList<PullRequestInfo> openPullRequests,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(openPullRequests);
        cancellationToken.ThrowIfCancellationRequested();
        openPullRequests = NormalizePullRequests(openPullRequests);
        _pullRequestSnapshots.Clear();
        if (openPullRequests.Count > PullRequestManifestEvidenceLimits.MaximumOpenPullRequests)
        {
            throw new PullRequestEvidenceLimitException(
                "Open pull-request discovery exceeds the safe evidence limit of " +
                $"{PullRequestManifestEvidenceLimits.MaximumOpenPullRequests}.");
        }

        var plannedPaths = new ManifestPathSet(plan);
        if (openPullRequests.Count > PullRequestManifestEvidenceLimits.MaximumCandidates)
        {
            PullRequestInfo[] canonicalCandidates =
            [
                .. openPullRequests
                    .Where(pullRequest => GitHubSubmissionFormatter.IsCanonicalTitleForEquivalentVersion(
                        pullRequest.Title,
                        plan.Request.LocalPlan.PackageIdentifier,
                        plan.Request.LocalPlan.PackageVersion))
                    .OrderBy(static pullRequest => pullRequest.Number),
            ];
            if (canonicalCandidates.Length > PullRequestManifestEvidenceLimits.MaximumCandidates)
            {
                throw new PullRequestEvidenceLimitException(
                    $"Manifest evidence candidate count exceeds the safe limit of {PullRequestManifestEvidenceLimits.MaximumCandidates}.");
            }

            var canonicalNumbers = canonicalCandidates
                .Select(static pullRequest => pullRequest.Number)
                .ToHashSet();
            PullRequestInfo[] pathScreeningCandidates =
            [
                .. openPullRequests.Where(pullRequest =>
                    !canonicalNumbers.Contains(pullRequest.Number)),
            ];
            var pathScreeningByNumber = pathScreeningCandidates.ToDictionary(
                static pullRequest => pullRequest.Number);
            var currentByNumber = pathScreeningCandidates.ToDictionary(
                static pullRequest => pullRequest.Number,
                pullRequest => ResolvePullRequestSnapshot(
                    plan.Request.UpstreamRepository,
                    pullRequest));
            var pathMatchNumbers = new HashSet<long>();
            var promotedCanonicalNumbers = new HashSet<long>();
            foreach ((long number, PullRequestInfo current) in currentByNumber)
            {
                PullRequestInfo original = pathScreeningByNumber[number];
                bool remainsInScope = current.State == PullRequestState.Open
                    && string.Equals(
                        current.BaseBranch,
                        original.BaseBranch,
                        StringComparison.Ordinal);
                if (remainsInScope
                    && GitHubSubmissionFormatter.IsCanonicalTitleForEquivalentVersion(
                        current.Title,
                        plan.Request.LocalPlan.PackageIdentifier,
                        plan.Request.LocalPlan.PackageVersion))
                {
                    promotedCanonicalNumbers.Add(number);
                }

                if (remainsInScope
                    && (IsContentFallbackCandidate(
                        plan.Request.UpstreamRepository,
                        current)
                    || (HasCurrentChangedFiles(
                            plan.Request.UpstreamRepository,
                            current,
                            plannedPaths.MayExistInBase)
                        && ContainsTargetPath(
                        GetCachedChangedFiles(plan.Request.UpstreamRepository, current),
                        plannedPaths))))
                {
                    pathMatchNumbers.Add(number);
                }
            }

            int retainedCandidateCount = canonicalNumbers
                .Concat(pathMatchNumbers)
                .Concat(promotedCanonicalNumbers)
                .Distinct()
                .Count();
            if (retainedCandidateCount > PullRequestManifestEvidenceLimits.MaximumCandidates)
            {
                throw new PullRequestEvidenceLimitException(
                    $"Manifest evidence candidate count exceeds the safe limit of {PullRequestManifestEvidenceLimits.MaximumCandidates}.");
            }

            PullRequestInfo[] missing =
            [
                .. currentByNumber.Values.Where(current =>
                    !HasCurrentChangedFiles(
                            plan.Request.UpstreamRepository,
                            current,
                            plannedPaths.MayExistInBase)
                    && !IsContentFallbackCandidate(
                        plan.Request.UpstreamRepository,
                        current)),
            ];
            IReadOnlyDictionary<long, PullRequestChangedFilesSnapshot> screened =
                missing.Length == 0
                    ? new Dictionary<long, PullRequestChangedFilesSnapshot>()
                    : await GetPathScreeningSnapshotsAsync(
                        plan.Request.UpstreamRepository,
                        missing,
                        plannedPaths,
                        PullRequestManifestEvidenceLimits.MaximumCandidates
                            - retainedCandidateCount,
                        cancellationToken).ConfigureAwait(false);
            if (screened.Count != missing.Length)
            {
                throw new PullRequestEvidenceLimitException(
                    "Pull request changed-file screening returned an incomplete batch.");
            }

            foreach (PullRequestInfo expected in missing)
            {
                if (!screened.TryGetValue(
                        expected.Number,
                        out PullRequestChangedFilesSnapshot? snapshot)
                    || !pathScreeningByNumber.TryGetValue(
                        expected.Number,
                        out PullRequestInfo? original))
                {
                    throw new PullRequestEvidenceLimitException(
                        $"Pull request #{expected.Number} changed-file screening returned incomplete or out-of-scope evidence.");
                }

                PullRequestInfo resolvedExpected = ResolvePullRequestSnapshot(
                    plan.Request.UpstreamRepository,
                    original);
                bool snapshotRemainsInScope =
                    snapshot.PullRequest.State == PullRequestState.Open
                    && string.Equals(
                        snapshot.PullRequest.BaseBranch,
                        original.BaseBranch,
                        StringComparison.Ordinal);
                PullRequestInfo current = !snapshotRemainsInScope
                    || snapshot.RequiresRescreen
                    ? snapshot.PullRequest
                    : snapshot.RequiresContentFallback
                        ? CacheContentFallbackSnapshot(
                        plan.Request.UpstreamRepository,
                        resolvedExpected,
                        original,
                        snapshot)
                        : CacheChangedFilesSnapshot(
                        plan.Request.UpstreamRepository,
                        resolvedExpected,
                        original,
                        snapshot);
                currentByNumber[original.Number] = current;
                bool remainsInScope = current.State == PullRequestState.Open
                    && string.Equals(
                        current.BaseBranch,
                        original.BaseBranch,
                        StringComparison.Ordinal);
                if (remainsInScope
                    && GitHubSubmissionFormatter.IsCanonicalTitleForEquivalentVersion(
                        current.Title,
                        plan.Request.LocalPlan.PackageIdentifier,
                        plan.Request.LocalPlan.PackageVersion))
                {
                    promotedCanonicalNumbers.Add(original.Number);
                }

                if (remainsInScope
                    && (snapshot.RequiresContentFallback
                        || ContainsTargetPath(
                            GetCachedChangedFiles(plan.Request.UpstreamRepository, current),
                            plannedPaths)))
                {
                    pathMatchNumbers.Add(original.Number);
                }
            }

            PullRequestInfo[] screenedCandidates =
            [
                .. canonicalCandidates
                    .Concat(pathScreeningCandidates.Where(pullRequest =>
                        pathMatchNumbers.Contains(pullRequest.Number)
                        || promotedCanonicalNumbers.Contains(pullRequest.Number)))
                    .DistinctBy(static pullRequest => pullRequest.Number)
                    .OrderBy(static pullRequest => pullRequest.Number),
            ];
            if (screenedCandidates.Length > PullRequestManifestEvidenceLimits.MaximumCandidates)
            {
                throw new PullRequestEvidenceLimitException(
                    $"Manifest evidence candidate count exceeds the safe limit of {PullRequestManifestEvidenceLimits.MaximumCandidates}.");
            }

            return screenedCandidates;
        }

        var candidates = new List<PullRequestInfo>();
        IReadOnlyDictionary<long, PullRequestInfo> currentPullRequests =
            await EnsureChangedFilesAsync(
            plan.Request.UpstreamRepository,
            openPullRequests,
            plannedPaths.MayExistInBase,
            cancellationToken).ConfigureAwait(false);
        foreach (PullRequestInfo pullRequest in openPullRequests.OrderBy(static item => item.Number))
        {
            cancellationToken.ThrowIfCancellationRequested();
            PullRequestInfo current = currentPullRequests[pullRequest.Number];
            if (current.State != PullRequestState.Open
                || !string.Equals(
                    current.BaseBranch,
                    pullRequest.BaseBranch,
                    StringComparison.Ordinal))
            {
                continue;
            }

            candidates.Add(pullRequest);
            if (candidates.Count > PullRequestManifestEvidenceLimits.MaximumCandidates)
            {
                throw new PullRequestEvidenceLimitException(
                    $"Manifest evidence candidate count exceeds the safe limit of {PullRequestManifestEvidenceLimits.MaximumCandidates}.");
            }
        }

        return candidates;
    }

    public async Task<PullRequestManifestEvidence> GetEvidenceAsync(
        GitHubSubmissionPlan plan,
        PullRequestInfo pullRequest,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(pullRequest);
        cancellationToken.ThrowIfCancellationRequested();
        PullRequestInfo snapshot = ResolvePullRequestSnapshot(
            plan.Request.UpstreamRepository,
            pullRequest);
        PullRequestInfo current = await ReadCurrentPullRequestAsync(
            plan,
            snapshot,
            cancellationToken).ConfigureAwait(false);
        string fingerprint = CreatePlanFingerprint(plan);
        var key = new EvidenceCacheKey(
            plan.Request.UpstreamRepository.ToString(),
            fingerprint,
            current.Number,
            current.HeadRepository!.ToString(),
            current.HeadSha,
            current.BaseBranch,
            current.BaseSha!);
        if (_cache.TryGetValue(key, out PullRequestManifestEvidence? cached))
        {
            bool hasCanonicalTitle = GitHubSubmissionFormatter.IsCanonicalTitleForEquivalentVersion(
                current.Title,
                plan.Request.LocalPlan.PackageIdentifier,
                plan.Request.LocalPlan.PackageVersion);
            if (!hasCanonicalTitle
                && cached.HasCanonicalTitle
                && !cached.HasManifestPath
                && !cached.HasMatchingContent)
            {
                _cache.TryRemove(key, out _);
            }
            else
            {
                return cached with { HasCanonicalTitle = hasCanonicalTitle };
            }
        }

        PullRequestManifestEvidence evidence = await GetEvidenceCoreAsync(
            plan,
            current,
            cancellationToken).ConfigureAwait(false);
        if (evidence.HasManifestPath
            || evidence.HasMatchingContent
            || !evidence.HasCanonicalTitle)
        {
            _cache.TryAdd(key, evidence);
        }

        return evidence;
    }

    private async Task<PullRequestManifestEvidence> GetEvidenceCoreAsync(
        GitHubSubmissionPlan plan,
        PullRequestInfo pullRequest,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        bool hasCanonicalTitle = GitHubSubmissionFormatter.IsCanonicalTitleForEquivalentVersion(
            pullRequest.Title,
            plan.Request.LocalPlan.PackageIdentifier,
            plan.Request.LocalPlan.PackageVersion);
        if (hasCanonicalTitle)
        {
            await VerifyPullRequestIdentityAsync(
                plan,
                pullRequest,
                cancellationToken).ConfigureAwait(false);
            return new(false, false, true);
        }

        string targetPrefix = plan.PackageVersionDirectory + "/";
        WorkflowFileChange[] plannedChanges =
        [
            .. plan.Request.LocalPlan.FileChanges.Where(change =>
                change.RepositoryPath.StartsWith(targetPrefix, StringComparison.Ordinal)),
        ];
        var targetPaths = new ManifestPathSet(plan);
        bool requiresContentFallback = IsContentFallbackCandidate(
            plan.Request.UpstreamRepository,
            pullRequest);
        bool hasManifestPath = false;
        if (!requiresContentFallback)
        {
            IReadOnlyDictionary<long, PullRequestInfo> currentPullRequests =
                await EnsureChangedFilesAsync(
                plan.Request.UpstreamRepository,
                [pullRequest],
                targetPaths.MayExistInBase,
                cancellationToken).ConfigureAwait(false);
            PullRequestInfo changedFilesIdentity = currentPullRequests[pullRequest.Number];
            if (!HasSamePullRequestIdentity(changedFilesIdentity, pullRequest))
            {
                throw new PullRequestEvidenceLimitException(
                    $"Pull request #{pullRequest.Number} head or base identity changed while gathering manifest evidence.");
            }

            requiresContentFallback = IsContentFallbackCandidate(
                plan.Request.UpstreamRepository,
                changedFilesIdentity);
            if (!requiresContentFallback)
            {
                IReadOnlyList<PullRequestChangedFile> changedFiles =
                    GetCachedChangedFiles(plan.Request.UpstreamRepository, changedFilesIdentity);
                hasManifestPath = ContainsTargetPath(changedFiles, targetPaths);
            }
        }

        if (hasCanonicalTitle || hasManifestPath)
        {
            await VerifyPullRequestIdentityAsync(
                plan,
                pullRequest,
                cancellationToken).ConfigureAwait(false);
            return new(hasManifestPath, false, hasCanonicalTitle);
        }

        RepositoryInfo headRepository = await _gitHub.GetRepositoryAsync(
            pullRequest.HeadRepository!,
            cancellationToken).ConfigureAwait(false);
        if (headRepository.Coordinates != pullRequest.HeadRepository || headRepository.IsPrivate)
        {
            throw new PullRequestEvidenceLimitException(
                $"Pull request #{pullRequest.Number} head repository is private or no longer has the reported coordinates.");
        }

        string mergeBaseSha;
        bool usingPinnedBaseTipFallback = false;
        try
        {
            mergeBaseSha = await _gitHub.GetMergeBaseAsync(
                plan.Request.UpstreamRepository,
                pullRequest.BaseSha!,
                pullRequest.HeadSha,
                cancellationToken).ConfigureAwait(false);
        }
        catch (NotSupportedException) when (requiresContentFallback)
        {
            mergeBaseSha = pullRequest.BaseSha!;
            usingPinnedBaseTipFallback = true;
        }
        catch (NotSupportedException exception)
        {
            throw new PullRequestEvidenceLimitException(
                $"Pull request #{pullRequest.Number} merge-base evidence is unavailable: {exception.Message}");
        }
        catch (GitHubApiException exception) when (
            requiresContentFallback
            && exception.ErrorKind != GitHubApiErrorKind.RateLimited)
        {
            mergeBaseSha = pullRequest.BaseSha!;
            usingPinnedBaseTipFallback = true;
        }

        if (plannedChanges.Length > PullRequestManifestEvidenceLimits.MaximumContentFiles)
        {
            throw new PullRequestEvidenceLimitException(
                $"Pull request #{pullRequest.Number} requires more than {PullRequestManifestEvidenceLimits.MaximumContentFiles} manifest path comparisons.");
        }

        bool hasMatchingContent = false;
        foreach (WorkflowFileChange change in plannedChanges)
        {
            RepositoryContent? baseContent = await TryGetContentAsync(
                plan.Request.UpstreamRepository,
                change.RepositoryPath,
                mergeBaseSha,
                cancellationToken).ConfigureAwait(false);
            RepositoryContent? headContent = await TryGetContentAsync(
                pullRequest.HeadRepository!,
                change.RepositoryPath,
                pullRequest.HeadSha,
                cancellationToken).ConfigureAwait(false);
            ValidateContentSize(pullRequest.Number, baseContent);
            ValidateContentSize(pullRequest.Number, headContent);

            bool changedAtPinnedIdentity = baseContent is null != (headContent is null)
                || (baseContent is not null
                    && headContent is not null
                    && !baseContent.Bytes.Span.SequenceEqual(headContent.Bytes.Span));
            if (!changedAtPinnedIdentity)
            {
                continue;
            }

            bool hasDesiredHeadContent = change.Kind != PlannedChangeKind.Delete
                && headContent is not null
                && string.Equals(
                    WorkflowFileChange.Hash(headContent.Bytes.Span),
                    WorkflowFileChange.Hash(change.Content.AsSpan()),
                    StringComparison.Ordinal);
            if (usingPinnedBaseTipFallback)
            {
                if (hasDesiredHeadContent)
                {
                    hasMatchingContent = true;
                    continue;
                }

                throw new PullRequestEvidenceLimitException(
                    $"Pull request #{pullRequest.Number} differs at planned path '{change.RepositoryPath}', " +
                    "but immutable merge-base evidence is unavailable.");
            }

            hasManifestPath = true;
            hasMatchingContent |= hasDesiredHeadContent;
        }

        await VerifyPullRequestIdentityAsync(plan, pullRequest, cancellationToken).ConfigureAwait(false);
        return new(hasManifestPath, hasMatchingContent, hasCanonicalTitle);
    }

    private async Task<IReadOnlyDictionary<long, PullRequestChangedFilesSnapshot>>
        GetPathScreeningSnapshotsAsync(
            RepositoryCoordinates repository,
            IReadOnlyList<PullRequestInfo> pullRequests,
            ManifestPathSet plannedPaths,
            int maximumMatches,
            CancellationToken cancellationToken)
    {
        try
        {
            return await _gitHub.GetPullRequestChangedFilesPathScreeningSnapshotsBatchAsync(
                repository,
                pullRequests,
                plannedPaths,
                plannedPaths.MayExistInBase,
                maximumMatches,
                cancellationToken).ConfigureAwait(false);
        }
        catch (NotSupportedException exception)
        {
            throw new PullRequestEvidenceLimitException(
                $"Pull request changed-file screening is unavailable: {exception.Message}");
        }
        catch (GitHubApiException exception) when (
            exception.StatusCode is null
            && exception.ErrorKind != GitHubApiErrorKind.RateLimited)
        {
            throw new PullRequestEvidenceLimitException(
                "Pull request changed-file screening failed a local transport safety bound: "
                + exception.Message);
        }
    }

    private static bool ContainsTargetPath(
        IReadOnlyList<PullRequestChangedFile> files,
        ManifestPathSet plannedPaths)
        => files.Any(file =>
            plannedPaths.Contains(file.Path)
            || (file.PreviousPath is not null && plannedPaths.Contains(file.PreviousPath)));

    private static List<PullRequestInfo> NormalizePullRequests(
        IReadOnlyList<PullRequestInfo> pullRequests)
    {
        var normalized = new List<PullRequestInfo>();
        foreach (IGrouping<long, PullRequestInfo> group in pullRequests.GroupBy(
                     static pullRequest => pullRequest.Number))
        {
            if (group.Select(static pullRequest => pullRequest.NodeId)
                .Distinct(StringComparer.Ordinal).Skip(1).Any())
            {
                throw new PullRequestEvidenceLimitException(
                    $"Pull request #{group.Key} was returned with conflicting node identities.");
            }

            normalized.Add(group
                .OrderByDescending(static pullRequest => pullRequest.UpdatedAt)
                .First());
        }

        return normalized;
    }

    private async Task<RepositoryContent?> TryGetContentAsync(
        RepositoryCoordinates repository,
        string path,
        string reference,
        CancellationToken cancellationToken)
    {
        try
        {
            return await _gitHub.GetContentAsync(
                repository,
                path,
                reference,
                cancellationToken).ConfigureAwait(false);
        }
        catch (GitHubApiException exception) when (exception.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private static void ValidateContentSize(
        long pullRequestNumber,
        RepositoryContent? content)
    {
        if (content is not null
            && (content.Size > PullRequestManifestEvidenceLimits.MaximumContentBytes
                || content.Bytes.Length > PullRequestManifestEvidenceLimits.MaximumContentBytes))
        {
            throw new PullRequestEvidenceLimitException(
                $"Pull request #{pullRequestNumber} manifest content exceeds the safe size limit.");
        }
    }

    private async Task<PullRequestInfo> ReadCurrentPullRequestAsync(
        GitHubSubmissionPlan plan,
        PullRequestInfo expected,
        CancellationToken cancellationToken)
    {
        PullRequestInfo current = await _gitHub.GetPullRequestAsync(
            plan.Request.UpstreamRepository,
            expected.Number,
            cancellationToken).ConfigureAwait(false);
        if (current.State != PullRequestState.Open
            || !string.Equals(current.NodeId, expected.NodeId, StringComparison.Ordinal)
            || expected.HeadRepository is null
            || expected.BaseSha is null
            || current.HeadRepository is null
            || current.HeadRepository != expected.HeadRepository
            || !string.Equals(current.HeadSha, expected.HeadSha, StringComparison.Ordinal)
            || !string.Equals(current.BaseBranch, expected.BaseBranch, StringComparison.Ordinal)
            || !string.Equals(current.BaseSha, expected.BaseSha, StringComparison.Ordinal))
        {
            throw new PullRequestEvidenceLimitException(
                $"Pull request #{expected.Number} head or base identity changed while gathering manifest evidence.");
        }

        return current;
    }

    private async Task VerifyPullRequestIdentityAsync(
        GitHubSubmissionPlan plan,
        PullRequestInfo expected,
        CancellationToken cancellationToken)
        => _ = await ReadCurrentPullRequestAsync(plan, expected, cancellationToken).ConfigureAwait(false);

    private async Task<IReadOnlyDictionary<long, PullRequestInfo>> EnsureChangedFilesAsync(
        RepositoryCoordinates repository,
        IReadOnlyList<PullRequestInfo> pullRequests,
        bool requirePreviousPaths,
        CancellationToken cancellationToken)
    {
        var currentByNumber = pullRequests
            .DistinctBy(static pullRequest => pullRequest.Number)
            .ToDictionary(
                static pullRequest => pullRequest.Number,
                pullRequest => ResolvePullRequestSnapshot(repository, pullRequest));
        PullRequestInfo[] missing =
        [
            .. currentByNumber.Values
                .Where(pullRequest =>
                    !HasCurrentChangedFiles(repository, pullRequest, requirePreviousPaths)
                    && !IsContentFallbackCandidate(repository, pullRequest)),
        ];
        if (missing.Length == 0)
        {
            return currentByNumber;
        }

        IReadOnlyDictionary<long, PullRequestChangedFilesSnapshot> fetched;
        try
        {
            fetched = await _gitHub.GetPullRequestChangedFilesSnapshotsBatchAsync(
                repository,
                missing,
                cancellationToken).ConfigureAwait(false);
        }
        catch (NotSupportedException exception)
        {
            throw new PullRequestEvidenceLimitException(
                $"Pull request changed-file evidence is unavailable: {exception.Message}");
        }
        catch (GitHubApiException exception) when (
            exception.StatusCode is null
            && exception.ErrorKind != GitHubApiErrorKind.RateLimited)
        {
            throw new PullRequestEvidenceLimitException(
                "Pull request changed-file evidence failed a local transport safety bound: "
                + exception.Message);
        }

        if (fetched.Count != missing.Length)
        {
            throw new PullRequestEvidenceLimitException(
                "Pull request changed-file evidence returned an incomplete batch.");
        }

        var originalByNumber = pullRequests
            .DistinctBy(static pullRequest => pullRequest.Number)
            .ToDictionary(static pullRequest => pullRequest.Number);
        foreach (PullRequestInfo expected in missing)
        {
            if (!fetched.TryGetValue(
                    expected.Number,
                    out PullRequestChangedFilesSnapshot? fetchedSnapshot)
                || fetchedSnapshot.PullRequest.Number != expected.Number
                || !string.Equals(
                    fetchedSnapshot.PullRequest.NodeId,
                    expected.NodeId,
                    StringComparison.Ordinal))
            {
                throw new PullRequestEvidenceLimitException(
                    $"Pull request #{expected.Number} changed-file evidence is missing or has a different node identity.");
            }

            PullRequestInfo original = originalByNumber[expected.Number];
            bool snapshotRemainsInScope =
                fetchedSnapshot.PullRequest.State == PullRequestState.Open
                && string.Equals(
                    fetchedSnapshot.PullRequest.BaseBranch,
                    original.BaseBranch,
                    StringComparison.Ordinal);
            PullRequestInfo current = !snapshotRemainsInScope
                || fetchedSnapshot.RequiresRescreen
                ? fetchedSnapshot.PullRequest
                : fetchedSnapshot.RequiresContentFallback
                    ? CacheContentFallbackSnapshot(
                    repository,
                    expected,
                    original,
                    fetchedSnapshot)
                    : CacheChangedFilesSnapshot(
                    repository,
                    expected,
                    original,
                    fetchedSnapshot);
            currentByNumber[expected.Number] = current;
        }

        return currentByNumber;
    }

    private PullRequestInfo CacheChangedFilesSnapshot(
        RepositoryCoordinates repository,
        PullRequestInfo expected,
        PullRequestInfo original,
        PullRequestChangedFilesSnapshot fetchedSnapshot)
    {
        if (fetchedSnapshot.PullRequest.Number != expected.Number
            || !string.Equals(
                fetchedSnapshot.PullRequest.NodeId,
                expected.NodeId,
                StringComparison.Ordinal))
        {
            throw new PullRequestEvidenceLimitException(
                $"Pull request #{expected.Number} changed-file evidence is missing or has a different node identity.");
        }

        PullRequestInfo current = fetchedSnapshot.PullRequest;
        PullRequestChangedFile[] snapshot = [.. fetchedSnapshot.Files];
        ValidateChangedFiles(current.Number, snapshot);
        var key = CreateChangedFilesCacheKey(repository, current);
        _changedFilesCache[key] = new(
            current.NodeId,
            current.BaseSha,
            snapshot);
        _contentFallbackCandidates.TryRemove(key, out _);
        _pullRequestSnapshots[CreatePullRequestSnapshotKey(repository, expected)] = current;
        _pullRequestSnapshots[CreatePullRequestSnapshotKey(repository, original)] = current;
        foreach (ChangedFilesCacheKey stale in _changedFilesCache.Keys.Where(candidate =>
                     string.Equals(
                         candidate.Repository,
                         key.Repository,
                         StringComparison.Ordinal)
                     && candidate.PullRequestNumber == key.PullRequestNumber
                     && !string.Equals(
                         candidate.HeadSha,
                         key.HeadSha,
                         StringComparison.Ordinal)))
        {
            _changedFilesCache.TryRemove(stale, out _);
        }

        foreach (EvidenceCacheKey stale in _cache.Keys.Where(candidate =>
                     string.Equals(
                         candidate.UpstreamRepository,
                         key.Repository,
                         StringComparison.Ordinal)
                     && candidate.PullRequestNumber == key.PullRequestNumber
                     && !string.Equals(
                         candidate.HeadSha,
                         key.HeadSha,
                         StringComparison.Ordinal)))
        {
            _cache.TryRemove(stale, out _);
        }

        return current;
    }

    private PullRequestInfo CacheContentFallbackSnapshot(
        RepositoryCoordinates repository,
        PullRequestInfo expected,
        PullRequestInfo original,
        PullRequestChangedFilesSnapshot fetchedSnapshot)
    {
        if (!fetchedSnapshot.RequiresContentFallback
            || fetchedSnapshot.PullRequest.Number != expected.Number
            || !string.Equals(
                fetchedSnapshot.PullRequest.NodeId,
                expected.NodeId,
                StringComparison.Ordinal))
        {
            throw new PullRequestEvidenceLimitException(
                $"Pull request #{expected.Number} content-fallback evidence is missing or has a different node identity.");
        }

        PullRequestInfo current = fetchedSnapshot.PullRequest;
        var key = CreateChangedFilesCacheKey(repository, current);
        _contentFallbackCandidates[key] = 0;
        _pullRequestSnapshots[CreatePullRequestSnapshotKey(repository, expected)] = current;
        _pullRequestSnapshots[CreatePullRequestSnapshotKey(repository, original)] = current;
        return current;
    }

    private bool IsContentFallbackCandidate(
        RepositoryCoordinates repository,
        PullRequestInfo pullRequest)
        => _contentFallbackCandidates.ContainsKey(
            CreateChangedFilesCacheKey(repository, pullRequest));

    private bool HasCurrentChangedFiles(
        RepositoryCoordinates repository,
        PullRequestInfo pullRequest,
        bool requirePreviousPaths)
    {
        var key = CreateChangedFilesCacheKey(repository, pullRequest);
        return _changedFilesCache.TryGetValue(key, out ChangedFilesCacheEntry? cached)
            && string.Equals(cached.NodeId, pullRequest.NodeId, StringComparison.Ordinal)
            && string.Equals(cached.BaseSha, pullRequest.BaseSha, StringComparison.Ordinal)
            // Screening for a plan that only adds files caches renames without their source path.
            && (!requirePreviousPaths
                || !cached.Files.Any(static file =>
                    file.PreviousPath is null
                    && file.Status is
                        PullRequestFileStatus.Renamed or PullRequestFileStatus.Copied));
    }

    private IReadOnlyList<PullRequestChangedFile> GetCachedChangedFiles(
        RepositoryCoordinates repository,
        PullRequestInfo pullRequest)
    {
        var key = CreateChangedFilesCacheKey(repository, pullRequest);
        if (_changedFilesCache.TryGetValue(key, out ChangedFilesCacheEntry? cached)
            && string.Equals(cached.NodeId, pullRequest.NodeId, StringComparison.Ordinal)
            && string.Equals(cached.BaseSha, pullRequest.BaseSha, StringComparison.Ordinal))
        {
            return cached.Files;
        }

        throw new PullRequestEvidenceLimitException(
            $"Pull request #{pullRequest.Number} changed-file evidence was not cached at its pinned identity.");
    }

    private static void ValidateChangedFiles(
        long pullRequestNumber,
        IReadOnlyList<PullRequestChangedFile> changedFiles)
    {
        if (changedFiles.Any(static file =>
                string.IsNullOrWhiteSpace(file.Path)
                || (file.PreviousPath is not null
                    && string.IsNullOrWhiteSpace(file.PreviousPath))))
        {
            throw new PullRequestEvidenceLimitException(
                $"Pull request #{pullRequestNumber} returned an invalid changed-file path.");
        }
    }

    private static ChangedFilesCacheKey CreateChangedFilesCacheKey(
        RepositoryCoordinates repository,
        PullRequestInfo pullRequest)
        => new(repository.ToString(), pullRequest.Number, pullRequest.HeadSha);

    private PullRequestInfo ResolvePullRequestSnapshot(
        RepositoryCoordinates repository,
        PullRequestInfo pullRequest)
        => _pullRequestSnapshots.TryGetValue(
            CreatePullRequestSnapshotKey(repository, pullRequest),
            out PullRequestInfo? snapshot)
                ? snapshot with
                {
                    Title = pullRequest.Title,
                    Body = pullRequest.Body,
                    State = pullRequest.State,
                    IsDraft = pullRequest.IsDraft,
                    CreatedAt = pullRequest.CreatedAt,
                    UpdatedAt = pullRequest.UpdatedAt,
                }
                : pullRequest;

    private static PullRequestSnapshotKey CreatePullRequestSnapshotKey(
        RepositoryCoordinates repository,
        PullRequestInfo pullRequest)
        => new(
            repository.ToString(),
            pullRequest.Number,
            pullRequest.NodeId,
            pullRequest.HeadRepository?.ToString(),
            pullRequest.HeadSha,
            pullRequest.BaseBranch,
            pullRequest.BaseSha);

    private static bool HasSamePullRequestIdentity(
        PullRequestInfo left,
        PullRequestInfo right)
        => left.Number == right.Number
            && string.Equals(left.NodeId, right.NodeId, StringComparison.Ordinal)
            && left.HeadRepository == right.HeadRepository
            && string.Equals(left.HeadSha, right.HeadSha, StringComparison.Ordinal)
            && string.Equals(left.BaseBranch, right.BaseBranch, StringComparison.Ordinal)
            && string.Equals(left.BaseSha, right.BaseSha, StringComparison.Ordinal);

    private static string CreatePlanFingerprint(GitHubSubmissionPlan plan)
    {
        using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        AppendHash(hash, plan.Request.LocalPlan.PackageIdentifier.Value);
        AppendHash(hash, plan.Request.LocalPlan.PackageVersion.Value);
        AppendHash(hash, plan.Request.LocalPlan.FileChanges.Length);
        foreach (WorkflowFileChange change in plan.Request.LocalPlan.FileChanges)
        {
            AppendHash(hash, (int)change.Kind);
            AppendHash(hash, change.RepositoryPath);
            AppendHash(hash, (int)change.ExpectedState);
            AppendHash(hash, change.ExpectedSha256);
            AppendHash(hash, (int)change.Provenance);
            AppendHash(hash, change.Content.AsSpan());
        }

        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static void AppendHash(IncrementalHash hash, string? value)
    {
        if (value is null)
        {
            AppendHash(hash, -1);
            return;
        }

        AppendHash(hash, Encoding.UTF8.GetByteCount(value));
        hash.AppendData(Encoding.UTF8.GetBytes(value));
    }

    private static void AppendHash(IncrementalHash hash, ReadOnlySpan<byte> value)
    {
        AppendHash(hash, value.Length);
        hash.AppendData(value);
    }

    private static void AppendHash(IncrementalHash hash, int value)
    {
        Span<byte> buffer = stackalloc byte[sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(buffer, value);
        hash.AppendData(buffer);
    }

    private readonly record struct EvidenceCacheKey(
        string UpstreamRepository,
        string PlanFingerprint,
        long PullRequestNumber,
        string HeadRepository,
        string HeadSha,
        string BaseBranch,
        string BaseSha);

    private readonly record struct ChangedFilesCacheKey(
        string Repository,
        long PullRequestNumber,
        string HeadSha);

    private readonly record struct PullRequestSnapshotKey(
        string Repository,
        long PullRequestNumber,
        string NodeId,
        string? HeadRepository,
        string HeadSha,
        string BaseBranch,
        string? BaseSha);

    private sealed record ChangedFilesCacheEntry(
        string NodeId,
        string? BaseSha,
        IReadOnlyList<PullRequestChangedFile> Files);
}

/// <summary>
/// The repository paths a submission plans to write, where <see cref="Contains"/> also accepts the
/// same file under a version directory that is a different spelling of the same WinGet version
/// (<c>2026.8.20</c> beside <c>2026.08.20</c>), so an open pull request for the equivalent
/// spelling screens as a duplicate. Set algebra delegates to the exact planned paths.
/// </summary>
internal sealed class ManifestPathSet : IReadOnlySet<string>
{
    private readonly HashSet<string> _exact;
    private readonly HashSet<string> _fileNames;
    private readonly string _packageDirectoryPrefix;
    private readonly PackageVersion _version;

    public ManifestPathSet(GitHubSubmissionPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        string targetPrefix = plan.PackageVersionDirectory + "/";
        WorkflowFileChange[] changes =
        [
            .. plan.Request.LocalPlan.FileChanges.Where(change =>
                change.RepositoryPath.StartsWith(targetPrefix, StringComparison.Ordinal)),
        ];
        _exact = new HashSet<string>(
            changes.Select(static change => change.RepositoryPath),
            StringComparer.Ordinal);
        MayExistInBase = changes.Any(static change =>
            change.ExpectedState != ExpectedFileState.Absent);
        _fileNames = new HashSet<string>(
            _exact.Select(path => path[targetPrefix.Length..]),
            StringComparer.Ordinal);
        int slash = plan.PackageVersionDirectory.LastIndexOf('/');
        _packageDirectoryPrefix = slash < 0 ? string.Empty : plan.PackageVersionDirectory[..(slash + 1)];
        _version = plan.Request.LocalPlan.PackageVersion;
    }

    public int Count => _exact.Count;

    /// <summary>
    /// Whether the plan changes or deletes a file that is already in the base branch. If not, no
    /// open pull request can move a planned path away.
    /// </summary>
    public bool MayExistInBase { get; }

    public bool Contains(string item)
    {
        if (item is null)
        {
            return false;
        }

        if (_exact.Contains(item))
        {
            return true;
        }

        if (_packageDirectoryPrefix.Length == 0
            || !item.StartsWith(_packageDirectoryPrefix, StringComparison.Ordinal))
        {
            return false;
        }

        string remainder = item[_packageDirectoryPrefix.Length..];
        int slash = remainder.IndexOf('/');
        if (slash <= 0)
        {
            return false;
        }

        return _fileNames.Contains(remainder[(slash + 1)..])
            && PackageVersion.TryCreate(remainder[..slash], out PackageVersion? parsed)
            && parsed!.IsEquivalentTo(_version);
    }

    public IEnumerator<string> GetEnumerator() => _exact.GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    public bool IsProperSubsetOf(IEnumerable<string> other) => _exact.IsProperSubsetOf(other);

    public bool IsProperSupersetOf(IEnumerable<string> other) => _exact.IsProperSupersetOf(other);

    public bool IsSubsetOf(IEnumerable<string> other) => _exact.IsSubsetOf(other);

    public bool IsSupersetOf(IEnumerable<string> other) => _exact.IsSupersetOf(other);

    public bool Overlaps(IEnumerable<string> other) => _exact.Overlaps(other);

    public bool SetEquals(IEnumerable<string> other) => _exact.SetEquals(other);
}

internal static class RepositorySubmissionEvidenceMerger
{
    public static GitHubSubmissionRequest Merge(
        GitHubSubmissionRequest request,
        RepositorySubmissionEvidence evidence)
    {
        DuplicateHashPolicy requestedHashes = request.Policy.DuplicateHashes;
        DuplicateHashPolicy repositoryHashes = evidence.DuplicateHashes;
        return request with
        {
            RepositoryEvidence = MergeInstallerEvidence(
                request.RepositoryEvidence,
                evidence.InstallerEvidence),
            VanityUrlAnnotations =
            [
                .. request.VanityUrlAnnotations,
                .. evidence.VanityUrlAnnotations
                    .Where(annotation => !request.VanityUrlAnnotations.Contains(
                        annotation,
                        StringComparer.Ordinal))
                    .Order(StringComparer.Ordinal),
            ],
            Policy = request.Policy with
            {
                DuplicateHashes = new()
                {
                    DeniedSha256 = requestedHashes.DeniedSha256.Union(
                        repositoryHashes.DeniedSha256),
                    AllowedSha256 = requestedHashes.AllowedSha256.Union(
                        repositoryHashes.AllowedSha256),
                    OverrideAnnotation = requestedHashes.OverrideAnnotation
                        ?? repositoryHashes.OverrideAnnotation,
                },
            },
        };
    }

    private static ImmutableArray<RepositoryInstallerEvidence> MergeInstallerEvidence(
        ImmutableArray<RepositoryInstallerEvidence> requested,
        ImmutableArray<RepositoryInstallerEvidence> repository)
    {
        var merged = requested.ToList();
        foreach (RepositoryInstallerEvidence candidate in repository)
        {
            int index = merged.FindIndex(existing =>
                string.Equals(
                    existing.PackageIdentifier.Value,
                    candidate.PackageIdentifier.Value,
                    StringComparison.OrdinalIgnoreCase)
                && string.Equals(
                    existing.PackageVersion.Value,
                    candidate.PackageVersion.Value,
                    StringComparison.OrdinalIgnoreCase)
                && string.Equals(
                    existing.InstallerSha256,
                    candidate.InstallerSha256,
                    StringComparison.OrdinalIgnoreCase)
                && string.Equals(
                    existing.ManifestPath,
                    candidate.ManifestPath,
                    StringComparison.Ordinal));
            if (index < 0)
            {
                merged.Add(candidate);
            }
            else if (candidate.RetiredIdentifier && !merged[index].RetiredIdentifier)
            {
                merged[index] = merged[index] with { RetiredIdentifier = true };
            }
        }

        return [.. merged];
    }
}

public sealed class PullRequestEvidenceLimitException(string message) : Exception(message);

public sealed class RepositorySubmissionEvidenceException(
    string message,
    Exception innerException) : Exception(message, innerException);
