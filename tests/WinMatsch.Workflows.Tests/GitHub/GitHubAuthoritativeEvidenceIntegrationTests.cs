using System.Net;
using System.Text;
using System.Text.Json;
using WinMatsch.GitHub;
using WinMatsch.Testing.Infrastructure;
using WinMatsch.Workflows.GitHub;
using WinMatsch.Workflows.Operations;
using Xunit;

namespace WinMatsch.Workflows.Tests.GitHub;

public sealed class GitHubAuthoritativeEvidenceIntegrationTests
{
    private static readonly RepositoryCoordinates _upstream = new("upstream", "repo");
    private static readonly RepositoryCoordinates _headRepository = new("contributor", "renamed-repo");
    private const string HeadSha = "cccccccccccccccccccccccccccccccccccccccc";
    private const string BaseSha = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    private const string MergeBaseSha = "dddddddddddddddddddddddddddddddddddddddd";

    [Fact]
    public async Task Authoritative_evidence_uses_authenticated_same_origin_ghe_transport()
    {
        WorkflowFileChange change = GitHubLifecycleTestSupport.Plan().FileChanges[0];
        string pullRequestJson = PullRequestJson();
        var steps = new Queue<Func<HttpRequestMessage, HttpResponseMessage>>(
        [
            request =>
            {
                Assert.Contains("base=main", request.RequestUri!.Query, StringComparison.Ordinal);
                return Json($"[{pullRequestJson}]");
            },
            request =>
            {
                Assert.EndsWith("/repos/upstream/repo/pulls/7", request.RequestUri!.AbsolutePath);
                return Json(pullRequestJson);
            },
            request =>
            {
                Assert.Equal("https://ghe.invalid/api/graphql", request.RequestUri!.AbsoluteUri);
                return Json(GraphQlFilesJson("unrelated/readme.txt"));
            },
            request =>
            {
                Assert.Equal("https://ghe.invalid/api/graphql", request.RequestUri!.AbsoluteUri);
                return Json(RepositoryGraphQlJson(), ("X-OAuth-Scopes", "repo, read:org, repo"));
            },
            request =>
            {
                Assert.EndsWith(
                    "/repos/contributor/renamed-repo/branches/main",
                    request.RequestUri!.AbsolutePath);
                return Json(BranchJson());
            },
            request =>
            {
                Assert.Contains(
                    $"/compare/{BaseSha}...{HeadSha}",
                    request.RequestUri!.AbsolutePath,
                    StringComparison.Ordinal);
                return Json(ComparisonJson());
            },
            request =>
            {
                Assert.Contains(
                    $"/repos/upstream/repo/contents/{change.RepositoryPath}",
                    request.RequestUri!.AbsolutePath,
                    StringComparison.Ordinal);
                Assert.Contains($"ref={MergeBaseSha}", request.RequestUri.Query, StringComparison.Ordinal);
                return Json(
                    """{"message":"Not Found"}""",
                    HttpStatusCode.NotFound);
            },
            request =>
            {
                Assert.Contains(
                    $"/repos/contributor/renamed-repo/contents/{change.RepositoryPath}",
                    request.RequestUri!.AbsolutePath,
                    StringComparison.Ordinal);
                Assert.Contains($"ref={HeadSha}", request.RequestUri.Query, StringComparison.Ordinal);
                return Json(ContentJson(change));
            },
            request =>
            {
                Assert.EndsWith("/repos/upstream/repo/pulls/7", request.RequestUri!.AbsolutePath);
                return Json(pullRequestJson);
            },
        ]);
        (GitHubRepositoryClient client, List<ObservedRequest> requests) = CreateClient(steps);
        GitHubSubmissionPlan plan = GitHubLifecycleWorkflow.Plan(
            GitHubLifecycleTestSupport.Request(WorkflowExecutionMode.Plan));
        PullRequestInfo candidate = Assert.Single(await client.SearchPullRequestsAsync(
            _upstream,
            new PullRequestSearch(BaseBranch: "main") { MaximumResults = 1 }));
        var provider = new GitHubPullRequestManifestEvidenceProvider(client);

        PullRequestManifestEvidence evidence = await provider.GetEvidenceAsync(
            plan,
            candidate,
            CancellationToken.None);

        Assert.True(evidence.HasManifestPath);
        Assert.True(evidence.HasMatchingContent);
        Assert.Empty(steps);
        Assert.All(requests, static request =>
        {
            Assert.Equal("ghe.invalid", request.Uri.Host);
            Assert.Equal("Bearer", request.AuthorizationScheme);
            Assert.True(request.HasAuthorizationParameter);
        });
        Assert.Equal(["repo", "read:org"], client.LastOAuthScopes);
    }

