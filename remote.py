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


def main(request):
    action = request["action"]
    if action == "projects":
        root = root_path(request["root"])
        print(json.dumps(sorted(p.name for p in root.iterdir() if p.is_dir())))
        return 0

    # These settings can otherwise select a different inherited session/socket.
    for key in ("HERDR_SESSION", "HERDR_SOCKET_PATH", "HERDR_ENV"):
        os.environ.pop(key, None)
    binary = herdr_binary()
    if action == "sessions":
        version = subprocess.check_output([binary, "--version"], text=True).strip()
        print(json.dumps({"sessions": session_list(binary),
                          "canAttach": version in CLIENT_VERSIONS,
                          "version": version}))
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
        enter_project(root_path(request["root"]), request["project"])
        return create(binary, request["names"])
    raise ValueError("未対応の操作です。")


if __name__ == "__main__":
    try:
        sys.exit(main(json.loads(base64.b64decode(sys.argv[1]))))
    except (OSError, ValueError, RuntimeError, subprocess.SubprocessError) as error:
        print(error, file=sys.stderr)
        sys.exit(1)
