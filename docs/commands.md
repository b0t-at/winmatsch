# Command reference

This reference matches the `--help` output of the built executable. When in
doubt, `winmatsch <command> --help` is the source of truth; the CLI test
suite exercises every command's help output to keep the surface stable.

```text
winmatsch [command] [options]
```

- [Global options](#global-options)
- [Environment variables](#environment-variables)
- [Exit codes](#exit-codes)
- [Output streams and the JSON contract](#output-streams-and-the-json-contract)
- [Non-interactive and CI behavior](#non-interactive-and-ci-behavior)
- [Read-only commands](#read-only-commands): [`analyze`](#analyze), [`validate`](#validate), [`show`](#show), [`list-versions`](#list-versions)
- [Mutation commands](#mutation-commands): [`new`](#new), [`update`](#update), [`remove`](#remove), [`submit`](#submit), [`new-locale`](#new-locale), [`update-locale`](#update-locale)
- [Repository maintenance](#repository-maintenance): [`sync`](#sync), [`cleanup`](#cleanup), [`complete`](#complete), [`submissions`](#submissions), [`remove-dead-versions` (hidden)](#remove-dead-versions-hidden)
- [Local maintenance](#local-maintenance): [`token`](#token), [`config`](#config), [`cache`](#cache), [`completion`](#completion)

## Global options

Every command accepts these recursive options. Each maps to the top layer of
the configuration precedence chain
(`command > environment > user file > defaults`); an option left unset falls
through to the next layer. See the
[configuration reference](configuration.md).

| Option | Value | Description |
|---|---|---|
| `--repo` | `owner/name` | Target repository (default: `microsoft/winget-pkgs`). |
| `--format` | `text` \| `json` | Result format on stdout. JSON output never prompts. |
| `--output` | directory | Where generated manifests and reports are written. |
| `--concurrent-downloads` | count | Maximum parallel installer downloads (default: 2). |
| `--override-store` | directory | Store for approved learned overrides and their recovery journals. |
| `--dry-run` | flag | Plan mode: validate and show what would change without mutating anything. |
| `--interaction` | `auto` \| `always` \| `never` | Prompting policy (default: `auto`). |
| `--no-color` | flag | Disable ANSI color (the `NO_COLOR` environment variable is also honored). |
| `--config` | file | Path to the user configuration file (default: `~/.config/winmatsch/config.yaml`). |
| `--token` | token | GitHub token. Precedence: `--token` > `GITHUB_TOKEN` > OS keyring. Never echoed. Prefer `token add --stdin` or `GITHUB_TOKEN` over passing a secret as a process argument. |
| `--result-json` | path | Atomically write one machine-readable terminal outcome object to this file on success or controlled failure. |
| `--github-api-url` | URL | GitHub REST API base URL. For GHES, use `https://host/api/v3/`. |
| `--github-graphql-url` | URL | Optional GitHub GraphQL endpoint; safely derived from `--github-api-url` when omitted. |
| `-?`, `-h`, `--help` | flag | Show help. |
| `--version` | flag | Show the version (root command only), e.g. `0.1.0+<commit sha>`. |

### `--dry-run`

`--dry-run` is honored by every command that could change anything: mutation
commands stop after local planning and validation, `sync`/`cleanup`/`complete`
report their plan without applying it, and `cache clear`/`cache prune` list
what would be removed. Exit code 0 means the plan is valid.

## Environment variables

| Variable | Effect |
|---|---|
| `WINMATSCH_REPOSITORY` | Configuration: target repository (`owner/name`). |
| `WINMATSCH_CONCURRENT_DOWNLOADS` | Configuration: max parallel downloads (integer ≥ 1). |
| `WINMATSCH_RULES_ENABLED` | Configuration: comma-separated rule IDs forced to *apply*. |
| `WINMATSCH_RULES_DISABLED` | Configuration: comma-separated rule IDs forced to *disabled*. |
| `WINMATSCH_CACHE_ENABLED` | Configuration: `true`/`false`, enable the download cache. |
| `WINMATSCH_CACHE_DIRECTORY` | Configuration: custom cache directory. |
| `WINMATSCH_OVERRIDE_STORE_DIRECTORY` | Configuration: learned override store directory. |
| `WINMATSCH_FRESHNESS_DELAY` | Configuration: `d.hh:mm:ss` or `hh:mm:ss` minimum release age before submission. |
| `WINMATSCH_OUTPUT_FORMAT` | Configuration: `text` or `json`. |
| `WINMATSCH_OUTPUT_DIRECTORY` | Configuration: output directory. |
| `WINMATSCH_INTERACTION` | Configuration: `auto`, `always`, or `never`. |
| `WINMATSCH_GITHUB_API_URL` | GitHub REST API base URL; CLI `--github-api-url` wins. |
| `WINMATSCH_GITHUB_GRAPHQL_URL` | Explicit GraphQL endpoint; must share the REST endpoint authority. |
| `WINMATSCH_FEEDBACK_DIRECTORY` | Feedback state directory (`complete` escalations read by the `WF_UPSTREAM_VERDICT` gate). Default: `feedback` next to the config file. Point it at a persisted directory on ephemeral CI runners. |
| `DRY_RUN` | Boolean plan-mode fallback. `--dry-run` explicitly wins when present. |
| `GITHUB_TOKEN` | GitHub token; used when `--token` is not given, before the OS keyring. |
| `NO_COLOR` | Any non-empty value disables ANSI color ([no-color.org](https://no-color.org)). |
| `CI`, `GITHUB_ACTIONS`, `TF_BUILD` | Truthy values (`1`, `true`, `yes`) mark the session as CI: `auto` interaction stops prompting. |
| `XDG_CONFIG_HOME` | Overrides the base directory of the default config path. |

Empty or whitespace-only `WINMATSCH_*` values are treated as unset. A
malformed value (for example a non-numeric `WINMATSCH_CONCURRENT_DOWNLOADS`)
fails the invocation with exit code 3.

`DRY_RUN=true` (`1`, `yes`, or `on`) selects plan mode and `DRY_RUN=false`
(`0`, `no`, or `off`) selects apply mode. An explicit `--dry-run` flag wins over
the environment. Approval flags deliberately have no environment equivalents.

## GitHub endpoints and GitHub Enterprise

The CLI defaults to `https://api.github.com/`. For GitHub Enterprise Server,
pass `--github-api-url https://host/api/v3/` or set
`WINMATSCH_GITHUB_API_URL`; the CLI safely derives `/api/graphql`. An explicit
`--github-graphql-url` / `WINMATSCH_GITHUB_GRAPHQL_URL` must share the REST
endpoint's scheme, host, and port. Both endpoints must be absolute HTTP(S)
URLs without user info, query, or fragment, so a token cannot be redirected to
another authority. `--repo` still selects the repository, not the host.

## Exit codes

The exit code contract is deterministic; scripts can branch on the category
without parsing output.

| Code | Meaning |
|---|---|
| `0` | Success. In plan mode (`--dry-run`) this means the plan is valid. |
| `1` | Unexpected internal error (a bug or unclassified failure). Message on stderr. |
| `2` | Usage error: unknown command/option, malformed option value. |
| `3` | Configuration error: malformed `WINMATSCH_*` variable, unreadable or invalid config file, contradictory settings. |
| `4` | Missing input: required input was not provided and prompting is unavailable (non-interactive session, `--interaction never`, or JSON output). |
| `5` | Operation failed for a domain reason: validation failed, resource not found, remote rejection. |
| `130` | Cancelled (Ctrl+C), following the POSIX 128+SIGINT convention. |

## Output streams and the JSON contract

The stream contract is stable and scripts may rely on it:

- **stdout** carries the result only: human-readable text in text mode, or
  exactly one JSON document in JSON mode. Nothing else is ever written there.
- **stderr** carries diagnostics, warnings, progress, prompts, and error
  messages as plain text in both formats.

`--result-json <path>` is independent of `--format`: it does not change either
stream or the process exit code. On every successful or controlled failing
invocation, the CLI creates parent directories and atomically replaces the
target with exactly one UTF-8 JSON object:

```json
{
  "command": "update",
  "success": true,
  "exitCode": 0,
  "packageIdentifier": "Publisher.Package",
  "packageVersion": "1.2.3",
  "manifestPath": "/absolute/output/manifests/p/Publisher/Package/1.2.3",
  "pullRequest": {
    "url": "https://github.com/microsoft/winget-pkgs/pull/12345",
    "number": 12345
  },
  "error": null
}
```

`command` is the selected command path (for example `update` or `config path`),
or `null` when parsing did not select one. Package fields and `manifestPath` are
populated when a mutation produced a local plan; other commands and failures
before planning use `null`.
`manifestPath` is absolute. `pullRequest` is non-null only when this invocation
actually created a pull request and both its URL and number were verified.
`error` is non-null exactly when `success` is false:

```json
{
  "code": "MAP_REMOVED",
  "message": "Previous installer assets have no compatible release assets."
}
```

Messages pass the same bounded secret and URL redaction used by console and
normal JSON output. Tokens, authorization values, credentials, URL user-info,
and URL query values are never intentionally persisted. If the outcome file
cannot be written, the original exit code is preserved and a redacted warning
is written to stderr.

### Result-file error codes

`error.code` is a stable SCREAMING_SNAKE_CASE identifier. The most specific
existing domain identifier wins, in this order:

1. the first remote diagnostic (`GH…`, `VLD…`, or another stable diagnostic);
2. the first unresolved workflow question, including mapping identifiers such
   as `MAP_REMOVED`, `MAP_AMBIGUOUS`, and `MAP_STRUCTURAL_REWRITE`;
3. the first blocking validation finding, including `VLD…`, `WF_INVALID`,
   `WF_…`, and `RULE_…` identifiers;
4. one of the fixed fallback identifiers below.

The reused diagnostic/question/finding identifiers are the same wire values
already emitted by mutation JSON; `--result-json` does not rename them.
The complete fixed fallback set is:

| Code | Meaning |
|---|---|
| `UNEXPECTED_ERROR` | Exit 1; unclassified internal failure. |
| `USAGE_ERROR` | Exit 2; parse or command-usage failure. |
| `CONFIGURATION_ERROR` | Exit 3; invalid environment, file, or effective configuration. |
| `KEYRING_FAILURE` | Exit 5; the OS credential store failed. |
| `MISSING_INPUT` | Exit 4; required input was unavailable and there was no more specific question code. |
| `QUESTIONS_REQUIRED` | Exit 4; questions remained but carried no more specific code. |
| `WF_REVIEW_REQUIRED` | Human-correction review approval is required. |
| `VALIDATION_FAILED` | Local validation failed without a specific finding code. |
| `WF_NO_CHANGES` | A mutation requiring a change produced none. |
| `WF_NOT_FOUND` | The requested local package/version was not found. |
| `WF_CONFLICT` | Local state conflicted with the requested mutation. |
| `WF_INVALID` | The local mutation request or plan was invalid. |
| `WF_APPLY_FAILED` | Applying a validated local plan failed. |
| `WF_STALE_PLAN` | The approved local plan changed before apply. |
| `GH_INVALID_PLAN` | The remote submission plan was invalid. |
| `GH_CONSENT_REQUIRED` | Remote account/repository mutation requires consent. |
| `GH_DUPLICATE_PULL_REQUEST` | An equivalent pull request already exists. |
| `GH_DUPLICATE_INSTALLER_HASH` | Installer hash policy rejected a duplicate. |
| `GH_CONFLICT` | Verified GitHub state changed or conflicted. |
| `GH_CANCELLED` | A remote operation was cancelled without process cancellation. |
| `GH_VALIDATION_FAILED` | Remote pre- or post-mutation validation failed. |
| `GH_REMOTE_FAILURE` | GitHub rejected or failed a remote operation. |
| `GH_HUMAN_ESCALATION_REQUIRED` | Remote state is uncertain and needs reconciliation. |
| `GH_NO_ACTION` | The remote workflow had no valid action to apply. |
| `OPERATION_FAILED` | Exit 5; domain failure without a more specific code. |
| `CANCELLED` | Exit 130; process cancellation. |

JSON documents are compact (not indented), UTF-8 with non-ASCII preserved,
byte-stable for identical inputs, and terminated by a single trailing newline.
The envelope carries **no `schemaVersion` (or any other version) key**, by
design: the shape below is the contract for the whole 0.x series, and any
breaking change to it is a breaking release, so consumers pin on the tool
version from `winmatsch --version` rather than on an in-document field. Fields
may be *added* in minor releases; consumers must ignore unknown fields. Do not
confuse this with the WinGet *manifest* schema version (`ManifestVersion`,
currently `1.12.0`), which is a property of generated manifests, not of the
JSON output.

Mutation commands (`new`, `update`, `remove`, `submit`, `new-locale`,
`update-locale`) emit this envelope:

```jsonc
{
  "operation": "update",              // kebab-case operation name
  "packageIdentifier": "…",
  "packageVersion": "…",
  "result": "…",                      // kebab-case result state
  "applied": false,                   // true only when something was mutated
  "warning": "…",                     // present only when there is a warning
  "outputDirectory": "…",
  "requiresReview": false,            // true => human-correction review needed
  "changes":   [ { "kind": "…", "path": "…" } ],
  "questions": [ { "code": "…", "prompt": "…", "path": null, "options": [] } ],
  "rules": {
    "executions": [ { "id": "WM0001", "mode": "apply", "source": "default" } ],
    "changes":    [ { "id": "…", "path": "…", "field": "…", "before": "…", "after": "…" } ],
    "reviews":    [ { "path": "…", "field": "…", "human": "…", "generated": "…" } ]
  },
  "validation": [ { "code": "…", "severity": "error", "message": "…", "path": null } ],
  "preview":    [ { "path": "…", "content": "…" } ],   // secrets redacted
  "remote": {                          // null unless --submit
    "result": "…",
    "applied": true,
    "operations": [ { "kind": "…", "target": "…", "description": "…" } ],
    "state": {
      "fork": "…", "branch": "…", "commitSha": "…",
      "pullRequestNumber": 123, "pullRequestUrl": "…",
      "forkCreated": true, "branchCreated": true, "commitCreated": true,
      "pullRequestCreated": true,
      "outcomeUncertain": false        // true => partial remote state, see below
    },
    "diagnostics": [ { "code": "…", "message": "…", "path": "…" } ]
  }
}
```

Free-form values in the document (messages, previews, before/after values)
pass a secret-scrubbing sanitizer that replaces recognizable secrets — GitHub
token shapes, authorization header values, password- and API-key-style
assignments, URL user-info and query strings — with `[REDACTED]`. This is
defense in depth; do not put secrets into URLs or manifest fields.

### Approvals, review-required, and partial remote states

- **Approvals.** Destructive or account-shaping actions (fork creation,
  branch push, PR creation, structural rewrites) require approval. In an
  interactive terminal you are prompted; otherwise pass the specific approval
  flag (`--yes`, `--approve-reviews`, `--allow-structural-rewrite`,
  `--allow-stable-url-change`, `--allow-shared-content`). Confirmation never
  defaults to yes.
  `--allow-structural-rewrite` and `--allow-stable-url-change` compare against
  the previously merged version, so they are available on `update` only.
- **Review required.** When the tool detects that a human edited a previously
  merged manifest in a way a new run would revert, it sets
  `requiresReview: true` and lists the conflicts under `rules.reviews`
  instead of silently overwriting the human's work.
  `--yes` does *not* approve reviews. A session that cannot prompt
  (`--interaction never`, CI, or `--format json`) first emits the full plan,
  including `requiresReview: true` and the fingerprint-bound
  `rules.reviews`, then exits 4. Inspect that output and rerun with
  `--approve-reviews` to approve only the listed reviews. An interactive or
  explicit approval is remembered: apply mode records it as a learned pack in the
  [override store](configuration.md#keys), so later versions of the package
  reapply the human value instead of asking again. See
  [learned corrections](rules.md#learned-corrections-approved-once-reapplied-later).
- **Partial remote state.** Remote submission is a sequence (fork → branch →
  commit → pull request). If it is interrupted, the `remote.state` object
  reports exactly which steps completed and `outcomeUncertain: true` when the
  tool could not verify the final state. WinMatsch retains the submission
  journal and **does not automatically retry** that uncertain mutation.
  Verified branch/commit/PR boundaries can resume; uncertain boundaries require
  human reconciliation.

## Non-interactive and CI behavior

With `--interaction auto` (the default), prompting is disabled whenever a CI
environment is detected (`CI`, `GITHUB_ACTIONS`, or `TF_BUILD` set to
`1`/`true`/`yes`) or stdin/stderr is redirected; `--interaction never` and
`--format json` disable prompting unconditionally. In a session that cannot
prompt:

- missing required input fails with exit code 4 instead of hanging;
- confirmations must be given explicitly with `--yes` — they never default
  to yes;
- prompts would render on stderr anyway, so stdout stays parseable.

See [interaction modes](configuration.md#interaction-modes) for the full
decision rules.

## Read-only commands

These commands never write to any repository. `analyze` and `validate` may
download installers into the local cache.

`show` and `list-versions` read public repositories anonymously when no token
is available, and retry anonymously if an optional stale token is rejected.
Private repositories require `--token`, `GITHUB_TOKEN`, or a keyring entry.
`analyze` and `validate` need no token.

### analyze

```text
winmatsch analyze <source> [options]
```

Analyze an installer without generating or changing manifests. `<source>` is
a local installer path or HTTPS URL. Reports the detected format, extracted
metadata (product name/version/publisher, architecture, product codes,
elevation, …) and the evidence each value came from. See the
[analyzer guide](analyzers.md).

### validate

```text
winmatsch validate <paths>... [options]
```

Validate a local multi-file manifest set (a manifest directory, or one or
more YAML manifest files) without changing files or repositories.

| Option | Description |
|---|---|
| `--offline` | Skip optional live metadata checks; mandatory origin/hash validation remains blocking. |
| `--warnings-as-errors` | Treat validation warnings as blocking findings. |

Exit code 5 when validation fails.

### show

```text
winmatsch show <package> <version> [options]
```

Read one exact package version from the configured repository. Package
identifier and version must match repository casing exactly.

| Option | Description |
|---|---|
| `--raw` | Display repository bytes instead of normalized readable YAML. |

### list-versions

```text
winmatsch list-versions <package> [options]
```

List versions of one package from the configured repository.

| Option | Description |
|---|---|
| `--skip <count>` | Number of newest versions to skip (default: 0). |
| `--limit <count>` | Maximum versions to return (default: 100). |

## Mutation commands

All mutation commands share a lifecycle: **discover → download → analyze →
generate → rules → validate → (optionally) submit**. Without `--submit` they
stop after writing validated manifests to the output directory. With
`--dry-run` they stop after planning and validation, writing nothing except
cache entries.

### Shared mutation options

| Option | Description |
|---|---|
| `--submit` | Submit the validated local plan through the GitHub lifecycle workflow (fork → branch → commit → PR). |
| `--open-pr` | Open the created pull request in the default browser. |
| `--resolves <ref>` | Issue reference included in the pull request body. |
| `--created-with <name>` | Tool name written to generated manifest headers. |
| `--created-with-url <url>` | Tool HTTP(S) URL written with generated manifest provenance. |
| `--skip-pr-check` | Skip only the early duplicate pull-request check. |
| `--ignore-upstream-verdict` | Plan although the feedback store holds a blocking winget-pkgs verdict for the package; see `WF_UPSTREAM_VERDICT` below. |
| `--prtitle <title>` | Custom pull-request title. |
| `--yes` | Explicitly approve destructive actions, fork creation, and submission. |
| `--edit` | Edit an isolated temporary manifest copy and rerun full preflight. |
| `--warnings-as-errors` | Treat validation warnings as blocking. |
| `--default-rule-mode <mode>` | Default rule mode: `apply`, `log-only`, or `disabled`. |
| `--rule-mode <RULE_ID=mode>` | Per-rule override, repeatable. Highest-precedence rule setting. |
| `--explain-rules` | Include deterministic rule trace output. |
| `--override-pack <file>` | Path to a package override-pack YAML file. See [rules guide](rules.md). |

`--submit` persists a recovery journal outside the repository after the exact
local commit is verified. A later identical command resumes that journal even
when local planning now reports `NoChanges`; it never reconstructs a submission
from unchecked journal paths or bytes.

`new` and `update` additionally accept installer selection options:

| Option | Description |
|---|---|
| `--version <version>` | Target package version. |
| `--release <tag>` | Release tag or name to discover. |
| `--urls <urls>` | Installer HTTP(S) URLs. |
| `--release-url <urls>` | Release metadata HTTP(S) URLs. |
| `--url <spec>` | Installer override in `url`, `url\|arch`, `url\|arch\|scope`, or `url\|arch\|scope\|displayVersion` form. Supplied components must be non-empty valid enum values. Repeat the option with the same URL for a file that serves several architectures or scopes; see [Same installer for several architectures](troubleshooting.md#same-installer-for-several-architectures). |
| `--allow-shared-content` | Approve distinct installer URLs resolving to identical bytes. |

`update` additionally accepts:

| Option | Description |
|---|---|
| `--allow-structural-rewrite` | Approve an installer architecture/type/scope layout rewrite. |
| `--allow-stable-url-change` | Approve changed bytes behind a stable installer URL. |

`new`, `new-locale`, and `update-locale` additionally accept locale metadata
options: `--locale`, `--publisher`, `--publisher-url`,
`--publisher-support-url`, `--privacy-url`, `--author`, `--package-name`,
`--package-url`, `--license`, `--license-url`, `--copyright`,
`--copyright-url`, `--short-description`, `--description`, `--tags`,
`--release-notes`, `--release-notes-url`.

### new

```text
winmatsch new [<package>] [options]
```

Create and validate a new package version. Prompts for missing inputs in
interactive sessions; in non-interactive sessions missing input fails with
exit code 4.

### update

```text
winmatsch update [<package> [<previousVersion>]] [options]
```

Update an existing exact package version. Carries hand-maintained fields
forward from the previous version (rule `WM0007`) and templates
version-bearing ARP fields (`ARP-1`).

`previousVersion` selects the exact manifest used as the update template. If it
is omitted, winmatsch uses the highest package version under `--output`, or the
highest version from the configured repository's default branch when no local
version exists. The repository defaults to `microsoft/winget-pkgs`. Supplying
the source explicitly is useful when intentionally basing an update on an older
version; the resolved source remains pinned between plan and apply.

Remote source manifests are read-only and are not copied into `--output`; only
the target version is written. Repository reads use `--token`, `GITHUB_TOKEN`,
or the keyring when available, and otherwise fall back to anonymous public
access. Remote submission always requires a token.

| Extra option | Description |
|---|---|
| `--replace <version>` | Replace a local previous version, optionally naming its exact version. |

### remove

```text
winmatsch remove [<package> [<version>]] [options]
```

Remove one exact package version. Destructive: requires approval (`--yes` in
non-interactive sessions).

### submit

```text
winmatsch submit [<path>] [options]
```

Validate and optionally submit existing raw manifests (a manifest file or
directory you already have on disk).

| Extra option | Description |
|---|---|
| `--normalize` | Explicitly normalize the raw manifest set before submission. |

### new-locale

```text
winmatsch new-locale [<package> [<version> [<locale>]]] [options]
```

Create one exact locale manifest (`<locale>` uses exact BCP-47 casing, e.g.
`de-DE`).

### update-locale

```text
winmatsch update-locale [<package> [<version> [<locale>]]] [options]
```

Update one exact locale manifest.

## Repository maintenance

These commands operate on your fork and your tool-created pull requests.

### sync

```text
winmatsch sync [options]
```

Synchronize the fork's default branch with the upstream repository. Plans
first; applying requires confirmation and never force-updates user commits.

| Option | Description |
|---|---|
| `--fork <owner/name>` | Fork repository (default: `<authenticated user>/<upstream name>`). |
| `--yes` | Confirm mutating actions without prompting. Required in non-interactive and JSON sessions. |

### cleanup

```text
winmatsch cleanup [options]
```

Inspect stale tool-created branches whose pull requests are closed. GitHub
offers no atomic expected-SHA branch delete, so candidates are rendered for
manual escalation; unknown or user branches are never touched.

| Option | Description |
|---|---|
| `--fork <owner/name>` | Fork repository (default: `<authenticated user>/<upstream name>`). |
| `--branch-prefix <prefix>` | Tool branch prefix considered for cleanup (default: `winmatsch/`). Branches outside this prefix are never candidates. |
| `--yes` | Confirm mutating actions without prompting. |

### complete

```text
winmatsch complete [options]
```

Inspect the lifecycle of open tool-created pull requests and report the
recommended action for each.

| Option | Description |
|---|---|
| `--fork <owner/name>` | Fork repository (default: `<authenticated user>/<upstream name>`). |
| `--apply-safe` | After inspection, apply only known-safe responses (fixed keep-alive comments for transient infrastructure failures). Requires confirmation; never posts arbitrary comments and never repairs manifests. |
| `--schedule-pending` | Persist the classified retry schedule and escalations without any remote write. Requires confirmation (`--yes` in non-interactive sessions). |
| `--branch-prefix <prefix>` | Also classify open pull requests your own automation opened from the fork on this head-branch prefix (for example `winget-autosubmit/`). May be repeated; must end in `/`. They carry no winmatsch body marker, so the package is taken from the conventional title (`Update version: <Id> version <Version>`, `New version: …`, `New package: …`); pull requests with another title stay unowned. Repairs, supersession and `--apply-safe` keep-alive comments remain limited to pull requests winmatsch opened. |
| `--yes` | Confirm mutating actions without prompting. |

Feedback is classified from the labels the `winget-pkgs` validator actually
applies (comment signatures from `wingetvalidator-prod`, `wingetbot` and the
policy service are the fallback):

| Upstream labels | Classification | Recommended action |
|---|---|---|
| `Error-Hash-Mismatch`, `Validation-Hash-Verification-Failed` | hash mismatch | allowlisted approved repair |
| `Possible-Duplicate`, `Resolution-Duplicate` | duplicate entry | allowlisted approved repair |
| `Validation-Defender-Error`, `Binary-Validation-Error` | scanner blocked | escalate (`GH3211`); resubmitting the same binaries fails again |
| `Validation-Certificate-Root` | untrusted certificate | escalate (`GH3211`) |
| `URL-Validation-Error` and its 404/HTTP/forbidden variants | URL validation error | escalate (`GH3211`); drop the URLs the validator named |
| `Error-Installer-Availability` | installer unavailable | escalate (`GH3211`) |
| `Validation-Unattended-Failed`, `Validation-Installation-Error`, `Validation-Shell-Execute`, `Blocking-Issue`, `DriverInstall` | installation failure | escalate (`GH3211`) |
| `Internal-Error*`, `Retry-1`, `Validation-Retry` | transient internal error | rerun checks |
| `Validation-Executable-Error`, `Validation-No-Executables` (with `Azure-Pipeline-Passed`) | awaiting manual validation | wait; do not supersede for a patch release |
| `Azure-Pipeline-Passed`, `Validation-Completed`, `Moderator-Approved`, `Publish-Pipeline-Succeeded` (and none of the above, and no `Needs-Author-Feedback`, `Changes-Requested` or `No-Recent-Activity`) | none | wait for moderators |

A blocking verdict outranks the manual-validation marker when both are present.
Escalations are persisted as `Escalated` work items together with the package
identity from the pull-request body (or, for `--branch-prefix` pull requests,
from the title), for URL failures the URLs the validator named, and for
installation failures the installer type, scope and switches of the rejected
manifest, read from the pull-request head. The wait state is only reported.
Unrecognized feedback is only recorded once it reaches the stale window, and a
later blocking verdict replaces an earlier non-blocking terminal item of the
same pull request, so the routine policy-service comments every pull request
receives cannot freeze it before the validator answers.

`new` and `update` consult those escalations before planning. A plan that
repeats the rejected version (or an equivalent spelling), still carries a URL
the validator rejected, keeps the installer type, scope and switches of a
version that failed installation testing (the traits recorded from the rejected
pull request, or the rejected manifest when no traits were recorded), or follows an
untrusted-certificate verdict fails validation with `WF_UPSTREAM_VERDICT`.
Scanner and installer-availability verdicts only block the rejected version
itself. `--ignore-upstream-verdict` bypasses the gate once the cause is fixed.

`--submit` additionally looks for manifests under other identifiers that
already carry an installer hash, so a package that moved to another identifier
trips `GH1011` locally instead of a `Possible-Duplicate` closure upstream. Two
sources are combined: GitHub code search — first probed with a hash already
published for the package, because code search does not index every repository
(`microsoft/winget-pkgs` is not indexed; a blind index is skipped instead of
read as "no duplicate") — and pull requests whose title names another
identifier with the same final segment and the same version, whose manifest at
the pinned upstream commit is read and compared. When a source is unavailable
the submission proceeds and records audit entry `GH1017`. Duplicate
pull-request discovery treats a title or manifest path whose version is an
equivalent spelling of the planned version as the same submission.

### submissions

```text
winmatsch submissions
```

List pending local-to-GitHub submission journals, including CAS revision,
package/version, lifecycle state, PR number when known, and whether the last
remote outcome is uncertain. This command is read-only and never exposes
tokens, credential-bearing URLs, or raw installer URLs.

Pipeline feedback is durable: every pull request whose feedback is
*actionable* is persisted as a work item under the per-user feedback state
directory, keyed by repository and pull-request number, so retry schedules and
terminal outcomes survive across runs. Feedback that needs no action is only
reported, never stored. A work item that has already reached `Completed` or
`Escalated` is never replaced; otherwise a newer observation replaces it, and
an incoming terminal outcome takes precedence regardless of its timestamp. Only
items in `AwaitingApprovedRepair` or `RetryScheduled` whose retry time has
elapsed are handed back as pending work. Applying a response still requires
`--apply-safe` and confirmation: classification is remembered, but no repair is
ever posted on its own.

### remove-dead-versions (hidden)

```text
winmatsch remove-dead-versions <package> <versions>... [--yes]
```

Hidden command (not listed in `--help`, and `remove-dead-versions --help`
prints nothing). Plans the removal of package versions whose installers are
no longer downloadable. It inspects each version, reports removability and
diagnostics, and escalates to a human when the state is uncertain — it does
**not** submit pull requests itself. Hidden because the workflow is
deliberately incomplete and its dead-installer probes are expensive.

## Local maintenance

### token

Manage the GitHub token in the OS keyring. See the
[security guide](security.md) for storage adapters per platform.

| Subcommand | Description |
|---|---|
| `token add [--stdin]` | Validate a token and store it in the OS keyring. `--stdin` reads the first line of standard input (recommended; keeps the secret out of the argument list and shell history). Alternatively supply the global `--token`. |
| `token remove` | Remove the stored token. Succeeds even when no token is stored. |
| `token status` | Show whether a token is stored. The token value is never shown. |

### config

Inspect and edit the user configuration file. See the
[configuration reference](configuration.md) for keys and semantics.

| Subcommand | Description |
|---|---|
| `config show` | Show the effective configuration and where each value comes from (`command > environment > user file > default`). Tokens are never configuration. |
| `config set <key> <value>` | Set one key in the user configuration file (atomic write). Value is validated with the same rules the CLI applies at startup. |
| `config unset <key>` | Remove one key. Succeeds when the key is absent. |
| `config path` | Print the user configuration file path in effect for this invocation. |

Valid keys: `repository`, `concurrentDownloads`, `rules.enabled`,
`rules.disabled`, `cache.enabled`, `cache.directory`, `freshnessDelay`,
`overrideStore`, `output.format`, `output.directory`, `interaction`.

### cache

Inspect and maintain the persistent download cache. See
[configuration](configuration.md#cache) for locations and limits.

| Subcommand | Description |
|---|---|
| `cache list` | List all entries with integrity state, size, and lifetime information. |
| `cache inspect <url>` | Details of the entry for one exact installer URL. |
| `cache clear [<url>] [--yes]` | Remove one entry, or the whole cache. Destructive; supports `--dry-run`. |
| `cache prune [--yes]` | Remove stale and corrupt entries, keeping fresh ones. Destructive; supports `--dry-run`. |

### completion

```text
winmatsch completion <bash|fish|powershell|zsh>
```

Write a static shell completion script to standard output, e.g.:

```bash
winmatsch completion bash > /etc/bash_completion.d/winmatsch
winmatsch completion zsh  > "${fpath[1]}/_winmatsch"
```
