import base64
import fcntl
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import sys

# These release sources route --session NAME client straight to the
# existing client socket. The private entry point must be reviewed per release.
CLIENT_VERSIONS = {"herdr 0.6.10", "herdr 0.7.0", "herdr 0.8.0",
                   "herdr 0.9.0", "herdr 0.9.4", "herdr 0.9.5"}


# Reviewed session stop targeting and JSON response in this release.
STOP_VERSIONS = {"herdr 0.9.5"}
DELETE_VERSIONS = {"herdr 0.9.5"}


def herdr_binary():
    binary = shutil.which("herdr")
    if binary is None:
        binary = Path.home() / ".local/bin/herdr"
        if not binary.is_file() or not os.access(binary, os.X_OK):
            raise RuntimeError("herdr が見つかりません。WSL の PATH を確認してください。")
    return str(Path(binary).resolve(strict=True))


def session_list(binary):
    output = subprocess.check_output([binary, "session", "list", "--json"])
    data = json.loads(output)
    if isinstance(data, dict):
        data = data.get("sessions")
    if not isinstance(data, list) or any(
        not isinstance(row, dict)
        or not isinstance(row.get("name"), str)
        or not isinstance(row.get("running"), bool)
        for row in data
    ):
        raise RuntimeError("herdr のセッション一覧の形式に対応していません。")
    return data


def root_path(value):
    if not (value.startswith("/") or value == "~" or value.startswith("~/")):
        raise ValueError("検索ルートは絶対パスか ~/ で指定してください。")
    return Path(value).expanduser().resolve(strict=True)


def enter_project(root, name):
    if not name or name in (".", "..") or "/" in name:
        raise ValueError("無効なプロジェクト名です。")
    project = (root / name).resolve(strict=True)
    if not project.is_relative_to(root) or project == root:
        raise ValueError("プロジェクトが検索ルートの外にあります。")
    flags = os.O_RDONLY | os.O_DIRECTORY | os.O_NOFOLLOW
    fd = os.open(root, flags)
    try:
        # Traverse the resolved path relative to the opened root and refuse
        # symlink substitutions while opening each component.
        for part in project.relative_to(root).parts:
            child = os.open(part, flags, dir_fd=fd)
            os.close(fd)
            fd = child
        os.fchdir(fd)
    finally:
        os.close(fd)


def check_project(root, name):
    """Reports whether an existing project folder can be opened. Never creates it."""
    try:
        enter_project(root, name)
    except (FileNotFoundError, NotADirectoryError):
        return "missing"
    return "ok"


def open_project(root, name):
    try:
        enter_project(root, name)
    except (FileNotFoundError, NotADirectoryError):
        raise RuntimeError(f"選択したフォルダ「{name}」が見つかりません。ランチャーで一覧を更新してください。") from None


def folder_name_problem(name):
    """Returns why a new project folder name is refused, or None."""
    if not isinstance(name, str) or name == "":
        return "フォルダ名を入力してください。"
    if name in (".", ".."):
        return "「.」と「..」はフォルダ名に使えません。"
    if "/" in name or "\\" in name:
        return "フォルダ名にパス区切り（/ や \\）は使えません。"
    if any(ord(c) < 32 or ord(c) == 127 for c in name):
        return "フォルダ名に制御文字は使えません。"
    if name != name.strip():
        return "フォルダ名の先頭と末尾に空白は使えません。"
    if len(name.encode("utf-8")) > 255:
        return "フォルダ名が長すぎます。"
    return None


def create_project(root_value, name):
    """Creates one new folder directly under the search root. Never reuses an existing entry."""
    problem = folder_name_problem(name)
    if problem is not None:
        return {"outcome": "invalid", "message": problem}
    try:
        root = root_path(root_value)
        fd = os.open(root, os.O_RDONLY | os.O_DIRECTORY)
    except (OSError, ValueError) as error:
        return {"outcome": "failed", "message": f"検索ルートを開けません: {error}"}
    try:
        # mkdir is atomic: an existing file, folder or symlink of that name is
        # never replaced, and concurrent requests create the folder only once.
        os.mkdir(name, 0o777, dir_fd=fd)
    except FileExistsError:
        return {"outcome": "exists", "path": str(root / name)}
    except OSError as error:
        return {"outcome": "failed", "message": f"フォルダを作成できません: {error}"}
    finally:
        os.close(fd)
    return {"outcome": "created", "path": str(root / name)}


def create(binary, names):
    lock_dir = Path.home() / ".cache/herdr-ssh-launcher"
    lock_dir.mkdir(mode=0o700, parents=True, exist_ok=True)
    for name in names:
        if re.fullmatch(r"[a-zA-Z0-9_-]{1,64}", name) is None or name == "default":
            raise ValueError("無効なセッション名です。")
        with (lock_dir / name).open("a") as lock:
            try:
                fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
            except BlockingIOError:
                continue
            if any(row["name"] == name for row in session_list(binary)):
                continue
            print(f"起動を要求したセッション: {name}", flush=True)
            return subprocess.call([binary, "--session", name])
    raise RuntimeError("生成名が競合しました。もう一度操作してください。")


