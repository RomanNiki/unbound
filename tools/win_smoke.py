#!/usr/bin/env python3
"""Reusable Linux-hosted Windows smoke runner for Unbound via Wine 10 + Windows .NET 10.

Runs an unpacked `unbound-windows-x86_64.zip` (or directory containing `unbound.exe`)
against a private copy of a Unity project inside a Wine prefix so Windows paths (`C:\\...`),
CoreCLR, CLI commands, headless MCP Edit+Play mode, Unbound Hub, and Vulkan windowed
rendering can all be verified end-to-end from Linux without touching the source project.

Usage:
    python3 tools/win_smoke.py --archive dist/unbound-windows-x86_64.zip --project /path/to/unity-project
    python3 tools/win_smoke.py --setup-wine --archive /path/to/unpacked --project /path/to/unity-project
"""

from __future__ import annotations

import argparse
import json
import os
import shutil
import signal
import struct
import subprocess
import sys
import threading
import time
import urllib.request
import zipfile
from dataclasses import dataclass
from pathlib import Path
from typing import Any


DEFAULT_DOTNET_VERSION = "10.0.0"
PNG_MAGIC = b"\x89PNG\r\n\x1a\n"


@dataclass
class StepResult:
    name: str
    seconds: float
    detail: str = ""


def default_cache_root() -> Path:
    xdg = os.environ.get("XDG_CACHE_HOME", "").strip()
    if xdg:
        return Path(xdg) / "unbound"
    return Path.home() / ".cache" / "unbound"


def default_wine_prefix() -> Path:
    env_prefix = os.environ.get("UNBOUND_WINE_PREFIX", "").strip()
    if env_prefix:
        return Path(env_prefix).expanduser()
    return default_cache_root() / "wine-win64"


def find_wine_binary() -> str:
    for name in ("wine64", "wine"):
        found = shutil.which(name)
        if found:
            return found
    raise RuntimeError("Neither 'wine64' nor 'wine' was found on PATH. Install Wine 10+ first.")


def to_wine_path(host_path: Path, wine_prefix: Path) -> str:
    resolved = host_path.resolve()
    drive_c = (wine_prefix / "drive_c").resolve()
    try:
        rel = resolved.relative_to(drive_c)
        return "C:\\" + str(rel).replace("/", "\\")
    except ValueError:
        return "Z:" + str(resolved).replace("/", "\\")


def verify_png(path: Path) -> tuple[int, int, int]:
    if not path.is_file():
        raise AssertionError(f"Expected screenshot PNG not found: {path}")
    data = path.read_bytes()
    if len(data) < 33 or not data.startswith(PNG_MAGIC):
        raise AssertionError(f"Invalid PNG file at {path} (size={len(data)} bytes)")
    chunk_type = data[12:16]
    if chunk_type != b"IHDR":
        raise AssertionError(f"Unexpected PNG header chunk {chunk_type!r} in {path}")
    width, height = struct.unpack(">II", data[16:24])
    if width == 0 or height == 0:
        raise AssertionError(f"Zero-sized PNG ({width}x{height}) at {path}")
    return width, height, len(data)


