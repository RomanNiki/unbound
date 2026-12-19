#!/usr/bin/env python3
"""Pack a built `unbound` (or `--playback-engine` template) into a release archive.

Default mode expects a finished release build (`cargo build --release --locked -p unbound`), which
also builds the managed engine into `<target>/managed`. Produces

    <out>/unbound-<platform>.tar.gz          unbound/{bin/unbound, managed/, LICENSE,
    <out>/unbound-<platform>.tar.gz.sha256            THIRD_PARTY_NOTICES.md, README.md, VERSION}

With `--playback-engine`, packs a self-contained cross-platform PlaybackEngine template from
`unbound-player`, `<target>/managed`, and the .NET 10 CoreCLR runtime:

    <out>/unbound-player-<platform>.tar.gz   unbound-player-<platform>/{bin/unbound-player[.exe],
    <out>/unbound-player-<platform>.*.sha256   managed/, dotnet/, VERSION, manifest.json, LICENSE}

The binary finds `managed/` next to its own directory (`crates/unbound-host`), so the unpacked
directory works from any location. Debug info is stripped from the binary (symbols stay, so
panics keep function names); macOS gets an ad-hoc signature again afterwards.

    python3 tools/release/package.py --platform linux-x86_64 --out dist [--tag v0.2.0]
    python3 tools/release/package.py --playback-engine --platform linux-x86_64 --out dist
"""
import argparse
import hashlib
import json
import os
import platform as host
import re
import shutil
import subprocess
import sys
import tarfile
import zipfile
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]

PLAYBACK_ENGINE_FORMAT = 'unbound-playback-engine-v1'
DOTNET_MAJOR = 10

PLATFORM_DOTNET_RIDS = {
    'linux-x86_64': 'linux-x64',
    'windows-x86_64': 'win-x64',
    'macos-arm64': 'osx-arm64',
}


def is_windows_platform(platform_name):
    return platform_name.startswith('windows-') or host.system() == 'Windows'


def binary_filename(platform_name):
    return 'unbound.exe' if is_windows_platform(platform_name) else 'unbound'


def player_binary_filename(platform_name):
    return 'unbound-player.exe' if is_windows_platform(platform_name) else 'unbound-player'


def dotnet_exe_filename(platform_name):
    return 'dotnet.exe' if is_windows_platform(platform_name) else 'dotnet'


def hostfxr_filename(platform_name):
    if is_windows_platform(platform_name):
        return 'hostfxr.dll'
    if platform_name.startswith('macos-'):
        return 'libhostfxr.dylib'
    return 'libhostfxr.so'


def dotnet_rid_for_platform(platform_name):
    if platform_name not in PLATFORM_DOTNET_RIDS:
        supported = ', '.join(sorted(PLATFORM_DOTNET_RIDS))
        raise ValueError(
            f'unsupported playback engine platform "{platform_name}" (expected one of: {supported})'
        )
    return PLATFORM_DOTNET_RIDS[platform_name]


def native_library_glob(platform_name):
    return 'unbound_physx.dll' if is_windows_platform(platform_name) else 'libunbound_physx.*'


def archive_filename(platform_name):
    ext = 'zip' if is_windows_platform(platform_name) else 'tar.gz'
    return f'unbound-{platform_name}.{ext}'


def playback_archive_filename(platform_name):
    ext = 'zip' if is_windows_platform(platform_name) else 'tar.gz'
    return f'unbound-player-{platform_name}.{ext}'


REQUIRED_MANAGED_FILES = (
    'Unbound.Host.dll',
    'Unbound.Host.runtimeconfig.json',
    'UnityEngine.CoreModule.dll',
    'UnityEditor.CoreModule.dll',
    'Unbound.Mcp.dll',
    'Unbound.Compiler.dll',
    'Unbound.ApiTools.dll',
)

REQUIRED_PLAYBACK_MANAGED_FILES = (
    'Unbound.Host.dll',
    'Unbound.Host.runtimeconfig.json',
    'UnityEngine.CoreModule.dll',
)

REQUIRED_PLAYER_HOST_MANAGED_FILES = (
    'Unbound.PlayerHost.dll',
    'Unbound.PlayerHost.runtimeconfig.json',
    'UnityEngine.CoreModule.dll',
)


