#!/usr/bin/env python3
"""
End-to-end test suite for `unbound edit` (Interactive Edit Mode + Rust-hosted MCP server)
covering all 9 specification areas over both `--mcp-stdio` and `--mcp-http`, plus optional
real Unity 6000.0.71f1 Editor `-batchmode -quit` round-trip verification.

Usage:
    python3 tests/test_edit_mcp.py [--unbound target/release/unbound] [--unity-roundtrip]
"""

from __future__ import annotations

import argparse
import base64
import json
import os
import re
import shutil
import socket
import stat
import struct
import subprocess
import sys
import tempfile
import threading
import time
import urllib.error
import urllib.parse
import urllib.request
import zlib
from pathlib import Path


DEFAULT_MAC_UNITY = Path("/Applications/Unity/Hub/Editor/6000.0.71f1/Unity.app/Contents/MacOS/Unity")
DEFAULT_LINUX_UNITY = Path.home() / "Unity/Hub/Editor/6000.0.71f1/Editor/Unity"


class McpStdioClient:
    """Strict newline-delimited JSON-RPC 2.0 MCP client over stdin/stdout."""

    def __init__(self, proc: subprocess.Popen[bytes]):
        self.proc = proc
        self._next_id = 1
        self.tool_schemas: dict[str, dict] = {}
        self.stderr_lines: list[str] = []
        self.http_url: str | None = None
        self.http_session_file: Path | None = None
        self._http_ready = threading.Event()
        self._stderr_thread = threading.Thread(target=self._drain_stderr, daemon=True)
        self._stderr_thread.start()

    def _drain_stderr(self) -> None:
        assert self.proc.stderr is not None
        for raw in self.proc.stderr:
            line = raw.decode("utf-8", errors="replace").rstrip("\r\n")
            self.stderr_lines.append(line)
            m = re.search(r"MCP HTTP listening on (http://\S+)", line)
            if m:
                self.http_url = m.group(1)
            m_sf = re.search(r"MCP HTTP session file: (.+)$", line)
            if m_sf:
                self.http_session_file = Path(m_sf.group(1).strip())
            if self.http_url and self.http_session_file:
                self._http_ready.set()

    def wait_for_http_session(self, timeout: float = 30.0) -> tuple[str, Path]:
        if not self._http_ready.wait(timeout):
            raise RuntimeError(
                "Timed out waiting for MCP HTTP URL and session file on stderr.\n"
                + "\n".join(self.stderr_lines[-40:])
            )
        assert self.http_url is not None
        assert self.http_session_file is not None
        return self.http_url, self.http_session_file

    def send_raw(self, obj: dict) -> None:
        assert self.proc.stdin is not None
        line = (json.dumps(obj, separators=(",", ":")) + "\n").encode("utf-8")
        self.proc.stdin.write(line)
        self.proc.stdin.flush()

    def read_response(self, expected_id: int, timeout: float = 60.0) -> dict:
        assert self.proc.stdout is not None
        result_box: list[bytes] = []
        err_box: list[BaseException] = []

        def reader() -> None:
            try:
                line = self.proc.stdout.readline()  # type: ignore[union-attr]
                result_box.append(line)
            except BaseException as exc:
                err_box.append(exc)

        t = threading.Thread(target=reader, daemon=True)
        t.start()
        t.join(timeout)
        if t.is_alive():
            raise TimeoutError(
                f"Timed out waiting for JSON-RPC response id={expected_id}.\n"
                + "Recent stderr:\n"
                + "\n".join(self.stderr_lines[-30:])
            )
        if err_box:
            raise err_box[0]
        raw = result_box[0]
        if not raw:
            raise RuntimeError(
                f"EOF on stdout waiting for id={expected_id} (returncode={self.proc.poll()}).\n"
                + "Recent stderr:\n"
                + "\n".join(self.stderr_lines[-40:])
            )
        text = raw.decode("utf-8")
        try:
            msg = json.loads(text)
        except json.JSONDecodeError as exc:
            raise AssertionError(
                f"Non-JSON line leaked onto MCP stdout: {text!r}"
            ) from exc
        if msg.get("id") != expected_id:
            raise AssertionError(f"Expected response id={expected_id}, got {msg!r}")
        return msg

    def request(self, method: str, params: dict | None = None, timeout: float = 60.0) -> dict:
        req_id = self._next_id
        self._next_id += 1
        payload: dict = {"jsonrpc": "2.0", "id": req_id, "method": method}
        if params is not None:
            payload["params"] = params
        self.send_raw(payload)
        resp = self.read_response(req_id, timeout=timeout)
        if "error" in resp and resp["error"] is not None:
            raise RuntimeError(f"JSON-RPC error for {method}: {resp['error']}")
        return resp["result"]

    def notify(self, method: str, params: dict | None = None) -> None:
        payload: dict = {"jsonrpc": "2.0", "method": method}
        if params is not None:
            payload["params"] = params
        self.send_raw(payload)

    def _validate_against_schema(self, name: str, arguments: dict) -> None:
        schema = self.tool_schemas.get(name)
        if not schema:
            return
        props = schema.get("properties", {})
        for req_key in schema.get("required", []):
            assert req_key in arguments, f"Tool '{name}' missing schema-required key '{req_key}'"
        if schema.get("additionalProperties") is False:
            unknown = set(arguments.keys()) - set(props.keys())
            assert not unknown, f"Tool '{name}' passed keys not in tools/list schema: {unknown}"
        for k, v in arguments.items():
            ps = props.get(k)
            if ps and "enum" in ps and v is not None:
                assert v in ps["enum"], f"Tool '{name}' param '{k}'={v!r} not in schema enum {ps['enum']}"

    def call_tool(self, name: str, arguments: dict | None = None, expect_error: bool = False, timeout: float = 60.0):
        args = arguments or {}
        if not expect_error:
            self._validate_against_schema(name, args)
        res = self.request(
            "tools/call",
            {"name": name, "arguments": args},
            timeout=timeout,
        )
        is_err = bool(res.get("isError", False))
        content = res.get("content", [])
        if expect_error:
            assert is_err, f"Expected tool '{name}' to return isError=true, got: {res}"
            text = next((c["text"] for c in content if c.get("type") == "text"), "{}")
            return json.loads(text)
        assert not is_err, f"Tool '{name}' failed unexpectedly: {res}"
        images = [c for c in content if c.get("type") == "image"]
        texts = [c["text"] for c in content if c.get("type") == "text"]
        parsed_text = json.loads(texts[0]) if texts else {}
        if images:
            return {"image": images[0], "metadata": parsed_text}
        return parsed_text


def http_jsonrpc(
    url: str,
    method: str,
    params: dict | None = None,
    req_id: int | None = 1,
    session_id: str | None = None,
    auth_token: str | None = None,
    extra_headers: dict[str, str] | None = None,
):
    payload: dict = {"jsonrpc": "2.0", "method": method}
    if req_id is not None:
        payload["id"] = req_id
    if params is not None:
        payload["params"] = params
    body = json.dumps(payload).encode("utf-8")
    headers = {"Content-Type": "application/json", "Accept": "application/json"}
    if auth_token:
        headers["Authorization"] = f"Bearer {auth_token}"
    if session_id:
        headers["Mcp-Session-Id"] = session_id
    if extra_headers:
        headers.update(extra_headers)
    req = urllib.request.Request(url, data=body, headers=headers, method="POST")
    with urllib.request.urlopen(req, timeout=20) as resp:
        sid = resp.headers.get("Mcp-Session-Id")
        raw = resp.read().decode("utf-8")
        if resp.status == 202:
            assert raw == "", f"Expected empty body for 202 Accepted notification, got: {raw!r}"
            return None, sid
        return json.loads(raw), sid


def raw_http_status(host: str, port: int, method: str, path: str, headers: dict[str, str], body: str = "") -> int:
    """Sends a raw HTTP/1.1 request so tests can exercise arbitrary Host/Origin headers."""
    lines = [f"{method} {path} HTTP/1.1"]
    for k, v in headers.items():
        lines.append(f"{k}: {v}")
    lines.append("Connection: close")
    lines.append(f"Content-Length: {len(body.encode('utf-8'))}")
    payload = ("\r\n".join(lines) + "\r\n\r\n" + body).encode("utf-8")
    with socket.create_connection((host, port), timeout=10) as sock:
        sock.sendall(payload)
        chunks = []
        while True:
            data = sock.recv(4096)
            if not data:
                break
            chunks.append(data)
    head = b"".join(chunks).split(b"\r\n", 1)[0].decode("ascii", errors="replace")
    return int(head.split()[1])


def write_test_png(path: Path, width: int, height: int, pixel_fn) -> None:
    """Writes an RGBA PNG image with pure stdlib zlib/struct (no external deps)."""
    def chunk(tag: bytes, data: bytes) -> bytes:
        crc = zlib.crc32(tag + data) & 0xFFFFFFFF
        return struct.pack(">I", len(data)) + tag + data + struct.pack(">I", crc)

    raw = bytearray()
    for y in range(height):
        raw.append(0)
        for x in range(width):
            r, g, b, a = pixel_fn(x, y)
            raw.extend((r & 0xFF, g & 0xFF, b & 0xFF, a & 0xFF))
    ihdr = struct.pack(">IIBBBBB", width, height, 8, 6, 0, 0, 0)
    png = (
        b"\x89PNG\r\n\x1a\n"
        + chunk(b"IHDR", ihdr)
        + chunk(b"IDAT", zlib.compress(bytes(raw), 6))
        + chunk(b"IEND", b"")
    )
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_bytes(png)


