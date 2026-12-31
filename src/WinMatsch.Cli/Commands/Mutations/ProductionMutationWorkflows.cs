using System.Collections.Immutable;
using System.Runtime.ExceptionServices;
using System.Text;
using WinMatsch.Analysis.Dependencies;
using WinMatsch.Cli.Commands.Diagnostics;
using WinMatsch.Core;
using WinMatsch.Core.Yaml;
using WinMatsch.Downloads;
using WinMatsch.GitHub;
using WinMatsch.GitHub.Auth;
using WinMatsch.Rules;
using WinMatsch.Rules.Policy;
using WinMatsch.Validation;
using WinMatsch.Workflows;
using WinMatsch.Workflows.Configuration;
using WinMatsch.Workflows.Diagnostics;
using WinMatsch.Workflows.Discovery;
using WinMatsch.Workflows.GitHub;
using WinMatsch.Workflows.Mapping;
using WinMatsch.Workflows.Operations;
using WinMatsch.Workflows.Versioning;

namespace WinMatsch.Cli.Commands.Mutations;

public sealed class ProductionMutationWorkflowFactory(
    IFeedbackStateStore? feedbackState = null) : IMutationWorkflowFactory
{
    public Task<IMutationWorkflow> CreateAsync(
        Hosting.CommandContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult<IMutationWorkflow>(
            new ProductionMutationWorkflow(
                context.Configuration,
                context.Tokens,
                context.GitHubOptions,
                context.Output.WriteDiagnostic,
                feedbackState: feedbackState));
    }
}

public sealed class ProductionSubmissionWorkflowFactory : ISubmissionWorkflowFactory
{
    public async Task<ISubmissionWorkflow> CreateAsync(
        Hosting.CommandContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ResolvedToken token = await context.Tokens.RequireAsync(cancellationToken).ConfigureAwait(false);
        return new ProductionSubmissionWorkflow(
            context.Configuration,
            token.Token,
            context.GitHubOptions);
    }
}