def validate_managed_dir(managed, platform_name):
    """Return missing required files/libraries under `managed` for `platform_name`."""
    missing = [
        str(managed / name)
        for name in REQUIRED_MANAGED_FILES
        if not (managed / name).exists()
    ]
    native_glob = native_library_glob(platform_name)
    if not any(managed.glob(native_glob)):
        missing.append(f'{managed / native_glob} (native library)')
    return missing


def validate_playback_managed_dir(managed, platform_name):
    """Return missing required player runtime files/libraries under `managed`."""
    required = (
        REQUIRED_PLAYER_HOST_MANAGED_FILES
        if (managed / 'Unbound.PlayerHost.dll').exists()
        else REQUIRED_PLAYBACK_MANAGED_FILES
    )
    missing = [
        str(managed / name)
        for name in required
        if not (managed / name).exists()
    ]
    native_glob = native_library_glob(platform_name)
    if not any(managed.glob(native_glob)):
        missing.append(f'{managed / native_glob} (native library)')
    return missing


def _parse_version_tuple(name):
    parts = []
    for token in re.split(r'[.-]', name):
        if token.isdigit():
            parts.append(int(token))
        else:
            break
    return tuple(parts)


def latest_dotnet_version_dir(parent_dir, major=DOTNET_MAJOR):
    """Return `(version_name, Path)` for the newest `<major>.*` subdir under `parent_dir`."""
    if not parent_dir.is_dir():
        return None
    prefix = f'{major}.'
    matches = [
        entry
        for entry in parent_dir.iterdir()
        if entry.is_dir() and entry.name.startswith(prefix)
    ]
    if not matches:
        return None
    matches.sort(key=lambda p: (_parse_version_tuple(p.name), '-' not in p.name, p.name))
    best = matches[-1]
    return best.name, best


def find_dotnet_runtime_root(platform_name, explicit_root=None, major=DOTNET_MAJOR):
    """Locate a .NET `<major>` runtime root containing target hostfxr and Microsoft.NETCore.App."""
    fxr_lib = hostfxr_filename(platform_name)

    def has_target_runtime(candidate):
        if not candidate or not candidate.is_dir():
            return False
        fxr = latest_dotnet_version_dir(candidate / 'host' / 'fxr', major=major)
        app = latest_dotnet_version_dir(
            candidate / 'shared' / 'Microsoft.NETCore.App', major=major
        )
        return bool(fxr and app and (fxr[1] / fxr_lib).is_file())

    if explicit_root is not None:
        resolved = Path(explicit_root).resolve()
        if not has_target_runtime(resolved):
            raise FileNotFoundError(
                f'dotnet root "{resolved}" lacks a .NET {major} runtime with {fxr_lib}'
            )
        return resolved

    candidates = []
    env_root = os.environ.get('DOTNET_ROOT')
    if env_root:
        candidates.append(Path(env_root))
    home = Path.home()
    candidates.append(home / '.dotnet')
    if is_windows_platform(platform_name):
        for var in ('ProgramFiles', 'ProgramW6432'):
            val = os.environ.get(var)
            if val:
                candidates.append(Path(val) / 'dotnet')
    else:
        candidates.extend([
            Path('/usr/local/share/dotnet'),
            Path('/usr/share/dotnet'),
            Path('/usr/lib/dotnet'),
        ])
    which = shutil.which(dotnet_exe_filename(platform_name)) or shutil.which('dotnet')
    if which:
        exe = Path(which)
        candidates.append(exe.resolve().parent)
        candidates.append(exe.parent)

    seen = set()
    for candidate in candidates:
        key = str(candidate)
        if key in seen:
            continue
        seen.add(key)
        if has_target_runtime(candidate):
            return candidate.resolve()

    raise FileNotFoundError(
        f'no .NET {major} runtime with {fxr_lib} found; install .NET {major} or pass --dotnet-root'
    )


