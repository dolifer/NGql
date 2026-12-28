# Publish NGql.Core and dotnet-ngql

**Run the package checks before pushing a tag.** A push of a numeric `X.Y.Z` tag starts [stable publishing](../../.github/workflows/release-package.yml) for both packages. Creating a GitHub release is a separate step. Leave the release in draft until both packages install from NuGet.

**Tag stable releases on `main` only.** Both stable workflows (`X.Y.Z` and `skill-vX.Y.Z`) fail before publishing if the tagged commit is not on `main`. Prereleases can still be published from other branches.

## 1. Check the proposed release

1. Select the reviewed commit. Check that **Build & Test** and **check-packages** passed for the changes you intend to release. Confirm the working tree is clean and the draft describes this revision.
2. Choose an unused version without a `v` prefix. Check both package histories on [NGql.Core](https://www.nuget.org/packages/NGql.Core) and [dotnet-ngql](https://www.nuget.org/packages/dotnet-ngql), including any partially published version.
3. From the repository root, set the intended version and check the remote tag. Run these commands in Bash with Git, Python 3.9+ and the .NET 8, 9 and 10 SDKs installed.

```bash
version=2.4.0  # example only
git status --short
git rev-parse HEAD
git ls-remote origin "refs/tags/$version"
python3 -B -m unittest discover -s eng
```

Stop if the status or tag lookup prints any entries, or if a command fails. For a retry of an existing tag, see recovery below.

## 2. Rehearse locally

Create the local tag only after confirming the commit. The following commands do not upload anything.

```bash
git tag -a "$version" -m "NGql $version" HEAD
python3 eng/nuget.py pack --tag "$version"
scratch=$(mktemp -d)
dotnet tool install dotnet-ngql --version "$version" --source "$PWD/artifacts/packages" --tool-path "$scratch/cli"
"$scratch/cli/ngql" --version
"$scratch/cli/ngql" tools/Tool/Fixtures/17_mutation_aliases.snippet
```

Check that the CLI prints the exact version and renders [both writes in order](../../tools/Tool/Fixtures/17_mutation_aliases.expected). Expect four verified archives in the pack log. The [packaging script](../../eng/nuget.py) checks the ID, version, source commit and .NET 8, 9 and 10 assets in each package and its symbols. It builds in an empty directory to prevent reuse of stale output.

## 3. Publish the packages

1. Compare `git rev-parse "refs/tags/$version^{commit}"` with the reviewed commit one last time. When ready to publish, push only that tag with `git push origin "refs/tags/$version"`.
2. Watch [Publish NuGet packages from tag](https://github.com/dolifer/NGql/actions/workflows/release-package.yml). The workflow packs and verifies both projects before NuGet login. It checks the files again before uploading only the two named packages and their symbols.
3. Check both package uploads and both symbol uploads. A successful upload can precede public availability by several minutes. Keep the GitHub release in draft while the feed updates.

## 4. Verify the public feed and publish the GitHub release

Use a fresh directory and cache so local rehearsal packages cannot satisfy these checks.

```bash
(
  set -e
  cd "$(mktemp -d)"
  export NUGET_PACKAGES="$PWD/packages" NUGET_HTTP_CACHE_PATH="$PWD/http"
  source_url=https://api.nuget.org/v3/index.json
  dotnet new classlib --no-restore
  dotnet add package NGql.Core --version "[$version]" --source "$source_url"
  dotnet tool install dotnet-ngql --version "$version" --source "$source_url" --tool-path "$PWD/cli"
  test "$("$PWD/cli/ngql" --version)" = "$version"
)
```

Confirm both package pages show the requested version. Check the draft's tag, target commit, comparison link and NuGet links, then publish the GitHub release. Verify that GitHub shows the intended latest stable version.

## Preventing a repeat of the 2.3.0 failure

The runner installed GitVersion.Tool 7.0.2 from an unpinned global install. It rejected the version arguments. The Makefile continued with an empty version, and MSBuild reported missing `PackageVersion` and `NuGetVersion`.

- Stable builds take the version directly from the checked-out tag. Keep the tag-to-commit check and pass both `Version` and `PackageVersion` when compiling. Disable GitVersion's MSBuild task for these explicit versions.
- Previews use the [pinned CLI](../../.config/dotnet-tools.json) and [GitVersion configuration](../../GitVersion.yml). Run `make pack PREVIEW=true` on an untagged preview branch to exercise the same path without uploading. An empty or stable version must fail. The skill uses a separate configuration and `skill-v*` tags.
- When updating GitVersion, review both the tool manifest and [GitVersion.MsBuild](../../Directory.Build.props). Check the JSON fields consumed by the script, preview numbering, `make skill-version` and the tag rehearsal. The CI rehearsal uses a runner-local tag and has no publishing credentials.
- Keep the stable workflow filename, NuGet owner, package IDs and trusted publishing policy aligned. The stable job needs `id-token: write`. The preview workflow uses the repository's `NUGET_API_KEY` secret.

## Recovery

For a transient failure, retry the original workflow run after verifying its tag and commit. If one package is already live, check its version and source commit first. The upload uses `--skip-duplicate`, so a retry can finish a missing upload without replacing the existing package.

Rerunning an old workflow also reruns its old packaging logic. For a tooling failure, use a reviewed recovery workflow that checks out the original tag and verifies the original commit and both manifests. Never move a published tag. If the actual package contents need to change, choose a new version.
