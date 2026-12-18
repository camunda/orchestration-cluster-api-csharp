# Maintainer Guide

This document covers building, testing, and releasing the C# SDK. For end-user documentation, see [README.md](README.md).

## Building from Source

### Prerequisites

- .NET 8.0 SDK
- Node.js (for spec bundling via `camunda-schema-bundler`)
- Docker (for integration tests)
- Git

### Build from the committed spec (what CI and releases do)

```bash
bash scripts/build-local.sh
```

CI and releases never fetch the spec: they generate from the committed
`external-spec/bundled/`. See [Upstream spec changes](#upstream-spec-changes-spec-sync).

### Refresh the spec from upstream, then build

```bash
bash scripts/build.sh
SPEC_REF=my-fix-branch bash scripts/build.sh   # another upstream ref
```

### Individual steps

```bash
# Fetch & bundle upstream OpenAPI spec (optionally pinned)
bash scripts/bundle-spec.sh
SPEC_REF=my-branch bash scripts/bundle-spec.sh

# Bundle only (skip fetch, use already-fetched local spec)
CAMUNDA_SDK_SKIP_FETCH_SPEC=1 bash scripts/bundle-spec.sh

# Generate C# SDK from the committed bundle
dotnet run --project src/Camunda.Orchestration.Sdk.Generator

# Build
dotnet build

# Unit tests (acceptance gate)
dotnet test test/Camunda.Orchestration.Sdk.Tests

# Integration tests (requires Docker)
bash scripts/integration-test.sh
```

## Generation Pipeline

1. (spec refresh only) `scripts/bundle-spec.sh` → uses `camunda-schema-bundler` to fetch upstream spec & produce `external-spec/bundled/rest-api.bundle.json`
2. `dotnet run --project src/Camunda.Orchestration.Sdk.Generator` → generate `src/Camunda.Orchestration.Sdk/Generated/*`
3. `dotnet format src/Camunda.Orchestration.Sdk/Camunda.Orchestration.Sdk.csproj --no-restore` → auto-fix generated code style
4. `dotnet build` → compile library + tests
5. `dotnet build docs/examples/Examples.csproj` → type-check compilable code examples
6. `dotnet format --verify-no-changes` → lint gate (ensures all code is compliant)
7. `python3 scripts/sync-readme-snippets.py` → sync code examples into README.md
8. `dotnet test` → run unit tests

Spec bundling uses the shared `camunda-schema-bundler` npm package which handles:
- Sparse clone of upstream `camunda/camunda` repo
- `SwaggerParser.bundle()` to merge multi-file YAML
- Schema augmentation from all upstream YAML files
- Path-local `$ref` normalization via signature matching
- Path-local `$ref` dereferencing (`--deref-path-local`, required for Microsoft.OpenApi)
- `SPEC_REF` env var to fetch another upstream ref

## Project Structure

```
├── .github/workflows/       # CI/CD (GitHub Actions)
├── external-spec/            # Upstream OpenAPI spec (fetched)
│   ├── upstream/             # Raw multi-file YAML
│   └── bundled/              # Bundled single JSON
├── scripts/                  # Build pipeline scripts
├── docs/
│   ├── examples/             # Compilable code examples (type-checked, synced to README)
│   └── overwrite/            # DocFX overwrite files (uid → example mapping for API docs)
├── src/
│   ├── Camunda.Orchestration.Sdk/       # Main SDK library
│   │   ├── Runtime/          # Auth, retry, backpressure, config
│   │   └── Generated/        # Auto-generated models & client methods
│   └── Camunda.Orchestration.Sdk.Generator/  # Code generator (reads OpenAPI, emits C#)
└── test/
    ├── Camunda.Orchestration.Sdk.Tests/             # Unit tests (build gate)
    └── Camunda.Orchestration.Sdk.IntegrationTests/  # Integration tests (live engine)
```

## Testing

### Unit Tests

Unit tests run as part of the build pipeline and serve as acceptance criteria during code generation. They verify serialization, configuration, domain key constraints, and generated model correctness.

```bash
dotnet test test/Camunda.Orchestration.Sdk.Tests
```

### Integration Tests

Integration tests exercise the generated client against a live Camunda engine running in Docker. They are separate from unit tests and are not part of the build pipeline.

**Run with a single command** (starts Docker, waits for readiness, runs tests, stops Docker):

```bash
bash scripts/integration-test.sh
```

**Run against an already-running engine** (e.g. from a separate Docker Compose session):

```bash
bash scripts/integration-test.sh --no-docker
```

By default, tests connect to `http://localhost:8080/v2`. Override with `CAMUNDA_REST_ADDRESS`:

```bash
CAMUNDA_REST_ADDRESS=http://my-host:8080/v2 bash scripts/integration-test.sh --no-docker
```

**What the integration tests cover:**

- **Topology** — cluster info retrieval
- **Deployment** — BPMN resource deployment
- **Process instances** — create, search, cancel lifecycle
- **Jobs** — activation, completion, process instance state transitions
- **Domain keys** — compile-time type safety, JSON serialization round-trips, `AssumeExists` / `IsValid` validation

## Code Style & Linting

Code style is enforced via `.editorconfig` rules and Roslyn analyzers.

### Configuration files

- **`.editorconfig`** — C# formatting, naming conventions, code style preferences, and analyzer severity overrides. Generated code under `src/Camunda.Orchestration.Sdk/Generated/` has relaxed rules (severity `none`) since it is auto-generated.
- **`Directory.Build.props`** — Solution-wide MSBuild properties: `EnforceCodeStyleInBuild=true` activates Roslyn style analysis during `dotnet build`, and `AnalysisLevel=latest-recommended` uses the latest recommended analyzer rule set.

### Key style rules

- Allman-style braces, 4-space indentation
- File-scoped namespaces (`namespace Foo;`)
- `using` directives outside namespace (sorted, no blank-line separation)
- PascalCase for types/methods/properties, `_camelCase` for private fields, `I` prefix for interfaces
- `var` preferred when type is apparent (suggestion severity)

### Running the linter

```bash
# Auto-fix all violations
dotnet format

# Check without modifying (CI gate)
dotnet format --verify-no-changes

# Auto-fix only the generated project
dotnet format src/Camunda.Orchestration.Sdk/Camunda.Orchestration.Sdk.csproj --no-restore
```

The build scripts (`build.sh`, `build-local.sh`) automatically run `dotnet format` on generated code and verify the full solution with `--verify-no-changes`. The CI workflow includes matching steps.

### Suppressed rules

- **CA1848** (Use LoggerMessage delegates) — globally suppressed; the SDK does minimal logging and the refactoring burden is not justified.
- **CA1707** (Identifiers should not contain underscores) — suppressed for test projects; `Should_Do_Something_When_Condition` is standard xUnit naming convention.

## Compilable Examples & README Integration

### Examples Directory

`docs/examples/` contains compilable C# examples organized by API domain:

| File | Domains |
| --- | --- |
| `ReadmeExamples.cs` | All README-synced examples (client construction, config, DI, job workers, error handling) |
| `ClientExamples.cs` | Client construction, configuration |
| `DecisionExamples.cs` | Decision evaluation, search |
| `DeploymentExamples.cs` | Deploy resources |
| `IncidentExamples.cs` | Incident resolution, search |
| `JobExamples.cs` | Job activation, completion, failure, workers |
| `MessageExamples.cs` | Message correlation |
| `ProcessInstanceExamples.cs` | Process start, cancel, search |
| `UserTaskExamples.cs` | User task assignment, completion, search |

Examples use `// <RegionName>` / `// </RegionName>` markers to define named regions that can be referenced individually.

`Examples.csproj` is a standalone project (not part of the solution) that references the SDK. It is compiled during the build to type-check all examples against the generated API surface.

### Type-Checking

Examples are type-checked at build time via `dotnet build docs/examples/Examples.csproj`. Since `Examples.csproj` references the SDK project, any type-contract regression caused by an upstream spec change will fail the build.

### README Snippet Sync

`scripts/sync-readme-snippets.py` extracts region-tagged code from example files and injects it into `README.md`. It runs as part of both `build.sh` and `build-local.sh`.

**How it works:**

- Scans all `docs/examples/*.cs` files for `// <Name>` ... `// </Name>` region blocks
- Finds matching snippet markers in `README.md` (format: `<!-- snippet-source: docs/examples/File.cs | regions: Name -->`)
- Replaces the fenced code block following each marker with the extracted code
- Auto-upgrades legacy `<!-- snippet:Name -->` markers to the new descriptive format

**Composite regions:** Use `+` to concatenate multiple regions:

```markdown
<!-- snippet-source: docs/examples/ReadmeExamples.cs | regions: UsingDirective+QuickStart -->
```

This inserts `UsingDirective` followed by `QuickStart` into a single code block.

**Un-injected code block detection:** The script also scans for C# fenced code blocks that are _not_ preceded by a snippet marker. In `--check` mode (CI), any un-injected C# block causes a failure. To exempt a block (e.g. pseudo-code), add `<!-- snippet-exempt: reason -->` above it.

**CI enforcement:** CI runs `python3 scripts/sync-readme-snippets.py --check` which fails if the README is out of sync or contains un-injected C# code blocks. The build scripts run the update form automatically.

### Adding a New README Example

1. Add a `// <MyExample>` ... `// </MyExample>` block to the appropriate example file in `docs/examples/`.
2. Add a `<!-- snippet-source: docs/examples/File.cs | regions: MyExample -->` marker in `README.md` followed by an empty fenced code block.
3. Run `bash scripts/build-local.sh` — the build compiles the example and syncs it into the README.

### API Reference Example Injection

Separately from README snippets, `docs/overwrite/CamundaClient.md` contains DocFX overwrite sections that map API method UIDs to compilable code examples. Each section uses the format:

```yaml
---
uid: Camunda.Orchestration.Sdk.CamundaClient.SomeMethodAsync(...)
example:
- *content
---

[!code-csharp[](../../examples/File.cs#RegionName)]
```

The `scripts/generate-docusaurus-md.py` script resolves these `[!code-csharp]` references by loading the corresponding region-tagged code from `docs/examples/*.cs` and injecting it into the generated API reference Markdown. Region names in overwrite files must match region tags in the example `.cs` files (the filename in the link is not used for resolution — only the region name matters).

## Upstream spec changes (Spec sync)

The committed `external-spec/bundled/` is the only spec CI and releases use. Upstream
changes reach each release branch through one pull request, `spec-sync/<branch>`, kept
by `.github/workflows/spec-sync.yml` on `main` (camunda/sdk-infra's `sdk-spec-sync.yml`; hourly
for `main`, daily for the stable branches listed in it). For each branch it runs that
branch's `spec-refresh-commands` (`.github/sdk-agent.yml`: `npm ci`, `bundle-spec.sh`)
and `regenerate` (`.github/backport.yml`: generate, format, build, refresh
`PublicApi.shipped.txt`), and titles the PR with the conventional commit that releases
it: `chore(gen)`, `fix(gen)`, `feat(gen)` or `feat(gen)!`.

- New operations fail the PR's example-coverage and overwrite-completeness checks;
  `agent-pr-followup-spec-sync.yml` (on `main`) adds their examples and DocFX overwrites on the branch.
- `agent-auto-merge.yml` (on `main`) merges the PR once it qualifies: `chore`, `fix` and `feat` on
  `main`, `chore` and `fix` on `stable/*`. A breaking change always waits for a human.
- The repo must squash-merge with the PR title as the commit header
  (Settings → General → "Default to pull request title"), since the title decides the release.

### Pinning the upstream ref

`scripts/bundle-spec.sh` fetches `SPEC_REF`, defaulting to the branch's upstream ref
(`stable/8.10` here, `main` on `main`). The Spec sync runs the branch's own copy,
so to pin a branch to another ref, change that default in a PR. For a one-off refresh
from another ref, run `SPEC_REF=<ref> bash scripts/build.sh` and open a PR with the result.

## Release Strategy

Releases are fully automated via [semantic-release](https://github.com/semantic-release/semantic-release), matching the JS SDK's configuration.

### Branch model

- **`main`** → alpha prereleases (`11.0.0-alpha.1`, `11.0.0-alpha.2`, ...)
- **`stable/<major>`** (current) → stable releases (`10.0.1`, `10.0.2`, ...)
- **`stable/<major>`** (older) → maintenance releases

The currently promoted stable major is configured via the `CAMUNDA_SDK_CURRENT_STABLE_MAJOR` repo variable (e.g. `9`).

SDK major version tracks Camunda server minor (server 8.9 → SDK 9.x, server 8.10 → SDK 10.x).

#### Branch-role-swapping

The release config (`release.config.cjs`) uses a dynamic branch model from the shared `@camunda8/sdk-infra` base config. The branch array is computed based on which branch CI is running on:

| CI runs on | `main` role | `stable/N` role |
|---|---|---|
| `main` | prerelease (alpha) | release (latest) |
| `stable/N` (current) | plain release branch | maintenance (range: N.x) |
| `stable/N` (older) | plain release branch | maintenance (range: N.x) |

This avoids version conflicts when semantic-release reconciles version history across branches. The published versions (alpha on main, stable on stable/N) are identical to a static model.

### Renovate

Dependency updates are handled by [Mend Renovate](https://docs.renovatebot.com/), configured in [.github/renovate.json](.github/renovate.json) (NuGet, npm, and GitHub Actions are auto-detected). Minor updates auto-merge once CI is green; stable branches receive patch updates only. When creating a new `stable/*` branch, add it to `baseBranchPatterns` in `renovate.json` (and mirror the patch-only `packageRules` entry for it).

### Version bumping

This repo uses standard semantic versioning:

| Commit type | Release bump | Use case |
|---|---|---|
| `fix:`, `perf:`, `revert:` | **patch** | Bug fixes and performance improvements |
| `feat:` | **minor** | New features |
| `feat!:` (`!` before the colon) | **major** | Breaking API changes |
| `chore:`, `docs:`, `ci:`, `style:` | no release | No NuGet publish |

### Commit message format

Commit messages must follow [Conventional Commits](https://www.conventionalcommits.org/). Enforced by commitlint in CI on pull requests.

```
<type>[optional scope][!]: <description>

[optional body]
```

PRs are squash-merged with the PR title as the commit header, so the PR title decides
the release. `pr-checks.yml` lints it.

Examples:
```
fix: handle null response in process instance search
feat: add signal broadcast support
```

To signal a **breaking change** (major bump), put `!` before the colon in the PR title
(`feat!: release SDK 12 for Camunda server 8.12`) and add the `breaking-change-approved`
label. The shared release config reads only the `!`: a `BREAKING CHANGE:` footer no
longer counts, and the breaking-change guard rejects it.

### How it works

1. `@semantic-release/commit-analyzer` inspects commits since the last tag
2. If release-worthy commits exist → determines version bump
3. `@semantic-release/exec` runs `scripts/prepare-release.sh` (stamps the .csproj version in the release workspace, builds, tests, packs)
4. `@semantic-release/exec` runs `scripts/publish-nuget.sh` (pushes to NuGet)
5. semantic-release pushes the `v<version>` tag on the commit the workflow tested
6. `@semantic-release/github` creates a GitHub Release with `.nupkg` assets

Releases are tag-only (camunda/sdk-infra#157): nothing is committed to the release
branch. The committed `<Version>` in the .csproj is not bumped and `CHANGELOG.md` is
frozen; release notes are on GitHub Releases. If the branch moves on during a run,
semantic-release stands down and the run for the newer commit releases instead.

### Releasing a new major version (new stable line)

When a new Camunda server minor ships (e.g. 8.11), the SDK bumps its major (e.g. 10 → 11). Follow these steps **in order**. Each one depends on the release state the previous one creates.

1. **Tag the cut point and create the stable branch with the spec pinned.** Put a lightweight `v11.0.0` tag on the current `main` tip. Create `stable/11` from it with one `chore:` commit that points the default `SPEC_REF` in `scripts/bundle-spec.sh` at `stable/8.11`. The release run this push starts releases nothing: a `chore` is not release-worthy, and it builds only from the committed spec.

   ```bash
   git fetch origin
   X=$(git rev-parse origin/main)
   git tag v11.0.0 "$X" && git push origin v11.0.0
   git checkout -b stable/11 "$X"
   # Point the SPEC_REF default in scripts/bundle-spec.sh at stable/8.11.
   git commit -am "chore: pin the 11.x line to the Camunda 8.11 spec"
   git push origin stable/11
   ```

   Then add `stable/11` to `daily-branches` in `main`'s `.github/workflows/spec-sync.yml`, so its spec follows `stable/8.11` through Spec sync PRs.

2. **Set the repo variable** `CAMUNDA_SDK_CURRENT_STABLE_MAJOR` to `11` (GitHub → Settings → Variables). Do this only after `stable/11` exists: with the variable set and the branch missing, every `main` release run fails with `ERELEASEBRANCHES`.

3. **Move `main` to the next major.** Merge a PR into `main` titled `feat!: release SDK 12 for Camunda server 8.12`, with the label `breaking-change-approved`. It must also set `<Version>` in `src/Camunda.Orchestration.Sdk/Camunda.Orchestration.Sdk.csproj` to `12.0.0-alpha.0`: releases no longer commit the version, and `scripts/check-api-compat.sh` reads the line's major from it. CI publishes `12.0.0-alpha.1`. A prerelease branch computes its major from the last release reachable from it; the `v11.0.0` tag is what makes this `12` rather than another `11.0.0-alpha.*`. With the variable at `11`, `scripts/prepare-release.sh` expects major `12` on `main`.

4. **Release the stable line.** Merge a release-worthy PR into `stable/11`; do not merge another release-worthy change to `stable/11` before this step. CI builds from the committed spec and publishes to NuGet:

   - To publish `11.0.0`, first delete the tag (`git push origin :refs/tags/v11.0.0`), then merge a PR whose title has `!` (`feat!:`), with the `breaking-change-approved` label.
   - If `11.0.0` must not be used, keep the tag and push a `fix:` commit to publish `11.0.1`. This is what 10.x did, because NuGet already held an unlisted `10.0.0` from an accidental release and NuGet versions can never be reused.

   This only works after step 3: the current stable branch can only release below `main`'s first release that is not on it, so until `main` has `12.0.0-alpha.1` there is no room for an `11.x` release (semantic-release reports `EINVALIDNEXTVERSION`).

5. **Add the new stable branch to Renovate** in `.github/renovate.json`: append it to `baseBranchPatterns` and mirror the patch-only `packageRules` entry (and any package pins) for it.

> **Important**: Mark the major with `!` in the PR title (`feat!:`). The shared release config reads only the `!`; a `BREAKING CHANGE:` footer no longer counts, and the breaking-change guard rejects it.

> **NuGet versions are permanent.** `scripts/publish-nuget.sh` pushes with `--skip-duplicate`, so a release whose version already exists on NuGet (even unlisted) reports success without publishing anything. Check `https://api.nuget.org/v3-flatcontainer/camunda.orchestration.sdk/index.json` before cutting a version.

### Configuration files

- `release.config.cjs` — semantic-release config (imports shared base from `@camunda8/sdk-infra`, appends C#-specific plugins)
- `commitlint.config.cjs` — commit message linting rules (imports shared base from `@camunda8/sdk-infra`)
- `scripts/next-version.mjs` — dry-run script to preview next version
- `scripts/prepare-release.sh` — builds and packs the NuGet package
- `scripts/publish-nuget.sh` — pushes to nuget.org

## Generator Architecture

The generator (`src/Camunda.Orchestration.Sdk.Generator/CSharpClientGenerator.cs`) reads the bundled OpenAPI spec and emits two files:

- `Models.Generated.cs` — model classes, enums, domain key types
- `CamundaClient.Generated.cs` — async API methods (one per OpenAPI operation)

Key generator behaviors:

- **oneOf schemas** → `abstract class` parent with `[JsonDerivedType]` attributes; variant classes inherit from the parent
- **Domain keys** — `readonly record struct` types with constraint validation, generated for string/long properties matching OpenAPI `x-]]` patterns
- **allOf with single $ref** — resolved to the referenced type (common pattern: `allOf: [{$ref: "..."}]` + description overlay)
- **Inline oneOf request bodies** — matched to component schemas by comparing required field sets

## Docusaurus Integration (camunda-docs)

The SDK's API reference documentation is published on the [Camunda docs site](https://docs.camunda.io) via an inversion-of-control pattern: a GitHub Actions workflow **in the camunda-docs repo** checks out this SDK, generates documentation, and opens a PR to copy the output into the docs site.

### How it works

1. The sync workflow (`sync-csharp-sdk-docs.yaml` in `camunda/camunda-docs`) runs on a weekly schedule (Thursdays at 4 PM UTC) or on manual dispatch.
2. It checks out this repo (default: `main` branch) and runs:
   ```bash
   dotnet build src/Camunda.Orchestration.Sdk/Camunda.Orchestration.Sdk.csproj -c Release
   dotnet docfx metadata docs/docfx.json
   python3 scripts/generate-docusaurus-md.py
   ```
3. The generated Markdown files from `docs-md/api-reference/` are copied into the docs repo at:
   - **Next version:** `docs/apis-tools/csharp-sdk/api-reference/`
   - **Released version:** `versioned_docs/version-<X.Y>/apis-tools/csharp-sdk/api-reference/`
4. A PR is opened automatically via `peter-evans/create-pull-request`.

### Doc generation pipeline

1. `dotnet build` compiles the SDK (Release configuration).
2. `dotnet docfx metadata` extracts API metadata from the compiled assembly using the DocFX config at `docs/docfx.json`.
3. `scripts/generate-docusaurus-md.py` converts the DocFX metadata into Docusaurus-compatible Markdown, output in `docs-md/api-reference/`.

### Updating a released version

To backport docs to a released version (e.g. 8.8):

1. Go to the **Actions** tab in `camunda/camunda-docs`.
2. Select the **Sync C# SDK API Reference** workflow.
3. Click **Run workflow** and enter `8.8` in the `docs_version` field.
4. The workflow checks out `stable/8.8` from this repo and copies docs into `versioned_docs/version-8.8/`.

The PR branch is version-scoped (e.g. `update-csharp-sdk-docs/8.8`), so backport and next-version syncs can coexist.

### What lives where

| What | Location |
| --- | --- |
| DocFX config | `docs/docfx.json` |
| Docusaurus MD generator | `scripts/generate-docusaurus-md.py` |
| Generated Markdown output | `docs-md/api-reference/` |
| Sync workflow (in camunda-docs) | `.github/workflows/sync-csharp-sdk-docs.yaml` |
| Docs site target (next) | `docs/apis-tools/csharp-sdk/api-reference/` |