def stage_dotnet_runtime(dotnet_root, dest_dir, platform_name, major=DOTNET_MAJOR):
    """Copy a minimal self-contained .NET `<major>` runtime into `dest_dir` and return its version."""
    fxr_info = latest_dotnet_version_dir(dotnet_root / 'host' / 'fxr', major=major)
    app_info = latest_dotnet_version_dir(
        dotnet_root / 'shared' / 'Microsoft.NETCore.App', major=major
    )
    if not fxr_info or not app_info:
        raise FileNotFoundError(
            f'dotnet root "{dotnet_root}" is missing host/fxr/{major}.* or '
            f'shared/Microsoft.NETCore.App/{major}.*'
        )
    fxr_ver, fxr_src = fxr_info
    app_ver, app_src = app_info
    fxr_lib = hostfxr_filename(platform_name)
    if not (fxr_src / fxr_lib).is_file():
        raise FileNotFoundError(f'missing target hostfxr library: {fxr_src / fxr_lib}')

    dest_dir.mkdir(parents=True, exist_ok=True)
    dotnet_exe = dotnet_root / dotnet_exe_filename(platform_name)
    if dotnet_exe.is_file():
        shutil.copy2(dotnet_exe, dest_dir / dotnet_exe.name)
    for notice in ('LICENSE.txt', 'ThirdPartyNotices.txt'):
        src_notice = dotnet_root / notice
        if src_notice.is_file():
            shutil.copy2(src_notice, dest_dir / notice)

    # Dereference symlinks so PlaybackEngine archives remain portable when unpacked on Windows.
    shutil.copytree(
        fxr_src,
        dest_dir / 'host' / 'fxr' / fxr_ver,
        symlinks=False,
    )
    shutil.copytree(
        app_src,
        dest_dir / 'shared' / 'Microsoft.NETCore.App' / app_ver,
        symlinks=False,
    )
    return app_ver


def build_playback_manifest(platform_name, version, dotnet_runtime_version):
    """Build the `manifest.json` dictionary for a PlaybackEngine template archive."""
    return {
        'platform': platform_name,
        'version': version,
        'format': PLAYBACK_ENGINE_FORMAT,
        'dotnetRid': dotnet_rid_for_platform(platform_name),
        'dotnetRuntimeVersion': dotnet_runtime_version,
    }


def parse_otool_dylib_id(stdout):
    """Extract the LC_ID_DYLIB install name from `otool -D <dylib>` output."""
    lines = [line.strip() for line in stdout.splitlines() if line.strip()]
    return lines[1] if len(lines) >= 2 else ''


def verify_macos_dylib_install_names(managed, run_cmd=subprocess.run):
    """Return errors for any packaged `libunbound_*.dylib` whose LC_ID_DYLIB is not `@rpath/<name>`."""
    errors = []
    for dylib in sorted(managed.glob('libunbound_*.dylib')):
        result = run_cmd(
            ['otool', '-D', str(dylib)],
            check=True,
            capture_output=True,
            text=True,
            encoding='utf-8',
        )
        install_name = parse_otool_dylib_id(result.stdout)
        expected = f'@rpath/{dylib.name}'
        if install_name != expected:
            errors.append(
                f'{dylib.name}: LC_ID_DYLIB is "{install_name}", expected "{expected}"'
            )
    return errors


def write_zip_archive(package_dir, archive_path, root_name='unbound'):
    with zipfile.ZipFile(
        archive_path,
        'w',
        compression=zipfile.ZIP_DEFLATED,
        compresslevel=9,
    ) as zf:
        for path in sorted(package_dir.rglob('*')):
            arcname = (Path(root_name) / path.relative_to(package_dir)).as_posix()
            if path.is_dir():
                zf.writestr(arcname + '/', b'')
            else:
                zf.write(path, arcname=arcname)


def workspace_version():
    # The [workspace.package] table's version (no tomllib: Python 3.10 has none).
    text = (ROOT / 'Cargo.toml').read_text(encoding='utf-8')
    table = text.split('[workspace.package]', 1)[1].split('\n[', 1)[0]
    return re.search(r'^version\s*=\s*"([^"]+)"', table, re.M).group(1)