    [Fact]
    public async Task Candidate_evidence_uses_the_head_observed_with_changed_files()
    {
        WorkflowFileChange change = GitHubLifecycleTestSupport.Plan().FileChanges[0];
        const string movedHead = "eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee";
        string movedPullRequestJson = PullRequestJson(movedHead);
        var steps = new Queue<Func<HttpRequestMessage, HttpResponseMessage>>(
        [
            _ => Json($"[{PullRequestJson()}]"),
            _ => Json(GraphQlFilesJson(change.RepositoryPath, headSha: movedHead)),
            _ => Json(movedPullRequestJson),
            _ => Json(movedPullRequestJson),
        ]);
        (GitHubRepositoryClient client, List<ObservedRequest> requests) = CreateClient(steps);
        GitHubSubmissionPlan plan = GitHubLifecycleWorkflow.Plan(
            GitHubLifecycleTestSupport.Request(WorkflowExecutionMode.Plan));
        PullRequestInfo discovered = Assert.Single(await client.SearchPullRequestsAsync(
            _upstream,
            new PullRequestSearch(BaseBranch: "main") { MaximumResults = 1 }));
        var provider = new GitHubPullRequestManifestEvidenceProvider(client);

        PullRequestInfo candidate = Assert.Single(await provider.GetCandidatesAsync(
            plan,
            [discovered],
            CancellationToken.None));
        PullRequestManifestEvidence evidence = await provider.GetEvidenceAsync(
            plan,
            candidate,
            CancellationToken.None);

        Assert.True(evidence.HasManifestPath);
        Assert.False(evidence.HasMatchingContent);
        Assert.Empty(steps);
        Assert.Equal(4, requests.Count);
    }

