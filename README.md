# <img src="assets/NSS-128x128.png" align="left" alt="Nefarius Software Solutions" /> AppVeyor Artifacts Receiver

[![Docker Image CI](https://github.com/nefarius/AppVeyorArtifactsReceiver/actions/workflows/docker-image.yml/badge.svg)](https://github.com/nefarius/AppVeyorArtifactsReceiver/actions/workflows/docker-image.yml)
![Requirements](https://img.shields.io/badge/Requires-.NET%209-blue.svg)

A webhook service that mirrors build artifacts from [AppVeyor](https://www.appveyor.com/) and [GitHub Actions](https://docs.github.com/en/actions) onto your own disk.

## About

This project hosts a small webhook server. When a CI job finishes, it POSTs artifact URLs; the receiver downloads them into a directory tree you control.

It started as an AppVeyor webhook target so builds could outlive AppVeyor's retention window. GitHub Actions is now a first-class source as well: this repository ships a composite action that lists the current run's artifacts, sends a compatible payload, and forwards a token so private `archive_download_url` values can be fetched. Both providers share the same webhook URL, path templates, latest symlink, timestamps, and PE metadata.

Use one receiver for either CI, or both at once (give each provider its own webhook GUID if you want different path layouts).

## Features

- **[Signed upload receipts](docs/receipts.md)** — Optionally report files saved by a GitHub Actions job to an HTTPS inbox. A private disk queue retries delivery across restarts. Existing direct Discord notifications remain independent.
- **Artifact mirroring** — Keep build outputs on your own infrastructure after the upstream CI expires them (AppVeyor retention, GitHub Actions artifact retention, or both).
- **Provider-aware completion** — AppVeyor webhooks have a short timeout, so the server returns `OK` immediately and downloads in the background. GitHub requests that send `X-GitHub-Token` wait until downloads finish so the short-lived token stays valid.
- **Latest symlink** — When configured, a symbolic link is created or updated at the path given by `LatestSymlinkTemplate`, pointing at the directory for the current build (derived from `TargetPathTemplate`). Use this for a stable URL to the newest artifacts. A single request can skip retargeting by setting `artifacts_receiver_skip_latest_symlink=true` (GitHub Action input `skip-latest-symlink`); artifacts and timestamp files are still written.
- **Latest timestamp file** — When `TargetPathTemplate` is set, `LAST_UPDATED_AT.txt` is written in the build directory with the ISO 8601 timestamp when each deployment completes, for APIs or scripts to consume (independent of whether `LatestSymlinkTemplate` is configured).
- **SVG badge** — `LAST_UPDATED_AT.svg` is generated alongside the timestamp file under the same rules.
- **Artifact metadata** — When `StoreMetaData` is enabled, hidden sidecar JSON is written for Windows binaries and installer packages. Every sidecar has a `type` discriminator (`pe` today, `msi` for Windows Installer packages, and further values such as `pdb` later) so a parser can tell the formats apart and ignore kinds it does not know. PE sidecars still contain `FileVersion` and `ProductVersion` (for example `.MyApp.exe.json`). MSI sidecars contain `ProductVersion`, `ProductName`, `Manufacturer`, and `ProductCode` (for example `.Setup.msi.json`). This applies to loose files, files unpacked from GitHub artifact zips, and packages found inside AppVeyor zips.
- **GitHub Actions zip extraction** — Requests that send `X-GitHub-Token` download a zip (`actions/upload-artifact`). The receiver unpacks that zip into the build directory (preserving in-archive paths, zip-slip checked), writes PE and MSI sidecars next to extracted files, and deletes the container zip. Nested zips are left as files. Set `artifacts_receiver_skip_zip_extraction=true` (GitHub Action input `skip-zip-extraction`) to keep that zip packed and scan metadata inside it instead. Missing, `false`, or malformed values keep extraction. AppVeyor uploads are not unpacked.
- **ZIP artifact metadata** — If an AppVeyor artifact is itself a ZIP (no GitHub token), or a GitHub artifact ZIP whose caller set `artifacts_receiver_skip_zip_extraction=true`, PE and MSI metadata is scanned inside the archive without extracting it: entries are scanned up to a configurable limit, oversized entries are skipped, paths are validated (including zip-slip checks), PEs without a typical extension are detected via the MZ header, and MSI packages are detected via the `.msi` extension or OLE compound-file signature. Sidecars are stored under a hidden tree rooted at `.{sanitized_zip_basename}/`, mirroring the in-archive path (each directory segment is stored as a hidden segment; each file gets a `.filename.json` sidecar in the corresponding mirrored folder).
- **Discord notifications** — Optional per-webhook Discord incoming-webhook URLs receive one embed after **each** job finishes: green on full success, red on failure or partial artifact failure. The embed includes a Job field (optional `job-label`, GitHub job/run/attempt, or AppVeyor job ids) so messages from the same batch of job runs can be told apart. When `PublicArtifactsBaseUrl` is set, the target folder is a clickable link; GitHub-hosted jobs also link branch and commit. Delivery is best-effort and does not change HTTP acceptance.

## Quick start

### Run with Docker

Published images are on Docker Hub as [`containinger/avar`](https://hub.docker.com/r/containinger/avar). The [Dockerfile](Dockerfile) exposes port **8080** by default for the base ASP.NET layer; in practice you configure the listen URL in your mounted `appsettings.Production.json` (the examples use **7089**). Map the host port to whatever port the app binds to inside the container.

The final image runs as the ASP.NET non-root user `$APP_UID`. In the current `mcr.microsoft.com/dotnet/aspnet:10.0` image that user is `app` with UID and GID **1654**. Every writable bind mount must exist on the host and be owned by that user before the container starts. The settings file stays mounted read-only.

```bash
sudo mkdir -p /path/to/data /path/to/logs
sudo chown -R 1654:1654 /path/to/data /path/to/logs

docker pull containinger/avar
docker run -d --name artifacts-receiver -p 7089:7089 \
  -v /path/to/data:/data \
  -v /path/to/logs:/app/logs \
  -v /path/to/appsettings.Production.json:/app/appsettings.Production.json:ro \
  containinger/avar
```

To build the image locally instead:

```bash
docker build -t appveyor-artifacts-receiver .
docker run -d --name artifacts-receiver -p 7089:7089 \
  -v /path/to/data:/data \
  -v /path/to/logs:/app/logs \
  -v /path/to/appsettings.Production.json:/app/appsettings.Production.json:ro \
  appveyor-artifacts-receiver
```

If a webhook fails with `UnauthorizedAccessException` on a path under `/data`, the mounted tree is not writable by the container user. Confirm the runtime identity and ownership, then give the existing tree to that user:

```bash
docker exec artifacts-receiver id
docker exec artifacts-receiver ls -ld /data /app/logs
sudo chown -R 1654:1654 /path/to/data /path/to/logs
```

`id` prints `uid=1654(app) gid=1654(app)` for the current base image. Use the printed UID and GID if a future base image changes `$APP_UID`. `chown -R` covers directories that an earlier container already created.

See [docker-compose.example.yml](docker-compose.example.yml) for a full compose example. The same ownership applies to `./data/htdocs` (mounted at `/data`) and `./data/logs` (mounted at `/app/logs`).

### Configure a webhook

1. Generate a new GUID and keep it secret. The public URL is `https://ci.example.org/webhooks/<guid>`.
2. Copy [src/appsettings.Production.example.json](src/appsettings.Production.example.json) to `appsettings.Production.json`.
3. Tune `Kestrel` and `ServiceConfig:Webhooks`: use that same GUID as the dictionary key, set `RootDirectory`, and pick `TargetPathTemplate` / `LatestSymlinkTemplate` for the CI you will send. Timestamp and badge files are written whenever `TargetPathTemplate` is set; omit `LatestSymlinkTemplate` if you do not want a `latest` link.

Once running, the service accepts POSTs with artifact URLs to download. Wire up GitHub Actions, AppVeyor, or both.

## GitHub Actions

The bundled composite action lists artifacts from the **current** workflow run, builds the payload (including the `github_*` placeholders below), and POSTs it to your receiver.

Store the webhook URL (including the secret GUID path) as `WEBHOOK_URL`. The calling job needs `actions: read`, and you must **upload artifacts before** invoking the action. When artifact URLs are GitHub `archive_download_url` values, the action sends the workflow token in **`X-GitHub-Token`**. The receiver uses it as a Bearer token for the download, **extracts the zip into the build directory** (so a glob such as `bin/*.exe` becomes `…/latest/bin/ControlApp.exe`), and **waits until processing finishes** before responding with `OK`. Set `skip-zip-extraction: true` to keep the downloaded zip packed and write version metadata inside `.{zip_basename}/` instead. Use a glob or directory `path:` on `upload-artifact` if you need that prefix; a single-file path is flattened to the zip root.

The `artifacts` array may contain **multiple** entries; each is downloaded in turn. Pin `uses:` to a tag or commit in production if you do not want to follow `master`.

Recommended path templates (rerun-safe):

```json
"TargetPathTemplate": "builds/{github_repository_owner}/{github_repository_name}/{github_ref_name}/{github_run_id}-{github_run_attempt}",
"LatestSymlinkTemplate": "builds/{github_repository_owner}/{github_repository_name}/latest"
```

For [run 33663544790](https://github.com/nefarius/DsHidMini/actions/runs/33663544790) (owner `nefarius`, `DsHidMini`, branch `master`, run id `33663544790`, attempt `2`) that resolves to `builds/nefarius/DsHidMini/master/33663544790-2`. Owner plus run id avoids collisions across same-named repositories and workflows; attempt 2 does not overwrite attempt 1. On an unmerged pull request, `{github_ref_name}` is `<pr_number>/merge` (an extra path segment). See [Path placeholders](#path-placeholders) for the full catalog.

### Example workflow

```yml
name: Build and Upload to Buildbot

on:
  push:
    tags:
      - "v*"   # Only run when pushing tags that start with 'v'

permissions:
  contents: read
  actions: read   # Required to list artifacts via the API

jobs:
  build:
    runs-on: windows-latest

    steps:
      - name: Checkout repository
        uses: actions/checkout@v4

      - name: Setup .NET 9 SDK
        uses: actions/setup-dotnet@v4
        with:
          dotnet-version: '9.0.x'

      - name: Restore dependencies
        run: dotnet restore

      - name: Publish .NET 9 Desktop App
        run: dotnet publish --configuration Release -o publish

      - name: Upload artifact
        uses: actions/upload-artifact@v4
        with:
          name: ${{ github.event.repository.name }}
          path: publish/**

      - name: Notify artifacts receiver
        uses: nefarius/AppVeyorArtifactsReceiver@master
        with:
          webhook-url: ${{ secrets.WEBHOOK_URL }}
          github-token: ${{ secrets.GITHUB_TOKEN }}
```

By default the action sends **every** non-expired artifact from the run. To send only one, set `artifact-name` to the exact `actions/upload-artifact` name:

```yml
      - name: Notify artifacts receiver
        uses: nefarius/AppVeyorArtifactsReceiver@master
        with:
          webhook-url: ${{ secrets.WEBHOOK_URL }}
          github-token: ${{ secrets.GITHUB_TOKEN }}
          artifact-name: ${{ github.event.repository.name }}
```

To store artifacts without retargeting the `latest` symlink (preview or matrix jobs, for example), set `skip-latest-symlink: true`. Timestamp and badge files are still written. The input must be `true` or `false`; omitted defaults to `false`.

```yml
      - name: Notify artifacts receiver
        uses: nefarius/AppVeyorArtifactsReceiver@master
        with:
          webhook-url: ${{ secrets.WEBHOOK_URL }}
          github-token: ${{ secrets.GITHUB_TOKEN }}
          skip-latest-symlink: true
```

To keep a GitHub artifact ZIP packed, set `skip-zip-extraction: true`. The receiver still authenticates the download, leaves `MyApp.zip` in the build directory, and writes sidecars such as `.MyApp/.MyApp.exe.json`. AppVeyor uploads are unaffected. The input must be `true` or `false`; omitted defaults to `false`.

```yml
      - name: Notify artifacts receiver
        uses: nefarius/AppVeyorArtifactsReceiver@master
        with:
          webhook-url: ${{ secrets.WEBHOOK_URL }}
          github-token: ${{ secrets.GITHUB_TOKEN }}
          skip-zip-extraction: true
```

Parallel or matrix jobs from the same workflow run each produce their own Discord message. Set `job-label` to a value that identifies that copy (GitHub does not expose matrix values automatically):

```yml
      - name: Notify artifacts receiver
        uses: nefarius/AppVeyorArtifactsReceiver@master
        with:
          webhook-url: ${{ secrets.WEBHOOK_URL }}
          github-token: ${{ secrets.GITHUB_TOKEN }}
          job-label: ${{ matrix.configuration }} / ${{ matrix.architecture }}
```

## AppVeyor

In AppVeyor, [create a deployment](https://ci.appveyor.com/environments/new) with the **Webhook** provider and point it at `https://ci.example.org/webhooks/<guid>` (the same secret GUID as in `ServiceConfig:Webhooks`).

AppVeyor sends its deployment environment variables in the payload, so the example templates use `appveyor_*` names:

```json
"TargetPathTemplate": "builds/{appveyor_project_name}/{appveyor_repo_branch}/{appveyor_build_version}",
"LatestSymlinkTemplate": "builds/{appveyor_project_name}/latest"
```

Then trigger that environment from `appveyor.yml`:

```yml
deploy:
  - provider: Environment
    name: BUILDBOT
    on:
      appveyor_repo_tag: true
```

To keep a preview or matrix job from retargeting `latest`, set `artifacts_receiver_skip_latest_symlink` to `true` in that deployment's environment variables (or in `appveyor.yml`). Artifacts and timestamp files are still written. Omit the variable, or set it to `false`, to keep the default.

```yml
environment:
  artifacts_receiver_skip_latest_symlink: true
```

## Configuration reference

Settings live under `ServiceConfig:Webhooks` in `appsettings` (see [src/appsettings.Production.example.json](src/appsettings.Production.example.json)). Each webhook is keyed by a GUID string matching the URL path `/webhooks/{Id}`.

| Property | Description |
| -------- | ----------- |
| `TargetPathTemplate` | **Required.** Subdirectory under `RootDirectory` for this build. Use `{placeholder}` tokens; values are taken from the webhook JSON `environmentVariables` object. An unknown placeholder **fails** the request. |
| `LatestSymlinkTemplate` | Optional. Set this only if you want a `latest`-style symlink: after the artifact loop finishes, the symlink at the expanded path is updated to point at the current build directory (same `{placeholder}` rules as `TargetPathTemplate`). Artifact failures are recorded and do not skip this step, so `latest` can point at an incomplete build when the job is unsuccessful. Omit it if you do not need that indirection. A single request can skip the update by setting `environmentVariables.artifacts_receiver_skip_latest_symlink` to `true` (GitHub Action input `skip-latest-symlink`); timestamp and badge files are still written. Missing, `false`, or malformed values keep this default. |
| `RootDirectory` | **Required.** Root folder on disk where build trees and metadata are stored (e.g. `/data` in Docker). |
| `StoreMetaData` | Optional; default `true`. Set `false` to skip PE and MSI metadata sidecars for loose files and ZIP contents. |
| `ZipMaxEntriesToScan` | Optional. Maximum ZIP entries examined per artifact (GitHub Actions extraction and AppVeyor metadata). Use `0` for the built-in default (**8192**). |
| `ZipMaxEntryBytes` | Optional. Maximum uncompressed size in bytes of a single ZIP entry to extract or load for parsing. Use `0` for the built-in default (**256 MiB**). |
| `ZipMaxTotalBytes` | Optional. Maximum total uncompressed size in bytes across all entries when validating a retained GitHub ZIP (`skip-zip-extraction`). Use `0` for the built-in default (**2 GiB**). |
| `DiscordWebhookUrls` | Optional. Array of Discord incoming-webhook URLs for this target. After each job the receiver POSTs one summary embed (project/repository, build, job identity, branch, abbreviated commit, artifact names and counts, target subdirectory, and error details). Every webhook event produces a message; use `job-label` (GitHub Action) or AppVeyor job ids to distinguish parallel jobs from the same run. A job is successful only when processing recorded no error-level failures (empty artifact sets, path escapes, download/copy failures, symlink/timestamp failures, and unhandled exceptions). Warning-only ZIP/PE skips stay non-fatal. Omit or use `[]` to disable. Treat each URL as a secret. |
| `PublicArtifactsBaseUrl` | Optional. Public HTTP(S) origin that maps to `RootDirectory` (for example `https://artifacts.example.com`). When set, Discord summaries link the target subdirectory under this base. Omit it to keep **only the target path** as plain text. Branch and commit links are generated independently when the job has valid GitHub repository metadata. |
| `Receipts` | Optional [signed receipt delivery](docs/receipts.md) for this GitHub target. Disabled by default. Configure `ServiceConfig:ReceiptQueueDirectory` on a private persistent volume before enabling it. |

### Path placeholders

`TargetPathTemplate` and `LatestSymlinkTemplate` expand `{placeholder}` tokens from the webhook JSON `environmentVariables` object. The receiver does not invent values: AppVeyor sends its deployment environment variables, and the bundled GitHub Action synthesizes the catalog below. An unknown placeholder **fails** processing for that request.

Token names must match `[a-z_][a-z0-9_]*` (letters, digits, underscore; must start with a letter or underscore). Matching is case-insensitive, but lookup uses the key as written in the template against the payload keys, so prefer the lowercase names in this document.

**Path safety:** After expanding `{placeholder}` tokens, the receiver resolves `TargetPathTemplate` and `LatestSymlinkTemplate` under `RootDirectory` and **rejects** rooted paths or `..` traversal that would escape that root (`Path.Combine` is not trusted alone: a rooted second argument replaces the root). Valid relative paths that stay inside the root are kept.

Placeholder values are still **not sanitized**. `github_ref_name` is not a guaranteed single segment: unmerged pull requests use `<pr_number>/merge` (for example `42/merge`). Workflow names, `github_ref`, and `github_repository` can also contain `/`. Those extra segments still create directories under `RootDirectory`. Sanitize placeholder values at the source, or use a guaranteed single-segment token (`github_run_id`, `github_run_number`, `github_sha`) before expanding templates.

#### GitHub Actions

The bundled action always sends a native `github_*` catalog **and** three AppVeyor-compatible aliases so older templates keep working. New GitHub-only templates should use the native names.

| Placeholder | Source | Notes |
| ----------- | ------ | ----- |
| `{github_repository_owner}` | `context.repo.owner` | Owner or org login |
| `{github_repository_name}` | Repository name | Single path segment; prefer this over `{github_repository}` |
| `{github_repository}` | `GITHUB_REPOSITORY` | `owner/name` — contains `/` |
| `{github_repository_id}` | `GITHUB_REPOSITORY_ID` | Numeric repository ID when available |
| `{github_ref}` | `GITHUB_REF` | e.g. `refs/heads/master` — contains `/` |
| `{github_ref_name}` | `GITHUB_REF_NAME` | Branch or tag name; unmerged PRs are `<pr_number>/merge` and contain `/` |
| `{github_head_ref}` | `GITHUB_HEAD_REF` | Source branch of a pull request; empty on `push` and other non-PR events |
| `{github_ref_type}` | `GITHUB_REF_TYPE` | `branch` or `tag` |
| `{github_sha}` | `GITHUB_SHA` | Commit SHA for the run |
| `{github_workflow}` | `GITHUB_WORKFLOW` | Workflow name (may contain spaces or `/`) |
| `{github_event_name}` | `GITHUB_EVENT_NAME` | e.g. `push`, `workflow_dispatch` |
| `{github_actor}` | `GITHUB_ACTOR` | User that triggered the run |
| `{github_run_id}` | `context.runId` | Unique **within the repository**; does not change on re-run |
| `{github_run_number}` | `context.runNumber` | Unique **within one workflow file**, not the whole repository |
| `{github_run_attempt}` | `GITHUB_RUN_ATTEMPT` | `1` on the first try; increments on *Re-run jobs* |
| `{github_job}` | `GITHUB_JOB` / `context.job` | Workflow job id (the key under `jobs:`). Shared by every matrix copy of that job |

The action also forwards `artifacts_receiver_job_label` when the `job-label` input is set. That value is intended for Discord summaries, not as a unique path segment: matrix jobs that share a `TargetPathTemplate` still write to the same folder.

Recommended GitHub templates (rerun-safe; unique across owners, repositories, and workflows):

```json
"TargetPathTemplate": "builds/{github_repository_owner}/{github_repository_name}/{github_ref_name}/{github_run_id}-{github_run_attempt}",
"LatestSymlinkTemplate": "builds/{github_repository_owner}/{github_repository_name}/latest"
```

`{github_run_id}` is unique within a repository (not globally across GitHub) and does not change on re-run. `{github_run_number}` is unique only within one workflow file; do not use it alone if multiple workflows or same-named repositories share a `RootDirectory`.

**Compatibility aliases** (not unique per GitHub run):

| Placeholder | Source |
| ----------- | ------ |
| `{appveyor_project_name}` | Repository name (`DsHidMini`) |
| `{appveyor_repo_branch}` | `GITHUB_REF_NAME` (branch or tag name) |
| `{appveyor_build_version}` | Same as `{appveyor_repo_branch}` — **not** a GitHub run number |

Using the AppVeyor example template against GitHub therefore stores artifacts under `builds/DsHidMini/master/master`. Every later push or rerun of `master` overwrites that directory and retargets `latest` at it.

#### AppVeyor

AppVeyor webhook deployments include the build's environment variables. Any of those keys can be used as `{placeholder}` tokens. Names are typically lowercase in the payload (for example `appveyor_build_version`, not `APPVEYOR_BUILD_VERSION`).

Common variables used in path templates:

| Placeholder | Typical meaning |
| ----------- | --------------- |
| `{appveyor_project_name}` | Project display name |
| `{appveyor_project_slug}` | Project slug from the AppVeyor URL |
| `{appveyor_repo_name}` | Repository as `owner-name/repo-name` (contains `/`) |
| `{appveyor_repo_branch}` | Branch being built (for PRs: the base branch) |
| `{appveyor_repo_tag_name}` | Tag name when the build was started by a tag |
| `{appveyor_build_version}` | Build version (unique per project when AppVeyor versioning is used) |
| `{appveyor_build_number}` | Incremental build number |
| `{appveyor_build_id}` | Unique AppVeyor build ID |
| `{appveyor_repo_commit}` | Commit SHA |

See AppVeyor's [environment variables](https://www.appveyor.com/docs/environment-variables/) for the full catalog, including commit author, PR, and job fields.

Example (also in [src/appsettings.Production.example.json](src/appsettings.Production.example.json)):

```json
"TargetPathTemplate": "builds/{appveyor_project_name}/{appveyor_repo_branch}/{appveyor_build_version}",
"LatestSymlinkTemplate": "builds/{appveyor_project_name}/latest",
"DiscordWebhookUrls": [
  "https://discord.com/api/webhooks/000000000000000000/replace-with-your-webhook-token"
],
"PublicArtifactsBaseUrl": "https://artifacts.example.com"
```

## Metadata sidecars

Sidecars are hidden JSON files. A PE named `MyApp.exe` gets `.MyApp.exe.json` in the same directory. An MSI named `Setup.msi` gets `.Setup.msi.json`. Inside a ZIP that is not unpacked — an AppVeyor upload, or a GitHub artifact ZIP with extraction skipped — the same file names are mirrored under `.{zip_basename}/`.

`type` is the format discriminator. Existing PE fields are unchanged apart from this added field:

```json
{ "type": "pe", "FileVersion": "1.2.3.4", "ProductVersion": "1.2.3.4" }
```

```json
{
  "type": "msi",
  "ProductVersion": "1.2.3",
  "ProductName": "My Product",
  "Manufacturer": "Nefarius",
  "ProductCode": "{00000000-0000-0000-0000-000000000000}"
}
```

Missing MSI properties are JSON `null`. A package that cannot be read does not get a sidecar, and that failure does not fail the artifact download.

Windows reads the MSI `Property` table through Windows Installer. Linux, including the published container image, reads it with `msiinfo` from Debian's [`msitools`](https://packages.debian.org/stable/msitools) package. The image installs that package. A non-container Linux host needs `msitools` on `PATH`.

## Third-Party Credits

- [Polly](https://github.com/App-vNext/Polly)
- [PeNet](https://github.com/secana/PeNet)
- [WiX Toolset DTF](https://wixtoolset.org/) (Windows MSI metadata)
- [msitools](https://wiki.gnome.org/msitools) (Linux MSI metadata)
- [Serilog](https://serilog.net/)
- [FastEndpoints](https://github.com/FastEndpoints/FastEndpoints)
- [Serilog.Enrichers.Sensitive](https://github.com/serilog-contrib/Serilog.Enrichers.Sensitive)
- [Nefarius.Utilities.AspNetCore](https://github.com/nefarius/Nefarius.Utilities.AspNetCore)
