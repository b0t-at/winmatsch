using System.Net;
using WinMatsch.Core;
using WinMatsch.Downloads;

namespace WinMatsch.Validation;

/// <summary>
/// Composes schema, package, repository, origin, and final artifact checks into the only
/// validation boundary that may precede a commit or pull request.
/// </summary>
public sealed class PreflightGate
{
    private readonly IPreflightNetwork? _network;
    private readonly ArchiveSizeLimits _archiveLimits;

    public PreflightGate(IPreflightNetwork? network = null)
        : this(network, ArchiveSizeLimits.Current)
    {
    }

    internal PreflightGate(IPreflightNetwork? network, ArchiveSizeLimits archiveLimits)
    {
        _network = network;
        _archiveLimits = archiveLimits;
    }

    /// <summary>Runs the complete preflight without invoking a submission boundary.</summary>
    public async Task<ValidationReport> ValidateAsync(
        PreflightRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Documents);
        ArgumentNullException.ThrowIfNull(request.Changes);
        ArgumentNullException.ThrowIfNull(request.Options);
        ArgumentNullException.ThrowIfNull(request.ExistingVersions);
        ArgumentNullException.ThrowIfNull(request.InstallerArtifacts);

        var findings = new List<ValidationFinding>();
        ParsedPackage? package = ManifestPackageParser.Parse(request.Documents, findings);
        SemanticValidationResult semantic = package is null
            ? new SemanticValidationResult([], [])
            : ManifestSemanticValidator.Validate(package, request, _archiveLimits, findings);

        await ValidateUrlsAsync(semantic.Urls, request.Options.NetworkMode, findings, cancellationToken)
            .ConfigureAwait(false);

        if (!HasBlockingFindings(findings, request.Options.WarningPolicy))
        {
            await RevalidateArtifactsAsync(
                    semantic.InstallerHashes,
                    request.InstallerArtifacts,
                    request.Options.NetworkMode,
                    findings,
                    cancellationToken)
                .ConfigureAwait(false);
        }