    [Fact]
    public async Task Authoritative_evidence_rejects_changed_file_pagination_loop()
    {
        WorkflowFileChange change = GitHubLifecycleTestSupport.Plan().FileChanges[0];
        string pullRequestJson = PullRequestJson();
        const string filesUri =
            "https://ghe.invalid/api/v3/repos/upstream/repo/pulls/7/files?per_page=100";
        var steps = new Queue<Func<HttpRequestMessage, HttpResponseMessage>>(
        [
            _ => Json($"[{pullRequestJson}]"),
            _ => Json(pullRequestJson),
            _ => Json(GraphQlFilesJson(change.RepositoryPath, hasNextPage: true)),
            _ => Json(
                $"[{{\"filename\":\"{change.RepositoryPath}\",\"status\":\"modified\"}}]",
                ("Link", $"<{filesUri}>; rel=\"next\"")),
        ]);
        (GitHubRepositoryClient client, List<ObservedRequest> requests) = CreateClient(steps);
        GitHubSubmissionPlan plan = GitHubLifecycleWorkflow.Plan(
            GitHubLifecycleTestSupport.Request(WorkflowExecutionMode.Plan));
        PullRequestInfo candidate = Assert.Single(await client.SearchPullRequestsAsync(
            _upstream,
            new PullRequestSearch(BaseBranch: "main") { MaximumResults = 1 }));
        var provider = new GitHubPullRequestManifestEvidenceProvider(client);

        PullRequestEvidenceLimitException exception =
            await Assert.ThrowsAsync<PullRequestEvidenceLimitException>(
                () => provider.GetEvidenceAsync(plan, candidate, CancellationToken.None));

        Assert.Contains("loops", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(steps);
        Assert.Equal(4, requests.Count);
        Assert.DoesNotContain(
            requests,
            request => request.Uri.AbsolutePath.Contains("/contents/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Production_scale_discovery_batches_and_reuses_pinned_head_evidence()
    {
        PullRequestInfo[] firstSnapshot =
        [
            .. Enumerable.Range(1, 400).Select(number => PullRequest(number)),
        ];
        var byNode = firstSnapshot.ToDictionary(
            static pullRequest => pullRequest.NodeId,
            StringComparer.Ordinal);
        var heads = firstSnapshot.ToDictionary(
            static pullRequest => pullRequest.NodeId,
            static pullRequest => pullRequest.HeadSha,
            StringComparer.Ordinal);
        var batchSizes = new List<int>();
        int pullRequestPageRequests = 0;
        int graphQlRequests = 0;
        var handler = new StubHttpMessageHandler(async (request, cancellationToken) =>
        {
            if (request.Method == HttpMethod.Get)
            {
                pullRequestPageRequests++;
                Assert.Contains("base=main", request.RequestUri!.Query, StringComparison.Ordinal);
                int page = ReadPage(request.RequestUri);
                PullRequestInfo[] pageItems =
                [
                    .. firstSnapshot
                        .Skip((page - 1) * 100)
                        .Take(100)
                        .Select(pullRequest => pullRequest with
                        {
                            HeadSha = heads[pullRequest.NodeId],
                        }),
                ];
                return page < 4
                    ? Json(
                        RestPullRequestsJson(pageItems),
                        ("Link",
                            $"<https://ghe.invalid/api/v3/repos/upstream/repo/pulls" +
                            $"?per_page=100&state=open&base=main&page={page + 1}>; rel=\"next\""))
                    : Json(RestPullRequestsJson(pageItems));
            }

            graphQlRequests++;
            Assert.Equal("https://ghe.invalid/api/graphql", request.RequestUri!.AbsoluteUri);
            string body = await request.Content!.ReadAsStringAsync(cancellationToken);
            using JsonDocument document = JsonDocument.Parse(body);
            string[] ids =
            [
                .. document.RootElement
                    .GetProperty("variables")
                    .GetProperty("ids")
                    .EnumerateArray()
                    .Select(static item => item.GetString()!),
            ];
            batchSizes.Add(ids.Length);
            return Json(GraphQlBatchFilesJson(ids.Select(id =>
                byNode[id] with { HeadSha = heads[id] })));
        });
        var options = new GitHubClientOptions
        {
            ApiBaseUri = new Uri("https://ghe.invalid/api/v3"),
            GraphQlUri = new Uri("https://ghe.invalid/api/graphql"),
            UserAgent = "winmatsch-evidence-budget-tests",
            RetryBaseDelay = TimeSpan.Zero,
            MaxTransientRetries = 0,
        };
        using var client = new GitHubRepositoryClient(
            new HttpClient(handler),
            "synthetic-token",
            options);
        var provider = new GitHubPullRequestManifestEvidenceProvider(client);
        GitHubSubmissionPlan plan = GitHubLifecycleWorkflow.Plan(
            GitHubLifecycleTestSupport.Request(WorkflowExecutionMode.Plan));

        IReadOnlyList<PullRequestInfo> discovered = await client.SearchPullRequestsAsync(
            _upstream,
            new PullRequestSearch(BaseBranch: "main"),
            CancellationToken.None);
        const string racedHead = "eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee";
        heads["PR_200"] = racedHead;
        Assert.Empty(await provider.GetCandidatesAsync(
            plan,
            discovered,
            CancellationToken.None));
        discovered = await client.SearchPullRequestsAsync(
            _upstream,
            new PullRequestSearch(BaseBranch: "main"),
            CancellationToken.None);
        Assert.Empty(await provider.GetCandidatesAsync(
            plan,
            discovered,
            CancellationToken.None));
        const string movedHead = "ffffffffffffffffffffffffffffffffffffffff";
        heads["PR_200"] = movedHead;
        discovered = await client.SearchPullRequestsAsync(
            _upstream,
            new PullRequestSearch(BaseBranch: "main"),
            CancellationToken.None);
        Assert.Empty(await provider.GetCandidatesAsync(
            plan,
            discovered,
            CancellationToken.None));

        Assert.Equal(21, handler.Requests.Count);
        Assert.Equal(12, pullRequestPageRequests);
        Assert.Equal(9, graphQlRequests);
        Assert.Equal([50, 50, 50, 50, 50, 50, 50, 50, 1], batchSizes);
        Assert.Equal("graphql", Assert.IsType<RateLimitInfo>(client.LastRateLimit).Resource);
    }

    [Fact]
    public async Task Large_upstream_path_screening_completes_more_than_sixteen_ambiguous_prs()
    {
        (
            IReadOnlyList<PullRequestInfo> candidates,
            bool associated,
            int graphQlRequests,
            int restCompletions,
            int restPageRequests) =
            await RunLargeUpstreamPathScreeningAsync(matchingPullRequestNumber: null);

        Assert.Empty(candidates);
        Assert.False(associated);
        Assert.Equal(25, graphQlRequests);
        Assert.Equal(26, restCompletions);
        Assert.Equal(78, restPageRequests);
    }

    [Fact]
    public async Task Large_upstream_path_screening_detects_duplicate_after_ambiguous_completion()
    {
        const long matchingPullRequestNumber = 17;

        (
            IReadOnlyList<PullRequestInfo> candidates,
            bool associated,
            int graphQlRequests,
            int restCompletions,
            int restPageRequests) =
            await RunLargeUpstreamPathScreeningAsync(matchingPullRequestNumber);

        Assert.Equal(matchingPullRequestNumber, Assert.Single(candidates).Number);
        Assert.True(associated);
        Assert.Equal(25, graphQlRequests);
        Assert.Equal(26, restCompletions);
        Assert.Equal(78, restPageRequests);
    }

    [Fact]
    public async Task Maximum_population_new_version_screens_renames_without_rest_completion()
    {
        var upstream = new RenamedPullRequestUpstream(
            openCount: PullRequestManifestEvidenceLimits.MaximumOpenPullRequests,
            renamedCount: 120)
        {
            RenamedToTarget = 17,
        };
        using GitHubRepositoryClient client = upstream.CreateClient();
        var provider = new GitHubPullRequestManifestEvidenceProvider(client);

        IReadOnlyList<PullRequestInfo> candidates = await provider.GetCandidatesAsync(
            ScreeningPlan(existingVersion: false),
            upstream.PullRequests,
            CancellationToken.None);

        Assert.Equal(17, Assert.Single(candidates).Number);
        Assert.Empty(upstream.CompletedNumbers);
    }

    [Fact]
    public async Task Maximum_population_existing_version_detects_rename_out_of_target()
    {
        var upstream = new RenamedPullRequestUpstream(
            openCount: PullRequestManifestEvidenceLimits.MaximumOpenPullRequests,
            renamedCount: 120)
        {
            RenamedFromTarget = 17,
        };
        using GitHubRepositoryClient client = upstream.CreateClient();
        var provider = new GitHubPullRequestManifestEvidenceProvider(client);

        IReadOnlyList<PullRequestInfo> candidates = await provider.GetCandidatesAsync(
            ScreeningPlan(existingVersion: true),
            upstream.PullRequests,
            CancellationToken.None);

        Assert.Equal(17, Assert.Single(candidates).Number);
        Assert.Equal(120, upstream.CompletedNumbers.Count);
    }

    [Fact]
    public async Task Existing_version_plan_does_not_reuse_renames_cached_without_their_source()
    {
        var upstream = new RenamedPullRequestUpstream(openCount: 200, renamedCount: 5)
        {
            RenamedFromTarget = 3,
        };
        using GitHubRepositoryClient client = upstream.CreateClient();
        var provider = new GitHubPullRequestManifestEvidenceProvider(client);

        Assert.Empty(await provider.GetCandidatesAsync(
            ScreeningPlan(existingVersion: false),
            upstream.PullRequests,
            CancellationToken.None));
        Assert.Empty(upstream.CompletedNumbers);
        IReadOnlyList<PullRequestInfo> candidates = await provider.GetCandidatesAsync(
            ScreeningPlan(existingVersion: true),
            upstream.PullRequests,
            CancellationToken.None);

        Assert.Equal(3, Assert.Single(candidates).Number);
        Assert.Equal(5, upstream.CompletedNumbers.Count);
    }

    [Fact]
    public async Task Existing_version_screening_fails_closed_above_the_rest_completion_bound()
    {
        var upstream = new RenamedPullRequestUpstream(openCount: 200, renamedCount: 65);
        using GitHubRepositoryClient client = upstream.CreateClient();
        var provider = new GitHubPullRequestManifestEvidenceProvider(client);

        PullRequestEvidenceLimitException exception =
            await Assert.ThrowsAsync<PullRequestEvidenceLimitException>(
                () => provider.GetCandidatesAsync(
                    ScreeningPlan(existingVersion: true),
                    upstream.PullRequests,
                    CancellationToken.None));

        Assert.Contains("REST fallback bound of 64", exception.Message, StringComparison.Ordinal);
        Assert.Empty(upstream.CompletedNumbers);
    }

    private static GitHubSubmissionPlan ScreeningPlan(bool existingVersion)
    {
        GitHubSubmissionRequest request =
            GitHubLifecycleTestSupport.Request(WorkflowExecutionMode.Plan);
        if (existingVersion)
        {
            WorkflowFileChange added = request.LocalPlan.FileChanges[0];
            request = request with
            {
                LocalPlan = GitHubLifecycleTestSupport.Plan(
                [
                    new WorkflowFileChange(
                        PlannedChangeKind.Update,
                        added.RepositoryPath,
                        added.Content.AsSpan(),
                        ExpectedFileState.Present,
                        WorkflowFileChange.Hash("old"u8)),
                ]),
            };
        }

        return GitHubLifecycleWorkflow.Plan(request);
    }

    /// <summary>An upstream whose first pull requests each rename one file.</summary>
    private sealed class RenamedPullRequestUpstream(int openCount, int renamedCount)
    {
        private readonly string _targetPath =
            GitHubLifecycleTestSupport.Plan().FileChanges[0].RepositoryPath;

        public PullRequestInfo[] PullRequests { get; } =
        [
            .. Enumerable.Range(1, openCount).Select(PullRequest),
        ];

        public long? RenamedToTarget { get; init; }

        public long? RenamedFromTarget { get; init; }

        public HashSet<long> CompletedNumbers { get; } = [];

        public GitHubRepositoryClient CreateClient()
            => new(
                new HttpClient(new StubHttpMessageHandler(RespondAsync)),
                "synthetic-token",
                new GitHubClientOptions
                {
                    ApiBaseUri = new Uri("https://ghe.invalid/api/v3"),
                    GraphQlUri = new Uri("https://ghe.invalid/api/graphql"),
                    UserAgent = "winmatsch-rename-screening-tests",
                    RetryBaseDelay = TimeSpan.Zero,
                    MaxTransientRetries = 0,
                });

        private string PathOf(long number)
            => number == RenamedToTarget ? _targetPath : $"unrelated/{number}.txt";

        private async Task<HttpResponseMessage> RespondAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Post)
            {
                using JsonDocument document = JsonDocument.Parse(
                    await request.Content!.ReadAsStringAsync(cancellationToken));
                return Json(GraphQlBatchFilesJson(
                    document.RootElement
                        .GetProperty("variables")
                        .GetProperty("ids")
                        .EnumerateArray()
                        .Select(id => PullRequests[
                            int.Parse(
                                id.GetString()!["PR_".Length..],
                                System.Globalization.CultureInfo.InvariantCulture) - 1]),
                    pullRequest => (
                        PathOf(pullRequest.Number),
                        pullRequest.Number <= renamedCount ? "RENAMED" : "MODIFIED")));
            }

            string[] segments = request.RequestUri!.AbsolutePath.Split('/');
            bool isFiles = segments[^1] == "files";
            int number = int.Parse(
                isFiles ? segments[^2] : segments[^1],
                System.Globalization.CultureInfo.InvariantCulture);
            if (!isFiles)
            {
                return Json(RestPullRequestsJson([PullRequests[number - 1]])[1..^1]);
            }

            CompletedNumbers.Add(number);
            string previousPath = number == RenamedFromTarget
                ? _targetPath
                : $"unrelated/old/{number}.txt";
            return Json(
                $$"""
                [{
                  "filename": "{{PathOf(number)}}",
                  "previous_filename": "{{previousPath}}",
                  "status": "renamed"
                }]
                """);
        }
    }

    private static async Task<(
        IReadOnlyList<PullRequestInfo> Candidates,
        bool Associated,
        int GraphQlRequests,
        int RestCompletions,
        int RestPageRequests)> RunLargeUpstreamPathScreeningAsync(
        long? matchingPullRequestNumber)
    {
        const int openPullRequestCount = 1_201;
        const int ambiguousPullRequestCount = 26;
        PullRequestInfo[] pullRequests =
        [
            .. Enumerable.Range(1, openPullRequestCount).Select(PullRequest),
        ];
        var byNode = pullRequests.ToDictionary(
            static pullRequest => pullRequest.NodeId,
            StringComparer.Ordinal);
        HashSet<long> ambiguousNumbers =
        [
            .. pullRequests
                .Take(ambiguousPullRequestCount)
                .Select(static pullRequest => pullRequest.Number),
        ];
        string targetPath = GitHubLifecycleTestSupport.Plan().FileChanges[0].RepositoryPath;
        int graphQlRequests = 0;
        int restPageRequests = 0;
        var restCompletionNumbers = new HashSet<long>();
        var handler = new StubHttpMessageHandler(async (request, cancellationToken) =>
        {
            if (request.Method == HttpMethod.Post)
            {
                graphQlRequests++;
                string body = await request.Content!.ReadAsStringAsync(cancellationToken);
                using JsonDocument document = JsonDocument.Parse(body);
                PullRequestInfo[] batch =
                [
                    .. document.RootElement
                        .GetProperty("variables")
                        .GetProperty("ids")
                        .EnumerateArray()
                        .Select(id => byNode[id.GetString()!]),
                ];
                return Json(GraphQlPathScreeningJson(batch, ambiguousNumbers));
            }

            string[] segments = request.RequestUri!.AbsolutePath.Split(
                '/',
                StringSplitOptions.RemoveEmptyEntries);
            long number = long.Parse(
                segments[^1] == "files" ? segments[^2] : segments[^1],
                System.Globalization.CultureInfo.InvariantCulture);
            PullRequestInfo pullRequest = pullRequests[checked((int)number - 1)];
            if (segments[^1] == "files")
            {
                restPageRequests++;
                restCompletionNumbers.Add(number);
                int page = ReadPage(request.RequestUri);
                string path = number == matchingPullRequestNumber && page == 3
                    ? targetPath
                    : $"unrelated/completed/{number}/{page}.txt";
                return page < 3
                    ? Json(
                        $$"""[{"filename":"{{path}}","status":"modified"}]""",
                        ("Link",
                            $"<https://ghe.invalid/api/v3/repos/upstream/repo/pulls/{number}" +
                            $"/files?per_page=100&page={page + 1}>; rel=\"next\""))
                    : Json($$"""[{"filename":"{{path}}","status":"modified"}]""");
            }

            return Json(RestPullRequestsJson([pullRequest])[1..^1]);
        });
        var options = new GitHubClientOptions
        {
            ApiBaseUri = new Uri("https://ghe.invalid/api/v3"),
            GraphQlUri = new Uri("https://ghe.invalid/api/graphql"),
            UserAgent = "winmatsch-large-screening-tests",
            RetryBaseDelay = TimeSpan.Zero,
            MaxTransientRetries = 0,
        };
        using var client = new GitHubRepositoryClient(
            new HttpClient(handler),
            "synthetic-token",
            options);
        var provider = new GitHubPullRequestManifestEvidenceProvider(client);
        GitHubSubmissionPlan plan = GitHubLifecycleWorkflow.Plan(
            GitHubLifecycleTestSupport.Request(WorkflowExecutionMode.Plan));

        IReadOnlyList<PullRequestInfo> candidates = await provider.GetCandidatesAsync(
            plan,
            pullRequests,
            CancellationToken.None);
        bool associated = candidates.Count == 1
            && (await provider.GetEvidenceAsync(
                plan,
                candidates[0],
                CancellationToken.None)).IsAssociated;
        return (
            candidates,
            associated,
            graphQlRequests,
            restCompletionNumbers.Count,
            restPageRequests);
    }

    private static (GitHubRepositoryClient Client, List<ObservedRequest> Requests) CreateClient(
        Queue<Func<HttpRequestMessage, HttpResponseMessage>> steps)
    {
        var requests = new List<ObservedRequest>();
        var handler = new StubHttpMessageHandler(request =>
        {
            requests.Add(new(
                request.Method,
                request.RequestUri ?? throw new InvalidOperationException("Missing request URI."),
                request.Headers.Authorization?.Scheme,
                !string.IsNullOrWhiteSpace(request.Headers.Authorization?.Parameter)));
            return steps.Dequeue()(request);
        });
        var options = new GitHubClientOptions
        {
            ApiBaseUri = new Uri("https://ghe.invalid/api/v3"),
            UserAgent = "winmatsch-evidence-tests",
            RetryBaseDelay = TimeSpan.Zero,
            MaxTransientRetries = 0,
        };
        return (
            new GitHubRepositoryClient(
                new HttpClient(handler),
                "synthetic-token",
                options),
            requests);
    }

    private static HttpResponseMessage Json(
        string json,
        params (string Name, string Value)[] headers)
        => Json(json, HttpStatusCode.OK, headers);

    private static HttpResponseMessage Json(
        string json,
        HttpStatusCode statusCode,
        params (string Name, string Value)[] headers)
    {
        var response = new HttpResponseMessage(statusCode)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };
        foreach ((string name, string value) in headers)
        {
            response.Headers.TryAddWithoutValidation(name, value);
        }

        return response;
    }

    private static string PullRequestJson(string headSha = HeadSha)
        => $$"""
        {
          "number": 7,
          "node_id": "PR_7",
          "title": "Hand-authored manifest update",
          "body": null,
          "state": "open",
          "draft": false,
          "head": {
            "ref": "update",
            "sha": "{{headSha}}",
            "repo": {
              "node_id": "R_head",
              "full_name": "{{_headRepository}}",
              "html_url": "https://ghe.invalid/{{_headRepository}}",
              "fork": true,
              "private": false,
              "default_branch": "main",
              "owner": { "login": "{{_headRepository.Owner}}" }
            },
            "user": { "login": "{{_headRepository.Owner}}" }
          },
          "base": {
            "ref": "main",
            "sha": "{{BaseSha}}",
            "repo": {
              "node_id": "R_base",
              "full_name": "{{_upstream}}",
              "html_url": "https://ghe.invalid/{{_upstream}}",
              "fork": false,
              "private": false,
              "default_branch": "main",
              "owner": { "login": "{{_upstream.Owner}}" }
            },
            "user": { "login": "{{_upstream.Owner}}" }
          },
          "html_url": "https://ghe.invalid/upstream/repo/pull/7",
          "created_at": "2026-01-01T00:00:00Z",
          "updated_at": "2026-01-02T00:00:00Z"
        }
        """;

    private static PullRequestInfo PullRequest(int number)
        => new(
            number,
            $"PR_{number}",
            $"Unrelated maintenance {number}",
            null,
            PullRequestState.Open,
            false,
            $"contributor-{number}",
            $"branch-{number}",
            number.ToString("D40", System.Globalization.CultureInfo.InvariantCulture),
            "main",
            new Uri($"https://ghe.invalid/upstream/repo/pull/{number}"),
            new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
            new DateTimeOffset(2026, 1, 2, 0, 0, 0, TimeSpan.Zero))
        {
            HeadRepository = new RepositoryCoordinates($"contributor-{number}", "repo"),
            BaseSha = BaseSha,
        };

    private static string RepositoryGraphQlJson()
        => $$"""
        {
          "data": {
            "repository": {
              "id": "R_head",
              "nameWithOwner": "{{_headRepository}}",
              "url": "https://ghe.invalid/{{_headRepository}}",
              "isPrivate": false,
              "isFork": true,
              "parent": { "nameWithOwner": "{{_upstream}}" },
              "defaultBranchRef": { "name": "main" }
            }
          }
        }
        """;

    private static string GraphQlFilesJson(
        string path,
        bool hasNextPage = false,
        string headSha = HeadSha)
        => $$"""
        {
          "data": {
            "nodes": [{
              "id": "PR_7",
              "number": 7,
              "title": "Hand-authored manifest update",
              "state": "OPEN",
              "isDraft": false,
              "headRefName": "update",
              "headRefOid": "{{headSha}}",
              "baseRefName": "main",
              "baseRefOid": "{{BaseSha}}",
              "url": "https://ghe.invalid/upstream/repo/pull/7",
              "createdAt": "2026-01-01T00:00:00Z",
              "updatedAt": "2026-01-02T00:00:00Z",
              "headRepository": { "nameWithOwner": "{{_headRepository}}" },
              "files": {
                "totalCount": 1,
                "nodes": [{
                  "path": "{{path}}",
                  "changeType": "MODIFIED"
                }],
                "pageInfo": {
                  "hasNextPage": {{hasNextPage.ToString().ToLowerInvariant()}}
                }
              }
            }],
            "rateLimit": {
              "limit": 5000,
              "remaining": 4998,
              "used": 2,
              "resetAt": "2026-01-01T01:00:00Z"
            }
          }
        }
        """;

    private static string GraphQlBatchFilesJson(
        IEnumerable<PullRequestInfo> pullRequests,
        Func<PullRequestInfo, (string Path, string ChangeType)>? file = null)
    {
        file ??= static pullRequest => ($"unrelated/{pullRequest.Number}.txt", "MODIFIED");
        string nodes = string.Join(
            ',',
            pullRequests.Select(pullRequest =>
                $$"""
                {
                  "id": "{{pullRequest.NodeId}}",
                  "number": {{pullRequest.Number}},
                  "title": "{{pullRequest.Title}}",
                  "state": "OPEN",
                  "isDraft": false,
                  "headRefName": "{{pullRequest.HeadBranch}}",
                  "headRefOid": "{{pullRequest.HeadSha}}",
                  "baseRefName": "{{pullRequest.BaseBranch}}",
                  "baseRefOid": "{{pullRequest.BaseSha}}",
                  "url": "{{pullRequest.WebUri}}",
                  "createdAt": "{{pullRequest.CreatedAt:O}}",
                  "updatedAt": "{{pullRequest.UpdatedAt:O}}",
                  "headRepository": {
                    "nameWithOwner": "{{pullRequest.HeadRepository}}"
                  },
                  "files": {
                    "totalCount": 1,
                    "nodes": [{
                      "path": "{{file(pullRequest).Path}}",
                      "changeType": "{{file(pullRequest).ChangeType}}"
                    }],
                    "pageInfo": { "hasNextPage": false }
                  }
                }
                """));
        return $$"""
        {
          "data": {
            "nodes": [{{nodes}}],
            "rateLimit": {
              "limit": 5000,
              "remaining": 4999,
              "used": 1,
              "resetAt": "2026-01-01T01:00:00Z"
            }
          }
        }
        """;
    }

    private static string GraphQlPathScreeningJson(
        IEnumerable<PullRequestInfo> pullRequests,
        HashSet<long> ambiguousNumbers)
    {
        string nodes = string.Join(
            ',',
            pullRequests.Select(pullRequest =>
            {
                bool ambiguous = ambiguousNumbers.Contains(pullRequest.Number);
                return $$"""
                {
                  "id":"{{pullRequest.NodeId}}",
                  "number":{{pullRequest.Number}},
                  "title":"{{pullRequest.Title}}",
                  "state":"OPEN",
                  "isDraft":false,
                  "headRefName":"{{pullRequest.HeadBranch}}",
                  "headRefOid":"{{pullRequest.HeadSha}}",
                  "baseRefName":"{{pullRequest.BaseBranch}}",
                  "baseRefOid":"{{pullRequest.BaseSha}}",
                  "url":"{{pullRequest.WebUri}}",
                  "createdAt":"{{pullRequest.CreatedAt:O}}",
                  "updatedAt":"{{pullRequest.UpdatedAt:O}}",
                  "headRepository":{"nameWithOwner":"{{pullRequest.HeadRepository}}"},
                  "files":{
                    "totalCount":{{(ambiguous ? 3 : 1)}},
                    "nodes":[{
                      "path":"unrelated/first/{{pullRequest.Number}}.txt",
                      "changeType":"MODIFIED"
                    }],
                    "pageInfo":{"hasNextPage":{{ambiguous.ToString().ToLowerInvariant()}}}
                  }
                }
                """;
            }));
        return $$"""
        {
          "data": {
            "nodes": [{{nodes}}],
            "rateLimit": {
              "limit": 5000,
              "remaining": 4900,
              "used": 100,
              "resetAt": "2026-01-01T01:00:00Z"
            }
          }
        }
        """;
    }

    private static string RestPullRequestsJson(IEnumerable<PullRequestInfo> pullRequests)
    {
        string items = string.Join(
            ',',
            pullRequests.Select(pullRequest =>
                $$"""
                {
                  "number": {{pullRequest.Number}},
                  "node_id": "{{pullRequest.NodeId}}",
                  "title": "{{pullRequest.Title}}",
                  "body": null,
                  "state": "open",
                  "draft": false,
                  "head": {
                    "ref": "{{pullRequest.HeadBranch}}",
                    "sha": "{{pullRequest.HeadSha}}",
                    "repo": {
                      "node_id": "R_head_{{pullRequest.Number}}",
                      "full_name": "{{pullRequest.HeadRepository}}",
                      "html_url": "https://ghe.invalid/{{pullRequest.HeadRepository}}",
                      "fork": true,
                      "private": false,
                      "default_branch": "main",
                      "owner": { "login": "{{pullRequest.HeadOwner}}" }
                    },
                    "user": { "login": "{{pullRequest.HeadOwner}}" }
                  },
                  "base": {
                    "ref": "{{pullRequest.BaseBranch}}",
                    "sha": "{{pullRequest.BaseSha}}",
                    "repo": {
                      "node_id": "R_base",
                      "full_name": "{{_upstream}}",
                      "html_url": "https://ghe.invalid/{{_upstream}}",
                      "fork": false,
                      "private": false,
                      "default_branch": "main",
                      "owner": { "login": "{{_upstream.Owner}}" }
                    },
                    "user": { "login": "{{_upstream.Owner}}" }
                  },
                  "html_url": "{{pullRequest.WebUri}}",
                  "created_at": "2026-01-01T00:00:00Z",
                  "updated_at": "2026-01-02T00:00:00Z"
                }
                """));
        return $"[{items}]";
    }

    private static int ReadPage(Uri uri)
    {
        const string marker = "&page=";
        int markerIndex = uri.Query.IndexOf(marker, StringComparison.Ordinal);
        if (markerIndex < 0)
        {
            return 1;
        }

        int valueStart = markerIndex + marker.Length;
        int valueEnd = uri.Query.IndexOf('&', valueStart);
        string value = valueEnd < 0
            ? uri.Query[valueStart..]
            : uri.Query[valueStart..valueEnd];
        return int.Parse(value, System.Globalization.CultureInfo.InvariantCulture);
    }

    private static string BranchJson()
        => $$"""
        {
          "name": "main",
          "commit": { "sha": "{{HeadSha}}" },
          "protected": false
        }
        """;

    private static string ComparisonJson()
        => $$"""
        {
          "status": "ahead",
          "ahead_by": 1,
          "behind_by": 0,
          "total_commits": 1,
          "merge_base_commit": { "sha": "{{MergeBaseSha}}" },
          "commits": []
        }
        """;

    private static string ContentJson(WorkflowFileChange change)
        => $$"""
        {
          "name": "Example.App.yaml",
          "path": "{{change.RepositoryPath}}",
          "sha": "{{WorkflowFileChange.Hash(change.Content.AsSpan())}}",
          "size": {{change.Content.Length}},
          "encoding": "base64",
          "content": "{{Convert.ToBase64String(change.Content.AsSpan())}}"
        }
        """;

    private sealed record ObservedRequest(
        HttpMethod Method,
        Uri Uri,
        string? AuthorizationScheme,
        bool HasAuthorizationParameter);
}
