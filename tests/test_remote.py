import json
import os
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch

import remote


class LauncherTests(unittest.TestCase):
    @patch.object(remote.subprocess, "check_output")
    def test_listing_uses_upstream_envelope(self, output):
        row = {"name": "default", "running": False}
        output.return_value = json.dumps({"sessions": [row]})
        self.assertEqual(remote.session_list("herdr"), [row])
        output.return_value = '{"sessions": [{"name": "default"}]}'
        with self.assertRaises(RuntimeError):
            remote.session_list("herdr")

    @patch.object(remote, "herdr_binary", return_value="herdr")
    @patch.object(remote, "session_list", return_value=[{"name": "work", "running": True}])
    @patch.object(remote.subprocess, "check_output", return_value="herdr 0.9.5")
    @patch.object(remote.subprocess, "call", return_value=1)
    def test_attach_never_falls_back_to_launch(self, call, version, listing, binary):
        request = {"action": "attach", "name": "work"}
        self.assertEqual(remote.main(request), 1)
        call.assert_called_once_with(["herdr", "--session", "work", "client"])
        call.reset_mock()
        listing.return_value = []
        with self.assertRaises(RuntimeError):
            remote.main(request)
        call.assert_not_called()
        version.return_value = "herdr unknown"
        with self.assertRaises(RuntimeError):
            remote.main(request)
        call.assert_not_called()

    @patch.object(remote, "session_list", return_value=[{"name": "project-used", "running": False}])
    @patch.object(remote.subprocess, "call", return_value=0)
    def test_new_session_skips_saved_name(self, call, listing):
        with tempfile.TemporaryDirectory() as home, patch.object(Path, "home", return_value=Path(home)):
            self.assertEqual(remote.create("herdr", ["project-used", "project-fresh"]), 0)
        call.assert_called_once_with(["herdr", "--session", "project-fresh"])

    def test_project_path_and_symlink_escape(self):
        previous = Path.cwd()
        with tempfile.TemporaryDirectory() as base:
            root = Path(base).resolve() / "dev"
            project = root / "空白 ' path"
            project.mkdir(parents=True)
            (root / "escape").symlink_to(root.parent, target_is_directory=True)
            try:
                remote.enter_project(root, project.name)
                self.assertEqual(Path.cwd(), project)
                with self.assertRaises(ValueError):
                    remote.enter_project(root, "escape")
                with self.assertRaises(FileNotFoundError):
                    remote.enter_project(root, "gone")
            finally:
                os.chdir(previous)


if __name__ == "__main__":
    unittest.main()
