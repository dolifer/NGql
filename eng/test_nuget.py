"""Offline release checks. No subprocess in these tests can upload a package."""

import json
from pathlib import Path
from tempfile import TemporaryDirectory
import unittest
from unittest.mock import patch
from zipfile import ZipFile

import nuget


class VersionTests(unittest.TestCase):
    def test_tag_requires_exact_commit_without_calling_gitversion(self):
        with patch("nuget.output", return_value="abc") as command:
            self.assertEqual(nuget.resolve_version("2.4.0", False, "abc"), "2.4.0")
            command.assert_called_once_with("git", "rev-parse", "--verify", "refs/tags/2.4.0^{commit}")
            with self.assertRaises(SystemExit):
                nuget.resolve_version("2.4.0", False, "def")

    def test_invalid_tag_never_falls_back_to_version_inference(self):
        for tag in ("", "main", "v2.4.0", "skill-v1.0.0", "2.4.0-preview.1", "2.04.0"):
            with self.subTest(tag=tag), self.assertRaises(SystemExit):
                nuget.resolve_version(tag, False, "abc")

    def test_preserve_preview_numbering_and_reject_stable_or_empty_versions(self):
        data = {"MajorMinorPatch": "2.3.1", "PreReleaseLabel": "preview", "CommitsSinceVersionSource": 7}
        with patch("nuget.output", return_value=json.dumps(data)):
            self.assertEqual(nuget.resolve_version(None, True, "abc"), "2.3.1-preview.7")
        for base in ("", "2.3.1"):
            data.update(MajorMinorPatch=base, PreReleaseLabel="")
            with patch("nuget.output", return_value=json.dumps(data)), self.assertRaises(SystemExit):
                nuget.resolve_version(None, True, "abc")


class UploadTests(unittest.TestCase):
    def setUp(self):
        tmp = TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.folder = Path(tmp.name)
        for name, (_, template) in nuget.PROJECTS.items():
            for ext, asset in (("nupkg", "dll"), ("snupkg", "pdb")):
                with ZipFile(self.folder / f"{name}.2.4.0.{ext}", "w") as z:
                    z.writestr(f"{name}.nuspec", f'<package><metadata><id>{name}</id>'
                               '<version>2.4.0</version><repository commit="abc"/></metadata></package>')
                    for tfm in ("net8.0", "net9.0", "net10.0"):
                        z.writestr(f"{template.format(tfm=tfm)}.{asset}", b"test")

    def push(self, commit):
        with patch("nuget.output", return_value=commit), patch.dict("os.environ", NUGET_API_KEY="fake"):
            nuget.main(["push", "--tag", "2.4.0", "--output", str(self.folder)])

    @patch("nuget.subprocess.run")
    def test_stale_packages_and_missing_cli_symbols_block_both_uploads(self, run):
        with self.assertRaises(SystemExit):
            self.push("def")
        (self.folder / "dotnet-ngql.2.4.0.snupkg").unlink()
        with self.assertRaises(FileNotFoundError):
            self.push("abc")
        run.assert_not_called()

    @patch("nuget.subprocess.run")
    def test_only_upload_the_two_verified_files(self, run):
        (self.folder / "NGql.Core.2.3.0.nupkg").touch()
        run.return_value.returncode = 0
        self.push("abc")
        self.assertEqual([call.args[0][3].name for call in run.call_args_list],
                         ["NGql.Core.2.4.0.nupkg", "dotnet-ngql.2.4.0.nupkg"])