def setup_wine_prefix(wine_bin: str, wine_prefix: Path, dotnet_version: str) -> None:
    wine_prefix.mkdir(parents=True, exist_ok=True)
    env = os.environ.copy()
    env["WINEPREFIX"] = str(wine_prefix)
    env["WINEARCH"] = "win64"
    env.setdefault("WINEDEBUG", "-all")

    system_reg = wine_prefix / "system.reg"
    if not system_reg.is_file():
        wineboot = shutil.which("wineboot")
        cmd = [wineboot, "--init"] if wineboot else [wine_bin, "wineboot", "--init"]
        print(f"[setup] Initializing Wine prefix at {wine_prefix} ...", flush=True)
        subprocess.run(cmd, env=env, check=True)

    dotnet_dir = wine_prefix / "drive_c" / "Program Files" / "dotnet"
    dotnet_exe = dotnet_dir / "dotnet.exe"
    if not dotnet_exe.is_file():
        url = (
            f"https://builds.dotnet.microsoft.com/dotnet/Runtime/{dotnet_version}/"
            f"dotnet-runtime-{dotnet_version}-win-x64.zip"
        )
        cache_dir = default_cache_root() / "downloads"
        cache_dir.mkdir(parents=True, exist_ok=True)
        zip_path = cache_dir / f"dotnet-runtime-{dotnet_version}-win-x64.zip"
        if not zip_path.is_file():
            tmp_path = zip_path.with_suffix(".zip.part")
            print(f"[setup] Downloading Windows .NET {dotnet_version} runtime from {url} ...", flush=True)
            try:
                urllib.request.urlretrieve(url, tmp_path)
                tmp_path.replace(zip_path)
            except BaseException:
                if tmp_path.exists():
                    tmp_path.unlink()
                raise
        print(f"[setup] Extracting {zip_path.name} into {dotnet_dir} ...", flush=True)
        dotnet_dir.mkdir(parents=True, exist_ok=True)
        with zipfile.ZipFile(zip_path, "r") as zf:
            zf.extractall(dotnet_dir)
    if not dotnet_exe.is_file():
        raise RuntimeError(f"Windows .NET runtime installation missing expected binary: {dotnet_exe}")


def locate_or_unpack_unbound(archive_or_dir: Path, work_dir: Path) -> Path:
    if archive_or_dir.is_file() and archive_or_dir.suffix.lower() == ".zip":
        dest = work_dir / "unpacked"
        dest.mkdir(parents=True, exist_ok=True)
        with zipfile.ZipFile(archive_or_dir, "r") as zf:
            zf.extractall(dest)
        root = dest
    elif archive_or_dir.is_file() and archive_or_dir.name.lower() == "unbound.exe":
        return archive_or_dir
    elif archive_or_dir.is_dir():
        root = archive_or_dir
    else:
        raise FileNotFoundError(f"Archive or directory not found: {archive_or_dir}")

    candidates = [
        root / "unbound" / "bin" / "unbound.exe",
        root / "bin" / "unbound.exe",
        root / "unbound.exe",
    ]
    for candidate in candidates:
        if candidate.is_file():
            return candidate
    raise FileNotFoundError(
        f"Could not find unbound.exe under {root} (checked unbound/bin/unbound.exe, bin/unbound.exe, unbound.exe)"
    )


def copy_project_private(src_project: Path, dst_project: Path) -> None:
    src_root = src_project.resolve()
    if not (src_root / "Assets").is_dir() or not (src_root / "ProjectSettings").is_dir():
        raise FileNotFoundError(
            f"Project directory must contain Assets/ and ProjectSettings/: {src_project}"
        )

    root_only_ignores = {"library", "temp", "obj", "logs", "usersettings"}

    def ignore_entries(dirpath: str, names: list[str]) -> set[str]:
        ignored = {n for n in names if n == ".git"}
        if Path(dirpath).resolve() == src_root:
            ignored.update(n for n in names if n.lower() in root_only_ignores)
        return ignored

    shutil.copytree(src_root, dst_project, ignore=ignore_entries, symlinks=False)