internal sealed class ProductionMutationWorkflow(
    WinMatschConfiguration configuration,
    Hosting.ITokenAccessor tokens,
    GitHubClientOptions gitHubOptions,
    Action<string>? cleanupWarning = null,
    Action<string>? deleteDirectory = null,
    IFeedbackStateStore? feedbackState = null) : IVerifiedMutationWorkflow, IDisposable
{
    private WorkflowOperationRequest? _preparedRequest;
    private string? _artifactDirectory;
    private string? _submitCacheDirectory;
    private readonly PreflightProbeCache _probeCache = new();
    private readonly Action<string> _deleteDirectory =
        deleteDirectory ?? (static path => Directory.Delete(path, recursive: true));

    private FeedbackStoreVerdictSource? UpstreamVerdicts()
        => feedbackState is null
            ? null
            : new FeedbackStoreVerdictSource(feedbackState, configuration.Repository.ToString());

    public async Task<WorkflowOperationResult> ExecuteAsync(
        WorkflowOperationRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        bool usePrepared = request.ExecutionMode == WorkflowExecutionMode.Apply
            && _preparedRequest is not null;
        if (usePrepared)
        {
            request = WithExecutionMode(_preparedRequest!, WorkflowExecutionMode.Apply);
        }
        else if (request.ExecutionMode == WorkflowExecutionMode.Plan)
        {
            CleanupArtifactDirectory();
            _preparedRequest = null;
            _probeCache.Clear();
        }

        using var downloader = new InstallerDownloader(
            DownloaderOptions(configuration, request is SubmitOperationRequest));
        using IGitHubRepositoryClient? gitHub = await CreateGitHubClientAsync(
            request,
            cancellationToken).ConfigureAwait(false);
        IWorkflowReleaseSource? releases = CreateReleaseSource(request, gitHub, gitHubOptions);
        try
        {
            LocalWorkflowEngine engine = WorkflowProductionComposition.CreateLocalEngine(
                downloader,
                releases,
                clock: null,
                overridePackStoreOptions: OverrideStoreOptions(configuration),
                fallbackManifestSource: CreateRepositoryManifestSource(request, gitHub),
                trustedGitHubHost: TrustedGitHubWebHost(gitHubOptions),
                upstreamVerdicts: UpstreamVerdicts(),
                probeCache: _probeCache);
            if (!usePrepared)
            {
                if (request is UpdateOperationRequest update)
                {
                    request = await engine.ResolveUpdateSourceAsync(update, cancellationToken)
                        .ConfigureAwait(false);
                }

                ImmutableArray<PreviousInstallerEntry> previousInstallers =
                    request is UpdateOperationRequest resolvedUpdate
                        ? await engine.LoadPreviousInstallersAsync(
                            resolvedUpdate,
                            cancellationToken).ConfigureAwait(false)
                        : [];
                (request, _artifactDirectory) = await EnrichAssetsAsync(
                    request,
                    releases,
                    downloader,
                    previousInstallers,
                    cancellationToken).ConfigureAwait(false);
                request = await PrefetchSubmitAsync(
                    request,
                    downloader,
                    cancellationToken).ConfigureAwait(false);
                if (request.ExecutionMode == WorkflowExecutionMode.Plan)
                {
                    _preparedRequest = request;
                }
            }

            WorkflowOperationResult result = await new LocalMutationWorkflow(engine)
                .ExecuteAsync(request, cancellationToken)
                .ConfigureAwait(false);
            return AttachTrustedReleaseProvenance(result, request, gitHubOptions);
        }
        catch (Exception primaryFailure)
        {
            try
            {
                if (!usePrepared)
                {
                    CleanupArtifactDirectory();
                }
            }
            catch (Exception cleanupFailure) when (
                cleanupFailure is IOException or UnauthorizedAccessException)
            {
                if (primaryFailure is OperationCanceledException
                    && cancellationToken.IsCancellationRequested)
                {
                    throw new OperationCanceledException(
                        $"{primaryFailure.Message} Cleanup of the mutation artifact directory "
                        + $"also failed: {cleanupFailure.Message}",
                        new AggregateException(primaryFailure, cleanupFailure),
                        cancellationToken);
                }

                throw new IOException(
                    $"{primaryFailure.Message} Cleanup of the mutation artifact directory also "
                    + $"failed: {cleanupFailure.Message}",
                    new AggregateException(primaryFailure, cleanupFailure));
            }

            ExceptionDispatchInfo.Capture(primaryFailure).Throw();
            throw;
        }
    }

    public async Task<WorkflowOperationResult> ApplyVerifiedAsync(
        WorkflowOperationRequest request,
        string expectedPlanFingerprint,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        WorkflowOperationRequest prepared = _preparedRequest is null
            ? request
            : WithExecutionMode(_preparedRequest, WorkflowExecutionMode.Apply);
        using var downloader = new InstallerDownloader(
            DownloaderOptions(configuration, prepared is SubmitOperationRequest));
        using IGitHubRepositoryClient? releaseGitHub = await CreateGitHubClientAsync(
            prepared,
            cancellationToken).ConfigureAwait(false);
        using IGitHubRepositoryClient? manifestGitHub =
            RequiresReleaseDiscovery(prepared)
                ? await CreateManifestGitHubClientAsync(prepared, cancellationToken)
                    .ConfigureAwait(false)
                : null;
        LocalWorkflowEngine engine = WorkflowProductionComposition.CreateLocalEngine(
            downloader,
            CreateReleaseSource(prepared, releaseGitHub, gitHubOptions),
            clock: null,
            overridePackStoreOptions: OverrideStoreOptions(configuration),
            fallbackManifestSource: CreateRepositoryManifestSource(
                prepared,
                manifestGitHub ?? releaseGitHub),
            trustedGitHubHost: TrustedGitHubWebHost(gitHubOptions),
            upstreamVerdicts: UpstreamVerdicts(),
            probeCache: _probeCache);
        WorkflowOperationResult result = await engine.ApplyVerifiedPlanAsync(
            prepared,
            expectedPlanFingerprint,
            cancellationToken).ConfigureAwait(false);
        return AttachTrustedReleaseProvenance(result, prepared, gitHubOptions);
    }

    public void Dispose()
    {
        var failures = new List<Exception>();
        try
        {
            CleanupArtifactDirectory();
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException)
        {
            failures.Add(exception);
        }

        try
        {
            if (_submitCacheDirectory is not null
                && Directory.Exists(_submitCacheDirectory))
            {
                _deleteDirectory(_submitCacheDirectory);
            }
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException)
        {
            failures.Add(exception);
        }
        GC.SuppressFinalize(this);
        foreach (Exception failure in failures)
        {
            cleanupWarning?.Invoke(
                $"Warning: a mutation temporary directory could not be removed: "
                + failure.Message);
        }
    }

    internal static IWorkflowReleaseSource? CreateReleaseSource(
        WorkflowOperationRequest request,
        IGitHubRepositoryClient? gitHub,
        GitHubClientOptions gitHubOptions)
    {
        ReleaseRequest? release = request switch
        {
            NewOperationRequest value => value.Release,
            UpdateOperationRequest value => value.Release,
            _ => null,
        };
        if (release is null)
        {
            return null;
        }

        if (!release.ReleaseUrls.IsEmpty)
        {
            RepositoryCoordinates explicitRepository = ParseGitHubRepository(
                release.ReleaseUrls[0],
                gitHubOptions);
            IGitHubRepositoryClient requiredGitHub = gitHub
                ?? throw new InvalidOperationException(
                    "GitHub release discovery requires an invocation-scoped GitHub client.");
            return new GitHubWorkflowReleaseSource(
                requiredGitHub,
                explicitRepository,
                new GitHubRepositoryReleaseMetadataSource(requiredGitHub));
        }

        if (request is UpdateOperationRequest
            && gitHub is not null
            && TryGetReleaseAssetRepository(
                release.InstallerUrls,
                gitHubOptions,
                out RepositoryCoordinates inferredRepository))
        {
            return new GitHubWorkflowReleaseSource(
                gitHub,
                inferredRepository,
                allowUnavailable: true);
        }

        return release.InstallerUrls.IsEmpty ? null : new DirectWorkflowReleaseSource();
    }

    private async Task<IGitHubRepositoryClient?> CreateGitHubClientAsync(
        WorkflowOperationRequest request,
        CancellationToken cancellationToken)
    {
        ReleaseRequest? release = request switch
        {
            NewOperationRequest value => value.Release,
            UpdateOperationRequest value => value.Release,
            _ => null,
        };
        bool requiresReleaseDiscovery = release is not null && !release.ReleaseUrls.IsEmpty;
        if (!requiresReleaseDiscovery)
        {
            return await CreateManifestGitHubClientAsync(request, cancellationToken)
                .ConfigureAwait(false);
        }

        cancellationToken.ThrowIfCancellationRequested();
        _ = ParseGitHubRepository(release!.ReleaseUrls[0], gitHubOptions);
        ResolvedToken required = await tokens.RequireAsync(cancellationToken)
            .ConfigureAwait(false);
        return new Hosting.RedactingGitHubRepositoryClient(
            new GitHubRepositoryClient(required.Token.RevealValue(), gitHubOptions));
    }

    private async Task<IGitHubRepositoryClient?> CreateManifestGitHubClientAsync(
        WorkflowOperationRequest request,
        CancellationToken cancellationToken)
    {
        if (request is not UpdateOperationRequest)
        {
            return null;
        }

        ResolvedToken? optional;
        try
        {
            optional = await tokens.ResolveAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (TokenStoreException exception)
        {
            cleanupWarning?.Invoke(
                "The token keyring is unavailable; continuing with an anonymous public read: "
                + exception.Message);
            optional = null;
        }

        return new Hosting.RedactingGitHubRepositoryClient(
            new PublicReadOnlyGitHubClient(
                gitHubOptions,
                optional?.Token.RevealValue()));
    }

    private static bool RequiresReleaseDiscovery(WorkflowOperationRequest request)
        => request switch
        {
            NewOperationRequest value => !value.Release.ReleaseUrls.IsEmpty,
            UpdateOperationRequest value => !value.Release.ReleaseUrls.IsEmpty,
            _ => false,
        };

    private RepositoryManifestSnapshotSource? CreateRepositoryManifestSource(
        WorkflowOperationRequest request,
        IGitHubRepositoryClient? gitHub)
        => request is UpdateOperationRequest && gitHub is not null
            ? new RepositoryManifestSnapshotSource(
                new RepositoryDiagnosticService(gitHub),
                configuration.Repository,
                ((UpdateOperationRequest)request).PreviousVersion)
            : null;

    private static RepositoryCoordinates ParseGitHubRepository(
        Uri releaseUri,
        GitHubClientOptions gitHubOptions)
    {
        string webHost = gitHubOptions.ApiBaseUri.Host.Equals(
            "api.github.com",
            StringComparison.OrdinalIgnoreCase)
            ? "github.com"
            : gitHubOptions.ApiBaseUri.Host;
        if (!releaseUri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            || !releaseUri.Host.Equals(webHost, StringComparison.OrdinalIgnoreCase))
        {
            throw new FormatException(
                $"Release URL '{releaseUri}' must be an HTTPS {webHost} repository URL.");
        }

        string[] segments = releaseUri.AbsolutePath.Split(
            '/',
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (segments.Length < 2)
        {
            throw new FormatException(
                $"Release URL '{releaseUri}' does not identify a GitHub owner and repository.");
        }

        return new(segments[0], segments[1]);
    }

    private static bool TryGetReleaseAssetRepository(
        ImmutableArray<Uri> installerUrls,
        GitHubClientOptions gitHubOptions,
        out RepositoryCoordinates repository)
    {
        string webAuthority = gitHubOptions.ApiBaseUri.Host.Equals(
            "api.github.com",
            StringComparison.OrdinalIgnoreCase)
            ? "github.com"
            : gitHubOptions.ApiBaseUri.Authority;
        GitHubReleaseAssetIdentity[] identities =
        [
            .. installerUrls
                .Select(static uri =>
                    GitHubReleaseAssetIdentity.TryParse(uri, out GitHubReleaseAssetIdentity identity)
                        ? identity
                        : null)
                .OfType<GitHubReleaseAssetIdentity>()
                .Where(identity => string.Equals(
                    identity.Authority,
                    webAuthority,
                    StringComparison.OrdinalIgnoreCase)),
        ];
        RepositoryCoordinates[] repositories =
        [
            .. identities
                .Select(static identity => identity.Repository)
                .DistinctBy(
                    static item => $"{item.Owner}/{item.Name}",
                    StringComparer.OrdinalIgnoreCase),
        ];
        repository = repositories.Length == 1 ? repositories[0] : null!;
        return repositories.Length == 1;
    }

    private static string TrustedGitHubWebHost(GitHubClientOptions options)
        => options.ApiBaseUri.Host.Equals("api.github.com", StringComparison.OrdinalIgnoreCase)
            ? "github.com"
            : options.ApiBaseUri.Host;

    private DownloaderOptions DownloaderOptions(
        WinMatschConfiguration configuration,
        bool submit)
        => new()
        {
            CacheDirectory = configuration.CacheEnabled
                ? configuration.CacheDirectory ?? DefaultCacheDirectory()
                : submit
                    ? _submitCacheDirectory ??= Directory.CreateTempSubdirectory(
                        "winmatsch-submit-cache-").FullName
                    : null,
        };

    private static OverridePackStoreOptions? OverrideStoreOptions(
        WinMatschConfiguration configuration)
        => configuration.OverrideStoreDirectory is null
            ? null
            : new OverridePackStoreOptions
            {
                RootDirectory = configuration.OverrideStoreDirectory,
            };

    private async Task<WorkflowOperationRequest> PrefetchSubmitAsync(
        WorkflowOperationRequest request,
        InstallerDownloader downloader,
        CancellationToken cancellationToken)
    {
        if (request is not SubmitOperationRequest submit)
        {
            return request;
        }

        ImmutableArray<string> urls = ExtractInstallerUrls(submit.Documents);
        if (urls.IsEmpty)
        {
            return request;
        }

        _artifactDirectory ??= Directory.CreateTempSubdirectory(
            "winmatsch-submit-artifacts-").FullName;
        IReadOnlyList<DownloadResult> downloads = await downloader.DownloadManyAsync(
            urls,
            _artifactDirectory,
            configuration.ConcurrentDownloads,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        return submit with
        {
            ArtifactDirectory = _artifactDirectory,
            InstallerArtifacts =
            [
                .. urls.Zip(
                    downloads,
                    static (url, download) => new InstallerArtifact(url, download)),
            ],
        };
    }

    private static ImmutableArray<string> ExtractInstallerUrls(
        ImmutableArray<RawManifestDocument> documents)
    {
        var urls = ImmutableArray.CreateBuilder<string>();
        foreach (RawManifestDocument document in documents)
        {
            try
            {
                string yaml = new UTF8Encoding(false, true).GetString(document.Content.AsSpan());
                if (ManifestYamlReader.TryDetectType(yaml) != ManifestType.Installer)
                {
                    continue;
                }

                InstallerManifest manifest = ManifestYamlReader.ReadInstaller(yaml);
                urls.AddRange((manifest.Installers ?? [])
                    .Select(static installer => installer.InstallerUrl)
                    .OfType<string>()
                    .Where(static url => !string.IsNullOrWhiteSpace(url)));
            }
            catch (Exception exception) when (
                exception is DecoderFallbackException
                    or FormatException
                    or ArgumentException
                    or InvalidOperationException
                    or YamlDotNet.Core.YamlException)
            {
                // Prefetch is an optimization. Structured SubmitAsync validation owns malformed
                // input diagnostics and must remain the user-facing failure path.
                return [];
            }
        }

        return urls
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToImmutableArray();
    }

    private static WorkflowOperationResult AttachTrustedReleaseProvenance(
        WorkflowOperationResult result,
        WorkflowOperationRequest request,
        GitHubClientOptions options)
    {
        if (result.Plan.Release is not null)
        {
            return result;
        }

        ImmutableArray<DiscoveredAsset> assets = request switch
        {
            NewOperationRequest value => value.Assets,
            UpdateOperationRequest value => value.Assets,
            _ => [],
        };
        DiscoveredAsset[] releaseAssets =
        [
            .. assets.Where(static asset => asset.ReleaseId > 0),
        ];
        if (releaseAssets.Length == 0
            || releaseAssets.Select(static asset => asset.ReleaseId).Distinct().Count() != 1)
        {
            return result;
        }

        string trustedWebHost = options.ApiBaseUri.Host.Equals(
            "api.github.com",
            StringComparison.OrdinalIgnoreCase)
            ? "github.com"
            : options.ApiBaseUri.Host;
        Uri releaseUri = releaseAssets[0].ReleaseUri;
        if (!releaseUri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            || !releaseUri.Host.Equals(trustedWebHost, StringComparison.OrdinalIgnoreCase))
        {
            return result;
        }

        string[] segments = releaseUri.AbsolutePath.Split(
            '/',
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        DateTimeOffset[] timestamps =
        [
            .. releaseAssets.SelectMany(static asset => new DateTimeOffset?[]
                {
                    asset.ReleaseUpdatedAt,
                    asset.ReleasePublishedAt,
                    asset.AssetUpdatedAt,
                    asset.AssetCreatedAt,
                })
                .OfType<DateTimeOffset>(),
        ];
        if (segments.Length < 2 || timestamps.Length == 0)
        {
            return result;
        }

        return result with
        {
            Plan = result.Plan with
            {
                Release = new(
                    new RepositoryCoordinates(segments[0], segments[1]),
                    releaseAssets[0].ReleaseId,
                    timestamps.Max()),
            },
        };
    }

    private static WorkflowOperationRequest WithExecutionMode(
        WorkflowOperationRequest request,
        WorkflowExecutionMode mode)
        => request switch
        {
            NewOperationRequest value => value with { ExecutionMode = mode },
            UpdateOperationRequest value => value with { ExecutionMode = mode },
            RemoveOperationRequest value => value with { ExecutionMode = mode },
            SubmitOperationRequest value => value with { ExecutionMode = mode },
            NewLocaleOperationRequest value => value with { ExecutionMode = mode },
            UpdateLocaleOperationRequest value => value with { ExecutionMode = mode },
            _ => throw new ArgumentException("Unsupported mutation request.", nameof(request)),
        };

    private void CleanupArtifactDirectory()
    {
        if (_artifactDirectory is not null && Directory.Exists(_artifactDirectory))
        {
            _deleteDirectory(_artifactDirectory);
        }
        _artifactDirectory = null;
    }

    internal async Task<(WorkflowOperationRequest Request, string? ArtifactDirectory)>
        EnrichAssetsAsync(
        WorkflowOperationRequest request,
        IWorkflowReleaseSource? releases,
        InstallerDownloader downloader,
        ImmutableArray<PreviousInstallerEntry> previousInstallers,
        CancellationToken cancellationToken)
    {
        PackageIdentifier? identifier = request switch
        {
            NewOperationRequest value => value.PackageIdentifier,
            UpdateOperationRequest value => value.PackageIdentifier,
            _ => null,
        };
        if (identifier is null)
        {
            return (request, null);
        }

        ReleaseRequest release = request switch
        {
            NewOperationRequest value => value.Release,
            UpdateOperationRequest value => value.Release,
            _ => throw new InvalidOperationException(),
        };
        ImmutableArray<DiscoveredAsset> assets = request switch
        {
            NewOperationRequest value => value.Assets,
            UpdateOperationRequest value => value.Assets,
            _ => [],
        };
        ImmutableArray<DiscoveredAsset> continuityCandidates = request is UpdateOperationRequest update
            ? update.ReleaseAssetCandidates
            : [];
        if (assets.IsEmpty && releases is not null)
        {
            WorkflowReleaseAssets discovered = await releases
                .DiscoverAsync(identifier, release, cancellationToken)
                .ConfigureAwait(false);
            assets = discovered.Selected;
            continuityCandidates = discovered.ContinuityCandidates;
        }

        DiscoveredAsset[] ordered =
        [
            .. assets.OrderBy(
                static asset => asset.DownloadUri.AbsoluteUri,
                StringComparer.Ordinal),
        ];
        bool forceFresh = request.ExecutionMode == WorkflowExecutionMode.Apply;
        bool requiresAcquisition = ordered.Any(asset =>
            forceFresh || asset.Content is null || asset.Analysis is null);
        bool mayComplete = request is UpdateOperationRequest
            && !previousInstallers.IsEmpty;
        bool requiresPreparedDirectory = requiresAcquisition
            || mayComplete;
        if (!requiresPreparedDirectory)
        {
            return request switch
            {
                NewOperationRequest value => (value with { Assets = assets }, null),
                UpdateOperationRequest value => (value with
                {
                    Assets = assets,
                    ReleaseAssetCandidates = continuityCandidates,
                }, null),
                _ => (request, null),
            };
        }

        _artifactDirectory = Directory.CreateTempSubdirectory(
            "winmatsch-mutation-artifacts-").FullName;
        string artifactDirectory = _artifactDirectory;
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(
                artifactDirectory,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        var processor = new InstallerWorkflowArtifactProcessor(downloader);
        using var gate = new SemaphoreSlim(configuration.ConcurrentDownloads);
        async Task<(ImmutableArray<DiscoveredAsset> Assets, ImmutableArray<ArtifactSnapshot> Snapshots)>
            AcquireAsync(DiscoveredAsset[] requested)
        {
            ArtifactSnapshot?[] snapshots = new ArtifactSnapshot?[requested.Length];
            await Task.WhenAll(requested.Select(async (asset, index) =>
            {
                if (!forceFresh && asset.Content is not null && asset.Analysis is not null)
                {
                    return;
                }

                await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    snapshots[index] = await processor.AcquireAsync(
                        asset,
                        artifactDirectory,
                        cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    gate.Release();
                }
            })).ConfigureAwait(false);
            return (
                [.. requested.Select((asset, index) => snapshots[index]?.Asset ?? asset)],
                [.. snapshots.OfType<ArtifactSnapshot>()]);
        }

        (ImmutableArray<DiscoveredAsset> selectedAssets, ImmutableArray<ArtifactSnapshot> selectedSnapshots) =
            await AcquireAsync(ordered).ConfigureAwait(false);
        ImmutableArray<AssetMappingCompletion> completions =
            request is UpdateOperationRequest preparedUpdate
                ? preparedUpdate.ReleaseAssetCompletions
                : [];
        ImmutableArray<AssetMappingBinding> bindings =
            request is UpdateOperationRequest preparedBindings
                ? preparedBindings.ReleaseAssetBindings
                : [];
        ImmutableArray<DiscoveredAsset> completedAssets = [];
        ImmutableArray<ArtifactSnapshot> completedSnapshots = [];
        if (request is UpdateOperationRequest updateRequest && mayComplete)
        {
            PackageVersionResolution version = PackageVersionResolver.Resolve(new()
            {
                PackageIdentifier = updateRequest.PackageIdentifier,
                ExplicitPackageVersion = updateRequest.PackageVersion,
                OverridePacks = updateRequest.OverridePacks,
                Assets = selectedAssets,
            });
            if (version.Version is { } targetVersion)
            {
                AssetMappingContinuityPlan continuity =
                    AssetMappingPlanner.CompleteReleaseAssetContinuity(
                    selectedAssets,
                    continuityCandidates,
                    previousInstallers,
                    targetVersion);
                ImmutableArray<AssetMappingCompletion> discoveredCompletions =
                    continuity.Completions;
                completions =
                [
                    .. completions
                        .Concat(discoveredCompletions)
                        .DistinctBy(static completion => completion.PreviousPosition)
                        .OrderBy(static completion => completion.PreviousPosition),
                ];
                bindings =
                [
                    .. bindings
                        .Concat(continuity.Bindings)
                        .DistinctBy(static binding => binding.PreviousPosition)
                        .OrderBy(static binding => binding.PreviousPosition),
                ];
                DiscoveredAsset[] orderedCompletions =
                [
                    .. discoveredCompletions
                        .Select(static completion => completion.Asset)
                        .OrderBy(static asset => asset.DownloadUri.AbsoluteUri, StringComparer.Ordinal),
                ];
                (completedAssets, completedSnapshots) = await AcquireAsync(orderedCompletions)
                    .ConfigureAwait(false);
            }

            continuityCandidates = [];
        }

        ImmutableArray<DiscoveredAsset> enriched =
        [
            .. selectedAssets
                .Concat(completedAssets)
                .DistinctBy(static asset => asset.DownloadUri.AbsoluteUri, StringComparer.Ordinal)
                .OrderBy(static asset => asset.DownloadUri.AbsoluteUri, StringComparer.Ordinal),
        ];
        ImmutableArray<InstallerArtifact> existing = request switch
        {
            NewOperationRequest value => value.InstallerArtifacts,
            UpdateOperationRequest value => value.InstallerArtifacts,
            _ => [],
        };
        ImmutableArray<InstallerArtifact> installerArtifacts =
        [
            .. existing,
            .. selectedSnapshots.Concat(completedSnapshots).Select(snapshot =>
                new InstallerArtifact(snapshot.Asset.DownloadUri.AbsoluteUri, snapshot.Download)),
        ];
        ImmutableArray<InstallerEvidence> suppliedEvidence = request switch
        {
            NewOperationRequest value => value.InstallerEvidence,
            UpdateOperationRequest value => value.InstallerEvidence,
            _ => [],
        };
        ImmutableArray<InstallerEvidence> installerEvidence =
        [
            .. selectedSnapshots.Concat(completedSnapshots)
                .Select(static snapshot => snapshot.ToInstallerEvidence())
                .Concat(suppliedEvidence)
                .DistinctBy(static item => item.InstallerUrl, StringComparer.Ordinal),
        ];
        ImmutableArray<AssetMappingCompletion> enrichedCompletions =
        [
            .. completions.Select(completion => completion with
            {
                Asset = enriched.Single(asset => string.Equals(
                    asset.DownloadUri.AbsoluteUri,
                    completion.Asset.DownloadUri.AbsoluteUri,
                    StringComparison.Ordinal)),
            }),
        ];
        PolicyEvidence policyEvidence = CarryDependencyAnalyses(
            request.PolicyEvidence,
            selectedSnapshots.Concat(completedSnapshots));
        return request switch
        {
            NewOperationRequest value => (value with
            {
                Assets = enriched,
                InstallerArtifacts = installerArtifacts,
                InstallerEvidence = installerEvidence,
                ArtifactDirectory = artifactDirectory,
                PolicyEvidence = policyEvidence,
            }, artifactDirectory),
            UpdateOperationRequest value => (value with
            {
                Assets = enriched,
                ReleaseAssetCandidates = continuityCandidates,
                ReleaseAssetCompletions = enrichedCompletions,
                ReleaseAssetBindings = bindings,
                InstallerArtifacts = installerArtifacts,
                InstallerEvidence = installerEvidence,
                ArtifactDirectory = artifactDirectory,
                UsePreparedArtifactDirectory = true,
                PolicyEvidence = policyEvidence,
            }, artifactDirectory),
            _ => (request, artifactDirectory),
        };
    }

    // Artifacts acquired here are not re-acquired by the engine, so the payload dependency
    // analysis produced during download would be lost unless it travels with the request, like
    // the installer analysis in InstallerEvidence.
    private static PolicyEvidence CarryDependencyAnalyses(
        PolicyEvidence supplied,
        IEnumerable<ArtifactSnapshot> snapshots)
    {
        var analyses = new Dictionary<string, PayloadDependencyAnalysis>(
            supplied.DependencyAnalyses,
            StringComparer.OrdinalIgnoreCase);
        foreach (ArtifactSnapshot snapshot in snapshots)
        {
            if (snapshot.DependencyAnalysis is not null)
            {
                analyses[snapshot.Asset.DownloadUri.AbsoluteUri] = snapshot.DependencyAnalysis;
            }
        }

        return analyses.Count == supplied.DependencyAnalyses.Count
            ? supplied
            : new PolicyEvidence
            {
                HttpsUpgradeConfirmations = supplied.HttpsUpgradeConfirmations,
                ConfirmedUrls = supplied.ConfirmedUrls,
                ExistingDisplayVersions = supplied.ExistingDisplayVersions,
                DependencyAnalyses = analyses,
                InstallerScopes = supplied.InstallerScopes,
                SiblingImportUrls = supplied.SiblingImportUrls,
                PipelineLogExcerpts = supplied.PipelineLogExcerpts,
                SchemaHeaderComments = supplied.SchemaHeaderComments,
                ReleaseDate = supplied.ReleaseDate,
            };
    }

    private static string DefaultCacheDirectory()
        => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "winmatsch",
            "downloads");
}

internal sealed class ProductionSubmissionWorkflow : IJournaledSubmissionWorkflow
{
    private readonly WinMatschConfiguration _configuration;
    private readonly GitHubToken _token;
    private readonly GitHubClientOptions _gitHubOptions;
    private readonly ISubmissionJournalStore _journals;

    public ProductionSubmissionWorkflow(
        WinMatschConfiguration configuration,
        GitHubToken token,
        GitHubClientOptions gitHubOptions)
        : this(
            configuration,
            token,
            gitHubOptions,
            WorkflowProductionComposition.CreateSubmissionJournal(
                configuration.OverrideStoreDirectory is null
                    ? null
                    : new OverridePackStoreOptions
                    {
                        RootDirectory = configuration.OverrideStoreDirectory,
                    }))
    {
    }

    internal ProductionSubmissionWorkflow(
        WinMatschConfiguration configuration,
        GitHubToken token,
        GitHubClientOptions gitHubOptions,
        ISubmissionJournalStore journals)
    {
        _configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));
        _token = token ?? throw new ArgumentNullException(nameof(token));
        _gitHubOptions = gitHubOptions ?? throw new ArgumentNullException(nameof(gitHubOptions));
        _journals = journals ?? throw new ArgumentNullException(nameof(journals));
    }

    public async Task<GitHubLifecycleResult> ExecuteAsync(
        GitHubSubmissionRequest request,
        CancellationToken cancellationToken = default)
    {
        using var httpClient = new HttpClient();
        using var gitHub = new Hosting.RedactingGitHubRepositoryClient(
            new GitHubRepositoryClient(
                httpClient,
                _token.RevealValue(),
                _gitHubOptions));
        using var downloader = new InstallerDownloader(new DownloaderOptions
        {
            CacheDirectory = _configuration.CacheEnabled
                ? _configuration.CacheDirectory ?? Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "winmatsch",
                    "downloads")
                : null,
        });
        GitHubLifecycleWorkflow workflow =
            WorkflowProductionComposition.CreateGitHubLifecycle(gitHub, downloader);
        return await new LifecycleSubmissionWorkflow(workflow)
            .ExecuteAsync(request, cancellationToken)
            .ConfigureAwait(false);
    }

    public Task<SubmissionJournalHandle> PrepareAsync(
        GitHubSubmissionRequest request,
        CancellationToken cancellationToken = default)
        => _journals.PrepareAsync(request, cancellationToken);

    public async Task<GitHubLifecycleResult> ExecutePreparedAsync(
        SubmissionJournalHandle handle,
        CancellationToken cancellationToken = default)
    {
        SubmissionJournalEntry entry = await _journals.ActivateAsync(
            handle,
            CancellationToken.None).ConfigureAwait(false);
        return await ExecuteEntryAsync(entry, cancellationToken).ConfigureAwait(false);
    }

    public async Task<GitHubLifecycleResult?> ResumePendingAsync(
        string outputDirectory,
        PackageIdentifier packageIdentifier,
        PackageVersion packageVersion,
        RepositoryCoordinates upstreamRepository,
        CancellationToken cancellationToken = default)
    {
        SubmissionJournalRecoveryResult recovery = await _journals
            .RecoverAsync(outputDirectory, cancellationToken)
            .ConfigureAwait(false);
        if (!recovery.Corruptions.IsDefaultOrEmpty
            && string.IsNullOrWhiteSpace(recovery.RepositoryFileSystemIdentity))
        {
            throw new SubmissionJournalTamperedException(
                "Journal recovery returned quarantined evidence without the verified repository "
                + "identity needed to prove package scope.");
        }

        string? repositoryFileSystemIdentity = recovery.RepositoryFileSystemIdentity;
        SubmissionJournalCorruption? unknown = recovery.Corruptions.FirstOrDefault(corruption =>
            string.IsNullOrWhiteSpace(corruption.RepositoryFileSystemIdentity)
            || string.IsNullOrWhiteSpace(corruption.PackageIdentifier));
        if (unknown is not null)
        {
            throw new SubmissionJournalTamperedException(
                "A quarantined submission journal has no verified package scope, so pending "
                + "work cannot be proven unrelated. Inspect the preserved evidence "
                + $"'{unknown.EvidencePath}' before resuming submissions.");
        }

        if (!recovery.Corruptions.IsDefaultOrEmpty
            && recovery.Corruptions.Any(corruption =>
                string.Equals(
                    corruption.RepositoryFileSystemIdentity,
                    repositoryFileSystemIdentity,
                    StringComparison.Ordinal)
                && string.Equals(
                    corruption.PackageIdentifier,
                    packageIdentifier.Value,
                    StringComparison.OrdinalIgnoreCase)))
        {
            SubmissionJournalCorruption matching = recovery.Corruptions.First(corruption =>
                string.Equals(
                    corruption.RepositoryFileSystemIdentity,
                    repositoryFileSystemIdentity,
                    StringComparison.Ordinal)
                && string.Equals(
                    corruption.PackageIdentifier,
                    packageIdentifier.Value,
                    StringComparison.OrdinalIgnoreCase));
            throw new SubmissionJournalTamperedException(
                $"A quarantined submission journal may contain unfinished remote work for package "
                + $"'{packageIdentifier}'. Inspect the preserved evidence "
                + $"'{Path.GetFileName(matching.EvidencePath)}' before resuming this package.");
        }

        ImmutableArray<SubmissionJournalEntry> candidates =
        [
            .. recovery.Pending
                .Where(entry =>
                    string.Equals(
                        Path.GetFullPath(entry.Repository.CanonicalPath),
                        Path.GetFullPath(outputDirectory),
                        OperatingSystem.IsWindows()
                            ? StringComparison.OrdinalIgnoreCase
                            : StringComparison.Ordinal)
                    && entry.LocalPlan.PackageIdentifier == packageIdentifier
                    && entry.LocalPlan.PackageVersion == packageVersion
                    && entry.RemoteRequest.UpstreamRepository == upstreamRepository),
        ];
        if (candidates.IsEmpty)
        {
            if (!recovery.Diagnostics.IsDefaultOrEmpty)
            {
                string[] operationalDiagnostics =
                [
                    .. recovery.Diagnostics.Where(diagnostic =>
                        !recovery.Corruptions.Any(corruption =>
                            diagnostic.Contains(
                                corruption.EvidencePath,
                                StringComparison.Ordinal))),
                ];
                if (operationalDiagnostics.Length == 0)
                {
                    return null;
                }

                string diagnostic =
                    "No matching pending submission was found. Journal recovery reported: "
                    + string.Join(" ", operationalDiagnostics);
                throw new SubmissionJournalConflictException(diagnostic);
            }

            return null;
        }

        if (candidates.Length != 1)
        {
            throw new SubmissionJournalConflictException(
                "Multiple pending submission journals match this package version.");
        }

        GitHubLifecycleResult result = await ExecuteEntryAsync(
            candidates[0],
            cancellationToken).ConfigureAwait(false);
        if (recovery.Diagnostics.IsDefaultOrEmpty)
        {
            return result;
        }

        return result with
        {
            Diagnostics =
            [
                .. result.Diagnostics,
                .. recovery.Diagnostics.Select(static diagnostic =>
                    new GitHubLifecycleDiagnostic("GH2042", diagnostic)),
            ],
        };
    }

    public Task<ImmutableArray<SubmissionJournalEntry>> ListPendingAsync(
        CancellationToken cancellationToken = default)
        => _journals.ListPendingAsync(cancellationToken);

    public Task CancelAsync(
        string id,
        long expectedRevision,
        CancellationToken cancellationToken = default)
        => _journals.CancelAsync(id, expectedRevision, cancellationToken);

    private async Task<GitHubLifecycleResult> ExecuteEntryAsync(
        SubmissionJournalEntry entry,
        CancellationToken cancellationToken)
    {
        using var httpClient = new HttpClient();
        using var gitHub = new Hosting.RedactingGitHubRepositoryClient(
            new GitHubRepositoryClient(
                httpClient,
                _token.RevealValue(),
                _gitHubOptions));
        using var downloader = new InstallerDownloader(new DownloaderOptions
        {
            CacheDirectory = _configuration.CacheEnabled
                ? _configuration.CacheDirectory ?? Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "winmatsch",
                    "downloads")
                : null,
        });
        await using VerifiedSubmissionRecoveryRequest recovery =
            await SubmissionJournalMaterializer.MaterializeVerifiedAsync(
            entry,
            gitHub,
            downloader,
            cancellationToken).ConfigureAwait(false);
        GitHubLifecycleWorkflow workflow =
            WorkflowProductionComposition.CreateGitHubLifecycle(gitHub, downloader);
        var progress = new JournalProgressSink(_journals, entry);
        GitHubLifecycleResult result = await workflow.ExecuteJournaledAsync(
            recovery,
            progress,
            cancellationToken).ConfigureAwait(false);

        SubmissionJournalEntry current = progress.Current;
        if (result.Applied)
        {
            if (current.State != SubmissionJournalState.PullRequestCreated)
            {
                current = await _journals.RecordRemoteStateAsync(
                    current.Id,
                    current.Revision,
                    result.RemoteState,
                    SubmissionJournalState.PullRequestCreated,
                    errorMessage: null,
                    CancellationToken.None).ConfigureAwait(false);
            }

            await _journals.CompleteAsync(
                current.Id,
                current.Revision,
                CancellationToken.None).ConfigureAwait(false);
            return result;
        }

        SubmissionJournalState next = result.Code == GitHubLifecycleResultCode.HumanEscalationRequired
                || result.RemoteState.RemoteOutcomeUncertain
            ? SubmissionJournalState.EscalationRequired
            : StateFor(result.RemoteState, current.State);
        _ = await _journals.RecordRemoteStateAsync(
            current.Id,
            current.Revision,
            result.RemoteState,
            next,
            string.Join("; ", result.Diagnostics.Select(static diagnostic => diagnostic.Message)),
            CancellationToken.None).ConfigureAwait(false);
        return result;
    }

    private static SubmissionJournalState StateFor(
        RemoteMutationState state,
        SubmissionJournalState current)
        => state.PullRequestCreated
            ? SubmissionJournalState.PullRequestCreated
            : state.CommitCreated
                ? SubmissionJournalState.CommitCreated
                : state.BranchCreated || state.BranchAdopted
                    ? SubmissionJournalState.BranchCreated
                    : current;

    private sealed class JournalProgressSink(
        ISubmissionJournalStore journals,
        SubmissionJournalEntry entry) : ISubmissionProgressSink
    {
        public SubmissionJournalEntry Current { get; private set; } = entry;

        public async Task RecordAsync(
            RemoteMutationState remoteState,
            SubmissionJournalState state,
            CancellationToken cancellationToken)
        {
            Current = await journals.RecordRemoteStateAsync(
                Current.Id,
                Current.Revision,
                remoteState,
                state,
                errorMessage: null,
                cancellationToken).ConfigureAwait(false);
        }
    }
}