def _strip_binary_for_host(packed_binary, platform_name):
    if is_windows_platform(platform_name):
        return
    if host.system() == 'Darwin' and platform_name.startswith('macos-'):
        subprocess.run(['strip', '-S', packed_binary], check=True)
        subprocess.run(['codesign', '--force', '--sign', '-', packed_binary], check=True)
        subprocess.run(['codesign', '--verify', '--strict', packed_binary], check=True)
    elif host.system() == 'Linux' and platform_name.startswith('linux-'):
        subprocess.run(['strip', '--strip-debug', packed_binary], check=True)


def package_playback_engine(
    platform_name,
    out,
    target,
    version,
    dotnet_root_override=None,
    dry_run=False,
):
    """Stage and archive a self-contained PlaybackEngine template for `platform_name`."""
    # Validate platform -> RID early.
    rid = dotnet_rid_for_platform(platform_name)
    windows = is_windows_platform(platform_name)
    bin_name = player_binary_filename(platform_name)
    binary = target / 'release' / bin_name
    managed_player = target / 'managed-player'
    managed = (
        managed_player
        if (managed_player / 'Unbound.PlayerHost.dll').is_file()
        else target / 'managed'
    )
    if not binary.exists():
        sys.exit(
            f'package: {binary} is missing; run `cargo build --release --locked -p unbound-player` first'
        )
    missing_managed = validate_playback_managed_dir(managed, platform_name)
    if missing_managed:
        sys.exit(
            'package: required managed runtime output is missing '
            f'({", ".join(missing_managed)}); run a release build first'
        )
    try:
        dotnet_root = find_dotnet_runtime_root(
            platform_name, explicit_root=dotnet_root_override
        )
    except FileNotFoundError as exc:
        sys.exit(f'package: {exc}')

    archive = out / playback_archive_filename(platform_name)
    root_name = f'unbound-player-{platform_name}'
    if dry_run:
        app_info = latest_dotnet_version_dir(
            dotnet_root / 'shared' / 'Microsoft.NETCore.App', major=DOTNET_MAJOR
        )
        dotnet_ver = app_info[0] if app_info else 'unknown'
        manifest = build_playback_manifest(platform_name, version, dotnet_ver)
        print(
            json.dumps(
                {
                    'archive': str(archive),
                    'rootName': root_name,
                    'binary': str(binary),
                    'managed': str(managed),
                    'dotnetRoot': str(dotnet_root),
                    'dotnetRid': rid,
                    'manifest': manifest,
                },
                indent=2,
            )
        )
        return archive

    out.mkdir(parents=True, exist_ok=True)
    stage = out / f'stage-player-{platform_name}'
    shutil.rmtree(stage, ignore_errors=True)
    package = stage / root_name
    (package / 'bin').mkdir(parents=True)
    packed_binary = package / 'bin' / bin_name
    shutil.copy2(binary, packed_binary)
    _strip_binary_for_host(packed_binary, platform_name)
    # Dereference symlinks so PlaybackEngine templates unpack cleanly on every host OS.
    shutil.copytree(managed, package / 'managed', symlinks=False)
    if host.system() == 'Darwin' and platform_name.startswith('macos-'):
        dylib_errors = verify_macos_dylib_install_names(package / 'managed')
        if dylib_errors:
            sys.exit(
                'package: macOS dylib install name check failed: '
                + '; '.join(dylib_errors)
            )
    dotnet_ver = stage_dotnet_runtime(dotnet_root, package / 'dotnet', platform_name)
    shutil.copy2(ROOT / 'LICENSE', package / 'LICENSE')
    (package / 'VERSION').write_text(version + '\n', encoding='utf-8')
    manifest = build_playback_manifest(platform_name, version, dotnet_ver)
    (package / 'manifest.json').write_text(
        json.dumps(manifest, indent=2) + '\n', encoding='utf-8'
    )
    subprocess.run(
        [sys.executable, ROOT / 'tools/release/notices.py',
         '--out', package / 'THIRD_PARTY_NOTICES.md'],
        check=True,
    )

    if windows:
        write_zip_archive(package, archive, root_name=root_name)
    else:
        with tarfile.open(archive, 'w:gz', compresslevel=9) as tar:
            tar.add(package, arcname=root_name)
    digest = hashlib.sha256(archive.read_bytes()).hexdigest()
    (out / f'{archive.name}.sha256').write_text(f'{digest}  {archive.name}\n', encoding='utf-8')
    shutil.rmtree(stage)
    size = archive.stat().st_size / 1e6
    print(
        f'package: {archive} ({size:.0f} MB), unbound-player {version} '
        f'({platform_name}, dotnet {dotnet_ver}), sha256 {digest}'
    )
    return archive


