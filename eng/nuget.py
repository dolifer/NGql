"""Pack both NGql packages and validate the exact files selected for upload."""

import argparse
import json
import os
from pathlib import Path
import re
import subprocess
from tempfile import TemporaryDirectory
import xml.etree.ElementTree as ET
from zipfile import ZipFile

PROJECTS = {
    "NGql.Core": ("src/Core/Core.csproj", "lib/{tfm}/NGql.Core"),
    "dotnet-ngql": ("tools/Tool/Tool.csproj", "tools/{tfm}/any/NGql.Tool"),
}
STABLE = r"(?:0|[1-9][0-9]*)(?:\.(?:0|[1-9][0-9]*)){2}"


def output(*args):
    return subprocess.check_output(args, text=True).strip()


def resolve_version(tag, preview, commit):
    if tag is not None:
        if not re.fullmatch(STABLE, tag):
            raise SystemExit(f"Expected an unprefixed X.Y.Z tag, got {tag!r}")
        if output("git", "rev-parse", "--verify", f"refs/tags/{tag}^{{commit}}") != commit:
            raise SystemExit(f"Tag {tag} does not point to HEAD ({commit})")
        return tag

    # Preserve the existing preview numbering, including the distance from the version source.
    data = json.loads(output("dotnet", "tool", "run", "dotnet-gitversion", "--", "/output", "json"))
    version = data["MajorMinorPatch"]
    label = data["PreReleaseLabel"]
    if not re.fullmatch(STABLE, version):
        raise SystemExit(f"Invalid GitVersion base version: {version!r}")
    if label:
        count = data["CommitsSinceVersionSource"]
        if (not re.fullmatch(r"[A-Za-z0-9-]+(?:[.][A-Za-z0-9-]+)*", label)
                or not isinstance(count, int) or count < 0):
            raise SystemExit("Invalid GitVersion prerelease label or commit count")
        return f"{version}-{label}.{count}"
    if preview:
        raise SystemExit("Refusing to publish a stable version from the preview workflow")
    return version


def verify(directory, version, commit):
    for package, (_, asset) in PROJECTS.items():
        for extension, kind in [("nupkg", "dll"), ("snupkg", "pdb")]:
            path = directory / f"{package}.{version}.{extension}"
            with ZipFile(path) as archive:
                metadata = ET.fromstring(archive.read(f"{package}.nuspec")).find("{*}metadata")
                repository = metadata.find("{*}repository")
                if (metadata.findtext("{*}id") != package or metadata.findtext("{*}version") != version
                        or repository is None or repository.get("commit") != commit):
                    raise SystemExit(f"{path}: expected {package} {version} from {commit}")
                for tfm in ("net8.0", "net9.0", "net10.0"):
                    archive.getinfo(f"{asset.format(tfm=tfm)}.{kind}")
            print(f"Verified {path.name} at {commit}", flush=True)


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("action", choices=["pack", "push"])
    parser.add_argument("--output", type=Path, default=Path("artifacts/packages"))
    parser.add_argument("--source", default="https://api.nuget.org/v3/index.json")
    mode = parser.add_mutually_exclusive_group()
    mode.add_argument("--tag", help="Require this exact stable release tag at HEAD")
    mode.add_argument("--preview", action="store_true", help="Require a prerelease version")
    args = parser.parse_args(argv)
    commit = output("git", "rev-parse", "HEAD")
    version = resolve_version(args.tag, args.preview, commit)

    if args.action == "pack":
        # Pack into an empty directory so MSBuild cannot skip a stale file of the same version.
        args.output.mkdir(parents=True, exist_ok=True)
        with TemporaryDirectory(dir=args.output) as staging:
            for project, _ in PROJECTS.values():
                subprocess.run([
                    "dotnet", "pack", project, "-c", "Release", "-o", staging,
                    "-p:DisableGitVersionTask=true", f"-p:RepositoryCommit={commit}",
                    f"-p:Version={version}", f"-p:PackageVersion={version}",
                ], check=True)
            verify(Path(staging), version, commit)
            for file in Path(staging).iterdir():
                file.replace(args.output / file.name)
        return

    # Check both pairs before the first upload. Other versions may share the output directory.
    verify(args.output, version, commit)
    key = os.environ.get("NUGET_API_KEY")
    if not key:
        raise SystemExit("NUGET_API_KEY is required")
    for package in PROJECTS:
        path = args.output / f"{package}.{version}.nupkg"
        # Avoid including the API key in an exception's command line.
        result = subprocess.run(["dotnet", "nuget", "push", path, "--skip-duplicate",
                                 "--source", args.source, "--api-key", key])
        if result.returncode:
            raise SystemExit(f"Upload failed for {path}")


if __name__ == "__main__":
    main()
