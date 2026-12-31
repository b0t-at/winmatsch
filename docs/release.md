# Release guide

Releases are automated with
[Release Please](https://github.com/googleapis/release-please). Merging the
release pull request is the only manual step.

## Version and tag policy

- The project follows semantic versioning and is currently **pre-1.0**.
- Current version: `0.9.4` <!-- x-release-please-version -->
- Tags have the form `v<major>.<minor>.<patch>` (optionally `-<prerelease>`),
  e.g. `v0.2.0`. The release workflow rejects malformed tags.
- The version bump follows the commit titles on `main`. While the project is
  0.x, `feat` and breaking changes raise the minor version. `fix`, `perf`, and
  `revert` raise the patch version. Other types do not start a release. See
  [CONTRIBUTING.md](../CONTRIBUTING.md#pull-requests).
- Release Please updates `VersionPrefix` in `Directory.Build.props`, the
  version above, `.release-please-manifest.json`, and `CHANGELOG.md`. Do not
  edit these by hand, and keep the `x-release-please` comments: they mark the
  lines to update.
- The tag version is stamped into the executable (`-p:Version`), so
  `winmatsch --version` of a release artifact prints the tag version plus
  the commit SHA. Other builds print the `VersionPrefix` plus SHA.
- Do not push `v*` tags by hand. A pushed tag does not start a release.

## How a release runs

1. **Release pull request.** On each push to `main`,
   `.github/workflows/release-please.yml` opens or updates a pull request
   named `chore(main): release <version>` if there is something to release.
2. **Tag and draft.** Merging that pull request makes the same workflow create
   the tag and a **draft** GitHub release with the changelog entry as notes.
3. **Build and publish.** It then calls `.github/workflows/release.yml` with
   the tag. If every step passes, the release is published automatically.
4. **Download site.** The release workflow starts **Publish download site**
   for the tag.

GitHub does not start workflows for tags and releases created with the built-in
`GITHUB_TOKEN`. That is why steps 3 and 4 are started directly.

## What the release workflow does (`.github/workflows/release.yml`)

Every job checks out the tag.

1. **Validate:** checks the tag format, requires exactly one draft release for
   the tag, refuses a tag that is already published, and fails hard if the CLI
   project is missing.
2. **Gate** (once, on Linux): restores, checks the third-party notices, builds
   Release, and runs the complete hermetic test suite including the E2E
   project.
3. **Publish** (six jobs): for each RID — `win-x64`, `win-arm64`,
   `linux-x64`, `linux-arm64`, `osx-x64`, `osx-arm64` — publishes a
   self-contained, trimmed, single-file executable with its managed
   assemblies compressed, trim-analysis warnings treated as errors, and the
   tag version stamped in. Verifies the executable, `LICENSE`, and
   `THIRD-PARTY-NOTICES.txt` are present, rejects binaries above the 20 MiB
   size budget, and smokes the binary on hosts whose architecture matches
   (`--version` must equal the tag version exactly, ignoring the `+<sha>`
   suffix; `--help`, `analyze --help`, `completion bash`, `config path`),
   then copies the raw executable to a deterministic release name
   `winmatsch-<tag>-<rid>` (`.exe` on Windows) — no zip/tar.gz wrapping.
4. **Release** (once): downloads all six binaries, **fails if any expected
   binary is missing**, adds the shared `LICENSE` and
   `THIRD-PARTY-NOTICES.txt` (published once, not per-platform, since they
   are identical across RIDs), generates and verifies `SHA256SUMS.txt`, and
   uploads everything to the draft. It then checks that the draft has exactly
   these files and publishes it. Tags with a `-<prerelease>` suffix are
   published as pre-releases. The release notes are not changed.
5. **Download site:** starts the workflow below for the tag.

## Azure publication and synchronization workflow (`.github/workflows/publish-azure-release.yml`)

The release workflow starts the separate **Publish download site** workflow
after it publishes a release. Publishing a draft by hand in the GitHub UI
triggers it too. Each release starts it once, and running it again for the same
tag is safe. It downloads and verifies the exact final asset set, publishes the
immutable version directory, then synchronizes the public catalog and stable
download aliases with GitHub Releases. GitHub's published release list is the
source of truth, and GitHub's `releases/latest` result selects `/latest`.

Deleting a GitHub release triggers the same synchronization without running
the publication steps. Any live Azure `v<version>/` tree that no longer has a
published GitHub release is copied to `archive/v<version>/` at the Azure
Archive access tier, verified, removed from the live namespace and catalog,
and purged from Front Door. There is no separate removal workflow or approval
gate: GitHub's permission to delete the release is the authorization boundary.

The workflow uses the `Release` GitHub environment and exchanges GitHub's OIDC
token for a short-lived Azure token. No storage key, SAS, or client secret is
stored in GitHub. **Actions > Publish download site > Run workflow** can
backfill or retry an already-published tag, or run with an empty tag to perform
repair and synchronization across all published releases. The publication job
rejects drafts and applies the same validation, immutability, and
synchronization checks. The publisher
implementation is always checked out from the default branch, so older
releases can be backfilled even when their tags predate the download-site
scripts.

### Azure release layout and catalog contract

The container layout is intentionally append-oriented and CDN-friendly:

```text
/
├── index.html
├── 404.html
├── versions.json
├── latest/
│  ├── index.html
│  ├── latest.json
│  ├── version.txt
│  ├── SHA256SUMS.txt
│  └── winmatsch-<rid>[.exe]
└── v0.8.0/
   ├── index.html
   ├── SHA256SUMS.txt
   ├── LICENSE
   ├── THIRD-PARTY-NOTICES.txt
   └── winmatsch-v0.8.0-<rid>[.exe]
```

- `v<version>/` is the stable, version-qualified download namespace.
  Versioned release files use a one-year immutable cache policy; the
  client-side `index.html` shell remains short-lived. Front Door also serves
  `/<version>/` as a human-page alias without creating a second storage tree;
  downloads remain canonical under `/v<version>/`.
- `versions.json` is the enumeration endpoint and the browser's source of
  truth. It is sorted by semantic-version precedence and includes each
  artifact's RID, platform, architecture, byte size, URL, and SHA-256.
- `latest/` mirrors the release selected by GitHub's native latest-release
  endpoint under unversioned names. Backfilling an older release or publishing
  a prerelease does not independently choose a different latest version.
- The mutable site and catalog files use a short revalidation cache policy.
  Updating `versions.json` is protected by its Azure Blob ETag so concurrent or
  stale writers fail instead of losing an entry.

Re-running publication is idempotent only when every existing versioned release
file and catalog entry are unchanged. Versioned release blobs are never
overwritten; a changed file at an already-published path fails the run. The
HTML shell can be refreshed independently. The complete URL and manifest
contract is documented in [download-site.md](download-site.md).

## Release checklist

1. **Green main.** CI must be green on the latest commit on `main`.
2. **Start CI on the release pull request.** GitHub holds back workflows on
   pull requests created with `GITHUB_TOKEN`. Select **Approve workflows to
   run** in the merge box. This is needed again after each update.
3. **Review the release pull request.** Check the version and the changelog
   entry. To change an entry, edit the description of the merged pull request
   it came from and add:

   ```text
   BEGIN_COMMIT_OVERRIDE
   fix: the text you want
   END_COMMIT_OVERRIDE
   ```

   The next push to `main`, or a manual run of **Release Please** with an empty
   tag, updates the release pull request.
4. **Docs sanity.** `README.md` and `docs/` must not promise anything the
   build does not do; re-check the command reference against `--help`.
5. **Optional live E2E.** Opt-in live verification against the dedicated
   test repository only (`WINMATSCH_E2E_TEST_REPOSITORY` /
   `WINMATSCH_E2E_LIVE_MUTATION=1` with the hard-allowlisted
   `b0t-at/winmatsch-e2e`); never against `microsoft/winget-pkgs`.
6. **Merge the release pull request.** There is no further approval: if all
   checks pass, the release goes public.
7. **Watch the runs.** **Release Please** and then **Publish download site**
   must succeed.
8. **Verify the release.** Download at least one binary, check
   `SHA256SUMS.txt`, run `winmatsch --version`, `--help`, and
   `winmatsch analyze` against a local file.
9. **Self-submission (post-1.0 goal).** Once the project is stable enough
   to publish to WinGet, use winmatsch itself:
   `winmatsch new <Publisher>.winmatsch --version <version> --urls <release binary URL> --submit`.

To choose a version yourself, for example `1.0.0`, merge a commit with the line
`Release-As: 1.0.0` at the end of its message.

## Retry, rollback, and recovery

- **A release run failed.** Nothing is public yet: the draft and the tag stay.
  If the cause was temporary, re-run the failed jobs within one day, or run
  **Actions > Release Please > Run workflow** with the tag. The retry builds
  everything again and replaces assets from the earlier attempt. It refuses a
  release that is already published.
- **The tagged code is broken.** A retry builds the same tag, so it cannot
  help. Merge a fix and release the next version. Delete the draft, but keep
  the tag: Release Please needs it to find the last release.
- **Release Please created the draft but then failed.** Retry with the tag as
  above. If the merged release pull request still has the label
  `autorelease: pending`, change it to `autorelease: tagged`; otherwise the
  next push creates a second draft for the same tag.
- **The release is public but the download site is not updated.** Run
  **Actions > Publish download site > Run workflow** with the tag.
- **A published release is bad.** Prefer shipping a fixed `v<version+1>`
  because users may already have downloaded the old artifact. To retract a
  release, delete it in GitHub but keep the tag; the synchronization run
  archives its Azure tree and removes it from the live catalog.

## v1.0 checklist (not yet shipped)

The project deliberately stays 0.x until:

- [ ] JSON output carries an explicit contract version field.
- [ ] The command surface has been stable for at least one release cycle.
- [ ] Live E2E against the test repository is part of the pre-release
      routine.
- [ ] winmatsch is itself published to WinGet via self-submission.
