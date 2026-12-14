#!/usr/bin/env python3
"""Tests for tools/release/package.py Windows and Unix packaging helpers."""
import sys
import tempfile
import unittest
import zipfile
from pathlib import Path
from unittest import mock

sys.path.insert(0, str(Path(__file__).resolve().parent))
import package  # noqa: E402


class PackageHelperTests(unittest.TestCase):
    def test_platform_names_and_archive_formats(self):
        with mock.patch.object(package.host, 'system', return_value='Linux'):
            self.assertFalse(package.is_windows_platform('linux-x86_64'))
            self.assertEqual(package.binary_filename('linux-x86_64'), 'unbound')
            self.assertEqual(package.native_library_glob('linux-x86_64'), 'libunbound_physx.*')
            self.assertEqual(package.archive_filename('linux-x86_64'), 'unbound-linux-x86_64.tar.gz')

            self.assertFalse(package.is_windows_platform('macos-arm64'))
            self.assertEqual(package.archive_filename('macos-arm64'), 'unbound-macos-arm64.tar.gz')

            self.assertTrue(package.is_windows_platform('windows-x86_64'))
            self.assertEqual(package.binary_filename('windows-x86_64'), 'unbound.exe')
            self.assertEqual(package.native_library_glob('windows-x86_64'), 'unbound_physx.dll')
            self.assertEqual(package.archive_filename('windows-x86_64'), 'unbound-windows-x86_64.zip')

    def test_write_zip_archive_uses_posix_paths_under_unbound_root(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            pkg = root / 'unbound'
            (pkg / 'bin').mkdir(parents=True)
            (pkg / 'managed').mkdir(parents=True)
            (pkg / 'bin/unbound.exe').write_bytes(b'MZ')
            (pkg / 'managed/unbound_physx.dll').write_bytes(b'DLL')
            (pkg / 'VERSION').write_text('6.0.0\n', encoding='utf-8')

            archive = root / 'unbound-windows-x86_64.zip'
            package.write_zip_archive(pkg, archive)

            with zipfile.ZipFile(archive, 'r') as zf:
                names = set(zf.namelist())
                self.assertIn('unbound/bin/unbound.exe', names)
                self.assertIn('unbound/managed/unbound_physx.dll', names)
                self.assertIn('unbound/VERSION', names)
                self.assertEqual(zf.read('unbound/VERSION'), b'6.0.0\n')
                for name in names:
                    self.assertNotIn('\\', name)

    def test_validate_managed_dir_requires_split_assemblies_and_native_lib(self):
        with tempfile.TemporaryDirectory() as tmp:
            managed = Path(tmp) / 'managed'
            managed.mkdir()
            for name in package.REQUIRED_MANAGED_FILES:
                (managed / name).write_bytes(b'ok')
            (managed / 'libunbound_physx.so').write_bytes(b'elf')

            with mock.patch.object(package.host, 'system', return_value='Linux'):
                self.assertEqual(package.validate_managed_dir(managed, 'linux-x86_64'), [])
                # Control: removing a split assembly or native library must fail validation.
                (managed / 'UnityEditor.CoreModule.dll').unlink()
                missing = package.validate_managed_dir(managed, 'linux-x86_64')
                self.assertEqual(len(missing), 1)
                self.assertIn('UnityEditor.CoreModule.dll', missing[0])

                (managed / 'UnityEditor.CoreModule.dll').write_bytes(b'ok')
                (managed / 'Unbound.Mcp.dll').unlink()
                missing = package.validate_managed_dir(managed, 'linux-x86_64')
                self.assertEqual(len(missing), 1)
                self.assertIn('Unbound.Mcp.dll', missing[0])

                (managed / 'Unbound.Mcp.dll').write_bytes(b'ok')
                (managed / 'libunbound_physx.so').unlink()
                missing = package.validate_managed_dir(managed, 'linux-x86_64')
                self.assertEqual(len(missing), 1)
                self.assertIn('libunbound_physx.*', missing[0])

                # Windows expects unbound_physx.dll instead of libunbound_physx.*.
                (managed / 'unbound_physx.dll').write_bytes(b'pe')
                self.assertEqual(package.validate_managed_dir(managed, 'windows-x86_64'), [])

    def test_verify_macos_dylib_install_names(self):
        with tempfile.TemporaryDirectory() as tmp:
            managed = Path(tmp) / 'managed'
            managed.mkdir()
            (managed / 'libunbound_physx.dylib').write_bytes(b'macho')
            (managed / 'libunbound_launch_guard.dylib').write_bytes(b'macho')

            def fake_otool_ok(cmd, **_kwargs):
                dylib = Path(cmd[2])
                return mock.Mock(stdout=f'{dylib}:\n@rpath/{dylib.name}\n')

            self.assertEqual(
                package.verify_macos_dylib_install_names(managed, run_cmd=fake_otool_ok),
                [],
            )

            def fake_otool_abs(cmd, **_kwargs):
                dylib = Path(cmd[2])
                if dylib.name == 'libunbound_physx.dylib':
                    return mock.Mock(
                        stdout=f'{dylib}:\n/Users/runner/work/unbound/unbound/target/managed/libunbound_physx.dylib\n'
                    )
                return mock.Mock(stdout=f'{dylib}:\n@rpath/{dylib.name}\n')

            errors = package.verify_macos_dylib_install_names(managed, run_cmd=fake_otool_abs)
            self.assertEqual(len(errors), 1)
            self.assertIn('libunbound_physx.dylib', errors[0])
            self.assertIn('@rpath/libunbound_physx.dylib', errors[0])


if __name__ == '__main__':
    unittest.main()