        return CreateStableReport(findings);
    }

    /// <summary>
    /// Runs the complete preflight and invokes <paramref name="boundary"/> only when policy permits.
    /// Artifact revalidation is the final awaited operation before the boundary.
    /// </summary>
    public async Task<ValidationReport> ExecuteAsync(
        PreflightRequest request,
        IPreflightBoundary boundary,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(boundary);
        ValidationReport report = await ValidateAsync(request, cancellationToken).ConfigureAwait(false);
        if (!report.CanProceed(request.Options.WarningPolicy))
        {
            return report;
        }

        await boundary.ExecuteAsync(cancellationToken).ConfigureAwait(false);
        return report;
    }

    private async Task ValidateUrlsAsync(
        IReadOnlyList<UrlTarget> urls,
        NetworkValidationMode mode,
        List<ValidationFinding> findings,
        CancellationToken cancellationToken)
    {
        if (urls.Count == 0)
        {
            return;
        }

        if (mode == NetworkValidationMode.Offline)
        {
            findings.Add(new ValidationFinding(
                "VLD5001",
                ValidationSeverity.Warning,
                $"Offline mode explicitly skipped {urls.Count} installer and metadata URL probe(s)."));
            return;
        }

        if (mode == NetworkValidationMode.Skip)
        {
            findings.Add(new ValidationFinding(
                "VLD5002",
                ValidationSeverity.Info,
                $"URL probing was explicitly skipped for {urls.Count} installer and metadata URL(s)."));
            return;
        }

        if (_network is null)
        {
            findings.Add(Error(
                "VLD5003",
                "Online preflight requires an IPreflightNetwork implementation."));
            return;
        }

        bool anyProbeSucceeded = false;
        var unreachableOrigins = new List<(UrlTarget Target, DownloadException Exception)>();
        foreach (UrlTarget target in urls)
        {
            try
            {
                _ = await _network.ProbeAsync(target.Url, cancellationToken).ConfigureAwait(false);
                anyProbeSucceeded = true;
            }
            catch (DownloadException exception) when (
                target.Kind == UrlTargetKind.Metadata && IsOriginUnreachable(exception))
            {
                unreachableOrigins.Add((target, exception));
            }
            catch (DownloadException exception)
            {
                findings.Add(ProbeFailure(target, exception));
            }
            catch (ArgumentException exception)
            {
                findings.Add(ProbeFailure(target, exception));
            }
            catch (InvalidOperationException exception)
            {
                findings.Add(ProbeFailure(target, exception));
            }
        }

        // A host that does not resolve or cannot complete a TLS handshake fails upstream URL
        // validation exactly like a 404 (yhay81.sqrail, OmniEdge.OmniEdgeCLI, RoniLehto.LMath),
        // but only counts as dead when another origin answered in the same run; when nothing
        // resolves the network itself is suspect and the failure stays transient.
        foreach ((UrlTarget target, DownloadException exception) in unreachableOrigins)
        {
            string detail = exception.InnerException?.Message ?? exception.Message;
            findings.Add(anyProbeSucceeded
                ? new ValidationFinding(
                    DeadMetadataUrlCode,
                    ValidationSeverity.Warning,
                    $"Metadata URL origin cannot be resolved or negotiated while other origins respond; treated as dead: {detail}",
                    target.Url)
                : new ValidationFinding(
                    "VLD5005",
                    ValidationSeverity.Warning,
                    $"Metadata URL probe failed: {detail}",
                    target.Url));
        }
    }

    /// <summary>
    /// The downloader retries name-resolution and TLS failures as transient and then wraps the
    /// last <see cref="HttpRequestException"/>; those two failure kinds are origin-side and
    /// permanent from the upstream validator's point of view.
    /// </summary>
    private static bool IsOriginUnreachable(DownloadException exception)
        => exception is DownloadNetworkException
        {
            InnerException: HttpRequestException
            {
                HttpRequestError: HttpRequestError.NameResolutionError
                    or HttpRequestError.SecureConnectionError,
            },
        };

    private async Task RevalidateArtifactsAsync(
        IReadOnlyList<ExpectedInstallerHash> expectedHashes,
        IReadOnlyList<InstallerArtifact> artifacts,
        NetworkValidationMode mode,
        List<ValidationFinding> findings,
        CancellationToken cancellationToken)
    {
        if (expectedHashes.Count == 0)
        {
            return;
        }

        if (mode != NetworkValidationMode.Online)
        {
            findings.Add(Error(
                "VLD6001",
                "Submission is blocked because immediate origin SHA revalidation cannot run in offline or skipped network mode."));
            return;
        }

        if (_network is null)
        {
            findings.Add(Error(
                "VLD6002",
                "Immediate origin SHA revalidation requires an IPreflightNetwork implementation."));
            return;
        }

        var artifactsByUrl = new Dictionary<string, InstallerArtifact>(StringComparer.Ordinal);
        foreach (InstallerArtifact artifact in artifacts.OrderBy(static item => item.InstallerUrl, StringComparer.Ordinal))
        {
            if (!artifactsByUrl.TryAdd(artifact.InstallerUrl, artifact))
            {
                findings.Add(Error(
                    "VLD6003",
                    "More than one downloaded artifact was supplied for the installer URL.",
                    artifact.InstallerUrl));
            }
        }

        foreach (IGrouping<string, ExpectedInstallerHash> group in expectedHashes.GroupBy(
                     static item => item.Url,
                     StringComparer.Ordinal))
        {
            ExpectedInstallerHash[] hashes = [.. group.DistinctBy(static item => item.Sha256)];
            if (hashes.Length != 1)
            {
                findings.Add(Error(
                    "VLD6004",
                    "The same installer URL has multiple manifest SHA-256 values.",
                    group.Key));
                continue;
            }

            ExpectedInstallerHash expected = hashes[0];
            if (!artifactsByUrl.TryGetValue(expected.Url, out InstallerArtifact? artifact))
            {
                findings.Add(Error(
                    "VLD6005",
                    "No downloaded artifact is available for immediate SHA revalidation.",
                    expected.Url));
                continue;
            }

            if (!string.Equals(
                    artifact.Download.InitialUrl,
                    artifact.InstallerUrl,
                    StringComparison.Ordinal))
            {
                findings.Add(Error(
                    "VLD6006",
                    "The artifact URL does not match the download's initial URL.",
                    expected.Url));
                continue;
            }

            if (artifact.Download.Sha256 != expected.Sha256)
            {
                findings.Add(Error(
                    "VLD6007",
                    $"Manifest SHA-256 '{expected.Sha256}' does not match downloaded SHA-256 '{artifact.Download.Sha256}'.",
                    expected.Url));
                continue;
            }

            try
            {
                DownloadRevalidationResult result = await _network
                    .RevalidateAsync(artifact.Download, cancellationToken)
                    .ConfigureAwait(false);
                if (result.Status != DownloadRevalidationStatus.Unchanged)
                {
                    findings.Add(Error(
                        "VLD6008",
                        "Installer content changed during immediate pre-commit revalidation.",
                        expected.Url));
                }
                else if (!DownloadRedirectIdentity.AreEquivalent(
                             result.Result.FinalUrl,
                             artifact.Download.FinalUrl))
                {
                    // Content was just re-downloaded and hashed as identical (the branch above
                    // only reaches here when Status is Unchanged), so a changed redirect host or
                    // path here is a CDN/mirror routing difference, not evidence of tampering.
                    // Warn instead of blocking so multi-CDN origins (common for large installers)
                    // do not fail submission on every run.
                    findings.Add(Warning(
                        "VLD6011",
                        "Installer redirect host or path changed during immediate revalidation, but the re-downloaded content hash is identical.",
                        expected.Url));
                }
                else if (result.Result.Sha256 != expected.Sha256)
                {
                    findings.Add(Error(
                        "VLD6009",
                        $"Revalidated SHA-256 '{result.Result.Sha256}' does not match manifest SHA-256 '{expected.Sha256}'.",
                        expected.Url));
                }
            }

            catch (DownloadException exception)
            {
                findings.Add(Error(
                    "VLD6010",
                    $"Immediate installer revalidation failed: {exception.Message}",
                    expected.Url));
            }
            catch (ArgumentException exception)
            {
                findings.Add(Error(
                    "VLD6010",
                    $"Immediate installer revalidation failed: {exception.Message}",
                    expected.Url));
            }
            catch (InvalidOperationException exception)
            {
                findings.Add(Error(
                    "VLD6010",
                    $"Immediate installer revalidation failed: {exception.Message}",
                    expected.Url));
            }
            catch (IOException exception)
            {
                findings.Add(Error(
                    "VLD6010",
                    $"Immediate installer revalidation failed: {exception.Message}",
                    expected.Url));
            }
            catch (UnauthorizedAccessException exception)
            {
                findings.Add(Error(
                    "VLD6010",
                    $"Immediate installer revalidation failed: {exception.Message}",
                    expected.Url));
            }
        }

    }

    private static bool HasBlockingFindings(
        IReadOnlyList<ValidationFinding> findings,
        WarningPolicy warningPolicy)
        => new ValidationReport(findings).CanProceed(warningPolicy) is false;

    private static ValidationReport CreateStableReport(IEnumerable<ValidationFinding> findings)
        => new(
            findings
                .Distinct()
                .OrderBy(static finding => finding.Code, StringComparer.Ordinal)
                .ThenBy(static finding => finding.Path, StringComparer.Ordinal)
                .ThenBy(static finding => finding.Message, StringComparer.Ordinal));

    private static ValidationFinding ProbeFailure(UrlTarget target, Exception exception)
    {
        if (target.Kind == UrlTargetKind.Installer)
        {
            return new(
                "VLD5004",
                ValidationSeverity.Error,
                $"Installer URL probe failed: {exception.Message}",
                target.Url);
        }

        // A definitive 404/410 means the metadata URL is dead at the origin, not merely
        // unreachable right now: the workflow drops the optional field instead of shipping a
        // manifest the upstream validator will reject. Transient failures (403/429/5xx,
        // network errors) stay ordinary warnings.
        if (exception is DownloadHttpException { StatusCode: HttpStatusCode.NotFound or HttpStatusCode.Gone })
        {
            return new(
                DeadMetadataUrlCode,
                ValidationSeverity.Warning,
                $"Metadata URL is definitively dead at the origin: {exception.Message}",
                target.Url);
        }

        return new(
            "VLD5005",
            ValidationSeverity.Warning,
            $"Metadata URL probe failed: {exception.Message}",
            target.Url);
    }

    /// <summary>
    /// The finding code for optional metadata URLs that are definitively dead: a HTTP 404/410, or
    /// an origin that does not resolve or cannot negotiate TLS while other origins respond.
    /// </summary>
    public const string DeadMetadataUrlCode = "VLD5006";

    private static ValidationFinding Error(string code, string message, string? path = null)
        => new(code, ValidationSeverity.Error, message, path);

    private static ValidationFinding Warning(string code, string message, string? path = null)
        => new(code, ValidationSeverity.Warning, message, path);
}