def build_wine_env(wine_prefix: Path, unity_host: Path | None) -> dict[str, str]:
    env = os.environ.copy()
    env.pop("UNBOUND_PROJECT_DATA", None)
    env["WINEPREFIX"] = str(wine_prefix)
    env["WINEDEBUG"] = "-all"
    env["DOTNET_ROOT"] = r"C:\Program Files\dotnet"
    env["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1"
    env["DOTNET_NOLOGO"] = "1"
    if unity_host is not None:
        env["UNBOUND_UNITY"] = to_wine_path(unity_host, wine_prefix)
    else:
        env.pop("UNBOUND_UNITY", None)
    explicit_cache = os.environ.get("UNBOUND_CACHE", "").strip()
    if explicit_cache:
        host_cache = Path(explicit_cache).expanduser()
        env["UNBOUND_CACHE"] = to_wine_path(host_cache, wine_prefix)
    else:
        default_cache = default_cache_root()
        if default_cache.is_dir():
            env["UNBOUND_CACHE"] = to_wine_path(default_cache, wine_prefix)
        else:
            env.pop("UNBOUND_CACHE", None)
    return env


def run_wine_cmd(
    wine_bin: str,
    exe_win: str,
    args: list[str],
    env: dict[str, str],
    *,
    timeout: float,
    use_xvfb: bool = False,
) -> subprocess.CompletedProcess[str]:
    cmd: list[str] = []
    if use_xvfb:
        xvfb = shutil.which("xvfb-run")
        if not xvfb:
            raise RuntimeError("'xvfb-run' was not found on PATH (required for windowed smoke checks).")
        cmd.extend([xvfb, "-a", "-s", "-screen 0 1920x1080x24"])
    cmd.extend([wine_bin, exe_win, *args])
    proc = subprocess.run(
        cmd,
        env=env,
        capture_output=True,
        text=True,
        timeout=timeout,
    )
    if proc.returncode != 0:
        raise RuntimeError(
            f"Command failed (exit {proc.returncode}): {' '.join(cmd)}\n"
            f"--- stdout ---\n{proc.stdout[-4000:]}\n"
            f"--- stderr ---\n{proc.stderr[-4000:]}"
        )
    return proc


class WineMcpClient:
    """Minimal newline-delimited JSON-RPC 2.0 MCP stdio client."""

    def __init__(self, proc: subprocess.Popen[bytes]):
        self.proc = proc
        self._next_id = 1
        self.stderr_lines: list[str] = []
        self._stderr_thread = threading.Thread(target=self._drain_stderr, daemon=True)
        self._stderr_thread.start()

    def _drain_stderr(self) -> None:
        assert self.proc.stderr is not None
        for raw in self.proc.stderr:
            self.stderr_lines.append(raw.decode("utf-8", errors="replace").rstrip("\r\n"))

    def send(self, payload: dict[str, Any]) -> None:
        assert self.proc.stdin is not None
        line = (json.dumps(payload, separators=(",", ":")) + "\n").encode("utf-8")
        self.proc.stdin.write(line)
        self.proc.stdin.flush()

    def read_response(self, expected_id: int, timeout: float) -> dict[str, Any]:
        assert self.proc.stdout is not None
        deadline = time.monotonic() + timeout
        while True:
            remaining = deadline - time.monotonic()
            if remaining <= 0:
                raise TimeoutError(
                    f"Timed out waiting for MCP response id={expected_id}.\n"
                    + "Recent stderr:\n"
                    + "\n".join(self.stderr_lines[-40:])
                )
            box: list[bytes] = []
            err: list[BaseException] = []

            def _read_line() -> None:
                try:
                    box.append(self.proc.stdout.readline())  # type: ignore[union-attr]
                except BaseException as exc:
                    err.append(exc)

            t = threading.Thread(target=_read_line, daemon=True)
            t.start()
            t.join(remaining)
            if t.is_alive():
                raise TimeoutError(
                    f"Timed out reading MCP stdout for id={expected_id}.\n"
                    + "Recent stderr:\n"
                    + "\n".join(self.stderr_lines[-40:])
                )
            if err:
                raise err[0]
            raw = box[0]
            if not raw:
                raise RuntimeError(
                    f"EOF on MCP stdout waiting for id={expected_id} (exit={self.proc.poll()}).\n"
                    + "Recent stderr:\n"
                    + "\n".join(self.stderr_lines[-40:])
                )
            text = raw.decode("utf-8", errors="replace").strip()
            if not text:
                continue
            try:
                msg = json.loads(text)
            except json.JSONDecodeError as exc:
                raise AssertionError(f"Non-JSON line leaked onto MCP stdout: {text!r}") from exc
            if "id" not in msg:
                # Server-initiated JSON-RPC notification; ignore and keep reading.
                continue
            if msg.get("id") != expected_id:
                raise AssertionError(f"Expected MCP response id={expected_id}, got {msg!r}")
            return msg

    def request(self, method: str, params: dict[str, Any] | None = None, timeout: float = 120.0) -> dict[str, Any]:
        req_id = self._next_id
        self._next_id += 1
        payload: dict[str, Any] = {"jsonrpc": "2.0", "id": req_id, "method": method}
        if params is not None:
            payload["params"] = params
        self.send(payload)
        resp = self.read_response(req_id, timeout=timeout)
        if resp.get("error") is not None:
            raise RuntimeError(f"MCP JSON-RPC error for {method}: {resp['error']}")
        return resp["result"]

    def notify(self, method: str, params: dict[str, Any] | None = None) -> None:
        payload: dict[str, Any] = {"jsonrpc": "2.0", "method": method}
        if params is not None:
            payload["params"] = params
        self.send(payload)

    def call_tool(
        self,
        name: str,
        arguments: dict[str, Any] | None = None,
        timeout: float = 120.0,
    ) -> dict[str, Any]:
        res = self.request("tools/call", {"name": name, "arguments": arguments or {}}, timeout=timeout)
        if res.get("isError"):
            raise RuntimeError(f"MCP tool '{name}' returned error: {res}")
        content = res.get("content", [])
        texts = [c["text"] for c in content if c.get("type") == "text"]
        return json.loads(texts[0]) if texts else {}


def run_bare_hub_check(wine_bin: str, exe_win: str, env: dict[str, str], hold_seconds: float = 4.0) -> None:
    xvfb = shutil.which("xvfb-run")
    if not xvfb:
        raise RuntimeError("'xvfb-run' was not found on PATH (required for bare Hub smoke check).")
    cmd = [xvfb, "-a", "-s", "-screen 0 1920x1080x24", wine_bin, exe_win]
    proc = subprocess.Popen(
        cmd,
        env=env,
        stdout=subprocess.PIPE,
        stderr=subprocess.PIPE,
        text=True,
        start_new_session=True,
    )
    try:
        deadline = time.monotonic() + hold_seconds
        while time.monotonic() < deadline:
            rc = proc.poll()
            if rc is not None:
                out, err = proc.communicate(timeout=5)
                raise RuntimeError(
                    f"Bare `unbound.exe` exited prematurely with code {rc} instead of opening Hub.\n"
                    f"--- stdout ---\n{out[-3000:]}\n--- stderr ---\n{err[-3000:]}"
                )
            time.sleep(0.25)
    finally:
        if proc.poll() is None:
            try:
                os.killpg(proc.pid, signal.SIGTERM)
            except ProcessLookupError:
                pass
            try:
                _, err = proc.communicate(timeout=10)
            except subprocess.TimeoutExpired:
                try:
                    os.killpg(proc.pid, signal.SIGKILL)
                except ProcessLookupError:
                    pass
                _, err = proc.communicate(timeout=5)
            if "panicked at" in err or "thread '" in err and "panicked" in err:
                raise RuntimeError(f"Panic detected during bare `unbound.exe` Hub startup:\n{err[-3000:]}")


def run_mcp_smoke(
    wine_bin: str,
    exe_win: str,
    project_win: str,
    pdata_win: str,
    editor_png_host: Path,
    game_png_host: Path,
    wine_prefix: Path,
    env: dict[str, str],
    scene: str | None,
    timeout: float,
) -> None:
    cmd = [
        wine_bin,
        exe_win,
        "edit",
        "-p",
        project_win,
        "--project-data",
        pdata_win,
        "--headless",
        "--mcp-stdio",
    ]
    if scene:
        cmd.extend(["--scene", scene])

    proc = subprocess.Popen(
        cmd,
        env=env,
        stdin=subprocess.PIPE,
        stdout=subprocess.PIPE,
        stderr=subprocess.PIPE,
    )
    client = WineMcpClient(proc)
    body_ok = False
    try:
        client.request(
            "initialize",
            {
                "protocolVersion": "2025-03-26",
                "capabilities": {},
                "clientInfo": {"name": "unbound-win-smoke", "version": "1.0"},
            },
            timeout=timeout,
        )
        client.notify("notifications/initialized")

        deadline = time.monotonic() + timeout
        status: dict[str, Any] | None = None
        while time.monotonic() < deadline:
            status = client.call_tool("session_status", timeout=min(60.0, timeout))
            if status.get("phase") == "edit":
                break
            time.sleep(0.3)
        if not status or status.get("phase") != "edit":
            raise RuntimeError(f"MCP session did not reach Edit phase: {status}")

        client.call_tool(
            "screenshot",
            {
                "source": "editor_camera",
                "width": 640,
                "height": 360,
                "savePath": to_wine_path(editor_png_host, wine_prefix),
            },
            timeout=timeout,
        )
        verify_png(editor_png_host)

        play_res = client.call_tool("play_enter", timeout=timeout)
        if not play_res.get("isPlaying"):
            raise AssertionError(f"play_enter did not enter Play mode: {play_res}")

        step_res = client.call_tool("play_step", {"frames": 60}, timeout=timeout)
        if not step_res.get("stepped"):
            raise AssertionError(f"play_step did not confirm stepped frames: {step_res}")

        client.call_tool(
            "screenshot",
            {
                "source": "game_view",
                "width": 640,
                "height": 360,
                "savePath": to_wine_path(game_png_host, wine_prefix),
            },
            timeout=timeout,
        )
        verify_png(game_png_host)

        console = client.call_tool(
            "console_read",
            {"levels": ["error", "exception", "assert"]},
            timeout=min(60.0, timeout),
        )
        entries = console.get("entries") or []
        filtered = int(console.get("filtered", len(entries)))
        if filtered != 0 or len(entries) != 0:
            raise AssertionError(
                f"Expected 0 errors/exceptions in Play mode, found {filtered}: {entries[:10]}"
            )

        stop_res = client.call_tool("play_stop", timeout=timeout)
        if stop_res.get("isPlaying"):
            raise AssertionError(f"play_stop did not exit Play mode: {stop_res}")

        try:
            client.call_tool("session_close", {"discard": True}, timeout=30.0)
        except Exception:
            pass
        body_ok = True
    finally:
        if proc.stdin is not None:
            try:
                proc.stdin.close()
            except OSError:
                pass
        try:
            rc = proc.wait(timeout=30)
        except subprocess.TimeoutExpired:
            proc.terminate()
            try:
                rc = proc.wait(timeout=10)
            except subprocess.TimeoutExpired:
                proc.kill()
                rc = proc.wait(timeout=5)
        if body_ok and rc != 0:
            raise RuntimeError(
                f"MCP stdio process exited with code {rc}.\n"
                + "Recent stderr:\n"
                + "\n".join(client.stderr_lines[-40:])
            )


def parse_args(argv: list[str]) -> argparse.Namespace:
    parser = argparse.ArgumentParser(
        description="Run Unbound Windows x86_64 smoke tests under Wine 10 + Windows .NET 10."
    )
    parser.add_argument(
        "--archive",
        required=True,
        type=Path,
        help="Path to unbound-windows-x86_64.zip, unpacked directory, or unbound.exe.",
    )
    parser.add_argument(
        "--project",
        required=True,
        type=Path,
        help="Path to a Unity project (copied privately into the Wine prefix; never modified).",
    )
    parser.add_argument(
        "--wine-prefix",
        type=Path,
        default=default_wine_prefix(),
        help="Wine prefix directory (default: $UNBOUND_WINE_PREFIX or ~/.cache/unbound/wine-win64).",
    )
    parser.add_argument(
        "--setup-wine",
        action="store_true",
        help="Initialize the Wine prefix and download/install Windows .NET 10 runtime if absent.",
    )
    parser.add_argument(
        "--dotnet-version",
        default=DEFAULT_DOTNET_VERSION,
        help=f"Windows .NET runtime version installed by --setup-wine (default: {DEFAULT_DOTNET_VERSION}).",
    )
    parser.add_argument(
        "--unity",
        type=Path,
        default=None,
        help="Optional Unity installation (or Editor/Data) path exposed to unbound.exe via UNBOUND_UNITY.",
    )
    parser.add_argument(
        "--scene",
        default=None,
        help="Optional scene asset path (e.g. Assets/Scenes/Main.unity) for edit/run checks.",
    )
    parser.add_argument(
        "--out-dir",
        type=Path,
        default=None,
        help="Directory to store captured PNG screenshots (default: ~/.cache/unbound/win-smoke-<timestamp>).",
    )
    parser.add_argument(
        "--timeout",
        type=float,
        default=300.0,
        help="Per-step timeout in seconds (default: 300).",
    )
    parser.add_argument(
        "--keep-workdir",
        action="store_true",
        help="Keep the temporary project copy and unpacked archive inside the Wine prefix.",
    )
    return parser.parse_args(argv)


def main(argv: list[str] | None = None) -> int:
    args = parse_args(argv if argv is not None else sys.argv[1:])

    wine_bin = find_wine_binary()
    wine_prefix = args.wine_prefix.expanduser().resolve()
    dotnet_exe = wine_prefix / "drive_c" / "Program Files" / "dotnet" / "dotnet.exe"

    if args.setup_wine:
        setup_wine_prefix(wine_bin, wine_prefix, args.dotnet_version)
    else:
        if not (wine_prefix / "system.reg").is_file() or not dotnet_exe.is_file():
            raise RuntimeError(
                f"Wine prefix at {wine_prefix} is missing Wine initialization or Windows .NET 10 "
                f"({dotnet_exe}). Re-run with --setup-wine to prepare it automatically."
            )

    stamp = time.strftime("%Y%m%d-%H%M%S")
    out_dir = (args.out_dir or (default_cache_root() / f"win-smoke-{stamp}")).expanduser().resolve()
    out_dir.mkdir(parents=True, exist_ok=True)

    work_dir = wine_prefix / "drive_c" / f"unbound-smoke-{stamp}-{os.getpid()}"
    work_dir.mkdir(parents=True, exist_ok=True)

    unity_host: Path | None = args.unity
    if unity_host is None and os.environ.get("UNBOUND_UNITY", "").strip():
        unity_host = Path(os.environ["UNBOUND_UNITY"]).expanduser()

    results: list[StepResult] = []
    screenshots: dict[str, Path] = {}

    def record_step(name: str, fn) -> None:
        print(f"==> [{name}] running...", flush=True)
        t0 = time.monotonic()
        detail = fn() or ""
        dt = time.monotonic() - t0
        results.append(StepResult(name=name, seconds=dt, detail=detail))
        suffix = f" ({detail})" if detail else ""
        print(f"<== [{name}] OK in {dt:.2f}s{suffix}", flush=True)

    try:
        exe_host = locate_or_unpack_unbound(args.archive.expanduser().resolve(), work_dir)
        project_copy = work_dir / "project"
        pdata_dir = work_dir / "pdata"
        shots_work = work_dir / "shots"
        shots_work.mkdir(parents=True, exist_ok=True)

        print(f"[prep] Copying project privately to {project_copy} ...", flush=True)
        copy_project_private(args.project.expanduser().resolve(), project_copy)

        exe_win = to_wine_path(exe_host, wine_prefix)
        project_win = to_wine_path(project_copy, wine_prefix)
        pdata_win = to_wine_path(pdata_dir, wine_prefix)
        env = build_wine_env(wine_prefix, unity_host)

        def save_shot(label: str, work_png: Path) -> str:
            w, h, size = verify_png(work_png)
            dest = out_dir / work_png.name
            shutil.copy2(work_png, dest)
            screenshots[label] = dest
            return f"{w}x{h}, {size} bytes -> {dest}"

        # 1. Version
        def step_version() -> str:
            proc = run_wine_cmd(wine_bin, exe_win, ["--version"], env, timeout=args.timeout)
            version_line = proc.stdout.strip().splitlines()[0] if proc.stdout.strip() else ""
            if "unbound" not in version_line.lower():
                raise AssertionError(f"Unexpected --version output: {proc.stdout!r}")
            return version_line

        record_step("version", step_version)

        # 2a. Bare unbound.exe (no args -> Hub)
        record_step("hub-bare", lambda: run_bare_hub_check(wine_bin, exe_win, env))

        # 2b. Explicit Hub screenshot under Xvfb
        def step_hub_shot() -> str:
            shot = shots_work / "hub-smoke.png"
            run_wine_cmd(
                wine_bin,
                exe_win,
                [
                    "edit",
                    "--hub",
                    "--force-vulkan",
                    "--frames",
                    "10",
                    "--screenshot",
                    to_wine_path(shot, wine_prefix),
                ],
                env,
                timeout=args.timeout,
                use_xvfb=True,
            )
            return save_shot("hub", shot)

        record_step("hub-screenshot", step_hub_shot)

        # 3. CLI commands: info, doctor, compile, shaders
        for subcmd in ("info", "doctor", "compile", "shaders"):
            def _make_cli(sc: str):
                def _run() -> str:
                    run_wine_cmd(
                        wine_bin,
                        exe_win,
                        [sc, "-p", project_win, "--project-data", pdata_win],
                        env,
                        timeout=args.timeout,
                    )
                    return f"unbound.exe {sc}"
                return _run

            record_step(f"cli-{subcmd}", _make_cli(subcmd))

        # 4. Headless Edit + Play Mode via MCP stdio
        def step_mcp() -> str:
            editor_shot = shots_work / "mcp-editor-camera.png"
            game_shot = shots_work / "mcp-game-view.png"
            run_mcp_smoke(
                wine_bin,
                exe_win,
                project_win,
                pdata_win,
                editor_shot,
                game_shot,
                wine_prefix,
                env,
                args.scene,
                args.timeout,
            )
            ed_info = save_shot("mcp_editor_camera", editor_shot)
            gv_info = save_shot("mcp_game_view", game_shot)
            return f"0 errors; editor={ed_info}; game={gv_info}"

        record_step("mcp-edit-play", step_mcp)

        # 5a. Windowed Edit mode under Xvfb
        def step_windowed_edit() -> str:
            shot = shots_work / "window-edit.png"
            edit_args = [
                "edit",
                "-p",
                project_win,
                "--project-data",
                pdata_win,
                "--force-vulkan",
                "--size",
                "1600x900",
                "--frames",
                "20",
                "--screenshot",
                to_wine_path(shot, wine_prefix),
            ]
            if args.scene:
                edit_args.extend(["--scene", args.scene])
            run_wine_cmd(wine_bin, exe_win, edit_args, env, timeout=args.timeout, use_xvfb=True)
            return save_shot("window_edit", shot)

        record_step("windowed-edit", step_windowed_edit)

        # 5b. Windowed Run mode under Xvfb
        def step_windowed_run() -> str:
            shot = shots_work / "window-run.png"
            run_args = [
                "run",
                "-p",
                project_win,
                "--project-data",
                pdata_win,
                "--force-vulkan",
                "--size",
                "1280x720",
                "--frames",
                "60",
                "--screenshot",
                to_wine_path(shot, wine_prefix),
            ]
            if args.scene:
                run_args.extend(["--scene", args.scene])
            run_wine_cmd(wine_bin, exe_win, run_args, env, timeout=args.timeout, use_xvfb=True)
            return save_shot("window_run", shot)

        record_step("windowed-run", step_windowed_run)

    finally:
        if not args.keep_workdir and work_dir.exists():
            shutil.rmtree(work_dir, ignore_errors=True)

    total = sum(r.seconds for r in results)
    print("\n=== Windows Smoke Summary ===")
    for r in results:
        print(f"  PASS  {r.name:<18} {r.seconds:6.2f}s  {r.detail}")
    print(f"Total: {len(results)} checks passed in {total:.2f}s")
    if screenshots:
        print("Screenshots:")
        for label, path in screenshots.items():
            print(f"  {label:<18} {path}")
    return 0


if __name__ == "__main__":
    try:
        raise SystemExit(main())
    except Exception as exc:
        print(f"ERROR: {exc}", file=sys.stderr)
        raise SystemExit(1)