def stop_session(binary, name):
    if re.fullmatch(r"[a-zA-Z0-9._-]{1,64}", name) is None or name in (".", ".."):
        raise ValueError("無効なセッション名です。")
    version = subprocess.check_output([binary, "--version"], text=True).strip()
    if version not in STOP_VERSIONS:
        raise RuntimeError(f"停止を確認していないバージョンです: {version}")

    lock_dir = Path.home() / ".cache/herdr-ssh-launcher/stop"
    lock_dir.mkdir(mode=0o700, parents=True, exist_ok=True)
    with (lock_dir / name).open("a") as lock:
        try:
            fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
        except BlockingIOError:
            return "busy"

        target = next((row for row in session_list(binary) if row["name"] == name), None)
        if target is not None and target.get("connection_error"):
            raise RuntimeError("対象セッションの稼働状態を確認できません。")
        if target is None or not target["running"]:
            return "gone"
        if target.get("default") is not (name == "default"):
            raise RuntimeError("既定セッションの識別情報が一致しません。")

        # End option parsing so a valid name such as --session is a literal target.
        result = subprocess.run(
            [binary, "session", "stop", "--json", "--", name],
            stdout=subprocess.PIPE, text=True,
        )
        if result.returncode != 0:
            raise RuntimeError(f"herdr の停止コマンドが終了しました ({result.returncode})。{result.stdout.strip()}")
        response = json.loads(result.stdout)
        if isinstance(response, dict) and response.get("stopped") is True:
            session = response.get("session")
            if (isinstance(session, dict) and session.get("name") == name
                    and session.get("default") is (name == "default")
                    and session.get("running") is False and not session.get("connection_error")):
                return "stopped"
        raise RuntimeError("herdr の停止結果を確認できません。")


def delete_session(binary, name):
    if re.fullmatch(r"[a-zA-Z0-9._-]{1,64}", name) is None or name in (".", "..", "default"):
        raise ValueError("削除できないセッション名です。")
    version = subprocess.check_output([binary, "--version"], text=True).strip()
    if version not in DELETE_VERSIONS:
        raise RuntimeError(f"削除を確認していないバージョンです: {version}")

    # Serialize destructive operations with the existing stop operation.
    lock_dir = Path.home() / ".cache/herdr-ssh-launcher/stop"
    lock_dir.mkdir(mode=0o700, parents=True, exist_ok=True)
    with (lock_dir / name).open("a") as lock:
        try:
            fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
        except BlockingIOError:
            return "busy"

        target = next((row for row in session_list(binary) if row["name"] == name), None)
        if target is None:
            return "gone"
        if target.get("default") is not False or target.get("connection_error") is not None:
            return "unknown"
        if target["running"]:
            return "running"

        result = subprocess.run(
            [binary, "session", "delete", "--json", "--", name],
            stdout=subprocess.PIPE, text=True,
        )
        if result.returncode != 0:
            raise RuntimeError(f"herdr の削除コマンドが終了しました ({result.returncode})。{result.stdout.strip()}")
        response = json.loads(result.stdout)
        session = response.get("session") if isinstance(response, dict) else None
        if (not isinstance(session, dict) or response.get("deleted") is not True
                or session.get("name") != name or session.get("default") is not False
                or session.get("running") is not False or session.get("connection_error") is not None):
            raise RuntimeError("herdr の削除結果を確認できません。")
        if any(row["name"] == name for row in session_list(binary)):
            raise RuntimeError("対象が引き続き一覧に表示されています。")
        return "deleted"


def main(request):
    action = request["action"]
    if action == "projects":
        root = root_path(request["root"])
        print(json.dumps(sorted(p.name for p in root.iterdir() if p.is_dir())))
        return 0
    if action == "create_project":
        print(json.dumps(create_project(request["root"], request["name"])))
        return 0
    if action == "check_project":
        print(json.dumps({"outcome": check_project(root_path(request["root"]), request["project"])}))
        return 0

    # These settings can otherwise select a different inherited session/socket.
    for key in ("HERDR_SESSION", "HERDR_SOCKET_PATH", "HERDR_ENV"):
        os.environ.pop(key, None)
    binary = herdr_binary()
    if action == "sessions":
        version = subprocess.check_output([binary, "--version"], text=True).strip()
        print(json.dumps({"sessions": session_list(binary),
                          "canAttach": version in CLIENT_VERSIONS,
                          "canStop": version in STOP_VERSIONS,
                          "canDelete": version in DELETE_VERSIONS,
                          "version": version}))
        return 0
    if action == "stop":
        print(json.dumps({"outcome": stop_session(binary, request["name"])}))
        return 0
    if action == "delete":
        print(json.dumps({"outcome": delete_session(binary, request["name"])}))
        return 0
    if action == "attach":
        version = subprocess.check_output([binary, "--version"], text=True).strip()
        if version not in CLIENT_VERSIONS:
            raise RuntimeError(f"既存限定の接続を確認していないバージョンです: {version}")
        name = request["name"]
        if re.fullmatch(r"[a-zA-Z0-9._-]{1,64}", name) is None or name in (".", ".."):
            raise ValueError("無効なセッション名です。")
        if not any(r["name"] == name and r["running"] for r in session_list(binary)):
            raise RuntimeError("対象セッションが終了しました。一覧を更新してください。")
        return subprocess.call([binary, "--session", name, "client"])
    if action == "create":
        open_project(root_path(request["root"]), request["project"])
        return create(binary, request["names"])
    raise ValueError("未対応の操作です。")


if __name__ == "__main__":
    try:
        sys.exit(main(json.loads(base64.b64decode(sys.argv[1]))))
    except (OSError, ValueError, RuntimeError, subprocess.SubprocessError) as error:
        print(error, file=sys.stderr)
        sys.exit(1)