def main():
    parser = argparse.ArgumentParser(description=__doc__,
                                     formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument('--platform', required=True, help='archive suffix, e.g. linux-x86_64')
    parser.add_argument('--out', type=Path, required=True)
    parser.add_argument('--target-dir', type=Path, default=Path(
        os.environ.get('CARGO_TARGET_DIR') or ROOT / 'target'))
    parser.add_argument('--tag', help='release tag; must be v<workspace version>')
    parser.add_argument(
        '--playback-engine',
        action='store_true',
        help='pack a self-contained PlaybackEngine template archive (`unbound-player-<platform>`)',
    )
    parser.add_argument(
        '--dotnet-root',
        type=Path,
        help='explicit .NET 10 runtime installation root for --playback-engine',
    )
    parser.add_argument(
        '--dry-run',
        action='store_true',
        help='validate inputs and print planned layout JSON without writing archives (--playback-engine)',
    )
    args = parser.parse_args()

    version = workspace_version()
    if args.tag is not None and args.tag != f'v{version}':
        sys.exit(f'package: tag {args.tag} does not match the workspace version {version} '
                 '(Cargo.toml [workspace.package] version)')
    target = args.target_dir.resolve()
    out = args.out.resolve()

    if args.playback_engine:
        package_playback_engine(
            platform_name=args.platform,
            out=out,
            target=target,
            version=version,
            dotnet_root_override=args.dotnet_root,
            dry_run=args.dry_run,
        )
        return

    windows = is_windows_platform(args.platform)
    bin_name = binary_filename(args.platform)
    binary = target / 'release' / bin_name
    managed = target / 'managed'
    if not binary.exists():
        sys.exit(f'package: {binary} is missing; run a release build first')
    missing_managed = validate_managed_dir(managed, args.platform)
    if missing_managed:
        sys.exit(
            'package: required managed runtime output is missing '
            f'({", ".join(missing_managed)}); run a release build first'
        )

    stage = out / 'stage'
    shutil.rmtree(stage, ignore_errors=True)
    package = stage / 'unbound'
    (package / 'bin').mkdir(parents=True)
    packed_binary = package / 'bin' / bin_name
    shutil.copy2(binary, packed_binary)
    _strip_binary_for_host(packed_binary, args.platform)
    shutil.copytree(managed, package / 'managed', symlinks=not windows)
    if host.system() == 'Darwin':
        dylib_errors = verify_macos_dylib_install_names(package / 'managed')
        if dylib_errors:
            sys.exit(
                'package: macOS dylib install name check failed: '
                + '; '.join(dylib_errors)
            )
    shutil.copy2(ROOT / 'LICENSE', package / 'LICENSE')
    shutil.copy2(ROOT / 'README.md', package / 'README.md')
    (package / 'VERSION').write_text(version + '\n', encoding='utf-8')
    subprocess.run([sys.executable, ROOT / 'tools/release/notices.py',
                    '--out', package / 'THIRD_PARTY_NOTICES.md'], check=True)

    reported = subprocess.run([packed_binary, '--version'], check=True,
                              capture_output=True, text=True, encoding='utf-8').stdout.strip()
    if not re.fullmatch(rf'unbound {re.escape(version)}', reported):
        sys.exit(f'package: the packed binary reports "{reported}", expected unbound {version}')

    archive = out / archive_filename(args.platform)
    if windows:
        write_zip_archive(package, archive)
    else:
        with tarfile.open(archive, 'w:gz', compresslevel=9) as tar:
            tar.add(package, arcname='unbound')
    digest = hashlib.sha256(archive.read_bytes()).hexdigest()
    (out / f'{archive.name}.sha256').write_text(f'{digest}  {archive.name}\n', encoding='utf-8')
    shutil.rmtree(stage)
    size = archive.stat().st_size / 1e6
    print(f'package: {archive} ({size:.0f} MB), unbound {version}, sha256 {digest}')


if __name__ == '__main__':
    main()
