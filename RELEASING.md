# Releasing

## Prerequisites

nuget.org must trust the publish workflow of this repository. There is no API key to store.
The owner of the packages adds one policy at https://www.nuget.org/account/trustedpublishing:

| Field | Value |
|---|---|
| Package Owner | `BeshoyHindy` |
| CI/CD Provider | GitHub Actions |
| Repository Owner | `BeshoyHindy` |
| Repository | `restate-sdk-dotnet` |
| Workflow File | `publish.yml` |
| Environment | empty |
| Scopes | Push new packages and package versions |
| Glob pattern | `Restate.Sdk*` |

## Release Steps

Releases are automated with [release-please](https://github.com/googleapis/release-please).

1. Merge PRs to `main` with conventional-commit titles (`feat:`, `fix:`, ...).
   The repo uses squash merges, so the PR title becomes the commit subject.
2. The `release-please.yml` workflow maintains a release PR that:
   - bumps `<Version>` in `Directory.Build.props` (the line is marked with
     `x-release-please-version`)
   - rewrites the version in the one row of the compatibility table in `README.md`,
     which carries the same marker, so the table names the version being shipped
   - adds the pending changes to `CHANGELOG.md`
   - updates `.release-please-manifest.json`
   - moves every `PublicAPI.Unshipped.txt` entry into the `PublicAPI.Shipped.txt`
     beside it, for each project that has those files — the API the release
     publishes stops being unshipped. The step runs
     `.github/scripts/roll-public-api.sh` and commits onto the release branch, so
     the roll is reviewed and merged with the rest of the release PR.

   release-please rewrites an open release PR only when the body it generates differs
   from the current one; otherwise it logs "remained the same" and skips the file
   changes. A change to `release-please-config.json`, or to a marked file, made while a
   release PR is open therefore needs the PR body edited (any small change) and the
   latest Release Please workflow run re-run (`gh run rerun <id>`), after which the PR
   picks up the file changes.
3. Start the checks of the release PR. GitHub does not start them for a branch that a
   workflow pushed:

   ```bash
   gh pr close <number> && gh pr reopen <number>
   ```

   If GitHub says that the branch is out of date, update it. This starts the checks too:

   ```bash
   gh pr update-branch <number>
   ```

4. When they pass, merge the release PR. release-please creates the `vX.Y.Z` tag and the
   GitHub Release, and the same workflow run then dispatches `publish.yml`
   on that tag.

> **Note:** tags created with the default `GITHUB_TOKEN` do not trigger
> `on: push: tags` workflows, which is why `release-please.yml` dispatches
> `publish.yml` explicitly (`workflow_dispatch` is allowed for that token).
> A `RELEASE_PLEASE_TOKEN` PAT secret (contents: write, pull-requests: write)
> is optional; with one the tag push also triggers `publish.yml`, and the
> `--skip-duplicate` push keeps the two runs from conflicting.
>
> If a release ever lands without a Publish run (check the Actions tab),
> dispatch it by hand on the tag:
>
> ```bash
> gh workflow run publish.yml --ref vX.Y.Z
> ```
>
> To publish a tag with the workflow of `main`, for example after a fix to the workflow:
>
> ```bash
> gh workflow run publish.yml --ref main -f tag=vX.Y.Z
> ```

### Manual fallback

If release-please is unavailable, make the release PR by hand:

1. Create a branch from `main`.
2. Set the new version in `Directory.Build.props`, in the compatibility table of `README.md`
   (both lines carry the `x-release-please-version` marker) and in `.release-please-manifest.json`.
3. Add a section for the version at the top of `CHANGELOG.md`.
4. Run `.github/scripts/roll-public-api.sh`.
5. Open a PR with the title `chore(main): release X.Y.Z`, and merge it when its checks pass.
6. Tag the merge commit. The tag starts `publish.yml`:

   ```bash
   git fetch origin
   git tag -m vX.Y.Z vX.Y.Z origin/main
   git push origin vX.Y.Z
   ```

### Fix a released version

Use this when `main` has changes that must not ship with the fix.

1. Create a branch from the released tag, and copy the fix from `main`:

   ```bash
   git switch -c hotfix/X.Y.Z vX.Y.W
   git cherry-pick <commit>
   ```

2. Do steps 2 to 4 of the manual fallback, and commit.
3. Tag the commit. The tag starts `publish.yml`:

   ```bash
   git tag -m vX.Y.Z vX.Y.Z
   git push origin vX.Y.Z
   ```

   Version 0.6.0 has an older `publish.yml` that cannot log in. For a fix of that version, use the workflow of `main` as shown above.
4. Add the new section of `CHANGELOG.md` to `main` with a `docs:` PR.

### What publish.yml does

For a `v*` tag, the `publish.yml` workflow does the steps below. It can run again for the same tag.
   - Validate the tag version matches `Directory.Build.props`
   - Build, test, and pack
   - Verify the source generator is bundled in the package
   - Log in to NuGet.org, in a job of its own that runs no code of this repository
   - Push packages to NuGet.org (Restate.Sdk, Restate.Sdk.Testing,
     Restate.Sdk.Lambda, Restate.Sdk.Testing.Containers)
   - Add the list of pull requests and the packages to the GitHub Release, or create it if there is none

## Published Packages

| Package | Description |
|---------|-------------|
| `Restate.Sdk` | Core SDK with bundled source generator |
| `Restate.Sdk.Testing` | Mock contexts for unit testing |
| `Restate.Sdk.Lambda` | AWS Lambda adapter |
| `Restate.Sdk.Testing.Containers` | Testcontainers harness for integration tests |

## Package ID Reservation

Reserve package names on NuGet.org to prevent squatting:

1. Go to https://www.nuget.org/account/Packages
2. Search for your packages and ensure you own the IDs
3. Consider enabling package ID prefix reservation if available

## Versioning

This project follows [Semantic Versioning](https://semver.org/):

- **Before 1.0:** `0.x.y` -- APIs may change between minor versions
- **Stable:** `1.0.0+` -- backwards-compatible API guaranteed within major versions