def create_test_project(project_dir: Path) -> None:
    (project_dir / "Assets/Art").mkdir(parents=True)
    (project_dir / "Assets/Scripts").mkdir(parents=True)
    (project_dir / "Assets/Editor").mkdir(parents=True)
    (project_dir / "Assets/Scenes").mkdir(parents=True)
    (project_dir / "Assets/Tests/Editor").mkdir(parents=True)
    (project_dir / "Assets/Tests/Runtime").mkdir(parents=True)
    (project_dir / "Packages").mkdir(parents=True)
    (project_dir / "ProjectSettings").mkdir(parents=True)

    (project_dir / "ProjectSettings/ProjectVersion.txt").write_text(
        "m_EditorVersion: 6000.0.71f1\n"
        "m_EditorVersionWithRevision: 6000.0.71f1 (000000000000)\n",
        encoding="utf-8",
    )

    # Seed baseline Unity 6000.0 ProjectSettings assets (TagManager, ProjectSettings, EditorSettings)
    # from the repo's minimal testrunner fixture so PlayerSettings & TagManager persist cleanly.
    repo_root = Path(__file__).resolve().parent.parent
    seed_settings = repo_root / "tests/projects/testrunner/ProjectSettings"
    if seed_settings.exists():
        for name in ("TagManager.asset", "ProjectSettings.asset", "EditorSettings.asset", "GraphicsSettings.asset", "QualitySettings.asset"):
            src = seed_settings / name
            if src.exists():
                shutil.copy2(src, project_dir / "ProjectSettings" / name)

    (project_dir / "Packages/manifest.json").write_text(
        json.dumps(
            {
                "dependencies": {
                    "com.unity.modules.animation": "1.0.0",
                    "com.unity.modules.audio": "1.0.0",
                    "com.unity.modules.imgui": "1.0.0",
                    "com.unity.modules.jsonserialize": "1.0.0",
                    "com.unity.modules.particlesystem": "1.0.0",
                    "com.unity.modules.physics": "1.0.0",
                    "com.unity.modules.physics2d": "1.0.0",
                    "com.unity.modules.tilemap": "1.0.0",
                    "com.unity.modules.ui": "1.0.0",
                    "com.unity.ugui": "2.0.0",
                    "com.unity.test-framework": "1.6.0",
                }
            },
            indent=2,
        )
        + "\n",
        encoding="utf-8",
    )

    # Seed deterministic 2D PNG sprite sheets for sprite_slice_set and tilemap_* E2E checks
    # (leave cell (3, 1) — bottom-right — 100% transparent to test grid.skipEmpty: true!).
    tile_palette = [
        (46, 168, 72, 255),
        (140, 102, 62, 255),
        (60, 128, 220, 255),
        (210, 180, 56, 255),
        (165, 64, 180, 255),
        (214, 72, 64, 255),
        (72, 196, 188, 255),
        (0, 0, 0, 0),
    ]
    write_test_png(
        project_dir / "Assets/Art/tilesheet.png",
        64,
        32,
        lambda x, y: tile_palette[(y // 16) * 4 + (x // 16)],
    )
    write_test_png(
        project_dir / "Assets/Art/icon.png",
        32,
        32,
        lambda x, y: (240, 190, 40, 255) if 4 <= x < 28 and 4 <= y < 28 else (30, 50, 90, 255),
    )

    # Seed a deterministic mono 16-bit PCM WAV clip for audio_import_* and audio_source_* E2E checks.
    import math
    import wave

    wav_path = project_dir / "Assets/Audio/Tone.wav"
    wav_path.parent.mkdir(parents=True, exist_ok=True)
    sample_rate = 22050
    num_frames = int(sample_rate * 0.1)
    pcm = bytearray()
    for i in range(num_frames):
        val = int(16000.0 * math.sin(2.0 * math.pi * 440.0 * i / sample_rate))
        pcm.extend(struct.pack("<h", val))
    with wave.open(str(wav_path), "wb") as wf:
        wf.setnchannels(1)
        wf.setsampwidth(2)
        wf.setframerate(sample_rate)
        wf.writeframes(bytes(pcm))

    (project_dir / "Assets/Scripts/McpUiButtonHook.cs").write_text(
        """using UnityEngine;
using UnityEngine.UI;

public class McpUiButtonHook : MonoBehaviour
{
    void Start()
    {
        var btn = GetComponent<Button>();
        if (btn != null)
        {
            btn.onClick.AddListener(() => Debug.Log("MCP_UI_BUTTON_CLICKED"));
        }
    }
}
""",
        encoding="utf-8",
    )

    (project_dir / "Assets/Scripts/McpTestConfig.cs").write_text(
        """using UnityEngine;

[CreateAssetMenu(menuName = "McpTest/Config")]
public class McpTestConfig : ScriptableObject
{
    public int maxHealth = 100;
    public string title = "DefaultConfig";
}
""",
        encoding="utf-8",
    )

    (project_dir / "Assets/Scripts/McpTestActor.cs").write_text(
        """using System;
using UnityEngine;

public enum McpActorMode
{
    Idle = 0,
    Patrol = 1,
    Chase = 2,
}

[Serializable]
public struct McpNestedData
{
    public int level;
    public string note;
}

public class McpTestActor : MonoBehaviour
{
    public int count = 5;
    public float speed = 2.5f;
    public string label = "Initial";
    public bool flag = false;
    public McpActorMode mode = McpActorMode.Idle;
    public Vector3 offset = Vector3.zero;
    public Color tint = Color.white;
    public AnimationCurve curve = AnimationCurve.Linear(0f, 0f, 1f, 1f);
    public Gradient gradient = new Gradient();
    public int[] numbers = new int[] { 1, 2, 3 };
    public McpNestedData nested = new McpNestedData { level = 1, note = "init" };
    public GameObject linkedObject;
    public McpTestConfig configAsset;

    private bool _loggedSpace;

    void Update()
    {
        if (Input.GetKey(KeyCode.Space) && !_loggedSpace)
        {
            _loggedSpace = true;
            Debug.Log("MCP_SPACE_PRESSED");
        }
    }
}
""",
        encoding="utf-8",
    )

    (project_dir / "Assets/Scripts/McpTestActor.cs.meta").write_text(
        "fileFormatVersion: 2\nguid: 631e521bafc942209c6121fe4ec5748e\n"
        "MonoImporter:\n  externalObjects: {}\n  serializedVersion: 2\n"
        "  defaultReferences: []\n  executionOrder: -45\n  icon: {instanceID: 0}\n",
        encoding="utf-8",
    )

    (project_dir / "Assets/Editor/McpTestMenu.cs").write_text(
        """using UnityEditor;
using UnityEngine;

public static class McpTestMenu
{
    [MenuItem("Tools/McpTest/Ping")]
    public static void Ping()
    {
        Debug.Log("MCP_MENU_PING_OK");
    }

    public static string Echo(string msg, int value)
    {
        return $"{msg}:{value}";
    }
}
""",
        encoding="utf-8",
    )

    (project_dir / "Assets/Tests/Editor/McpEditTests.asmdef").write_text(
        json.dumps(
            {
                "name": "McpEditTests",
                "references": ["UnityEngine.TestRunner", "UnityEditor.TestRunner"],
                "includePlatforms": ["Editor"],
                "overrideReferences": True,
                "precompiledReferences": ["nunit.framework.dll"],
                "autoReferenced": False,
                "defineConstraints": ["UNITY_INCLUDE_TESTS"],
            },
            indent=2,
        )
        + "\n",
        encoding="utf-8",
    )

    (project_dir / "Assets/Tests/Editor/SampleEditModeTests.cs").write_text(
        """using NUnit.Framework;

public class SampleEditModeTests
{
    [Test]
    public void EditModeMathPasses()
    {
        Assert.AreEqual(4, 2 + 2);
    }
}
""",
        encoding="utf-8",
    )

    (project_dir / "Assets/Tests/Runtime/McpPlayTests.asmdef").write_text(
        json.dumps(
            {
                "name": "McpPlayTests",
                "references": ["UnityEngine.TestRunner", "UnityEditor.TestRunner"],
                "overrideReferences": True,
                "precompiledReferences": ["nunit.framework.dll"],
                "autoReferenced": False,
                "defineConstraints": ["UNITY_INCLUDE_TESTS"],
            },
            indent=2,
        )
        + "\n",
        encoding="utf-8",
    )

    (project_dir / "Assets/Tests/Runtime/SamplePlayModeTests.cs").write_text(
        """using System.Collections;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

public class SamplePlayModeTests
{
    [UnityTest]
    public IEnumerator PlayModeFrameAdvances()
    {
        int start = Time.frameCount;
        yield return null;
        Assert.Greater(Time.frameCount, start);
    }
}
""",
        encoding="utf-8",
    )


def verify_png(b64_data: str, expected_w: int, expected_h: int) -> None:
    raw = base64.b64decode(b64_data)
    assert raw[:8] == b"\x89PNG\r\n\x1a\n", "Invalid PNG signature"
    w, h = struct.unpack(">II", raw[16:24])
    assert (w, h) == (expected_w, expected_h), f"Expected PNG {expected_w}x{expected_h}, got {w}x{h}"
    assert len(raw) > 500, f"PNG too small ({len(raw)} bytes), likely blank/corrupt"


def verify_png_not_all_black(png_path: Path) -> None:
    """Uses zlib to check decoded PNG scanlines are not uniformly black."""
    import zlib

    raw = png_path.read_bytes()
    assert raw[:8] == b"\x89PNG\r\n\x1a\n"
    pos = 8
    idat = bytearray()
    while pos < len(raw):
        length = struct.unpack(">I", raw[pos : pos + 4])[0]
        ctype = raw[pos + 4 : pos + 8]
        cdata = raw[pos + 8 : pos + 8 + length]
        pos += 12 + length
        if ctype == b"IDAT":
            idat.extend(cdata)
        elif ctype == b"IEND":
            break
    pixels = zlib.decompress(bytes(idat))
    nonzero = sum(1 for b in pixels if b > 5)
    assert nonzero > 100, f"Screenshot {png_path} appears blank/black (nonzero bytes={nonzero})"


def verify_png_not_uniform(png_path: Path) -> None:
    """Checks that a PNG contains visual variation (not a single uniform clear color)."""
    import zlib

    raw = png_path.read_bytes()
    pos = 8
    idat = bytearray()
    while pos < len(raw):
        length = struct.unpack(">I", raw[pos : pos + 4])[0]
        ctype = raw[pos + 4 : pos + 8]
        cdata = raw[pos + 8 : pos + 8 + length]
        pos += 12 + length
        if ctype == b"IDAT":
            idat.extend(cdata)
        elif ctype == b"IEND":
            break
    pixels = zlib.decompress(bytes(idat))
    # Sample byte values across scanlines; a uniform solid clear has at most ~5 distinct byte values.
    distinct = len(set(pixels[::17]))
    assert distinct >= 8, f"Screenshot {png_path} appears to be a uniform solid color (distinct sampled bytes={distinct})"


def check_no_project_pollution(project_dir: Path) -> None:
    for root_name in ("Assets", "Packages", "ProjectSettings"):
        root = project_dir / root_name
        if not root.exists():
            continue
        for p in root.rglob("*"):
            low = p.name.lower()
            assert "playsnapshot" not in low and "unbound-save" not in low and "domainreloadsnapshot" not in low, (
                f"Unexpected temporary file leaked into project tree: {p}"
            )
    lib_dir = project_dir / "Library"
    if lib_dir.exists():
        entries = [p.name for p in lib_dir.iterdir()]
        assert entries in ([], ["Unbound"]), (
            f"Unbound must not write Unity's own Library/ files (found: {entries})"
        )


def run_headless_screenshot_e2e(unbound_bin: Path) -> None:
    """Verify `unbound edit --headless` honors `--frames` and `--screenshot` and exits cleanly."""
    temp_root = Path(tempfile.mkdtemp(prefix="unbound-headless-shot-"))
    project_dir = temp_root / "TestProject"
    data_dir = temp_root / "project-data"
    shots_dir = temp_root / "shots"
    shots_dir.mkdir(parents=True, exist_ok=True)
    try:
        create_test_project(project_dir)

        print("[H1/4] Testing `unbound edit --headless --size 640x360 --frames 5 --screenshot`...")
        shot_abs = shots_dir / "edit-headless-5f.png"
        res = subprocess.run(
            [
                str(unbound_bin),
                "--project-data",
                str(data_dir),
                "edit",
                "-p",
                str(project_dir),
                "--headless",
                "--no-prewarm",
                "--size",
                "640x360",
                "--frames",
                "5",
                "--screenshot",
                str(shot_abs),
            ],
            capture_output=True,
            text=True,
            timeout=120,
        )
        assert res.returncode == 0, (
            f"headless edit --frames 5 --screenshot failed (rc={res.returncode}):\n"
            f"STDOUT:\n{res.stdout}\nSTDERR:\n{res.stderr}"
        )
        assert shot_abs.exists(), f"Expected screenshot at {shot_abs}"
        verify_png(base64.b64encode(shot_abs.read_bytes()).decode("ascii"), 640, 360)
        verify_png_not_all_black(shot_abs)
        verify_png_not_uniform(shot_abs)

        print("[H2/4] Testing default 5-frame capture and relative --screenshot path...")
        res_rel = subprocess.run(
            [
                str(unbound_bin),
                "--project-data",
                str(data_dir),
                "edit",
                "-p",
                str(project_dir),
                "--headless",
                "--no-prewarm",
                "--size",
                "320x180",
                "--screenshot",
                "relative-default-5f.png",
            ],
            cwd=shots_dir,
            capture_output=True,
            text=True,
            timeout=120,
        )
        assert res_rel.returncode == 0, (
            f"headless edit default-frame --screenshot failed (rc={res_rel.returncode}):\n"
            f"STDERR:\n{res_rel.stderr}"
        )
        shot_rel = shots_dir / "relative-default-5f.png"
        assert shot_rel.exists(), f"Expected relative screenshot at {shot_rel}"
        verify_png(base64.b64encode(shot_rel.read_bytes()).decode("ascii"), 320, 180)
        verify_png_not_all_black(shot_rel)

        print("[H3/4] Testing `unbound edit --headless --frames 2` exits without hanging...")
        res_frames = subprocess.run(
            [
                str(unbound_bin),
                "--project-data",
                str(data_dir),
                "edit",
                "-p",
                str(project_dir),
                "--headless",
                "--no-prewarm",
                "--frames",
                "2",
            ],
            capture_output=True,
            text=True,
            timeout=120,
        )
        assert res_frames.returncode == 0, (
            f"headless edit --frames 2 failed (rc={res_frames.returncode}):\n"
            f"STDERR:\n{res_frames.stderr}"
        )

        print("[H4/4] Testing control: `--frames 0 --screenshot` fails explicitly...")
        shot_zero = shots_dir / "zero-frames.png"
        res_zero = subprocess.run(
            [
                str(unbound_bin),
                "--project-data",
                str(data_dir),
                "edit",
                "-p",
                str(project_dir),
                "--headless",
                "--no-prewarm",
                "--frames",
                "0",
                "--screenshot",
                str(shot_zero),
            ],
            capture_output=True,
            text=True,
            timeout=120,
        )
        assert res_zero.returncode != 0, "Expected `--frames 0 --screenshot` to fail explicitly"
        assert not shot_zero.exists(), "Failed screenshot must not leave an output PNG"
        assert "no rendered frame" in res_zero.stderr.lower(), (
            f"Expected clear error on stderr, got:\n{res_zero.stderr}"
        )
        check_no_project_pollution(project_dir)
    finally:
        shutil.rmtree(temp_root, ignore_errors=True)


def run_compact_mode_e2e(unbound_bin: Path) -> int:
    """Tests default `compact` MCP Progressive Discovery mode (<=18 tools, <=14 KB,
    tool_search, tool_call, domain-consolidated facades, and batch_execute translation)."""
    temp_root = Path(tempfile.mkdtemp(prefix="unbound-edit-compact-e2e-"))
    project_dir = temp_root / "TestProject"
    proc: subprocess.Popen[bytes] | None = None
    try:
        create_test_project(project_dir)
        print(f"[0/10] Launching default compact mode `unbound edit --headless --mcp-stdio --mcp-http 127.0.0.1:0` on {project_dir}")

        # Invalid --mcp-tools and invalid UNBOUND_MCP_TOOLS must fail fast with a clear error.
        bad_mode = subprocess.run(
            [str(unbound_bin), "edit", "-p", str(project_dir), "--headless", "--mcp-tools=bogus"],
            capture_output=True,
            text=True,
            timeout=15,
        )
        assert bad_mode.returncode != 0, "Expected non-zero exit for --mcp-tools=bogus"
        assert "compact" in bad_mode.stderr and "full" in bad_mode.stderr, (
            f"Expected clear error listing compact/full, got: {bad_mode.stderr!r}"
        )

        bad_env = os.environ.copy()
        bad_env["UNBOUND_MCP_TOOLS"] = "bogus"
        bad_env_run = subprocess.run(
            [str(unbound_bin), "edit", "-p", str(project_dir), "--headless"],
            capture_output=True,
            text=True,
            timeout=15,
            env=bad_env,
        )
        assert bad_env_run.returncode != 0, "Expected non-zero exit for UNBOUND_MCP_TOOLS=bogus"
        assert "UNBOUND_MCP_TOOLS" in bad_env_run.stderr and "compact" in bad_env_run.stderr, (
            f"Expected clear UNBOUND_MCP_TOOLS error, got: {bad_env_run.stderr!r}"
        )

        env = os.environ.copy()
        env.pop("UNBOUND_MCP_TOOLS", None)
        cmd = [
            str(unbound_bin),
            "edit",
            "-p",
            str(project_dir),
            "--headless",
            "--size",
            "640x360",
            "--mcp-stdio",
            "--mcp-http",
            "127.0.0.1:0",
            "--no-watch",
            "--fixed-fps",
            "60",
        ]
        proc = subprocess.Popen(
            cmd,
            stdin=subprocess.PIPE,
            stdout=subprocess.PIPE,
            stderr=subprocess.PIPE,
            env=env,
        )
        client = McpStdioClient(proc)

        init = client.request(
            "initialize",
            {
                "protocolVersion": "2024-11-05",
                "capabilities": {},
                "clientInfo": {"name": "e2e-compact", "version": "1.0"},
            },
        )
        assert init["serverInfo"]["name"] == "unbound-edit"
        client.notify("notifications/initialized")
        assert client.request("ping") == {}

        # Verify default compact `tools/list` size and contents.
        tools_list = client.request("tools/list")
        compact_bytes = len(json.dumps(tools_list, separators=(",", ":")).encode("utf-8"))
        compact_names = [t["name"] for t in tools_list["tools"]]
        compact_set = set(compact_names)
        assert len(compact_names) == 17, f"Expected 17 compact tools, got {len(compact_names)}: {compact_names}"
        assert len(compact_names) <= 18
        assert compact_bytes <= 14_336, f"Compact tools/list too large: {compact_bytes} bytes (> 14 KB)"
        for eager_tool in (
            "session_status",
            "scene_hierarchy",
            "scene_open",
            "scene_save",
            "gameobject_create",
            "gameobject_modify",
            "property_get",
            "property_set",
            "screenshot",
            "play_enter",
            "play_stop",
            "console_read",
            "scripts_compile",
            "undo_redo",
            "batch_execute",
            "tool_search",
            "tool_call",
        ):
            assert eager_tool in compact_set, f"Missing eager tool '{eager_tool}' in compact tools/list"
        for deferred_tool in ("navmesh_bake", "terrain_create", "prefab_create", "material_create", "build"):
            assert deferred_tool not in compact_set, f"Deferred tool '{deferred_tool}' must not be eagerly listed in compact mode"
        print(f"      Compact tools/list verified: {len(compact_names)} tools, {compact_bytes} bytes.")

        # Verify HTTP transport exposes the exact same compact tools/list.
        http_url, session_file = client.wait_for_http_session(timeout=60.0)
        sf_data = json.loads(session_file.read_text(encoding="utf-8"))
        http_token = sf_data["authToken"]
        http_init, sid = http_jsonrpc(
            http_url,
            "initialize",
            {"protocolVersion": "2024-11-05", "capabilities": {}, "clientInfo": {"name": "http-compact", "version": "1"}},
            req_id=1,
            auth_token=http_token,
        )
        assert http_init["result"]["serverInfo"]["name"] == "unbound-edit"
        http_list, _ = http_jsonrpc(http_url, "tools/list", req_id=2, session_id=sid, auth_token=http_token)
        http_names = [t["name"] for t in http_list["result"]["tools"]]
        assert http_names == compact_names, "HTTP and stdio tools/list must match in compact mode"

        # Verify tool_search directory & keyword search (works immediately, even during Starting).
        directory = client.call_tool("tool_search", {})
        assert directory["mode"] == "directory"
        assert directory["totalUnderlyingTools"] == 148
        assert directory["totalDomainTools"] == 12
        domain_ids = {d["domain"] for d in directory["domains"]}
        for d in ("settings", "build", "prefab", "navmesh", "terrain", "material", "asset", "physics", "audio", "animator", "sprite_2d", "scriptable_object"):
            assert d in domain_ids, f"Missing domain '{d}' from tool_search directory"

        build_search = client.call_tool("tool_search", {"query": "build"})
        assert build_search["mode"] == "search"
        build_names = [t["name"] for t in build_search["tools"]]
        assert build_names[0] == "build", f"Expected 'build' facade first for query='build', got {build_names}"
        assert build_search["tools"][0]["kind"] == "domain"
        assert "inputSchema" in build_search["tools"][0]
        assert "list_targets" in build_search["tools"][0]["inputSchema"]["properties"]["action"]["enum"]
        assert "run" in build_search["tools"][0]["inputSchema"]["properties"]["action"]["enum"]

        nav_search = client.call_tool("tool_search", {"query": "navmesh"})
        assert nav_search["mode"] == "search"
        nav_names = [t["name"] for t in nav_search["tools"]]
        assert nav_names[0] == "navmesh", f"Expected 'navmesh' facade first, got {nav_names}"
        assert "navmesh_bake" in nav_names
        assert "inputSchema" in nav_search["tools"][0]

        terrain_search = client.call_tool("tool_search", {"query": "terrain"})
        terrain_names = [t["name"] for t in terrain_search["tools"]]
        assert terrain_names[0] == "terrain", f"Expected 'terrain' facade first, got {terrain_names}"
        assert "terrain_create" in terrain_names

        # Wait for Edit phase using `tool_call` on `session_status`.
        deadline = time.time() + 90.0
        status = None
        while time.time() < deadline:
            status = client.call_tool("tool_call", {"name": "session_status"})
            if status.get("phase") == "edit":
                break
            time.sleep(0.2)
        assert status and status.get("phase") == "edit", f"Did not reach Edit phase: {status}"

        # Verify tool_call recursion guard and unknown-tool error.
        rec_err = client.call_tool(
            "tool_call",
            {"name": "tool_call", "arguments": {"name": "session_status"}},
            expect_error=True,
        )
        assert rec_err["code"] == "recursive_tool_call"
        unk_err = client.call_tool(
            "tool_call",
            {"name": "totally_unknown_tool"},
            expect_error=True,
        )
        assert unk_err["code"] == "unknown_tool"

        # Verify domain-consolidated facades via BOTH `tool_call` and direct `tools/call`.
        build_targets = client.call_tool(
            "tool_call",
            {"name": "build", "arguments": {"action": "list_targets"}},
        )
        assert isinstance(build_targets.get("hostOs"), str) and build_targets["hostOs"]
        targets_by_name = {t["target"]: t for t in build_targets.get("targets", [])}
        for expected_target in ("macos", "linux", "windows", "ios", "ios-sim", "ios-xcode", "android"):
            assert expected_target in targets_by_name, f"Missing build target '{expected_target}': {targets_by_name}"
            entry = targets_by_name[expected_target]
            assert isinstance(entry.get("available"), bool)
            assert isinstance(entry.get("artifactKind"), str) and entry["artifactKind"]
            if not entry["available"]:
                assert isinstance(entry.get("unavailableReason"), str) and entry["unavailableReason"]
        assert targets_by_name["ios-xcode"]["available"] is True
        assert targets_by_name["ios-xcode"]["artifactKind"] == "xcodeproj"
        if sys.platform == "darwin":
            assert targets_by_name["macos"]["available"] is True
            assert targets_by_name["macos"]["artifactKind"] == ".app"
            assert targets_by_name["linux"]["available"] is False
            assert targets_by_name["windows"]["available"] is False
            # Exercise `build(action="run")` negative path: unsupported cross-host target returns structured ok=False.
            cross_res = client.call_tool(
                "tool_call",
                {"name": "build", "arguments": {"action": "run", "target": "linux"}},
            )
            assert cross_res["ok"] is False and cross_res["target"] == "linux"
            assert cross_res["exitCode"] != 0 and isinstance(cross_res.get("error"), str) and cross_res["error"]
        elif sys.platform.startswith("linux"):
            assert targets_by_name["linux"]["available"] is True
            assert targets_by_name["macos"]["available"] is False
            assert targets_by_name["ios"]["available"] is False
            assert "ios-xcode" in targets_by_name["ios"]["unavailableReason"]
            cross_res = client.call_tool(
                "tool_call",
                {"name": "build", "arguments": {"action": "run", "target": "macos"}},
            )
            assert cross_res["ok"] is False and cross_res["target"] == "macos"
            assert cross_res["exitCode"] != 0 and isinstance(cross_res.get("error"), str) and cross_res["error"]

        # Output path inside project Assets/ must be rejected before spawning a build.
        bad_out_err = client.call_tool(
            "tool_call",
            {"name": "build", "arguments": {"action": "run", "target": "macos", "outputPath": "Assets/Bad.app"}},
            expect_error=True,
        )
        assert bad_out_err["code"] == "invalid_argument"

        tags_via_tc = client.call_tool(
            "tool_call",
            {"name": "settings", "arguments": {"domain": "tags_layers", "action": "get"}},
        )
        assert "tags" in tags_via_tc
        phys_direct = client.call_tool(
            "settings",
            {"domain": "physics", "action": "get", "params": {"mode": "both"}},
        )
        assert "gravity" in phys_direct["physics3d"] and "gravity" in phys_direct["physics2d"]

        nav_settings = client.call_tool(
            "tool_call",
            {"name": "navmesh", "arguments": {"action": "settings_get"}},
        )
        assert len(nav_settings["agents"]) >= 1
        nav_bad = client.call_tool("navmesh", {"action": "not_an_action"}, expect_error=True)
        assert nav_bad["code"] == "invalid_argument"
        assert "bake" in nav_bad["message"]

        shaders = client.call_tool("tool_call", {"name": "material", "arguments": {"action": "shader_list"}})
        assert "shaders" in shaders
        mat_created = client.call_tool(
            "tool_call",
            {"name": "material", "arguments": {"action": "create", "params": {"path": "Assets/CompactMat.mat", "shader": "Standard"}}},
        )
        assert mat_created.get("path") == "Assets/CompactMat.mat"
        mat_info = client.call_tool("material", {"action": "get", "params": {"path": "Assets/CompactMat.mat"}})
        assert mat_info.get("path") == "Assets/CompactMat.mat"

        cube = client.call_tool("gameobject_create", {"name": "CompactCube", "primitive": "Cube"})
        pf_created = client.call_tool(
            "tool_call",
            {"name": "prefab", "arguments": {"action": "create", "params": {"gameObjectId": cube["id"], "assetPath": "Assets/CompactCube.prefab"}}},
        )
        assert pf_created.get("assetPath") == "Assets/CompactCube.prefab"
        pf_inst = client.call_tool(
            "prefab",
            {"action": "instantiate", "params": {"assetPath": "Assets/CompactCube.prefab", "name": "CompactCubeInst"}},
        )
        assert pf_inst.get("name") == "CompactCubeInst"

        terr = client.call_tool(
            "tool_call",
            {"name": "terrain", "arguments": {"action": "create", "params": {"name": "CompactTerrain", "assetPath": "Assets/CompactTerrainData.asset"}}},
        )
        terr_id = terr.get("gameObjectId") or terr.get("id")
        assert terr_id, f"Expected terrain id, got {terr}"
        heights = client.call_tool("terrain", {"action": "heights_get", "params": {"id": terr_id, "includeGrid": False}})
        assert "max" in heights and "min" in heights

        # Direct non-eager underlying tool call still works in compact mode.
        direct_tags = client.call_tool("tags_layers_get", {})
        assert "tags" in direct_tags

        # batch_execute accepts mixed underlying + domain-consolidated tools with $0 interpolation.
        batch_res = client.call_tool(
            "batch_execute",
            {
                "undoGroupName": "Compact Batch Facade",
                "operations": [
                    {"tool": "gameobject_create", "arguments": {"name": "BatchPrefabSrc", "primitive": "Sphere"}},
                    {"tool": "material", "arguments": {"action": "create", "params": {"path": "Assets/BatchMat.mat", "shader": "Standard"}}},
                    {"tool": "prefab", "arguments": {"action": "create", "params": {"gameObjectId": "$0.id", "assetPath": "Assets/BatchSrc.prefab"}}},
                ],
            },
        )
        assert batch_res["succeeded"] == 3 and batch_res["failed"] == 0, f"Batch facade failed: {batch_res}"

        # Invalid domain action in batch_execute fails up front with zero partial mutations.
        bad_batch = client.call_tool(
            "batch_execute",
            {
                "operations": [
                    {"tool": "gameobject_create", "arguments": {"name": "BatchMustNotExist"}},
                    {"tool": "prefab", "arguments": {"action": "not_an_action"}},
                ],
            },
            expect_error=True,
        )
        assert bad_batch["code"] == "invalid_argument"
        assert bad_batch["details"]["index"] == 1
        found_bad = client.call_tool("scene_find", {"name": "BatchMustNotExist", "matchMode": "exact"})
        assert len(found_bad["results"]) == 0, f"Invalid batch mutated scene: {found_bad}"

        # Close cleanly via tool_call (session_close is non-eager).
        closed = client.call_tool("tool_call", {"name": "session_close", "arguments": {"discard": True}})
        assert closed["closed"] is True
        rc = proc.wait(timeout=15)
        assert rc == 0, f"Expected clean exit code 0 from compact mode session, got {rc}"
        proc = None
        check_no_project_pollution(project_dir)
        print("      Default compact mode E2E passed (tool_search, tool_call, domain facades, batch_execute)!")
        return compact_bytes
    finally:
        if proc is not None and proc.poll() is None:
            proc.kill()
            proc.wait(timeout=5)
        shutil.rmtree(temp_root, ignore_errors=True)


def run_e2e(
    unbound_bin: Path,
    run_unity_roundtrip: bool,
    unity_bin: Path | None,
    compact_bytes: int | None = None,
) -> None:
    temp_root = Path(tempfile.mkdtemp(prefix="unbound-edit-e2e-"))
    project_dir = temp_root / "TestProject"
    scratch_out = temp_root / "out"
    scratch_out.mkdir(parents=True)
    proc: subprocess.Popen[bytes] | None = None
    try:
        create_test_project(project_dir)
        print(f"[1/10] Launching `unbound edit --headless --mcp-stdio --mcp-http 127.0.0.1:0 --mcp-tools=full` on {project_dir}")
        cmd = [
            str(unbound_bin),
            "edit",
            "-p",
            str(project_dir),
            "--headless",
            "--size",
            "640x360",
            "--mcp-stdio",
            "--mcp-http",
            "127.0.0.1:0",
            "--mcp-tools=full",
            "--no-watch",
            "--fixed-fps",
            "60",
        ]
        proc = subprocess.Popen(
            cmd,
            stdin=subprocess.PIPE,
            stdout=subprocess.PIPE,
            stderr=subprocess.PIPE,
        )
        client = McpStdioClient(proc)

        # ── Handshake & Dual Transport (Stdio + Streamable HTTP) ──
        init = client.request(
            "initialize",
            {
                "protocolVersion": "2024-11-05",
                "capabilities": {},
                "clientInfo": {"name": "e2e-test", "version": "1.0"},
            },
        )
        assert init["serverInfo"]["name"] == "unbound-edit"
        client.notify("notifications/initialized")
        assert client.request("ping") == {}
        tools_list = client.request("tools/list")
        full_bytes = len(json.dumps(tools_list, separators=(",", ":")).encode("utf-8"))
        client.tool_schemas = {t["name"]: t["inputSchema"] for t in tools_list["tools"]}
        tool_names = set(client.tool_schemas.keys())
        assert len(tool_names) == 162, f"Expected 162 tools in --mcp-tools=full mode (148 + 12 domain + 2 meta), got {len(tool_names)}"
        if compact_bytes is not None:
            ratio = full_bytes / compact_bytes
            assert ratio >= 8.0, f"Expected >8x compact savings, got compact={compact_bytes}B full={full_bytes}B ({ratio:.2f}x)"
            print(f"      Full tools/list verified: {len(tool_names)} tools, {full_bytes} bytes ({ratio:.1f}x vs compact).")
        for domain_or_meta in (
            "tool_search",
            "tool_call",
            "settings",
            "build",
            "prefab",
            "navmesh",
            "terrain",
            "animator",
            "audio",
            "physics",
            "material",
            "asset",
            "sprite_2d",
            "scriptable_object",
        ):
            assert domain_or_meta in tool_names, f"Missing facade/meta tool {domain_or_meta} from --mcp-tools=full tools/list"
        for required_superpower in (
            "type_inspect",
            "shader_properties_list",
            "bounds_get",
            "scene_raycast",
            "animation_clip_get",
            "animation_clip_set_curve",
            "animator_controller_create",
            "animator_controller_inspect",
            "animator_controller_edit",
            "runtime_stats",
            "batch_execute",
            "ui_create",
            "rect_transform_get",
            "rect_transform_set",
            "render_settings_get",
            "render_settings_set",
            "sprite_slice_set",
            "tilemap_create",
            "tilemap_set_tiles",
            "tilemap_get_tiles",
            "particle_system_get",
            "particle_system_set",
            "particle_system_preview",
            "physics_settings_get",
            "physics_settings_set",
            "packages_list",
            "asmdef_list",
            "asmdef_create",
            "tags_layers_get",
            "tags_layers_set",
            "build_settings_get",
            "build_settings_set",
            "quality_settings_get",
            "quality_settings_set",
            "player_settings_get",
            "player_settings_set",
            "audio_source_get",
            "audio_source_set",
            "audio_import_get",
            "audio_import_set",
            "scene_validate",
            "asset_dependencies",
            "navmesh_bake",
            "navmesh_clear",
            "navmesh_settings_get",
            "navmesh_settings_set",
            "navmesh_query",
            "scriptable_object_create",
            "scriptable_object_get",
            "scriptable_object_set",
            "material_create",
            "material_get",
            "material_set",
            "shader_list",
            "light_configure",
            "camera_configure",
            "undo_redo",
            "undo_history_get",
        ):
            assert required_superpower in tool_names, f"Missing tool {required_superpower} from tools/list"
        resources = client.request("resources/list")["resources"]
        assert any(r["uri"] == "unbound://session/status" for r in resources)

        # Wait until Edit phase is ready (session_status answers immediately even during Starting).
        http_url, reported_session_file = client.wait_for_http_session(timeout=60.0)
        session_file = project_dir / "Library/Unbound/EditSession/mcp-http.json"
        assert reported_session_file.resolve() == session_file.resolve(), (
            f"Expected session file {session_file}, stderr reported {reported_session_file}"
        )
        assert session_file.exists(), f"Missing MCP HTTP session file at {session_file}"
        if os.name == "posix":
            file_mode = stat.S_IMODE(session_file.stat().st_mode)
            assert file_mode == 0o600, f"Expected 0600 permissions on {session_file}, got {oct(file_mode)}"
            dir_mode = stat.S_IMODE(session_file.parent.stat().st_mode)
            assert dir_mode == 0o700, f"Expected 0700 permissions on {session_file.parent}, got {oct(dir_mode)}"
        sf_data = json.loads(session_file.read_text(encoding="utf-8"))
        assert sf_data["httpUrl"] == http_url
        http_token = sf_data["authToken"]
        assert len(http_token) >= 32, f"Expected CSPRNG Bearer token, got {http_token!r}"
        assert all(http_token not in line for line in client.stderr_lines), (
            "Raw Bearer auth token must not be printed to stderr"
        )

        deadline = time.time() + 90.0
        status = None
        while time.time() < deadline:
            status = client.call_tool("session_status")
            if status.get("phase") == "edit":
                break
            time.sleep(0.2)
        assert status and status.get("phase") == "edit", f"Did not reach Edit phase: {status}"
        assert status.get("isPlaying") is False

        # Verify Streamable HTTP security (Host, Origin, Bearer auth) AND authenticated RPC!
        parsed_http = urllib.parse.urlparse(http_url)
        http_host = parsed_http.hostname or "127.0.0.1"
        http_port = parsed_http.port or 80
        valid_host_header = f"{http_host}:{http_port}"
        ping_body = '{"jsonrpc":"2.0","id":99,"method":"ping"}'

        # Missing Bearer token -> 401
        assert raw_http_status(http_host, http_port, "GET", "/health", {"Host": valid_host_header}) == 401
        assert raw_http_status(
            http_host, http_port, "POST", "/mcp",
            {"Host": valid_host_header, "Content-Type": "application/json"},
            ping_body,
        ) == 401
        # Wrong Bearer token -> 401
        assert raw_http_status(
            http_host, http_port, "POST", "/mcp",
            {"Host": valid_host_header, "Authorization": "Bearer wrong-token", "Content-Type": "application/json"},
            ping_body,
        ) == 401
        # Evil Origin -> 403
        assert raw_http_status(
            http_host, http_port, "POST", "/mcp",
            {
                "Host": valid_host_header,
                "Origin": "https://evil.example",
                "Authorization": f"Bearer {http_token}",
                "Content-Type": "application/json",
            },
            ping_body,
        ) == 403
        # DNS-rebinding Host -> 403
        assert raw_http_status(
            http_host, http_port, "POST", "/mcp",
            {
                "Host": "evil.example:8080",
                "Authorization": f"Bearer {http_token}",
                "Content-Type": "application/json",
            },
            ping_body,
        ) == 403

        health_url = http_url.rsplit("/mcp", 1)[0] + "/health"
        health_req = urllib.request.Request(
            health_url,
            headers={"Authorization": f"Bearer {http_token}"},
            method="GET",
        )
        with urllib.request.urlopen(health_req, timeout=10) as resp:
            health = json.loads(resp.read().decode("utf-8"))
            assert health["ok"] is True
        http_init, sid = http_jsonrpc(
            http_url,
            "initialize",
            {"protocolVersion": "2024-11-05", "capabilities": {}, "clientInfo": {"name": "http-test", "version": "1"}},
            req_id=1,
            auth_token=http_token,
        )
        assert http_init["result"]["serverInfo"]["name"] == "unbound-edit"
        # JSON-RPC 2.0 notification without `id` -> 202 Accepted
        notif_resp, _ = http_jsonrpc(
            http_url,
            "notifications/initialized",
            req_id=None,
            session_id=sid,
            auth_token=http_token,
            extra_headers={"Origin": f"http://127.0.0.1:{http_port}"},
        )
        assert notif_resp is None
        http_status, _ = http_jsonrpc(
            http_url,
            "tools/call",
            {"name": "session_status", "arguments": {}},
            req_id=2,
            session_id=sid,
            auth_token=http_token,
        )
        assert json.loads(http_status["result"]["content"][0]["text"])["phase"] == "edit"
        print(f"      Dual transport + HTTP auth/Host/Origin/notifications verified (stdio + {http_url}, {len(tool_names)} MCP tools).")

        # ── Section 3: Scenes ──
        print("[2/10] Testing Section 3 (Scenes CRUD, hierarchy, find)...")
        main_scene = client.call_tool("scene_new", {"setup": "DefaultGameObjects", "mode": "Single"})
        saved_main = client.call_tool("scene_save_as", {"path": "Assets/Scenes/Main.unity"})
        assert saved_main["path"] == "Assets/Scenes/Main.unity"
        assert saved_main["isDirty"] is False

        extra_scene = client.call_tool("scene_new", {"setup": "EmptyScene", "mode": "Additive"})
        client.call_tool("scene_save_as", {"scene": f"handle:{extra_scene['handle']}", "path": "Assets/Scenes/Extra.unity"})
        client.call_tool("scene_set_active", {"scene": "Assets/Scenes/Main.unity"})
        hier = client.call_tool("scene_hierarchy", {"scene": "Assets/Scenes/Main.unity"})
        assert len(hier["scenes"][0]["roots"]) >= 2
        found_cam = client.call_tool("scene_find", {"componentType": "Camera"})
        assert found_cam["total"] >= 1
        client.call_tool("scene_close", {"scene": "Assets/Scenes/Extra.unity", "remove": True})

        # ── Section 6a: Assets (create Material + ScriptableObject before wiring ObjectReferences) ──
        print("[3/10] Testing Section 6 (Assets, Importers & Project Settings)...")
        client.call_tool("asset_create", {"kind": "folder", "path": "Assets/Materials"})
        client.call_tool("asset_create", {"kind": "folder", "path": "Assets/Prefabs"})
        client.call_tool("asset_create", {"kind": "folder", "path": "Assets/Data"})

        mat = client.call_tool("asset_create", {"kind": "material", "path": "Assets/Materials/TestMat.mat", "shader": "Standard"})
        assert mat["path"] == "Assets/Materials/TestMat.mat"

        cfg = client.call_tool(
            "asset_create",
            {"kind": "scriptableObject", "path": "Assets/Data/ActorConfig.asset", "typeName": "McpTestConfig"},
        )
        assert cfg["path"] == "Assets/Data/ActorConfig.asset"
        client.call_tool("asset_property_set", {"path": "Assets/Data/ActorConfig.asset", "propertyPath": "maxHealth", "value": 250})
        cfg_val = client.call_tool("asset_property_get", {"path": "Assets/Data/ActorConfig.asset", "propertyPath": "maxHealth"})
        assert cfg_val["value"] == 250

        clip = client.call_tool("asset_create", {"kind": "animationClip", "path": "Assets/Data/Idle.anim"})
        assert clip["path"] == "Assets/Data/Idle.anim"

        client.call_tool("asset_copy", {"sourcePath": "Assets/Data/ActorConfig.asset", "destPath": "Assets/Data/ActorConfigCopy.asset"})
        client.call_tool("asset_move", {"sourcePath": "Assets/Data/ActorConfigCopy.asset", "destPath": "Assets/Data/ActorConfigMoved.asset"})
        info = client.call_tool("asset_info", {"path": "Assets/Data/ActorConfigMoved.asset"})
        assert info["guid"]
        listed = client.call_tool("asset_list", {"folder": "Assets/Data", "pattern": "*.asset"})
        assert listed["total"] >= 2
        found_assets = client.call_tool("asset_find", {"type": "McpTestConfig", "folder": "Assets/Data"})
        assert found_assets["total"] >= 2
        client.call_tool("asset_delete", {"path": "Assets/Data/ActorConfigMoved.asset"})

        imp = client.call_tool("importer_get", {"path": "Assets/Scripts/McpTestActor.cs"})
        assert "MonoImporter" in imp["importerType"]
        client.call_tool("asset_reimport", {"path": "Assets/Data/ActorConfig.asset"})
        client.call_tool("asset_refresh")

        # Security check: path traversal outside project root must be refused cleanly.
        trav_err = client.call_tool(
            "asset_create",
            {"kind": "text", "path": "Assets/../../escaped_file.txt", "contents": "nope"},
            expect_error=True,
        )
        assert trav_err["code"] == "invalid_argument", f"Expected invalid_argument on traversal, got {trav_err}"
        assert not (project_dir.parent / "escaped_file.txt").exists()

        # Material shader property shortcut (`_Color`) + disk persistence + persisted EditorBuildSettings.asset
        mat_set = client.call_tool(
            "asset_property_set",
            {"path": "Assets/Materials/TestMat.mat", "propertyPath": "_Color", "value": [0.9, 0.2, 0.1, 1.0], "save": True},
        )
        assert mat_set["applied"] is True and abs(mat_set["value"][0] - 0.9) < 1e-3
        mat_get = client.call_tool("asset_property_get", {"path": "Assets/Materials/TestMat.mat", "propertyPath": "_Color"})
        assert abs(mat_get["value"][0] - 0.9) < 1e-3
        mat_disk = (project_dir / "Assets/Materials/TestMat.mat").read_text(encoding="utf-8")
        assert "_Color" in mat_disk and "0.9" in mat_disk, (
            "asset_property_set(save=True) must persist _Color into Assets/Materials/TestMat.mat on disk"
        )

        # Project Settings
        client.call_tool("project_settings_set", {"section": "buildScenes", "values": [{"path": "Assets/Scenes/Main.unity", "enabled": True}]})
        eb_path = project_dir / "ProjectSettings/EditorBuildSettings.asset"
        assert eb_path.exists() and "Assets/Scenes/Main.unity" in eb_path.read_text(encoding="utf-8"), (
            "project_settings_set(buildScenes) must persist ProjectSettings/EditorBuildSettings.asset on disk"
        )
        client.call_tool("project_settings_set", {"section": "tags", "values": {"add": ["McpHero"]}})
        client.call_tool("project_settings_set", {"section": "layers", "values": {"8": "McpActors"}})
        client.call_tool(
            "project_settings_set",
            {
                "section": "player",
                "values": {
                    "productName": "McpRoundTripGame",
                    "companyName": "UnboundTest",
                    "bundleVersion": "1.2.3",
                    "defaultScreenWidth": 1280,
                    "defaultScreenHeight": 720,
                },
            },
        )
        ps = client.call_tool("project_settings_get", {"section": "all"})
        assert "McpHero" in ps["tags"]
        assert any(l["name"] == "McpActors" and l["index"] == 8 for l in ps["layers"])
        assert ps["player"]["productName"] == "McpRoundTripGame"
        assert ps["buildScenes"][0]["path"] == "Assets/Scenes/Main.unity"

        script_path = "Assets/Scripts/McpTestActor.cs"
        orders = client.call_tool("project_settings_get", {"section": "scriptOrder"})["scriptOrder"]
        assert {"path": script_path, "order": -45} in orders
        assert not any(row["path"].startswith("Assets/Editor/") for row in orders)
        for path, order in ((script_path, 40000), ("Assets/Editor/McpTestMenu.cs", 0)):
            client.call_tool(
                "project_settings_set",
                {"section": "scriptOrder", "values": {"path": path, "order": order}},
                expect_error=True,
            )
        changed_order = {"path": script_path, "order": -176}
        client.call_tool("project_settings_set", {"section": "scriptOrder", "values": changed_order})
        assert changed_order in client.call_tool("project_settings_get", {"section": "scriptOrder"})["scriptOrder"]
        assert "executionOrder: -176" in (project_dir / (script_path + ".meta")).read_text(encoding="utf-8")

        # ── Section 4: GameObjects, Transforms, Components, SerializedProperties, Validation, Undo/Redo ──
        print("[4/10] Testing Section 4 (GameObjects, Transforms, Components, Properties, Validation, Undo/Redo)...")
        cube = client.call_tool(
            "gameobject_create",
            {
                "name": "HeroCube",
                "primitive": "Cube",
                "position": [0, 1, 0],
                "localScale": [1.5, 1.5, 1.5],
                "tag": "McpHero",
                "layer": "McpActors",
            },
        )
        cube_id = cube["id"]
        assert cube["tag"] == "McpHero"
        assert cube["layer"] == 8

        child = client.call_tool("gameobject_create", {"name": "ChildNode", "parentId": cube_id, "position": [1, 2, 3]})
        dup = client.call_tool("gameobject_duplicate", {"id": child["id"], "name": "ChildClone"})
        client.call_tool("gameobject_modify", {"id": dup["id"], "active": False, "siblingIndex": 0, "select": True})
        client.call_tool("gameobject_delete", {"id": dup["id"]})

        # Confirm stale deleted handle returns structured stale_object_handle error!
        stale_err = client.call_tool("transform_get", {"id": dup["id"]}, expect_error=True)
        assert stale_err["code"] == "stale_object_handle", f"Expected stale_object_handle, got {stale_err}"

        client.call_tool("transform_set", {"id": cube_id, "space": "world", "position": [0, 1.25, 0], "eulerAngles": [0, 45, 0]})
        tr = client.call_tool("transform_get", {"id": cube_id})
        assert abs(tr["position"][1] - 1.25) < 1e-3

        actor = client.call_tool("component_add", {"gameObjectId": cube_id, "type": "McpTestActor"})
        actor_id = actor["id"]
        rb = client.call_tool("component_add", {"gameObjectId": cube_id, "type": "Rigidbody"})
        client.call_tool("component_set_enabled", {"id": actor_id, "enabled": False})
        client.call_tool("component_set_enabled", {"id": actor_id, "enabled": True})
        reordered = client.call_tool("component_reorder", {"id": rb["id"], "direction": "up"})
        assert reordered["newIndex"] < rb["index"]
        client.call_tool("component_remove", {"id": rb["id"]})

        # Universal SerializedProperty tests (numbers, string, bool, enum, Vector3, Color, Curve, Gradient, array, struct, ObjectRef)
        client.call_tool("property_set", {"targetId": actor_id, "propertyPath": "count", "value": 42})
        client.call_tool("property_set", {"targetId": actor_id, "propertyPath": "speed", "value": 9.5})
        client.call_tool("property_set", {"targetId": actor_id, "propertyPath": "label", "value": "UpdatedHero"})
        client.call_tool("property_set", {"targetId": actor_id, "propertyPath": "flag", "value": True})
        client.call_tool("property_set", {"targetId": actor_id, "propertyPath": "mode", "value": "Chase"})
        client.call_tool("property_set", {"targetId": actor_id, "propertyPath": "offset", "value": [3, 4, 5]})
        client.call_tool("property_set", {"targetId": actor_id, "propertyPath": "tint", "value": [0.2, 0.4, 0.8, 1.0]})
        client.call_tool(
            "property_set",
            {
                "targetId": actor_id,
                "propertyPath": "curve",
                "value": {"keys": [{"time": 0, "value": 0}, {"time": 0.5, "value": 2}, {"time": 1, "value": 1}]},
            },
        )
        client.call_tool(
            "property_set",
            {
                "targetId": actor_id,
                "propertyPath": "gradient",
                "value": {
                    "colorKeys": [{"color": [1, 0, 0, 1], "time": 0}, {"color": [0, 0, 1, 1], "time": 1}],
                    "alphaKeys": [{"alpha": 1, "time": 0}, {"alpha": 0.5, "time": 1}],
                },
            },
        )
        client.call_tool("property_set", {"targetId": actor_id, "propertyPath": "numbers", "value": [10, 20, 30, 40]})
        client.call_tool("property_set", {"targetId": actor_id, "propertyPath": "nested", "value": {"level": 7, "note": "deep"}})
        client.call_tool("property_set", {"targetId": actor_id, "propertyPath": "linkedObject", "value": child["id"]})
        client.call_tool("property_set", {"targetId": actor_id, "propertyPath": "configAsset", "value": "Assets/Data/ActorConfig.asset"})

        assert client.call_tool("property_get", {"targetId": actor_id, "propertyPath": "count"})["value"] == 42
        assert client.call_tool("property_get", {"targetId": actor_id, "propertyPath": "mode"})["value"]["name"] == "Chase"
        assert client.call_tool("property_get", {"targetId": actor_id, "propertyPath": "numbers"})["value"] == [10, 20, 30, 40]
        assert client.call_tool("property_get", {"targetId": actor_id, "propertyPath": "nested.level"})["value"] == 7
        assert client.call_tool("property_get", {"targetId": actor_id, "propertyPath": "configAsset"})["value"]["assetPath"] == "Assets/Data/ActorConfig.asset"

        # Validation errors in gameobject_create must not leave orphaned objects in the scene!
        before_count = client.call_tool("scene_find", {"name": "OrphanCandidate"})["total"]
        bad_go = client.call_tool(
            "gameobject_create",
            {"name": "OrphanCandidate", "tag": "NonExistentTag12345"},
            expect_error=True,
        )
        assert bad_go["code"] == "not_found"
        assert client.call_tool("scene_find", {"name": "OrphanCandidate"})["total"] == before_count
        bad_path = client.call_tool("property_set", {"targetId": actor_id, "propertyPath": "doesNotExist", "value": 1}, expect_error=True)
        assert bad_path["code"] == "not_found"
        bad_type = client.call_tool("property_set", {"targetId": actor_id, "propertyPath": "speed", "value": "not-a-float"}, expect_error=True)
        assert bad_type["code"] == "type_mismatch"
        assert abs(client.call_tool("property_get", {"targetId": actor_id, "propertyPath": "speed"})["value"] - 9.5) < 1e-4

        # Undo/Redo grouping
        grp = client.call_tool("undo_begin_group", {"name": "BatchHeroChange"})
        client.call_tool("property_set", {"targetId": actor_id, "propertyPath": "count", "value": 99})
        client.call_tool("property_set", {"targetId": actor_id, "propertyPath": "label", "value": "Grouped"})
        client.call_tool("undo_end_group", {"groupId": grp["groupId"], "collapse": True})
        assert client.call_tool("property_get", {"targetId": actor_id, "propertyPath": "count"})["value"] == 99
        client.call_tool("undo", {"steps": 1})
        assert client.call_tool("property_get", {"targetId": actor_id, "propertyPath": "count"})["value"] == 42
        assert client.call_tool("property_get", {"targetId": actor_id, "propertyPath": "label"})["value"] == "UpdatedHero"
        client.call_tool("redo", {"steps": 1})
        assert client.call_tool("property_get", {"targetId": actor_id, "propertyPath": "count"})["value"] == 99

        # ── Section 5: Prefabs ──
        print("[5/10] Testing Section 5 (Prefabs create, instantiate, overrides apply/revert, edit stage, unpack)...")
        created_prefab = client.call_tool(
            "prefab_create",
            {"gameObjectId": cube_id, "assetPath": "Assets/Prefabs/Hero.prefab", "connect": True},
        )
        assert created_prefab["assetPath"] == "Assets/Prefabs/Hero.prefab"

        inst = client.call_tool(
            "prefab_instantiate",
            {"assetPath": "Assets/Prefabs/Hero.prefab", "position": [4, 1, 0]},
        )
        inst_actor_id = next(c["id"] for c in inst["components"] if c["shortType"] == "McpTestActor")
        client.call_tool("property_set", {"targetId": inst_actor_id, "propertyPath": "count", "value": 123})
        ovs = client.call_tool("prefab_overrides_get", {"id": inst["id"]})
        assert ovs["hasOverrides"] is True
        client.call_tool("prefab_override_revert", {"id": inst["id"], "targetId": inst_actor_id, "propertyPath": "count"})
        assert client.call_tool("property_get", {"targetId": inst_actor_id, "propertyPath": "count"})["value"] == 99

        client.call_tool("property_set", {"targetId": inst_actor_id, "propertyPath": "count", "value": 321})
        client.call_tool("prefab_override_apply", {"id": inst["id"]})
        ovs_after = client.call_tool("prefab_overrides_get", {"id": inst["id"]})
        assert len(ovs_after["objectOverrides"]) == 0 or ovs_after["hasOverrides"] is False

        # Direct prefab asset edit stage
        stage = client.call_tool("prefab_edit_open", {"assetPath": "Assets/Prefabs/Hero.prefab"})
        client.call_tool("gameobject_create", {"name": "StageAddedChild", "parentId": stage["rootId"]})
        client.call_tool("prefab_edit_save", {"sessionId": stage["sessionId"]})
        client.call_tool("prefab_edit_close", {"sessionId": stage["sessionId"], "save": False})

        # Unpack instance
        unpacked = client.call_tool("prefab_unpack", {"id": inst["id"], "mode": "OutermostRoot"})
        assert unpacked["prefab"]["isPrefabInstance"] is False

        # Instantiate a second named prefab instance that stays linked across Play/Stop!
        linked_inst = client.call_tool(
            "prefab_instantiate",
            {"assetPath": "Assets/Prefabs/Hero.prefab", "name": "LinkedHeroInst", "position": [3, 1, 0]},
        )
        assert linked_inst["name"] == "LinkedHeroInst" and linked_inst["prefab"]["isPrefabInstance"] is True

        # Add a ScreenSpaceOverlay Canvas + CanvasRenderer to confirm UI scenes save cleanly!
        ui_canvas = client.call_tool("gameobject_create", {"name": "HudCanvas"})
        c_comp = client.call_tool("component_add", {"gameObjectId": ui_canvas["id"], "type": "Canvas"})
        client.call_tool("component_add", {"gameObjectId": ui_canvas["id"], "type": "CanvasRenderer"})
        client.call_tool("property_set", {"targetId": c_comp["id"], "propertyPath": "m_SortingOrder", "value": 5})

        # Save scene cleanly before screenshot & Play tests
        client.call_tool("scene_save", {"scene": "Assets/Scenes/Main.unity"})
        # Confirm primitive mesh serialized with built-in Cube fileID 10202 (never {fileID: 0})!
        saved_scene_yaml = (project_dir / "Assets/Scenes/Main.unity").read_text(encoding="utf-8")
        assert "fileID: 10202, guid: 0000000000000000e000000000000000, type: 0" in saved_scene_yaml, (
            "Expected built-in Cube mesh reference in saved scene YAML"
        )

        # ── Section 7: Editor Camera, Selection, Tool Hotkeys, Picking & Gizmo Screenshot ──
        print("[6/10] Testing Section 7 (Editor Camera, Selection, Picking, 3D Gizmos, Headless Screenshots)...")
        client.call_tool("editor_selection_set", {"id": cube_id})
        sel = client.call_tool("editor_selection_get")
        assert sel["activeId"] == cube_id and cube_id in sel["selectedIds"]
        st_sel = client.call_tool("session_status")
        assert st_sel["activeSelectionId"] == cube_id and cube_id in st_sel["selectedIds"]

        tool_res = client.call_tool("editor_tool_set", {"tool": "move", "pivotSpace": "global", "showGizmos": True})
        assert tool_res["tool"] == "move" and tool_res["pivotSpace"] == "global"

        client.call_tool("editor_camera_focus", {"targetId": cube_id, "distance": 5.0, "eulerAngles": [20, -30, 0]})
        ecam = client.call_tool("editor_camera_get")
        assert ecam["showGrid"] is True and ecam["showGizmos"] is True and ecam["tool"] == "move"
        client.call_tool("editor_camera_set", {"fov": 55.0, "showGrid": True, "showGizmos": True})

        ed_shot_path = scratch_out / "editor_camera.png"
        ed_shot = client.call_tool(
            "screenshot",
            {"source": "editor_camera", "width": 320, "height": 180, "savePath": str(ed_shot_path)},
        )
        verify_png(ed_shot["image"]["data"], 320, 180)
        verify_png_not_all_black(ed_shot_path)

        # Verify 3D Transform Gizmo renders visibly on top of the selected object when showGizmos=true
        # by comparing against showGizmos=false from the exact same camera viewpoint.
        client.call_tool("editor_camera_set", {"showGrid": False, "showGizmos": False})
        no_gizmo_path = scratch_out / "editor_no_gizmo.png"
        no_gizmo_shot = client.call_tool(
            "screenshot",
            {"source": "editor_camera", "width": 320, "height": 180, "savePath": str(no_gizmo_path)},
        )
        verify_png(no_gizmo_shot["image"]["data"], 320, 180)

        client.call_tool("editor_camera_set", {"showGrid": False, "showGizmos": True})
        with_gizmo_path = scratch_out / "editor_with_gizmo.png"
        with_gizmo_shot = client.call_tool(
            "screenshot",
            {"source": "editor_camera", "width": 320, "height": 180, "savePath": str(with_gizmo_path)},
        )
        verify_png(with_gizmo_shot["image"]["data"], 320, 180)
        assert with_gizmo_shot["image"]["data"] != no_gizmo_shot["image"]["data"], (
            "Expected visible 3D transform gizmo difference between showGizmos=true and showGizmos=false"
        )
        client.call_tool("editor_camera_set", {"showGrid": True, "showGizmos": True})

        # Interactive viewport hotkeys & scene object picking via input_key / input_mouse in Edit mode
        client.call_tool("input_key", {"action": "press", "key": "E", "holdFrames": 1})
        assert client.call_tool("session_status")["editorTool"] == "rotate"
        client.call_tool("input_key", {"action": "press", "key": "R", "holdFrames": 1})
        assert client.call_tool("session_status")["editorTool"] == "scale"
        client.call_tool("input_key", {"action": "press", "key": "W", "holdFrames": 1})
        assert client.call_tool("session_status")["editorTool"] == "move"
        client.call_tool("input_key", {"action": "press", "key": "X", "holdFrames": 1})
        assert client.call_tool("session_status")["pivotSpace"] == "local"

        # Clear selection, focus straight onto cube_id, and click viewport center (320, 180) to pick it!
        client.call_tool("editor_selection_set", {"clear": True})
        assert client.call_tool("editor_selection_get")["count"] == 0
        client.call_tool("editor_camera_focus", {"targetId": cube_id, "distance": 5.0, "eulerAngles": [0, 0, 0]})
        client.call_tool("input_mouse", {"action": "click", "x": 320, "y": 180, "button": 0})
        picked_sel = client.call_tool("editor_selection_get")
        assert picked_sel["activeId"] == cube_id, f"Expected LMB click to pick cube_id {cube_id}, got {picked_sel}"

        # Interactive Move gizmo drag along +X (global): X arrow extends right from screen center (320, 180).
        client.call_tool("editor_tool_set", {"tool": "move", "pivotSpace": "global", "showGizmos": True})
        before_drag = client.call_tool("transform_get", {"id": cube_id})["position"]
        client.call_tool("input_mouse", {"action": "drag", "x": 355, "y": 180, "toX": 420, "toY": 180, "button": 0, "steps": 4})
        after_drag = client.call_tool("transform_get", {"id": cube_id})["position"]
        assert after_drag[0] > before_drag[0] + 0.3, f"Expected Move gizmo +X drag to increase X: {before_drag} -> {after_drag}"
        assert abs(after_drag[1] - before_drag[1]) < 0.05 and abs(after_drag[2] - before_drag[2]) < 0.05

        # Single grouped Undo reverts the entire multi-step gizmo drag in one step!
        client.call_tool("undo", {"steps": 1})
        undone_drag = client.call_tool("transform_get", {"id": cube_id})["position"]
        assert abs(undone_drag[0] - before_drag[0]) < 1e-3, f"Expected single Undo to revert gizmo drag: {before_drag} vs {undone_drag}"
        client.call_tool("scene_save", {"scene": "Assets/Scenes/Main.unity"})

        gv_shot_path = scratch_out / "game_view.png"
        gv_shot = client.call_tool(
            "screenshot",
            {"source": "game_view", "width": 320, "height": 180, "savePath": str(gv_shot_path)},
        )
        verify_png(gv_shot["image"]["data"], 320, 180)
        verify_png_not_all_black(gv_shot_path)
        print("      Verified non-black 320x180 PNG screenshots, visible 3D gizmos, picking, hotkeys, and gizmo drag+undo.")

        # ── Section 9 & 10: Agent Superpowers (Introspection, Spatial, Animation/Animator YAML, Telemetry) ──
        print("[6.5/10] Testing Agent Superpowers (type_inspect, shader_properties_list, bounds_get, scene_raycast, anim/controller YAML, runtime_stats)...")
        inspected_actor = client.call_tool("type_inspect", {"typeName": "McpTestActor"})
        assert inspected_actor["isMonoBehaviour"] is True
        actor_prop_paths = {p["propertyPath"] for p in inspected_actor["properties"]}
        assert "speed" in actor_prop_paths and "label" in actor_prop_paths

        inspected_light = client.call_tool("type_inspect", {"typeName": "Light"})
        light_props = {p["propertyPath"]: p for p in inspected_light["properties"]}
        assert "m_Intensity" in light_props and "m_Type" in light_props
        assert light_props["m_Type"]["propertyType"] == "Enum"
        assert "Directional" in light_props["m_Type"]["enumNames"]

        std_shader = client.call_tool("shader_properties_list", {"shader": "Standard"})
        std_names = {p["name"]: p for p in std_shader["properties"]}
        assert "_Color" in std_names and "_Metallic" in std_names and "_MainTex" in std_names
        assert std_names["_Metallic"]["type"] == "Range" and len(std_names["_Metallic"]["range"]) == 2

        mat_shader = client.call_tool("shader_properties_list", {"materialPath": "Assets/Materials/TestMat.mat"})
        mat_names = {p["name"]: p for p in mat_shader["properties"]}
        assert "_Color" in mat_names and "currentValue" in mat_names["_Color"]

        # Spatial bounds & raycast surface placement
        floor_pad = client.call_tool(
            "gameobject_create",
            {"name": "RaycastFloor", "primitive": "Cube", "position": [0, -0.5, 8], "localScale": [6, 1, 6]},
        )
        floor_bounds = client.call_tool("bounds_get", {"id": floor_pad["id"]})
        assert floor_bounds["hasBounds"] is True
        assert abs(floor_bounds["max"][1] - 0.0) < 1e-2
        assert abs(floor_bounds["size"][0] - 6.0) < 1e-2

        rc = client.call_tool(
            "scene_raycast",
            {"origin": [0, 5, 8], "direction": [0, -1, 0], "maxDistance": 20},
        )
        assert rc["hitCount"] >= 1
        assert rc["hits"][0]["objectId"] == floor_pad["id"]
        assert abs(rc["hits"][0]["point"][1] - 0.0) < 1e-2
        assert abs(rc["hits"][0]["normal"][1] - 1.0) < 1e-2

        # AnimationClip authoring & readback (standard Unity .anim YAML)
        clip_res = client.call_tool(
            "animation_clip_set_curve",
            {
                "path": "Assets/Animations/CrystalBob.anim",
                "sampleRate": 60,
                "loopTime": True,
                "curves": [
                    {
                        "relativePath": "",
                        "componentType": "Transform",
                        "propertyName": "localPosition.y",
                        "tangentMode": "linear",
                        "keys": [
                            {"time": 0.0, "value": 1.0},
                            {"time": 0.5, "value": 2.5},
                            {"time": 1.0, "value": 1.0},
                        ],
                    },
                    {
                        "relativePath": "",
                        "componentType": "Transform",
                        "propertyName": "localEulerAnglesRaw.y",
                        "tangentMode": "linear",
                        "keys": [
                            {"time": 0.0, "value": 0.0},
                            {"time": 1.0, "value": 360.0},
                        ],
                    },
                ],
            },
        )
        assert clip_res["saved"] is True and clip_res["curveCount"] == 2
        assert clip_res["loopTime"] is True and clip_res["settings"]["loopTime"] is True
        clip_read = client.call_tool("animation_clip_get", {"path": "Assets/Animations/CrystalBob.anim"})
        assert clip_read["curveCount"] == 2 and clip_read["loopTime"] is True and abs(clip_read["frameRate"] - 60.0) < 1e-3
        assert (project_dir / "Assets/Animations/CrystalBob.anim").exists()

        # Verify atomic error handling on unwritable clip (must NOT create orphan .anim on disk).
        bad_clip_err = client.call_tool(
            "animation_clip_set_curve",
            {
                "path": "Assets/Animations/ShouldNotExist.anim",
                "legacy": True,
                "componentType": "Transform",
                "propertyName": "localPosition.y",
                "keys": [{"time": 0.0, "value": 0.0}, {"time": 1.0, "value": 1.0}],
            },
            expect_error=True,
        )
        assert bad_clip_err["code"] == "unsupported_clip_curve"
        assert not (project_dir / "Assets/Animations/ShouldNotExist.anim").exists(), "Failed clip creation left orphan file!"

        # AnimatorController create (with 2D [x, y] state position), inspect, and edit (standard Unity .controller YAML)
        ctrl_res = client.call_tool(
            "animator_controller_create",
            {
                "path": "Assets/Animations/Crystal.controller",
                "parameters": [
                    {"name": "Active", "type": "Bool", "defaultBool": False},
                    {"name": "Speed", "type": "Float", "defaultFloat": 1.0},
                ],
                "states": [
                    {"name": "Float", "motionPath": "Assets/Animations/CrystalBob.anim", "speed": 1.0, "position": [240, 40]},
                    {"name": "Idle", "speed": 1.0, "position": [240, 140]},
                ],
                "defaultState": "Float",
                "transitions": [
                    {
                        "from": "Float",
                        "to": "Idle",
                        "hasExitTime": False,
                        "duration": 0.2,
                        "conditions": [{"parameter": "Active", "mode": "If"}],
                    }
                ],
            },
        )
        assert ctrl_res["parameterCount"] == 2 and ctrl_res["layers"][0]["defaultState"] == "Float"

        # Atomic edit rollback check: failing second op must NOT partially apply first op!
        bad_edit = client.call_tool(
            "animator_controller_edit",
            {
                "path": "Assets/Animations/Crystal.controller",
                "operations": [
                    {"op": "add_parameter", "name": "ShouldNotBeAdded", "type": "Trigger"},
                    {"op": "add_transition", "from": "Idle", "to": "NonExistentState"},
                ],
            },
            expect_error=True,
        )
        assert bad_edit["code"] == "not_found"
        after_bad = client.call_tool("animator_controller_inspect", {"path": "Assets/Animations/Crystal.controller"})
        assert after_bad["parameterCount"] == 2, f"Failed batch edit mutated controller partially: {after_bad}"

        ctrl_edit = client.call_tool(
            "animator_controller_edit",
            {
                "path": "Assets/Animations/Crystal.controller",
                "operations": [
                    {"op": "add_parameter", "name": "Pulse", "type": "Trigger"},
                    {"op": "edit_state", "name": "Float", "speed": 1.5, "position": [260, 60]},
                    {"op": "add_transition", "from": "Idle", "to": "Float", "hasExitTime": False, "duration": 0.15, "conditions": [{"parameter": "Pulse", "mode": "If"}]},
                ],
            },
        )
        assert ctrl_edit["parameterCount"] == 3 and ctrl_edit["saved"] is True
        ctrl_insp = client.call_tool("animator_controller_inspect", {"path": "Assets/Animations/Crystal.controller"})
        float_state = next(s for s in ctrl_insp["layers"][0]["states"] if s["name"] == "Float")
        assert abs(float_state["speed"] - 1.5) < 1e-3
        assert float_state["motionPath"] == "Assets/Animations/CrystalBob.anim"
        assert (project_dir / "Assets/Animations/Crystal.controller").exists()

        # Attach Animator + controller to a crystal placed on RaycastFloor!
        crystal = client.call_tool(
            "gameobject_create",
            {"name": "AnimatedCrystal", "primitive": "Cube", "position": [0, 1.0, 8], "localScale": [0.5, 0.5, 0.5]},
        )
        crystal_anim = client.call_tool("component_add", {"gameObjectId": crystal["id"], "type": "Animator"})
        client.call_tool(
            "property_set",
            {"targetId": crystal_anim["id"], "propertyPath": "m_Controller", "value": "Assets/Animations/Crystal.controller"},
        )
        client.call_tool("scene_save", {"scene": "Assets/Scenes/Main.unity"})

        edit_stats = client.call_tool("runtime_stats")
        assert edit_stats["phase"] == "edit" and edit_stats["isPlaying"] is False
        assert edit_stats["managedHeapMb"] > 0

        # ── Sections 11-14: Batch Execution, uGUI/RectTransform, RenderSettings, 2D Sprites & Tilemaps ──
        print("[6b/10] Testing batch_execute, uGUI/RectTransform, RenderSettings, sprite_slice_set, and tilemap_*...")

        # 1. batch_execute guards: recursive batch_execute & disallowed session_close fail cleanly with zero mutations.
        rec_err = client.call_tool(
            "batch_execute",
            {"operations": [{"tool": "batch_execute", "arguments": {"operations": []}}]},
            expect_error=True,
        )
        assert rec_err["code"] == "recursive_batch", f"Expected recursive_batch, got {rec_err}"

        close_err = client.call_tool(
            "batch_execute",
            {"operations": [{"tool": "session_close", "arguments": {"discard": True}}]},
            expect_error=True,
        )
        assert close_err["code"] == "disallowed_in_batch", f"Expected disallowed_in_batch, got {close_err}"

        # 2. batch_execute stopOnError: true stops at failed step and reports failedIndex.
        stop_batch = client.call_tool(
            "batch_execute",
            {
                "stopOnError": True,
                "operations": [
                    {"tool": "gameobject_create", "arguments": {"name": "BatchTempBeforeFail"}},
                    {"tool": "transform_get", "arguments": {"id": "go:999999:1"}},
                    {"tool": "gameobject_create", "arguments": {"name": "BatchTempSkipped"}},
                ],
            },
        )
        assert stop_batch["ok"] is False and stop_batch["stoppedOnError"] is True
        assert stop_batch["failedIndex"] == 1 and stop_batch["completed"] == 2
        assert client.call_tool("scene_find", {"name": "BatchTempSkipped", "matchMode": "exact"})["total"] == 0
        client.call_tool("gameobject_delete", {"id": stop_batch["results"][0]["result"]["id"]})

        # 3. sprite_slice_set: Multiple grid slice (64x32 with 1 transparent cell -> 7 sprites when skipEmpty=true),
        # trailing underscore in namePrefix doesn't double-underscore, and re-slicing preserves exact slice order!
        sliced_skip = client.call_tool(
            "sprite_slice_set",
            {
                "path": "Assets/Art/tilesheet.png",
                "mode": "Multiple",
                "pixelsPerUnit": 16,
                "filterMode": "Point",
                "grid": {"cellWidth": 16, "cellHeight": 16, "namePrefix": "tile_", "skipEmpty": True},
            },
        )
        assert sliced_skip["mode"] == "Multiple" and sliced_skip["spriteCount"] == 7, f"skipEmpty failed: {sliced_skip}"
        assert [s["name"] for s in sliced_skip["sprites"]] == [f"tile_{i}" for i in range(7)], f"Order/prefix mismatch: {sliced_skip}"

        # Re-slice without skipEmpty -> must still return tile_0..tile_7 in exact declared order!
        sliced = client.call_tool(
            "sprite_slice_set",
            {
                "path": "Assets/Art/tilesheet.png",
                "mode": "Multiple",
                "pixelsPerUnit": 16,
                "filterMode": "Point",
                "grid": {"cellWidth": 16, "cellHeight": 16, "namePrefix": "tile"},
            },
        )
        assert sliced["mode"] == "Multiple" and sliced["spriteCount"] == 8, f"Unexpected slice result: {sliced}"
        sprite_names = [s["name"] for s in sliced["sprites"]]
        assert sprite_names == [f"tile_{i}" for i in range(8)], f"Re-slice order mismatch: {sprite_names}"

        single_icon = client.call_tool(
            "sprite_slice_set",
            {
                "path": "Assets/Art/icon.png",
                "mode": "Single",
                "pixelsPerUnit": 32,
                "filterMode": "Point",
                "pivot": [0.5, 0.5],
            },
        )
        assert single_icon["mode"] == "Single" and single_icon["spriteCount"] == 1

        # 4. batch_execute with grouped Undo + $0.id / $prev.id interpolation: verify single Undo reverts entire batch!
        undo_batch = client.call_tool(
            "batch_execute",
            {
                "undoGroupName": "BuildThrowawayHud",
                "operations": [
                    {"tool": "ui_create", "arguments": {"kind": "canvas", "name": "ThrowawayCanvas"}},
                    {"tool": "ui_create", "arguments": {"kind": "panel", "name": "ThrowawayPanel", "parentId": "$0.id"}},
                    {"tool": "ui_create", "arguments": {"kind": "button", "name": "ThrowawayBtn", "parentId": "$prev.id", "text": "Temp"}},
                ],
            },
        )
        assert undo_batch["ok"] is True and undo_batch["succeeded"] == 3
        undo_status = client.call_tool("session_status")["undo"]
        assert undo_status["latestUndo"] == "BuildThrowawayHud", f"Expected batch undoGroupName preserved, got {undo_status}"
        assert client.call_tool("scene_find", {"name": "ThrowawayCanvas", "matchMode": "exact"})["total"] == 1
        assert client.call_tool("scene_find", {"name": "ThrowawayBtn", "matchMode": "exact"})["total"] == 1
        client.call_tool("undo")
        assert client.call_tool("scene_find", {"name": "ThrowawayCanvas", "matchMode": "exact"})["total"] == 0
        assert client.call_tool("scene_find", {"name": "ThrowawayBtn", "matchMode": "exact"})["total"] == 0

        # Create the real MainUiCanvas + TopBar + TitleText + centered ActionButton + McpUiButtonHook in ONE batch!
        ui_batch = client.call_tool(
            "batch_execute",
            {
                "undoGroupName": "BuildMainUiBatch",
                "operations": [
                    {
                        "tool": "ui_create",
                        "arguments": {
                            "kind": "canvas",
                            "name": "MainUiCanvas",
                            "renderMode": "ScreenSpaceOverlay",
                            "scaleMode": "ScaleWithScreenSize",
                            "referenceResolution": [640, 360],
                            "sortingOrder": 10,
                            "ensureEventSystem": True,
                        },
                    },
                    {
                        "tool": "ui_create",
                        "arguments": {
                            "kind": "panel",
                            "name": "TopBar",
                            "parentId": "$0.id",
                            "color": [0.1, 0.12, 0.18, 0.85],
                            "preset": "top_stretch",
                            "anchoredPosition": [0, 0],
                            "sizeDelta": [0, 48],
                        },
                    },
                    {
                        "tool": "ui_create",
                        "arguments": {
                            "kind": "text",
                            "name": "TitleText",
                            "parentId": "$1.id",
                            "text": "Unbound HUD",
                            "fontSize": 18,
                            "color": [1, 1, 1, 1],
                            "preset": "center",
                            "sizeDelta": [240, 36],
                        },
                    },
                    {
                        "tool": "ui_create",
                        "arguments": {
                            "kind": "button",
                            "name": "ActionButton",
                            "parentId": "$0.id",
                            "text": "Click Me",
                            "fontSize": 18,
                            "color": [0.2, 0.6, 0.9, 1.0],
                            "textColor": [1, 1, 1, 1],
                            "preset": "center",
                            "anchoredPosition": [0, 0],
                            "sizeDelta": [220, 90],
                        },
                    },
                    {
                        "tool": "component_add",
                        "arguments": {
                            "gameObjectId": "$prev.id",
                            "type": "McpUiButtonHook",
                        },
                    },
                ],
            },
        )
        assert ui_batch["ok"] is True and ui_batch["succeeded"] == 5, f"UI batch failed: {ui_batch}"
        hud_canvas_id = ui_batch["results"][0]["result"]["id"]
        assert ui_batch["results"][0]["result"].get("eventSystemId"), "Expected EventSystem auto-created"
        action_btn_id = ui_batch["results"][3]["result"]["id"]

        # Test remaining UI kinds (image, slider, toggle, input_field, scroll_view, horizontal/vertical/grid layouts) & rect_transform_get/set!
        img_ui = client.call_tool(
            "ui_create",
            {
                "kind": "image",
                "name": "IconImg",
                "parentId": hud_canvas_id,
                "spritePath": "Assets/Art/icon.png",
                "preset": "top_left",
                "anchoredPosition": [20, -20],
                "sizeDelta": [32, 32],
            },
        )
        rt_read = client.call_tool("rect_transform_get", {"id": img_ui["id"]})
        assert abs(rt_read["anchorMin"][0] - 0.0) < 1e-3 and abs(rt_read["anchorMin"][1] - 1.0) < 1e-3
        rt_updated = client.call_tool(
            "rect_transform_set",
            {"id": img_ui["id"], "preset": "bottom_right", "anchoredPosition": [-16, 16], "sizeDelta": [40, 40]},
        )
        assert abs(rt_updated["anchorMax"][0] - 1.0) < 1e-3 and abs(rt_updated["sizeDelta"][0] - 40.0) < 1e-3

        for extra_ui_args in (
            {"kind": "slider", "name": "VolumeSlider", "parentId": hud_canvas_id, "minValue": 0, "maxValue": 100, "value": 50, "wholeNumbers": True, "preset": "bottom_left", "anchoredPosition": [100, 30]},
            {"kind": "toggle", "name": "MuteToggle", "parentId": hud_canvas_id, "text": "Mute", "isOn": False, "preset": "bottom_left", "anchoredPosition": [100, 65]},
            {"kind": "input_field", "name": "NameField", "parentId": hud_canvas_id, "placeholder": "Enter name...", "preset": "bottom_center", "anchoredPosition": [0, 28]},
            {"kind": "scroll_view", "name": "LogScroll", "parentId": hud_canvas_id, "preset": "middle_right", "anchoredPosition": [-100, 0], "sizeDelta": [160, 120]},
            {"kind": "horizontal_layout", "name": "HRow", "parentId": hud_canvas_id, "spacing": 8, "padding": [4, 4, 4, 4], "childAlignment": "MiddleCenter"},
            {"kind": "vertical_layout", "name": "VCol", "parentId": hud_canvas_id, "spacing": 6, "childControlWidth": True, "childForceExpandHeight": False},
            {"kind": "grid_layout", "name": "ItemGrid", "parentId": hud_canvas_id, "cellSize": [48, 48], "spacing": [4, 4], "constraint": "FixedColumnCount", "constraintCount": 3},
        ):
            created_ui = client.call_tool("ui_create", extra_ui_args)
            assert created_ui["kind"] == extra_ui_args["kind"]

        # 5. render_settings_get / render_settings_set (ambient, fog, skybox, explicit sun) + YAML persistence!
        dir_lights = client.call_tool("scene_find", {"componentType": "Light"})
        sun_handle = dir_lights["results"][0]["id"]
        sky_mat = client.call_tool("asset_create", {"kind": "material", "path": "Assets/Materials/TestSky.mat", "shader": "Skybox/Procedural"})
        assert sky_mat["path"] == "Assets/Materials/TestSky.mat"
        rs_after = client.call_tool(
            "render_settings_set",
            {
                "ambientMode": "Trilight",
                "ambientSkyColor": [0.25, 0.35, 0.55, 1.0],
                "ambientEquatorColor": [0.18, 0.22, 0.28, 1.0],
                "ambientGroundColor": [0.08, 0.07, 0.06, 1.0],
                "ambientIntensity": 1.2,
                "fog": True,
                "fogMode": "Linear",
                "fogColor": [0.6, 0.7, 0.8, 1.0],
                "fogStartDistance": 12.0,
                "fogEndDistance": 140.0,
                "skybox": "Assets/Materials/TestSky.mat",
                "sun": sun_handle,
            },
        )
        assert rs_after["ambientMode"] == "Trilight" and rs_after["fog"] is True
        assert rs_after["skybox"]["assetPath"] == "Assets/Materials/TestSky.mat"
        assert rs_after["sun"]["isExplicit"] is True
        rs_get = client.call_tool("render_settings_get")
        assert abs(rs_get["fogEndDistance"] - 140.0) < 1e-3

        # 6. tilemap_create, tilemap_set_tiles (spritePath auto-Tile creation + tilePath + clear), tilemap_get_tiles!
        tm_created = client.call_tool(
            "tilemap_create",
            {
                "name": "GroundTiles",
                "gridName": "LevelGrid",
                "cellSize": [1, 1, 0],
                "sortingOrder": 1,
                "addCollider": True,
            },
        )
        assert tm_created["id"] == tm_created["tilemapId"], f"Expected tilemap_create to expose id == tilemapId: {tm_created}"
        tm_id = tm_created["id"]
        paint_res = client.call_tool(
            "tilemap_set_tiles",
            {
                "id": tm_id,
                "tiles": [
                    {"position": [0, 0, 0], "spritePath": "Assets/Art/tilesheet.png:tile_0", "tileAssetPath": "Assets/Art/Tiles/Grass.asset"},
                    {"position": [1, 0, 0], "spritePath": "Assets/Art/tilesheet.png:tile_1", "tileAssetPath": "Assets/Art/Tiles/Dirt.asset"},
                    {"position": [2, 0, 0], "spritePath": "Assets/Art/tilesheet.png:tile_0", "tileAssetPath": "Assets/Art/Tiles/Grass.asset", "color": [0.8, 1.0, 0.8, 1.0]},
                    {"position": [3, 0, 0], "spritePath": "Assets/Art/tilesheet.png:tile_2"},
                ],
            },
        )
        assert paint_res["paintedCount"] == 4 and paint_res["totalTiles"] == 4
        assert "Assets/Art/Tiles/Grass.asset" in paint_res["createdTileAssets"]

        # Paint using explicit tilePath & clear one tile!
        paint_res2 = client.call_tool(
            "tilemap_set_tiles",
            {
                "id": tm_id,
                "tiles": [
                    {"position": [0, 1, 0], "tilePath": "Assets/Art/Tiles/Grass.asset"},
                    {"position": [3, 0, 0], "clear": True},
                ],
            },
        )
        assert paint_res2["paintedCount"] == 1 and paint_res2["clearedCount"] == 1 and paint_res2["totalTiles"] == 4

        got_tiles = client.call_tool("tilemap_get_tiles", {"id": tm_id})
        assert got_tiles["totalTiles"] == 4
        assert any(t["position"] == [0, 1, 0] and t["tilePath"] == "Assets/Art/Tiles/Grass.asset" for t in got_tiles["tiles"])
        got_filtered = client.call_tool("tilemap_get_tiles", {"id": tm_id, "bounds": {"min": [0, 1], "max": [1, 1]}})
        assert got_filtered["totalTiles"] == 1

        # Save scene and verify RenderSettings + Tilemap + Canvas YAML are persisted cleanly on disk!
        # 7. ParticleSystem authoring, Edit-mode preview + screenshot, Physics/Physics2D settings + layer matrices, packages_list, asmdef_create/list!
        vfx_go = client.call_tool(
            "gameobject_create",
            {"name": "SparkEmitter", "position": [0, 1.5, 0]},
        )
        vfx_id = vfx_go["id"]
        client.call_tool("component_add", {"gameObjectId": vfx_id, "type": "ParticleSystem"})
        ps_initial = client.call_tool("particle_system_get", {"id": vfx_id})
        assert ps_initial["renderer"] is not None

        ps_configured = client.call_tool(
            "particle_system_set",
            {
                "id": vfx_id,
                "main": {
                    "duration": 2.0,
                    "loop": True,
                    "startLifetime": [0.4, 0.8],
                    "startSpeed": 4.0,
                    "startSize": 0.4,
                    "startColor": [1.0, 0.6, 0.1, 1.0],
                    "gravityModifier": 0.25,
                    "maxParticles": 300,
                    "simulationSpace": "World",
                    "playOnAwake": True,
                },
                "emission": {
                    "enabled": True,
                    "rateOverTime": 50,
                    "bursts": [{"time": 0.0, "count": 15, "cycleCount": 1, "repeatInterval": 0.01, "probability": 1.0}],
                },
                "shape": {
                    "enabled": True,
                    "shapeType": "Cone",
                    "radius": 0.5,
                    "angle": 25.0,
                },
                "colorOverLifetime": {
                    "enabled": True,
                    "gradient": {
                        "colorKeys": [
                            {"color": [1.0, 0.9, 0.2, 1.0], "time": 0.0},
                            {"color": [1.0, 0.1, 0.0, 0.0], "time": 1.0},
                        ]
                    },
                },
                "sizeOverLifetime": {
                    "enabled": True,
                    "curve": [
                        {"time": 0.0, "value": 1.0},
                        {"time": 1.0, "value": 0.15},
                    ],
                },
                "renderer": {
                    "renderMode": "Billboard",
                    "material": "Default-ParticleSystem.mat",
                    "sortingOrder": 4,
                },
                "undoGroupName": "SetupSparkEmitter",
            },
        )
        assert abs(ps_configured["main"]["duration"] - 2.0) < 1e-3
        assert ps_configured["main"]["maxParticles"] == 300
        assert ps_configured["emission"]["bursts"][0]["maxCount"] == 15
        assert ps_configured["colorOverLifetime"]["enabled"] is True
        assert ps_configured["sizeOverLifetime"]["enabled"] is True
        assert ps_configured["renderer"]["sortingOrder"] == 4
        assert ps_configured["renderer"]["material"] is not None

        # Undo + Redo on particle_system_set
        client.call_tool("undo")
        assert client.call_tool("particle_system_get", {"id": vfx_id})["main"]["maxParticles"] == 1000
        client.call_tool("redo")
        assert client.call_tool("particle_system_get", {"id": vfx_id})["main"]["maxParticles"] == 300

        # Edit-mode particle_system_preview + screenshot verification
        preview = client.call_tool("particle_system_preview", {"id": vfx_id, "time": 0.5, "restart": True})
        assert preview["particleCount"] > 0, f"Expected live preview particles, got {preview}"
        client.call_tool("editor_camera_focus", {"targetId": vfx_id})
        vfx_shot_path = scratch_out / "vfx_edit_preview.png"
        vfx_shot = client.call_tool(
            "screenshot",
            {"source": "editor_camera", "width": 320, "height": 180, "savePath": str(vfx_shot_path)},
        )
        verify_png(vfx_shot["image"]["data"], 320, 180)
        verify_png_not_all_black(vfx_shot_path)
        cleared_preview = client.call_tool("particle_system_preview", {"id": vfx_id, "clear": True})
        assert cleared_preview["particleCount"] == 0

        # Physics & Physics2D settings + 3D/2D Layer Collision Matrices
        client.call_tool("project_settings_set", {"section": "layers", "values": {"8": "Player", "9": "Enemy"}})
        phys_set = client.call_tool(
            "physics_settings_set",
            {
                "physics3d": {
                    "gravity": [0, -14.5, 0],
                    "defaultSolverIterations": 8,
                    "defaultSolverVelocityIterations": 2,
                    "defaultContactOffset": 0.02,
                    "layerCollisions": [{"layerA": "Player", "layerB": "Enemy", "collide": False}],
                },
                "physics2d": {
                    "gravity": [0, -11.0],
                    "velocityIterations": 9,
                    "positionIterations": 4,
                    "defaultContactOffset": 0.015,
                    "layerCollisions": [{"layerA": "Player", "layerB": "Enemy", "collide": False}],
                },
            },
        )
        assert phys_set["saved"] is True
        phys_get = client.call_tool("physics_settings_get", {"mode": "both"})
        assert abs(phys_get["physics3d"]["gravity"][1] - (-14.5)) < 1e-3
        assert phys_get["physics3d"]["defaultSolverIterations"] == 8
        assert any(
            p["layerAName"] == "Player" and p["layerBName"] == "Enemy"
            for p in phys_get["physics3d"]["ignoredLayerPairs"]
        ), f"Missing 3D ignored pair: {phys_get['physics3d']['ignoredLayerPairs']}"
        assert abs(phys_get["physics2d"]["gravity"][1] - (-11.0)) < 1e-3
        assert any(
            p["layerAName"] == "Player" and p["layerBName"] == "Enemy"
            for p in phys_get["physics2d"]["ignoredLayerPairs"]
        ), f"Missing 2D ignored pair: {phys_get['physics2d']['ignoredLayerPairs']}"
        assert "m_Gravity: {x: 0, y: -14.5, z: 0}" in (project_dir / "ProjectSettings/DynamicsManager.asset").read_text(encoding="utf-8")
        assert "m_Gravity: {x: 0, y: -11}" in (project_dir / "ProjectSettings/Physics2DSettings.asset").read_text(encoding="utf-8")

        # Packages & Assembly Definitions (packages_list, asmdef_create, asmdef_list + live compile!)
        pkgs = client.call_tool("packages_list", {})
        assert pkgs["hasManifest"] is True and pkgs["count"] >= 1
        assert any(p["name"] == "com.unity.ugui" for p in pkgs["packages"])

        asm_created = client.call_tool(
            "asmdef_create",
            {
                "path": "Assets/Scripts/CustomModule/CustomModule.asmdef",
                "rootNamespace": "CustomModule",
                "references": [],
                "autoReferenced": True,
            },
        )
        assert asm_created["created"] is True and asm_created["name"] == "CustomModule"
        assert (project_dir / "Assets/Scripts/CustomModule/CustomModule.asmdef.meta").exists()
        (project_dir / "Assets/Scripts/CustomModule/CustomHelper.cs").write_text(
            "namespace CustomModule { public static class CustomHelper { public static int Answer() => 42; } }\n",
            encoding="utf-8",
        )
        asm_list = client.call_tool("asmdef_list", {"search": "CustomModule"})
        assert asm_list["count"] == 1 and asm_list["assemblies"][0]["scriptCount"] == 1
        custom_compile = client.call_tool("scripts_compile", {"reload": True, "force": True})
        assert custom_compile["errorCount"] == 0, f"CustomModule asmdef compile failed: {custom_compile}"

        # ── Section 18–20: Project Settings (Tags/Layers/Build/Quality/Player), Audio, Prefab Overrides & Diagnostics ──
        print("[6d/10] Testing Tags/Layers, Build/Quality/Player Settings, Audio, Prefab Overrides & Scene Validation...")
        tl_set = client.call_tool(
            "tags_layers_set",
            {
                "tags": {"add": ["Collectible", "Hazard"]},
                "layers": {"set": [{"index": 10, "name": "Collectibles"}]},
                "sortingLayers": {"add": ["Background", {"name": "Gameplay", "locked": False}, "UIFront"]},
            },
        )
        assert tl_set["saved"] is True
        assert "Collectible" in tl_set["tags"]["custom"]
        assert any(sl["name"] == "Gameplay" for sl in tl_set["sortingLayers"])
        # Built-in layer protection control
        bad_layer_err = client.call_tool(
            "tags_layers_set",
            {"layers": {"set": [{"index": 5, "name": "Illegal"}]}},
            expect_error=True,
        )
        assert bad_layer_err["code"] == "invalid_argument"

        bs_set = client.call_tool(
            "build_settings_set",
            {
                "scenes": [
                    {"path": "Assets/Scenes/Main.unity", "enabled": True},
                    {"path": "Assets/Scenes/Extra.unity", "enabled": True},
                ]
            },
        )
        assert bs_set["saved"] is True and bs_set["count"] == 2 and bs_set["enabledCount"] == 2
        bs_get = client.call_tool("build_settings_get")
        assert bs_get["scenes"][0]["path"] == "Assets/Scenes/Main.unity" and bs_get["scenes"][0]["exists"] is True

        qs_set = client.call_tool(
            "quality_settings_set",
            {
                "currentLevel": "High",
                "vSyncCount": 0,
                "shadows": "All",
                "shadowResolution": "High",
                "shadowDistance": 95.0,
                "shadowCascades": 2,
                "antiAliasing": 4,
                "pixelLightCount": 4,
                "anisotropicFiltering": "ForceEnable",
            },
        )
        assert qs_set["saved"] is True and qs_set["currentLevelName"] == "High"
        assert qs_set["settings"]["antiAliasing"] == 4 and qs_set["settings"]["vSyncCount"] == 0
        qs_get = client.call_tool("quality_settings_get")
        assert qs_get["currentLevelName"] == "High" and abs(qs_get["settings"]["shadowDistance"] - 95.0) < 1e-2

        ps_set = client.call_tool(
            "player_settings_set",
            {
                "productName": "UnboundMcpDemo",
                "companyName": "UnboundTest",
                "bundleVersion": "1.2.0",
                "defaultScreenWidth": 1280,
                "defaultScreenHeight": 720,
                "runInBackground": True,
            },
        )
        assert ps_set["saved"] is True and ps_set["productName"] == "UnboundMcpDemo"
        ps_get = client.call_tool("player_settings_get")
        assert ps_get["bundleVersion"] == "1.2.0"

        # AudioImporter (.meta) + AudioSource authoring, Undo/Redo & YAML persistence
        audio_imp_before = client.call_tool("audio_import_get", {"path": "Assets/Audio/Tone.wav"})
        assert audio_imp_before["importerType"] == "UnityEditor.AudioImporter"
        audio_imp_after = client.call_tool(
            "audio_import_set",
            {
                "path": "Assets/Audio/Tone.wav",
                "forceToMono": True,
                "loadInBackground": True,
                "ambisonic": False,
                "defaultSampleSettings": {
                    "loadType": "DecompressOnLoad",
                    "compressionFormat": "PCM",
                    "quality": 0.85,
                    "sampleRateSetting": "PreserveSampleRate",
                },
            },
        )
        assert audio_imp_after["saved"] is True and audio_imp_after["forceToMono"] is True
        assert audio_imp_after["defaultSampleSettings"]["compressionFormat"] == "PCM"
        tone_meta = (project_dir / "Assets/Audio/Tone.wav.meta").read_text(encoding="utf-8")
        assert "forceToMono: 1" in tone_meta and "loadInBackground: 1" in tone_meta

        sfx_go = client.call_tool("gameobject_create", {"name": "SfxSpeaker", "position": [0, 1, 2]})
        client.call_tool("component_add", {"gameObjectId": sfx_go["id"], "type": "AudioSource"})
        sfx_set = client.call_tool(
            "audio_source_set",
            {
                "id": sfx_go["id"],
                "clip": "Assets/Audio/Tone.wav",
                "volume": 0.75,
                "pitch": 1.1,
                "loop": True,
                "playOnAwake": False,
                "mute": False,
                "spatialBlend": 0.5,
                "minDistance": 2.0,
                "maxDistance": 60.0,
                "rolloffMode": "Linear",
                "dopplerLevel": 0.5,
                "priority": 96,
                "undoGroupName": "SetupSfxSpeaker",
            },
        )
        assert sfx_set["clip"] is not None and sfx_set["clip"]["path"] == "Assets/Audio/Tone.wav"
        assert sfx_set["clip"]["frequency"] == 22050 and sfx_set["clip"]["channels"] == 1
        assert sfx_set["clip"]["length"] > 0.05
        assert sfx_set["isPlaying"] is False, f"AudioSource should not report isPlaying=True in Edit mode: {sfx_set}"
        assert abs(sfx_set["volume"] - 0.75) < 1e-3 and sfx_set["rolloffMode"] == "Linear"
        client.call_tool("undo", {"steps": 1})
        sfx_undone = client.call_tool("audio_source_get", {"id": sfx_go["id"]})
        assert abs(sfx_undone["volume"] - 1.0) < 1e-3
        client.call_tool("redo", {"steps": 1})
        sfx_redone = client.call_tool("audio_source_get", {"id": sfx_go["id"]})
        assert abs(sfx_redone["volume"] - 0.75) < 1e-3 and sfx_redone["clip"]["path"] == "Assets/Audio/Tone.wav"

        # Prefab override inspection (prefabAssetGuid + instanceValue vs prefabValue), revert, apply, unpack
        linked_hero = client.call_tool("scene_find", {"name": "LinkedHeroInst", "matchMode": "exact"})["results"][0]
        client.call_tool("transform_set", {"id": linked_hero["id"], "localScale": [2.25, 2.25, 2.25]})
        ov_before = client.call_tool("prefab_overrides_get", {"id": linked_hero["id"]})
        assert ov_before["hasOverrides"] is True and len(ov_before["prefabAssetGuid"]) == 32
        scale_mods = [m for m in ov_before["propertyModifications"] if "m_LocalScale.x" in m["propertyPath"]]
        assert scale_mods and abs(scale_mods[0]["instanceValue"] - 2.25) < 1e-3 and abs(scale_mods[0]["prefabValue"] - 1.5) < 1e-3, (
            f"Expected m_LocalScale.x override (2.25 vs 1.5), got: {ov_before}"
        )
        ov_reverted = client.call_tool("prefab_override_revert", {"id": linked_hero["id"]})
        assert ov_reverted["reverted"] is True
        tr_reverted = client.call_tool("transform_get", {"id": linked_hero["id"]})
        assert abs(tr_reverted["localScale"][0] - 1.5) < 1e-3
        # Undo revert -> override MUST come back (Battle-Test #5 regression) -> apply to source prefab!
        client.call_tool("undo", {"steps": 1})
        tr_after_undo_revert = client.call_tool("transform_get", {"id": linked_hero["id"]})
        assert abs(tr_after_undo_revert["localScale"][0] - 2.25) < 1e-3, (
            f"Undo after prefab_override_revert failed to restore localScale=2.25: {tr_after_undo_revert}"
        )
        ov_applied = client.call_tool("prefab_override_apply", {"id": linked_hero["id"]})
        assert ov_applied["applied"] is True and ov_applied["saved"] is True

        # Unpack with `completely: true` + Undo control on a fresh temporary prefab instance
        temp_inst = client.call_tool("prefab_instantiate", {"assetPath": "Assets/Prefabs/Hero.prefab", "name": "TempUnpackHero"})
        unpacked = client.call_tool("prefab_unpack", {"id": temp_inst["id"], "completely": True})
        assert unpacked["unpacked"] is True and unpacked["completely"] is True
        client.call_tool("undo", {"steps": 1})
        ov_restored_after_undo = client.call_tool("prefab_overrides_get", {"id": temp_inst["id"]})
        assert ov_restored_after_undo["prefabAssetPath"] == "Assets/Prefabs/Hero.prefab"
        client.call_tool("gameobject_delete", {"id": temp_inst["id"]})

        # Scene validation: inject intentional defects, verify caught, then fix to 0 issues!
        bad_val_go = client.call_tool("gameobject_create", {"name": "IntentionalDefectObj", "localScale": [0, 1, 1]})
        client.call_tool("component_add", {"gameObjectId": bad_val_go["id"], "type": "MeshCollider"})
        client.call_tool("component_add", {"gameObjectId": bad_val_go["id"], "type": "AudioListener"})
        val_bad = client.call_tool("scene_validate", {})
        bad_codes = {i["code"] for i in val_bad["issues"]}
        assert val_bad["ok"] is False
        assert "missing_mesh_collider_mesh" in bad_codes
        assert "invalid_collider_scale" in bad_codes
        assert "duplicate_audio_listener" in bad_codes
        client.call_tool("gameobject_delete", {"id": bad_val_go["id"]})

        client.call_tool("scene_save", {"scene": "Assets/Scenes/Main.unity"})
        val_clean = client.call_tool("scene_validate", {})
        assert val_clean["errorCount"] == 0, f"Unexpected scene_validate errors: {val_clean}"

        # Asset dependencies & reverse referencers
        deps_main = client.call_tool("asset_dependencies", {"path": "Assets/Scenes/Main.unity", "recursive": True})
        dep_paths = {d["path"] for d in deps_main["dependencies"] if d["exists"]}
        assert "Assets/Audio/Tone.wav" in dep_paths, f"Expected Tone.wav in Main.unity deps: {dep_paths}"
        tone_refs = client.call_tool(
            "asset_dependencies",
            {"path": "Assets/Audio/Tone.wav", "recursive": False, "includeReferencers": True},
        )
        assert any(r["path"] == "Assets/Scenes/Main.unity" for r in tone_refs["referencers"]), f"Expected Main.unity in Tone.wav referencers: {tone_refs}"

        main_scene_yaml = (project_dir / "Assets/Scenes/Main.unity").read_text(encoding="utf-8")
        assert "m_Fog: 1" in main_scene_yaml and "m_LinearFogEnd: 140" in main_scene_yaml
        assert "m_Tiles:" in main_scene_yaml and "first: {x: 0, y: 1, z: 0}" in main_scene_yaml
        assert "MainUiCanvas" in main_scene_yaml and "ActionButton" in main_scene_yaml
        assert "ParticleSystem:" in main_scene_yaml and "maxNumParticles: 300" in main_scene_yaml
        assert "ParticleSystemRenderer:" in main_scene_yaml and "m_SortingOrder: 4" in main_scene_yaml
        assert "AudioSource:" in main_scene_yaml and "m_Volume: 0.75" in main_scene_yaml

        # ── Battle-Test #5: NavMesh, ScriptableObject CRUD, Material/Shader, Light/Camera & Undo/Redo ──
        print("[6e/10] Battle-Test #5 (NavMesh bake/query/settings, ScriptableObject CRUD, Material/Shader, Light/Camera, Undo/Redo)...")
        client.call_tool("console_clear")

        # 1) Author and compile a user ScriptableObject type so scriptable_object_create exercises user-compiled scripts!
        so_script_src = (
            "using System;\n"
            "using UnityEngine;\n\n"
            "public enum Wave5Mode { Patrol = 0, Chase = 1, Boss = 2 }\n\n"
            "[Serializable]\n"
            "public struct Wave5Tuning\n"
            "{\n"
            "    public float speed;\n"
            "    public int maxAgents;\n"
            "}\n\n"
            "public class Wave5GameConfig : ScriptableObject\n"
            "{\n"
            "    public string arenaName = \"Arena\";\n"
            "    public int roundLimit = 3;\n"
            "    public Wave5Mode mode = Wave5Mode.Patrol;\n"
            "    public Vector3 origin = Vector3.zero;\n"
            "    public Color accentColor = Color.white;\n"
            "    public string[] tags = new[] { \"nav\" };\n"
            "    public Wave5Tuning tuning = new Wave5Tuning { speed = 3.5f, maxAgents = 4 };\n"
            "    public Material obstacleMaterial;\n"
            "}\n"
        )
        client.call_tool(
            "asset_create",
            {
                "kind": "script",
                "path": "Assets/Scripts/Wave5GameConfig.cs",
                "contents": so_script_src,
                "overwrite": True,
            },
        )
        bt5_compile = client.call_tool("scripts_compile", {"reload": True, "force": True})
        assert bt5_compile["errorCount"] == 0, f"Wave5GameConfig compile failed: {bt5_compile}"

        # 2) Create a dedicated 3D scene with walkable floor + obstacle wall.
        client.call_tool("scene_new", {"setup": "DefaultGameObjects", "mode": "Single"})
        client.call_tool("scene_save_as", {"path": "Assets/Scenes/BattleTest5.unity"})

        nav_floor = client.call_tool(
            "gameobject_create",
            {
                "name": "NavFloor",
                "primitive": "Plane",
                "position": [0, 0, 0],
                "localScale": [2, 1, 2],
            },
        )
        nav_obstacle = client.call_tool(
            "gameobject_create",
            {
                "name": "NavObstacle",
                "primitive": "Cube",
                "position": [0, 1, 0],
                "localScale": [1, 2, 10],
            },
        )

        # 3) NavMesh Settings read/write + Bake + Query path around obstacle + Clear + Re-bake.
        nm_settings_0 = client.call_tool("navmesh_settings_get", {})
        assert len(nm_settings_0["agents"]) >= 1
        nm_settings_1 = client.call_tool(
            "navmesh_settings_set",
            {
                "areas": [{"index": 3, "name": "Swamp", "cost": 4.0}],
                "agents": [
                    {"agentTypeID": 0, "agentRadius": 0.5, "agentHeight": 2.0, "agentSlope": 45.0, "stepHeight": 0.4},
                    {"name": "Scout", "create": True, "agentRadius": 0.35, "agentHeight": 1.6, "agentSlope": 50.0, "stepHeight": 0.5},
                ],
            },
        )
        assert nm_settings_1["exists"] is True
        assert any(a["index"] == 3 and a["name"] == "Swamp" and abs(a["cost"] - 4.0) < 1e-4 for a in nm_settings_1["areas"])
        assert any(ag["name"] == "Scout" for ag in nm_settings_1["agents"])
        assert (project_dir / "ProjectSettings/NavMeshAreas.asset").exists()

        bake_out = client.call_tool(
            "navmesh_bake",
            {
                "agentRadius": 0.5,
                "agentHeight": 2.0,
                "agentSlope": 45.0,
                "stepHeight": 0.4,
                "saveAsset": True,
            },
        )
        assert bake_out["baked"] is True and bake_out["tileCount"] >= 1
        assert bake_out["polygonCount"] > 0 and bake_out["vertexCount"] > 0
        assert bake_out["saved"] is True and bake_out["assetPath"] == "Assets/Scenes/BattleTest5/NavMesh.asset"
        assert (project_dir / "Assets/Scenes/BattleTest5/NavMesh.asset").exists()

        q_sample = client.call_tool(
            "navmesh_query",
            {"operation": "sample_position", "position": [-5, 0.2, 0], "maxDistance": 2.0},
        )
        assert q_sample["hit"] is True, f"Expected sample_position hit on floor: {q_sample}"
        q_miss = client.call_tool(
            "navmesh_query",
            {"operation": "sample_position", "position": [40, 0, 40], "maxDistance": 1.0},
        )
        assert q_miss["hit"] is False and q_miss["position"] is None

        q_path = client.call_tool(
            "navmesh_query",
            {
                "operation": "calculate_path",
                "sourcePosition": [-5, 0, 0],
                "targetPosition": [5, 0, 0],
            },
        )
        assert q_path["found"] is True and q_path["status"] == "PathComplete", f"Expected complete path around obstacle: {q_path}"
        assert q_path["cornerCount"] >= 3 and q_path["totalLength"] > 10.5, f"Expected detour around obstacle (>10.5m): {q_path}"

        clear_out = client.call_tool("navmesh_clear", {"all": True})
        assert clear_out["cleared"] is True
        q_after_clear = client.call_tool(
            "navmesh_query",
            {"operation": "sample_position", "position": [-5, 0.2, 0], "maxDistance": 2.0},
        )
        assert q_after_clear["hit"] is False
        # Re-bake so the scene keeps a valid live NavMesh (without leaving non-binary YAML asset for Unity roundtrip if needed — wait: keep saved=False after re-bake? No, test asset persistence too!)
        rebake_out = client.call_tool("navmesh_bake", {"agentRadius": 0.5, "agentHeight": 2.0, "agentSlope": 45.0, "stepHeight": 0.4, "saveAsset": True})
        assert rebake_out["polygonCount"] > 0

        # 4) Shader list + Material create/get/set + assign to NavObstacle MeshRenderer!
        shaders_std = client.call_tool("shader_list", {"filter": "Standard"})
        assert any(s["name"] == "Standard" for s in shaders_std["shaders"]), f"Missing Standard shader: {shaders_std}"

        mat_created = client.call_tool(
            "material_create",
            {
                "path": "Assets/Materials/Wave5Alloy.mat",
                "shader": "Standard",
                "properties": {
                    "_Color": [0.2, 0.6, 0.9, 1.0],
                    "_Metallic": 0.8,
                    "_Glossiness": 0.7,
                },
                "keywords": ["_EMISSION"],
                "renderQueue": 2450,
                "enableInstancing": True,
                "doubleSidedGI": False,
                "overwrite": True,
            },
        )
        assert mat_created["created"] is True and mat_created["shader"]["name"] == "Standard"
        assert (project_dir / "Assets/Materials/Wave5Alloy.mat").exists()

        mat_updated = client.call_tool(
            "material_set",
            {
                "path": "Assets/Materials/Wave5Alloy.mat",
                "properties": {
                    "_Color": [0.9, 0.3, 0.1, 1.0],
                    "_Metallic": 0.5,
                    "_MainTex": {"scale": [2, 2], "offset": [0.25, 0.5]},
                },
                "enableKeywords": ["_NORMALMAP"],
                "renderQueue": 2480,
                "enableInstancing": True,
                "undoGroupName": "Tune Wave5Alloy",
            },
        )
        assert mat_updated["renderQueue"] == 2480
        assert abs(mat_updated["properties"]["_Metallic"]["value"] - 0.5) < 1e-3
        assert "_NORMALMAP" in mat_updated["enabledKeywords"] and "_EMISSION" in mat_updated["enabledKeywords"]

        # Assign custom material to NavObstacle's MeshRenderer.
        obs_mr = next(
            c for c in client.call_tool("scene_hierarchy", {"includeComponents": True})["scenes"][0]["roots"]
            if c["name"] == "NavObstacle"
        )
        obs_mr_comp = next(c for c in obs_mr["components"] if c["type"] == "UnityEngine.MeshRenderer")
        client.call_tool(
            "property_set",
            {
                "targetId": obs_mr_comp["id"],
                "propertyPath": "m_Materials.Array.data[0]",
                "value": "Assets/Materials/Wave5Alloy.mat",
            },
        )

        # 5) ScriptableObject create/get/set with user-compiled Wave5GameConfig!
        so_created = client.call_tool(
            "scriptable_object_create",
            {
                "typeName": "Wave5GameConfig",
                "path": "Assets/Configs/Wave5Config.asset",
                "fields": {
                    "arenaName": "Citadel",
                    "roundLimit": 5,
                    "mode": "Chase",
                    "origin": [1.0, 0.0, -2.0],
                    "accentColor": [0.1, 0.9, 0.4, 1.0],
                    "tags": ["nav", "wave5"],
                    "tuning": {"speed": 6.0, "maxAgents": 12},
                    "obstacleMaterial": "Assets/Materials/Wave5Alloy.mat",
                },
                "overwrite": True,
            },
        )
        assert so_created["created"] is True and so_created["fields"]["arenaName"] == "Citadel"
        assert (project_dir / "Assets/Configs/Wave5Config.asset").exists()

        so_patched = client.call_tool(
            "scriptable_object_set",
            {
                "path": "Assets/Configs/Wave5Config.asset",
                "fields": {
                    "mode": "Boss",
                    "roundLimit": 10,
                    "tuning.maxAgents": 20,
                },
                "undoGroupName": "Patch Wave5GameConfig",
            },
        )
        assert so_patched["fields"]["mode"]["name"] == "Boss"
        assert so_patched["fields"]["roundLimit"] == 10
        assert so_patched["fields"]["tuning"]["maxAgents"] == 20

        # 6) Configure Light & Camera + verify undo_history_get + undo_redo rollback & redo!
        light_found = client.call_tool("scene_find", {"componentType": "Light"})
        assert light_found["total"] >= 1
        bt5_light_id = light_found["results"][0]["id"]
        cam_found = client.call_tool("scene_find", {"componentType": "Camera"})
        assert cam_found["total"] >= 1
        bt5_cam_id = cam_found["results"][0]["id"]

        light_before = client.call_tool("light_configure", {"id": bt5_light_id})
        assert light_before["modified"] is False
        cam_before = client.call_tool("camera_configure", {"id": bt5_cam_id})
        assert cam_before["modified"] is False
        undo_hist_before = client.call_tool("undo_history_get", {"limit": 50})

        light_cfg = client.call_tool(
            "light_configure",
            {
                "id": bt5_light_id,
                "type": "Directional",
                "color": [1.0, 0.92, 0.8, 1.0],
                "intensity": 2.4,
                "shadows": "Soft",
                "shadowStrength": 0.9,
                "shadowBias": 0.06,
                "lightmapBakeType": "Mixed",
                "undoGroupName": "BT5 Configure Light",
            },
        )
        assert light_cfg["modified"] is True and abs(light_cfg["intensity"] - 2.4) < 1e-3

        cam_cfg = client.call_tool(
            "camera_configure",
            {
                "id": bt5_cam_id,
                "clearFlags": "SolidColor",
                "backgroundColor": [0.08, 0.12, 0.2, 1.0],
                "fieldOfView": 68.0,
                "orthographic": False,
                "nearClipPlane": 0.2,
                "farClipPlane": 400.0,
                "depth": 1.0,
                "rect": {"x": 0.0, "y": 0.0, "width": 1.0, "height": 1.0},
                "allowHDR": True,
                "allowMSAA": True,
                "undoGroupName": "BT5 Configure Camera",
            },
        )
        assert cam_cfg["modified"] is True and abs(cam_cfg["fieldOfView"] - 68.0) < 1e-3

        undo_hist = client.call_tool("undo_history_get", {"limit": 20})
        assert undo_hist["canUndo"] is True
        assert undo_hist["undoCount"] == undo_hist_before["undoCount"] + 2, f"Expected +2 exact undo groups: {undo_hist_before} -> {undo_hist}"
        assert undo_hist["latestUndo"] == "BT5 Configure Camera", f"Unexpected latestUndo: {undo_hist}"

        # Roll back Camera & Light in one 2-step undo_redo call!
        undo_res = client.call_tool("undo_redo", {"action": "undo", "steps": 2})
        assert undo_res["performed"] == 2 and undo_res["canRedo"] is True
        cam_undone = client.call_tool("camera_configure", {"id": bt5_cam_id})
        light_undone = client.call_tool("light_configure", {"id": bt5_light_id})
        assert abs(cam_undone["fieldOfView"] - cam_before["fieldOfView"]) < 1e-3
        assert abs(light_undone["intensity"] - light_before["intensity"]) < 1e-3

        # Reapply Camera & Light in one 2-step redo call!
        redo_res = client.call_tool("undo_redo", {"action": "redo", "steps": 2})
        assert redo_res["performed"] == 2
        assert abs(client.call_tool("camera_configure", {"id": bt5_cam_id})["fieldOfView"] - 68.0) < 1e-3
        assert abs(client.call_tool("light_configure", {"id": bt5_light_id})["intensity"] - 2.4) < 1e-3

        # 7) Save, reload BattleTest5.unity, verify persisted Light, Camera, Material, ScriptableObject, NavMeshSettings, and zero console errors!
        client.call_tool("scene_save", {"scene": "Assets/Scenes/BattleTest5.unity"})
        client.call_tool("scene_open", {"path": "Assets/Scenes/BattleTest5.unity", "mode": "Single"})

        reloaded_light_id = client.call_tool("scene_find", {"componentType": "Light"})["results"][0]["id"]
        reloaded_cam_id = client.call_tool("scene_find", {"componentType": "Camera"})["results"][0]["id"]
        reloaded_light = client.call_tool("light_configure", {"id": reloaded_light_id})
        reloaded_cam = client.call_tool("camera_configure", {"id": reloaded_cam_id})
        assert abs(reloaded_light["intensity"] - 2.4) < 1e-3, f"Light intensity not persisted: {reloaded_light}"
        assert abs(reloaded_cam["fieldOfView"] - 68.0) < 1e-3, f"Camera FOV not persisted: {reloaded_cam}"
        assert reloaded_cam["clearFlags"] == "SolidColor", f"Camera clearFlags not persisted: {reloaded_cam}"

        reloaded_mat = client.call_tool("material_get", {"path": "Assets/Materials/Wave5Alloy.mat"})
        assert reloaded_mat["renderQueue"] == 2480
        assert abs(reloaded_mat["properties"]["_Metallic"]["value"] - 0.5) < 1e-3

        reloaded_so = client.call_tool("scriptable_object_get", {"path": "Assets/Configs/Wave5Config.asset"})
        assert reloaded_so["fields"]["arenaName"] == "Citadel"
        assert reloaded_so["fields"]["mode"]["name"] == "Boss"
        assert reloaded_so["fields"]["roundLimit"] == 10
        assert reloaded_so["fields"]["tuning"]["maxAgents"] == 20
        assert reloaded_so["fields"]["obstacleMaterial"]["assetPath"] == "Assets/Materials/Wave5Alloy.mat"

        bt5_errors = client.call_tool("console_read", {"levels": ["error", "exception", "assert"]})
        assert bt5_errors["filtered"] == 0, f"Battle-Test #5 produced console errors: {bt5_errors}"

        # Cleanly return to Main.unity after Battle-Test #5.
        client.call_tool("navmesh_clear", {"all": True})
        print("      Battle-Test #5 verified (NavMesh, ScriptableObject, Material/Shader, Light/Camera, Undo/Redo, reload, 0 errors).")

        # ── Battle-Test #6: Terrain, Physics/Colliders/Rigidbodies, Diagnostics, Scripts & SpriteAtlas ──
        print("[6f/10] Battle-Test #6 (Terrain, Physics/Colliders/RB, Diagnostics, Scripts, Component Copy & SpriteAtlas)...")
        client.call_tool("console_clear")

        client.call_tool("scene_new", {"setup": "DefaultGameObjects", "mode": "Single"})
        client.call_tool("scene_save", {"path": "Assets/Scenes/BattleTest6.unity"})

        # 1) Create Terrain + sculpt a hill + configure TerrainLayers & paint alphamap splat weights + Undo/Redo!
        bt6_terrain = client.call_tool(
            "terrain_create",
            {
                "name": "BattleTerrain",
                "assetPath": "Assets/Terrain/BattleTerrainData.asset",
                "width": 64.0,
                "length": 64.0,
                "height": 30.0,
                "heightmapResolution": 33,
                "alphamapResolution": 32,
                "baseMapResolution": 64,
                "position": [-32.0, 0.0, -32.0],
                "addCollider": True,
            },
        )
        bt6_terrain_id = bt6_terrain["id"]
        assert bt6_terrain["heightmapResolution"] == 33
        assert (project_dir / "Assets/Terrain/BattleTerrainData.asset").exists()
        assert (project_dir / "Assets/Terrain/BattleTerrainData.asset.meta").exists()

        # Sculpt a central hill using radial brush + verify Undo/Redo rollback!
        hill_res = client.call_tool(
            "terrain_heights_set",
            {
                "id": bt6_terrain_id,
                "mode": "brush",
                "brushOp": "raise",
                "center": [0.5, 0.5],
                "radius": 0.35,
                "strength": 0.45,
                "falloff": "smooth",
                "undoGroupName": "BT6 Sculpt Hill",
            },
        )
        assert hill_res["max"] > 0.40 and hill_res["saved"] is True
        h_sample = client.call_tool("terrain_heights_get", {"id": bt6_terrain_id, "maxGridSize": 17, "worldSpace": True})
        assert h_sample["worldMax"] > 12.0 and h_sample["gridWidth"] == 17

        # Undo hill sculpt -> back to flat 0 -> Redo -> hill restored!
        client.call_tool("undo_redo", {"action": "undo", "steps": 1})
        assert client.call_tool("terrain_heights_get", {"id": bt6_terrain_id, "includeGrid": False})["max"] < 0.01
        client.call_tool("undo_redo", {"action": "redo", "steps": 1})
        assert client.call_tool("terrain_heights_get", {"id": bt6_terrain_id, "includeGrid": False})["max"] > 0.40

        # Configure 2 TerrainLayers with tilesheet diffuse texture + paint alphamap splat region
        tl_res = client.call_tool(
            "terrain_layers_set",
            {
                "id": bt6_terrain_id,
                "layers": [
                    {
                        "assetPath": "Assets/Terrain/GrassLayer.terrainlayer",
                        "diffuseTexture": "Assets/Art/tilesheet.png",
                        "tileSize": [8.0, 8.0],
                        "smoothness": 0.25,
                    },
                    {
                        "assetPath": "Assets/Terrain/StoneLayer.terrainlayer",
                        "tileSize": [4.0, 4.0],
                        "metallic": 0.1,
                    },
                ],
                "paint": {
                    "layerIndex": 1,
                    "center": [0.5, 0.5],
                    "radius": 0.3,
                    "weight": 0.85,
                    "falloff": "smooth",
                },
                "undoGroupName": "BT6 Terrain Layers",
            },
        )
        assert tl_res["layerCount"] == 2 and tl_res["paintedOps"] == 1 and tl_res["saved"] is True
        assert (project_dir / "Assets/Terrain/GrassLayer.terrainlayer").exists()

        # 2) Physics materials (3D + 2D) + dynamic prop with Rigidbody + Collider + component_copy_values!
        pm3d = client.call_tool(
            "physics_material_create",
            {
                "path": "Assets/Physics/BouncyBall.physicMaterial",
                "dynamicFriction": 0.2,
                "staticFriction": 0.35,
                "bounciness": 0.85,
                "frictionCombine": "Minimum",
                "bounceCombine": "Maximum",
            },
        )
        assert pm3d["created"] is True and pm3d["dimension"] == "3d"

        pm2d = client.call_tool(
            "physics_material_create",
            {
                "path": "Assets/Physics/Slippery2D.physicsMaterial2D",
                "friction": 0.05,
                "bounciness": 0.4,
                "frictionCombine": "Minimum",
                "bounceCombine": "Maximum",
            },
        )
        assert pm2d["created"] is True and pm2d["dimension"] == "2d"

        bt6_prop = client.call_tool(
            "gameobject_create",
            {"name": "DynamicCrate", "primitive": "Cube", "position": [0, 18, 0]},
        )
        bt6_prop_id = bt6_prop["id"]
        client.call_tool("component_add", {"gameObjectId": bt6_prop_id, "type": "Rigidbody"})

        col_cfg = client.call_tool(
            "collider_configure",
            {
                "id": bt6_prop_id,
                "colliderType": "BoxCollider",
                "isTrigger": False,
                "center": [0, 0.1, 0],
                "size": [1.5, 1.5, 1.5],
                "sharedMaterial": "Assets/Physics/BouncyBall.physicMaterial",
                "undoGroupName": "BT6 Configure Crate Collider",
            },
        )
        assert col_cfg["modified"] is True and abs(col_cfg["size"][0] - 1.5) < 1e-3
        assert col_cfg["sharedMaterial"]["assetPath"] == "Assets/Physics/BouncyBall.physicMaterial"

        rb_cfg = client.call_tool(
            "rigidbody_configure",
            {
                "id": bt6_prop_id,
                "mass": 8.5,
                "linearDamping": 0.3,
                "angularDamping": 0.15,
                "useGravity": True,
                "interpolation": "Interpolate",
                "collisionDetectionMode": "ContinuousDynamic",
                "constraints": ["FreezeRotationX", "FreezeRotationZ"],
                "undoGroupName": "BT6 Configure Crate RB",
            },
        )
        assert rb_cfg["modified"] is True and abs(rb_cfg["mass"] - 8.5) < 1e-3
        assert rb_cfg["interpolation"] == "Interpolate"

        # Undo + Redo rigidbody_configure!
        client.call_tool("undo_redo", {"action": "undo", "steps": 1})
        assert abs(client.call_tool("rigidbody_configure", {"id": bt6_prop_id})["mass"] - 1.0) < 1e-3
        client.call_tool("undo_redo", {"action": "redo", "steps": 1})
        assert abs(client.call_tool("rigidbody_configure", {"id": bt6_prop_id})["mass"] - 8.5) < 1e-3

        # Clone values to a second prop using component_copy_values + verify Undo!
        bt6_prop2 = client.call_tool(
            "gameobject_create",
            {"name": "DynamicCrateClone", "primitive": "Cube", "position": [3, 18, 0]},
        )
        bt6_prop2_id = bt6_prop2["id"]
        client.call_tool("component_add", {"gameObjectId": bt6_prop2_id, "type": "Rigidbody"})
        copy_rb = client.call_tool(
            "component_copy_values",
            {
                "sourceId": bt6_prop_id,
                "targetId": bt6_prop2_id,
                "componentType": "Rigidbody",
                "undoGroupName": "BT6 Copy RB",
            },
        )
        assert copy_rb["copied"] is True and copy_rb["copiedCount"] > 0
        assert abs(client.call_tool("rigidbody_configure", {"id": bt6_prop2_id})["mass"] - 8.5) < 1e-3
        client.call_tool("undo_redo", {"action": "undo", "steps": 1})
        assert abs(client.call_tool("rigidbody_configure", {"id": bt6_prop2_id})["mass"] - 1.0) < 1e-3
        client.call_tool("undo_redo", {"action": "redo", "steps": 1})
        assert abs(client.call_tool("rigidbody_configure", {"id": bt6_prop2_id})["mass"] - 8.5) < 1e-3

        # 3) script_create with immediate compile=True verification!
        sc_res = client.call_tool(
            "script_create",
            {
                "path": "Assets/Scripts/Wave6CrateBehaviour.cs",
                "template": "MonoBehaviour",
                "namespace": "Wave6",
                "body": "public float bounceBoost = 2.5f;\npublic static int Version() => 6;",
                "compile": True,
                "reload": True,
            },
        )
        assert sc_res["created"] is True and sc_res["compiled"] is True, f"script_create compile failed: {sc_res}"
        assert sc_res["compile"]["errorCount"] == 0
        ver = client.call_tool("editor_invoke", {"typeName": "Wave6.Wave6CrateBehaviour", "methodName": "Version"})
        assert ver["result"] == 6, f"Expected compiled script method to return 6, got {ver}"

        # Re-query DynamicCrate after domain reload and attach our newly compiled MonoBehaviour!
        bt6_prop_id = client.call_tool("scene_find", {"name": "DynamicCrate", "matchMode": "exact"})["results"][0]["id"]
        client.call_tool("component_add", {"gameObjectId": bt6_prop_id, "type": "Wave6.Wave6CrateBehaviour"})

        # 4) sprite_atlas_create + sprite_atlas_configure (V2 with packable texture + Undo!)
        atlas_created = client.call_tool(
            "sprite_atlas_create",
            {
                "path": "Assets/Art/Wave6Atlas.spriteatlasv2",
                "packables": ["Assets/Art/tilesheet.png"],
                "padding": 4,
                "allowRotation": True,
                "tightPacking": True,
                "sRGB": True,
                "filterMode": "Point",
            },
        )
        assert atlas_created["created"] is True and atlas_created["version"] == "v2"
        assert atlas_created["packableCount"] == 1
        assert atlas_created["packingSettings"]["padding"] == 4

        atlas_cfg = client.call_tool(
            "sprite_atlas_configure",
            {
                "path": "Assets/Art/Wave6Atlas.spriteatlasv2",
                "padding": 8,
                "allowRotation": False,
                "tightPacking": False,
                "filterMode": "Bilinear",
                "undoGroupName": "BT6 Tune Atlas",
            },
        )
        assert atlas_cfg["modified"] is True and atlas_cfg["packingSettings"]["padding"] == 8
        assert atlas_cfg["packingSettings"]["allowRotation"] is False
        assert atlas_cfg["textureSettings"]["filterMode"] == "Bilinear"
        client.call_tool("undo_redo", {"action": "undo", "steps": 1})
        assert client.call_tool("sprite_atlas_configure", {"path": "Assets/Art/Wave6Atlas.spriteatlasv2"})["packingSettings"]["padding"] == 4
        client.call_tool("undo_redo", {"action": "redo", "steps": 1})
        assert client.call_tool("sprite_atlas_configure", {"path": "Assets/Art/Wave6Atlas.spriteatlasv2"})["packingSettings"]["padding"] == 8

        # 5) Save BattleTest6.unity, verify diagnostics (scene_dependencies, asset_references_find, mesh_info, texture_info), reload & verify persistence!
        client.call_tool("scene_save", {"scene": "Assets/Scenes/BattleTest6.unity"})

        bt6_deps = client.call_tool("scene_dependencies", {"scene": "Assets/Scenes/BattleTest6.unity", "recursive": True})
        assert bt6_deps["ok"] is True, f"BattleTest6.unity had broken deps/missing scripts: {bt6_deps}"
        bt6_dep_paths = {d["path"] for d in bt6_deps["dependencies"] if d["exists"]}
        assert "Assets/Terrain/BattleTerrainData.asset" in bt6_dep_paths, f"Missing TerrainData in deps: {bt6_dep_paths}"
        assert "Assets/Physics/BouncyBall.physicMaterial" in bt6_dep_paths, f"Missing PhysicsMaterial in deps: {bt6_dep_paths}"

        # Reverse reference lookup (fast Rust scan!)
        pm_refs = client.call_tool("asset_references_find", {"path": "Assets/Physics/BouncyBall.physicMaterial"})
        assert pm_refs["count"] >= 1, f"Expected BattleTest6.unity to reference BouncyBall.physicMaterial: {pm_refs}"
        assert any(r["path"] == "Assets/Scenes/BattleTest6.unity" for r in pm_refs["references"]), f"Missing scene ref: {pm_refs}"

        tile_refs = client.call_tool("asset_references_find", {"path": "Assets/Art/tilesheet.png"})
        tile_ref_paths = {r["path"] for r in tile_refs["references"]}
        assert "Assets/Terrain/GrassLayer.terrainlayer" in tile_ref_paths, f"Missing GrassLayer in tilesheet refs: {tile_ref_paths}"
        assert "Assets/Art/Wave6Atlas.spriteatlasv2" in tile_ref_paths, f"Missing Wave6Atlas in tilesheet refs: {tile_ref_paths}"

        # mesh_info (on DynamicCrate's Cube MeshFilter) & texture_info (on tilesheet.png)
        mesh_diag = client.call_tool("mesh_info", {"id": bt6_prop_id})
        assert mesh_diag["vertexCount"] > 0 and mesh_diag["triangleCount"] > 0 and mesh_diag["subMeshCount"] >= 1
        assert mesh_diag["channels"]["positions"] is True and mesh_diag["channels"]["normals"] is True

        tex_diag = client.call_tool("texture_info", {"path": "Assets/Art/tilesheet.png"})
        assert tex_diag["width"] > 0 and tex_diag["height"] > 0
        assert tex_diag["importer"] is not None and tex_diag["importer"]["spriteImportMode"] == "Multiple"
        assert len(tex_diag["importer"]["platformOverrides"]) >= 1

        # Reload BattleTest6.unity from disk and verify Terrain + Rigidbody + Collider persisted cleanly!
        client.call_tool("scene_open", {"path": "Assets/Scenes/BattleTest6.unity", "mode": "Single"})
        reloaded_terrain_id = client.call_tool("scene_find", {"name": "BattleTerrain", "matchMode": "exact"})["results"][0]["id"]
        reloaded_h = client.call_tool("terrain_heights_get", {"id": reloaded_terrain_id, "includeGrid": False})
        assert reloaded_h["max"] > 0.40, f"Terrain hill height did not persist across reload: {reloaded_h}"
        reloaded_crate_id = client.call_tool("scene_find", {"name": "DynamicCrate", "matchMode": "exact"})["results"][0]["id"]
        reloaded_rb = client.call_tool("rigidbody_configure", {"id": reloaded_crate_id})
        assert abs(reloaded_rb["mass"] - 8.5) < 1e-3, f"Rigidbody mass did not persist: {reloaded_rb}"
        reloaded_col = client.call_tool("collider_configure", {"id": reloaded_crate_id, "colliderType": "BoxCollider"})
        assert reloaded_col["sharedMaterial"]["assetPath"] == "Assets/Physics/BouncyBall.physicMaterial"

        bt6_errors = client.call_tool("console_read", {"levels": ["error", "exception", "assert"]})
        assert bt6_errors["filtered"] == 0, f"Battle-Test #6 produced console errors: {bt6_errors}"

        # Cleanly return to Main.unity for Section [7/10] (Play mode restore test).
        client.call_tool("scene_open", {"path": "Assets/Scenes/Main.unity", "mode": "Single"})
        print("      Battle-Test #6 verified (Terrain, Physics/Colliders/RB, Diagnostics, Scripts, Component Copy, SpriteAtlas, reload, 0 errors).")

        # ── Section 2 & 7: Edit -> Unsaved Edit -> Play -> Input + Wait -> Stop -> Exact Restore ──
        print("[7/10] Testing Section 2 & 7 (Unsaved edit -> Play -> Input/Wait -> Stop -> Exact pre-Play restore)...")
        marker = client.call_tool(
            "gameobject_create",
            {"name": "UnsavedPrePlayMarker", "position": [7.5, 2.5, -1.5]},
        )
        marker_edit_id = marker["id"]
        pre_status = client.call_tool("session_status")
        assert pre_status["openScenes"][0]["isDirty"] is True, "Scene should be dirty after unsaved edit"
        check_no_project_pollution(project_dir)

        client.call_tool("console_clear")
        play_res = client.call_tool("play_enter")
        assert play_res["isPlaying"] is True

        # Pre-Play handle must now return stale_object_handle!
        stale_play_err = client.call_tool("transform_get", {"id": marker_edit_id}, expect_error=True)
        assert stale_play_err["code"] == "stale_object_handle"

        # Verify UnsavedPrePlayMarker AND LinkedHeroInst (PrefabInstance) are alive inside Play mode!
        play_found = client.call_tool("scene_find", {"name": "UnsavedPrePlayMarker", "matchMode": "exact"})
        assert play_found["total"] == 1
        play_prefab = client.call_tool("scene_find", {"name": "LinkedHeroInst", "matchMode": "exact"})
        assert play_prefab["total"] == 1, f"PrefabInstance lost on play_enter: {play_prefab}"

        # Inject Space key press & wait for C# MonoBehaviour.Update() log!
        client.call_tool("input_key", {"action": "press", "key": "Space", "holdFrames": 2})
        wait_log = client.call_tool(
            "wait_for",
            {"kind": "console_log", "pattern": "MCP_SPACE_PRESSED", "timeoutMs": 5000, "maxFrames": 60},
        )
        assert wait_log["matched"] is True

        # Click the centered uGUI ActionButton via input_mouse and verify Button.onClick fires!
        client.call_tool("input_mouse", {"action": "click", "button": 0, "x": 320, "y": 180})
        wait_btn = client.call_tool(
            "wait_for",
            {"kind": "console_log", "pattern": "MCP_UI_BUTTON_CLICKED", "timeoutMs": 5000, "maxFrames": 60},
        )
        assert wait_btn["matched"] is True, "Expected uGUI ActionButton onClick to fire from input_mouse click"

        # Test Pause, Step, Resume, WaitFrames, runtime_stats in Play mode, and runtime-only mutation
        play_stats = client.call_tool("runtime_stats")
        assert play_stats["isPlaying"] is True and play_stats["phase"] == "play"
        assert play_stats["frameCount"] >= 1 and play_stats["activeCameraCount"] >= 1
        assert play_stats["timeScale"] > 0

        # Verify AnimatedCrystal moved via Animator playback!
        crystal_play = client.call_tool("scene_find", {"name": "AnimatedCrystal", "matchMode": "exact"})
        assert crystal_play["total"] == 1
        client.call_tool("wait_frames", {"frames": 15})
        crystal_tr = client.call_tool("transform_get", {"id": crystal_play["results"][0]["id"]})
        assert crystal_tr["position"][1] > 1.05, f"Expected Animator to animate crystal Y > 1.05, got {crystal_tr['position']}"

        client.call_tool("play_pause")
        assert client.call_tool("session_status")["isPaused"] is True
        client.call_tool("play_step", {"frames": 2})
        client.call_tool("play_resume")
        client.call_tool("wait_frames", {"frames": 3})
        client.call_tool("gameobject_create", {"name": "RuntimeOnlyEphemeral"})
        client.call_tool(
            "transform_set",
            {"id": play_found["results"][0]["id"], "space": "world", "position": [99, 99, 99]},
        )

        # Stop Play mode -> verify exact pre-Play unsaved state & isDirty restored!
        stop_res = client.call_tool("play_stop")
        assert stop_res["isPlaying"] is False
        post_status = client.call_tool("session_status")
        assert post_status["openScenes"][0]["isDirty"] is True, "isDirty must be preserved across Play/Stop!"
        assert client.call_tool("scene_find", {"name": "RuntimeOnlyEphemeral", "matchMode": "exact"})["total"] == 0
        restored_marker = client.call_tool("scene_find", {"name": "UnsavedPrePlayMarker", "matchMode": "exact"})
        assert restored_marker["total"] == 1
        restored_tr = client.call_tool("transform_get", {"id": restored_marker["results"][0]["id"]})
        assert abs(restored_tr["position"][0] - 7.5) < 1e-3, f"Pre-Play position not restored: {restored_tr}"
        restored_prefab = client.call_tool("scene_find", {"name": "LinkedHeroInst", "matchMode": "exact"})
        assert restored_prefab["total"] == 1, f"PrefabInstance lost on play_stop: {restored_prefab}"

        # Regression: editor_camera screenshot followed by game_view screenshot AFTER play_stop must NOT be blank!
        ec_after = client.call_tool("screenshot", {"source": "editor_camera", "width": 320, "height": 180})
        verify_png(ec_after["image"]["data"], 320, 180)
        gv_after_path = scratch_out / "game_view_after_play_stop.png"
        gv_after = client.call_tool(
            "screenshot",
            {"source": "game_view", "width": 320, "height": 180, "savePath": str(gv_after_path)},
        )
        verify_png(gv_after["image"]["data"], 320, 180)
        verify_png_not_all_black(gv_after_path)
        verify_png_not_uniform(gv_after_path)
        check_no_project_pollution(project_dir)

        # ── Section 8: Console, In-Process Script Compile + Domain Reload, Menus, Invoke, Tests ──
        print("[8/10] Testing Section 8 (Console, live C# compile + in-process domain reload, menus, invoke, tests)...")
        logs = client.call_tool("console_read", {"levels": ["log"], "search": "MCP_SPACE_PRESSED"})
        assert logs["filtered"] >= 1

        menus = client.call_tool("menu_list", {"prefix": "Tools/McpTest"})
        assert any(m["path"] == "Tools/McpTest/Ping" for m in menus["items"])
        client.call_tool("menu_execute", {"path": "Tools/McpTest/Ping"})
        ping_logs = client.call_tool("console_read", {"search": "MCP_MENU_PING_OK"})
        assert ping_logs["filtered"] >= 1

        invoked = client.call_tool("editor_invoke", {"typeName": "McpTestMenu", "methodName": "Echo", "args": ["hello", 42]})
        assert invoked["result"] == "hello:42"

        # Live script edit -> compile + in-process domain reload -> MCP stdio MUST STAY ALIVE!
        actor_cs = project_dir / "Assets/Scripts/McpTestActor.cs"
        orig_actor_src = actor_cs.read_text(encoding="utf-8")
        # 1) Test structured compile error without crashing
        actor_cs.write_text(orig_actor_src + "\npublic class BrokenSyntax { int x = ; }\n", encoding="utf-8")
        bad_compile = client.call_tool("scripts_compile", {"reload": True})
        assert bad_compile["errorCount"] > 0 and len(bad_compile["diagnostics"]) > 0
        assert bad_compile["diagnostics"][0]["line"] > 0

        # 2) Fix and add a new static method + field -> reload in-process!
        reloaded_src = orig_actor_src.replace(
            "private bool _loggedSpace;",
            "public int addedAfterReload = 777;\n    public static int GetReloadedMagic() => 777;\n    private bool _loggedSpace;",
        )
        actor_cs.write_text(reloaded_src, encoding="utf-8")
        good_compile = client.call_tool("scripts_compile", {"reload": True, "force": True})
        assert good_compile["errorCount"] == 0, f"Compile failed: {good_compile}"
        assert good_compile["reloaded"] is True, f"Expected in-process reload: {good_compile}"
        magic = client.call_tool("editor_invoke", {"typeName": "McpTestActor", "methodName": "GetReloadedMagic"})
        assert magic["result"] == 777, f"Reloaded code did not execute: {magic}"

        # Confirm UnsavedPrePlayMarker survived the in-process domain reload too!
        assert client.call_tool("scene_find", {"name": "UnsavedPrePlayMarker", "matchMode": "exact"})["total"] == 1

        # Run EditMode & PlayMode tests via `tests_run`
        edit_tests = client.call_tool("tests_run", {"mode": "EditMode"}, timeout=120.0)
        assert edit_tests["passed"] >= 1 and edit_tests["failed"] == 0, f"EditMode tests failed: {edit_tests}"
        play_tests = client.call_tool("tests_run", {"mode": "PlayMode"}, timeout=120.0)
        assert play_tests["passed"] >= 1 and play_tests["failed"] == 0, f"PlayMode tests failed: {play_tests}"
        print(f"      tests_run verified (EditMode: {edit_tests['passed']} passed, PlayMode: {play_tests['passed']} passed).")

        # ── Section 2: Safe `session_close` unsaved-changes guard ──
        print("[9/10] Testing Section 2 (`session_close` unsaved-changes refusal & clean save/exit)...")
        refused = client.call_tool("session_close", {})
        assert refused["closed"] is False and refused["refused"] is True
        assert len(refused["dirtyScenes"]) >= 1

        closed = client.call_tool("session_close", {"save": True})
        assert closed["closed"] is True and closed["saved"] is True
        rc = proc.wait(timeout=15)
        assert rc == 0, f"Expected clean exit code 0 after session_close, got {rc}"
        proc = None
        assert not session_file.exists(), f"Expected MCP HTTP session file {session_file} to be cleaned up on exit"
        check_no_project_pollution(project_dir)

        # ── Section 9: Real Unity 6000.0.71f1 Editor Round-Trip Verification ──
        if run_unity_roundtrip:
            assert unity_bin is not None and unity_bin.exists(), f"Unity binary not found: {unity_bin}"
            print(f"[10/10] Opening edited project in Unity 6000.0.71f1 Editor ({unity_bin})...")
            unity_log = scratch_out / "unity_roundtrip.log"
            u_cmd = [
                str(unity_bin),
                "-batchmode",
                "-nographics",
                "-quit",
                "-projectPath",
                str(project_dir),
                "-logFile",
                str(unity_log),
            ]
            u_proc = subprocess.run(u_cmd, timeout=240)
            log_text = unity_log.read_text(encoding="utf-8", errors="replace") if unity_log.exists() else ""
            if u_proc.returncode != 0:
                tail = "\n".join(log_text.splitlines()[-80:])
                raise AssertionError(
                    f"Unity 6000.0.71f1 Editor exited with code {u_proc.returncode}!\nLog tail:\n{tail}"
                )
            forbidden_patterns = [
                r"error CS\d+:",
                r"Unable to parse YAML",
                r"YAML parsing error",
                r"The referenced script .* is missing",
                r"Prefab instance .* missing",
                r"Failed to load scene",
            ]
            hits = []
            for pat in forbidden_patterns:
                for m in re.finditer(pat, log_text, re.IGNORECASE):
                    hits.append(m.group(0))
            assert not hits, f"Unity 6000.0.71f1 round-trip reported errors: {hits}\nLog: {unity_log}"
            print("       Unity 6000.0.71f1 Editor opened the edited project cleanly with 0 errors!")
        else:
            print("[10/10] Skipped Unity Editor round-trip (pass --unity-roundtrip to enable).")

        print("\nALL E2E CHECKS PASSED!")
    finally:
        if proc is not None and proc.poll() is None:
            proc.kill()
            proc.wait(timeout=5)
        shutil.rmtree(temp_root, ignore_errors=True)


def default_unbound_path() -> Path:
    for env_key in ("UNBOUND", "UNBOUND_CLI"):
        val = os.environ.get(env_key)
        if val:
            return Path(val)
    target_dir = os.environ.get("CARGO_TARGET_DIR")
    if target_dir:
        candidate = Path(target_dir) / "release" / "unbound"
        if candidate.exists():
            return candidate
    return Path("target/release/unbound")


def main() -> int:
    parser = argparse.ArgumentParser(description="E2E test suite for `unbound edit` MCP mode")
    parser.add_argument(
        "--unbound",
        type=Path,
        default=None,
        help="Path to the compiled `unbound` binary (defaults to $UNBOUND, $UNBOUND_CLI, $CARGO_TARGET_DIR/release/unbound, or target/release/unbound)",
    )
    parser.add_argument(
        "--unity-roundtrip",
        action="store_true",
        help="Open the resulting edited project in Unity 6000.0.71f1 Editor (-batchmode -quit)",
    )
    parser.add_argument(
        "--unity",
        type=Path,
        default=None,
        help="Explicit path to Unity Editor executable",
    )
    args = parser.parse_args()

    unbound_bin = (args.unbound if args.unbound is not None else default_unbound_path()).resolve()
    if not unbound_bin.exists():
        print(f"Error: unbound binary not found at {unbound_bin}", file=sys.stderr)
        return 1

    unity_bin = args.unity
    if args.unity_roundtrip and unity_bin is None:
        if DEFAULT_MAC_UNITY.exists():
            unity_bin = DEFAULT_MAC_UNITY
        elif DEFAULT_LINUX_UNITY.exists():
            unity_bin = DEFAULT_LINUX_UNITY
        else:
            print("Error: --unity-roundtrip requested, but Unity 6000.0.71f1 Editor not found.", file=sys.stderr)
            return 1

    run_headless_screenshot_e2e(unbound_bin)
    compact_bytes = run_compact_mode_e2e(unbound_bin)
    run_e2e(unbound_bin, args.unity_roundtrip, unity_bin, compact_bytes=compact_bytes)
    return 0


if __name__ == "__main__":
    sys.exit(main())
