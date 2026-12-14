#!/usr/bin/env python3
"""Pack a built `unbound` into a release archive.

Expects a finished release build (`cargo build --release --locked -p unbound`), which also builds
the managed engine into `<target>/managed`. Produces

    <out>/unbound-<platform>.tar.gz          unbound/{bin/unbound, managed/, LICENSE,
    <out>/unbound-<platform>.tar.gz.sha256            THIRD_PARTY_NOTICES.md, README.md, VERSION}

The binary finds `managed/` next to its own directory (`crates/unbound-host`), so the unpacked
directory works from any location. Debug info is stripped from the binary (symbols stay, so
panics keep function names); macOS gets an ad-hoc signature again afterwards.

    python3 tools/release/package.py --platform linux-x86_64 --out dist [--tag v0.2.0]
"""
import argparse
import hashlib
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


def is_windows_platform(platform_name):
    return platform_name.startswith('windows-') or host.system() == 'Windows'


def binary_filename(platform_name):
    return 'unbound.exe' if is_windows_platform(platform_name) else 'unbound'


def native_library_glob(platform_name):
    return 'unbound_physx.dll' if is_windows_platform(platform_name) else 'libunbound_physx.*'


def archive_filename(platform_name):
    ext = 'zip' if is_windows_platform(platform_name) else 'tar.gz'
    return f'unbound-{platform_name}.{ext}'


REQUIRED_MANAGED_FILES = (
    'Unbound.Host.dll',
    'Unbound.Host.runtimeconfig.json',
    'UnityEngine.CoreModule.dll',
    'UnityEditor.CoreModule.dll',
    'Unbound.Mcp.dll',
    'Unbound.Compiler.dll',
    'Unbound.ApiTools.dll',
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


def write_zip_archive(package_dir, archive_path):
    with zipfile.ZipFile(
        archive_path,
        'w',
        compression=zipfile.ZIP_DEFLATED,
        compresslevel=9,
    ) as zf:
        for path in sorted(package_dir.rglob('*')):
            arcname = (Path('unbound') / path.relative_to(package_dir)).as_posix()
            if path.is_dir():
                zf.writestr(arcname + '/', b'')
            else:
                zf.write(path, arcname=arcname)


def workspace_version():
    # The [workspace.package] table's version (no tomllib: Python 3.10 has none).
    text = (ROOT / 'Cargo.toml').read_text(encoding='utf-8')
    table = text.split('[workspace.package]', 1)[1].split('\n[', 1)[0]
    return re.search(r'^version\s*=\s*"([^"]+)"', table, re.M).group(1)


def main():
    parser = argparse.ArgumentParser(description=__doc__,
                                     formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument('--platform', required=True, help='archive suffix, e.g. linux-x86_64')
    parser.add_argument('--out', type=Path, required=True)
    parser.add_argument('--target-dir', type=Path, default=Path(
        os.environ.get('CARGO_TARGET_DIR') or ROOT / 'target'))
    parser.add_argument('--tag', help='release tag; must be v<workspace version>')
    args = parser.parse_args()

    version = workspace_version()
    if args.tag is not None and args.tag != f'v{version}':
        sys.exit(f'package: tag {args.tag} does not match the workspace version {version} '
                 '(Cargo.toml [workspace.package] version)')
    target = args.target_dir.resolve()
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

    out = args.out.resolve()
    stage = out / 'stage'
    shutil.rmtree(stage, ignore_errors=True)
    package = stage / 'unbound'
    (package / 'bin').mkdir(parents=True)
    packed_binary = package / 'bin' / bin_name
    shutil.copy2(binary, packed_binary)
    if not windows:
        if host.system() == 'Darwin':
            subprocess.run(['strip', '-S', packed_binary], check=True)
            subprocess.run(['codesign', '--force', '--sign', '-', packed_binary], check=True)
        else:
            subprocess.run(['strip', '--strip-debug', packed_binary], check=True)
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
