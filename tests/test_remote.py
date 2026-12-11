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

    @patch.object(remote.subprocess, "check_output", return_value="herdr 0.9.5")
    @patch.object(remote.subprocess, "run")
    @patch.object(remote, "session_list")
    def test_stop_uses_only_explicit_running_target(self, listing, run, version):
        with tempfile.TemporaryDirectory() as home, patch.object(Path, "home", return_value=Path(home)):
            for name in ("default", "--session"):
                target = {"name": name, "running": True, "default": name == "default"}
                listing.return_value = [target, {"name": "other", "running": True, "default": False}]
                run.return_value.returncode = 0
                run.return_value.stdout = json.dumps({"stopped": True, "session": dict(target, running=False)})
                self.assertEqual(remote.stop_session("herdr", name), "stopped")
                run.assert_called_once_with(["herdr", "session", "stop", "--json", "--", name],
                                            stdout=remote.subprocess.PIPE, text=True)
                run.reset_mock()
            listing.return_value = [{"name": "other", "running": True, "default": False}]
            self.assertEqual(remote.stop_session("herdr", "default"), "gone")
            listing.return_value.append({"name": "default", "running": True, "default": False})
            with self.assertRaises(RuntimeError):
                remote.stop_session("herdr", "default")
            version.return_value = "herdr unknown"
            with self.assertRaises(RuntimeError):
                remote.stop_session("herdr", "other")
            run.assert_not_called()

    @patch.object(remote.subprocess, "check_output", return_value="herdr 0.9.5")
    @patch.object(remote, "session_list", return_value=[{"name": "work", "running": True, "default": False}])
    @patch.object(remote.subprocess, "run")
    def test_stop_blocks_duplicate_and_rejects_unverified_result(self, run, listing, version):
        with tempfile.TemporaryDirectory() as home, patch.object(Path, "home", return_value=Path(home)):
            lock = Path(home) / ".cache/herdr-ssh-launcher/stop/work"
            lock.parent.mkdir(parents=True)
            with lock.open("a") as handle:
                remote.fcntl.flock(handle, remote.fcntl.LOCK_EX)
                self.assertEqual(remote.stop_session("herdr", "work"), "busy")
                run.assert_not_called()
            run.return_value.returncode = 1
            run.return_value.stdout = '{"error":{"code":"session_stop_failed"}}'
            with self.assertRaisesRegex(RuntimeError, "session_stop_failed"):
                remote.stop_session("herdr", "work")
            run.return_value.returncode = 0
            run.return_value.stdout = '{"stopped":true,"session":{"name":"other","running":false,"default":false}}'
            with self.assertRaises(RuntimeError):
                remote.stop_session("herdr", "work")

    @patch.object(remote, "session_list", return_value=[{"name": "project-used", "running": False}])
    @patch.object(remote.subprocess, "call", return_value=0)
    def test_new_session_skips_saved_name(self, call, listing):
        with tempfile.TemporaryDirectory() as home, patch.object(Path, "home", return_value=Path(home)):
            self.assertEqual(remote.create("herdr", ["project-used", "project-fresh"]), 0)
        call.assert_called_once_with(["herdr", "--session", "project-fresh"])

    @patch.object(remote.subprocess, "check_output", return_value="herdr 0.9.5")
    @patch.object(remote, "session_list")
    @patch.object(remote.subprocess, "run")
    def test_delete_checks_target_and_cli_result(self, run, listing, version):
        target = {"name": "--session", "default": False, "running": False}
        with tempfile.TemporaryDirectory() as home, patch.object(Path, "home", return_value=Path(home)):
            with self.assertRaises(ValueError):
                remote.delete_session("herdr", "default")
            for rows, outcome in (
                ([], "gone"),
                ([dict(target, running=True)], "running"),
                ([dict(target, connection_error="access denied")], "unknown"),
                ([dict(target, default=True)], "unknown"),
            ):
                listing.return_value = rows
                self.assertEqual(remote.delete_session("herdr", "--session"), outcome)
            run.assert_not_called()

            listing.side_effect = [[target], []]
            run.return_value.returncode = 0
            run.return_value.stdout = json.dumps({"deleted": True, "session": target})
            self.assertEqual(remote.delete_session("herdr", "--session"), "deleted")
            run.assert_called_once_with(["herdr", "session", "delete", "--json", "--", "--session"],
                                        stdout=remote.subprocess.PIPE, text=True)

    @patch.object(remote.subprocess, "check_output", return_value="herdr 0.9.5")
    @patch.object(remote, "session_list")
    @patch.object(remote.subprocess, "run")
    def test_delete_rejects_unverified_deletion(self, run, listing, version):
        target = {"name": "work", "default": False, "running": False}
        listing.return_value = [target]
        with tempfile.TemporaryDirectory() as home, patch.object(Path, "home", return_value=Path(home)):
            run.return_value.returncode = 1
            run.return_value.stdout = '{"error":{"code":"session_delete_failed"}}'
            with self.assertRaisesRegex(RuntimeError, "session_delete_failed"):
                remote.delete_session("herdr", "work")
            run.return_value.returncode = 0
            run.return_value.stdout = json.dumps({"deleted": True, "session": dict(target, name="other")})
            with self.assertRaisesRegex(RuntimeError, "削除結果"):
                remote.delete_session("herdr", "work")
            run.return_value.stdout = json.dumps({"deleted": True, "session": target})
            with self.assertRaisesRegex(RuntimeError, "一覧"):
                remote.delete_session("herdr", "work")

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

    def test_existing_project_check_never_creates_folders(self):
        previous = Path.cwd()
        with tempfile.TemporaryDirectory() as base:
            root = Path(base).resolve() / "dev"
            (root / "work").mkdir(parents=True)
            (root / "file").write_text("")
            try:
                self.assertEqual(remote.check_project(root, "work"), "ok")
                self.assertEqual(remote.check_project(root, "gone"), "missing")
                self.assertEqual(remote.check_project(root, "file"), "missing")
                with self.assertRaisesRegex(RuntimeError, "gone"):
                    remote.open_project(root, "gone")
                self.assertEqual(sorted(p.name for p in root.iterdir()), ["file", "work"])
            finally:
                os.chdir(previous)

    @patch.object(remote, "herdr_binary", return_value="herdr")
    @patch.object(remote, "create")
    def test_vanished_project_does_not_start_session(self, create, binary):
        previous = Path.cwd()
        with tempfile.TemporaryDirectory() as base:
            root = Path(base).resolve()
            try:
                with self.assertRaisesRegex(RuntimeError, "見つかりません"):
                    remote.main({"action": "create", "root": str(root), "project": "gone",
                                 "names": ["gone-0123456789abcdef0123"]})
            finally:
                os.chdir(previous)
        create.assert_not_called()
        self.assertFalse((root / "gone").exists())

    def test_new_project_name_is_one_directory(self):
        for name in ("", ".", "..", "a/b", "a\\b", "../x", "a\nb", " lead", "trail ", "x" * 256):
            self.assertIsNotNone(remote.folder_name_problem(name), name)
        for name in ("new-app", "空白 ' \"quote\"", "$(touch pwned)", "-rf"):
            self.assertIsNone(remote.folder_name_problem(name), name)

    def test_create_project_never_reuses_or_escapes(self):
        with tempfile.TemporaryDirectory() as base:
            root = Path(base).resolve() / "dev"
            root.mkdir()
            outside = Path(base).resolve() / "outside"
            outside.mkdir()
            created = remote.create_project(str(root), "$(touch pwned)")
            self.assertEqual(created, {"outcome": "created", "path": str(root / "$(touch pwned)")})
            self.assertTrue((root / "$(touch pwned)").is_dir())
            self.assertFalse((root / "pwned").exists())

            (root / "$(touch pwned)" / "keep").write_text("data")
            self.assertEqual(remote.create_project(str(root), "$(touch pwned)")["outcome"], "exists")
            self.assertEqual((root / "$(touch pwned)" / "keep").read_text(), "data")
            (root / "file").write_text("")
            self.assertEqual(remote.create_project(str(root), "file")["outcome"], "exists")
            (root / "link").symlink_to(outside / "target", target_is_directory=True)
            self.assertEqual(remote.create_project(str(root), "link")["outcome"], "exists")
            self.assertFalse((outside / "target").exists())

            self.assertEqual(remote.create_project(str(root), "../escape")["outcome"], "invalid")
            self.assertFalse((Path(base) / "escape").exists())
            self.assertEqual(remote.create_project(str(root / "missing"), "new")["outcome"], "failed")
            self.assertFalse((root / "missing").exists())

    def test_concurrent_new_project_is_created_once(self):
        from concurrent.futures import ThreadPoolExecutor
        with tempfile.TemporaryDirectory() as base:
            root = Path(base).resolve()
            with ThreadPoolExecutor(max_workers=8) as pool:
                results = list(pool.map(lambda _: remote.create_project(str(root), "same")["outcome"], range(16)))
            self.assertEqual(results.count("created"), 1)
            self.assertEqual(results.count("exists"), 15)


if __name__ == "__main__":
    unittest.main()
