#!/usr/bin/env python3
"""Unit tests for tools/release/check_sparse_checkout.py."""
import shutil
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
import check_sparse_checkout as checker  # noqa: E402


WORKFLOW_TEMPLATE = """name: release
jobs:
  build:
    steps:
      - uses: actions/checkout@v7
        with:
          sparse-checkout-cone-mode: false
          sparse-checkout: |
{rules}
"""


def _write(path, content):
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(content, encoding='utf-8')


def _make_repo(tmp, rules, csproj_items, disk_files):
    root = Path(tmp)
    indented = '\n'.join(f'            {rule}' for rule in rules)
    _write(root / '.github/workflows/release.yml', WORKFLOW_TEMPLATE.format(rules=indented))
    _write(
        root / 'managed/Unbound.Host/Unbound.Host.csproj',
        '<Project Sdk="Microsoft.NET.Sdk">'
        '<ItemGroup><ProjectReference Include="../UnityEngine/UnityEngine.csproj" /></ItemGroup>'
        '</Project>\n',
    )
    items_xml = '\n'.join(f'    {item}' for item in csproj_items)
    _write(
        root / 'managed/UnityEngine/UnityEngine.csproj',
        f'<Project Sdk="Microsoft.NET.Sdk"><ItemGroup>\n{items_xml}\n</ItemGroup></Project>\n',
    )
    for rel in disk_files:
        _write(root / rel, 'data\n')
    return root


class SparseCheckoutCheckTests(unittest.TestCase):
    def test_repository_release_workflow_covers_embedded_test_resources(self):
        verified, errors = checker.check()
        self.assertEqual(errors, [])
        # Release build profile tables live under data/profiles/, so no tests/ inputs are required.
        self.assertEqual(verified, [])

    def test_missing_sparse_rule_fails(self):
        with tempfile.TemporaryDirectory() as tmp:
            files = [
                'tests/projects/classids/Reference/unity-6000.0.71f1.jsonl',
                'tests/projects/propertyids/Reference/unity-6000.0.71f1/values.jsonl',
            ]
            root = _make_repo(
                tmp,
                rules=['/*', '!/tests/', '/tests/projects/classids/Reference/'],
                csproj_items=[
                    '<EmbeddedResource Include="../../tests/projects/classids/Reference/unity-*.jsonl" />',
                    '<EmbeddedResource Include="../../tests/projects/propertyids/Reference/unity-6000.0.71f1/values.jsonl" />',
                ],
                disk_files=files,
            )
            _, errors = checker.check(root, tracked_files=files)
            self.assertEqual(len(errors), 1)
            self.assertIn('propertyids/Reference/unity-6000.0.71f1/values.jsonl', errors[0])
            self.assertIn('sparse-checkout does not include', errors[0])

    def test_missing_file_on_disk_fails(self):
        with tempfile.TemporaryDirectory() as tmp:
            tracked = [
                'tests/projects/classids/Reference/unity-6000.0.71f1.jsonl',
                'tests/projects/scenesave/Reference/unity-6000.0.71f1/defaults.unity',
            ]
            root = _make_repo(
                tmp,
                rules=[
                    '/*',
                    '!/tests/',
                    '/tests/projects/classids/Reference/',
                    '/tests/projects/scenesave/Reference/unity-6000.0.71f1/defaults.unity',
                ],
                csproj_items=[
                    '<EmbeddedResource Include="../../tests/projects/classids/Reference/unity-*.jsonl" />',
                    '<EmbeddedResource Include="../../tests/projects/scenesave/Reference/unity-6000.0.71f1/defaults.unity" />',
                ],
                disk_files=['tests/projects/classids/Reference/unity-6000.0.71f1.jsonl'],
            )
            _, errors = checker.check(root, tracked_files=tracked)
            self.assertEqual(len(errors), 1)
            self.assertIn('defaults.unity: missing on disk', errors[0])

    def test_unmatched_pattern_fails(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = _make_repo(
                tmp,
                rules=['/*', '!/tests/', '/tests/projects/missing/Reference/'],
                csproj_items=[
                    '<EmbeddedResource Include="../../tests/projects/missing/Reference/data.json" />',
                ],
                disk_files=[],
            )
            _, errors = checker.check(root, tracked_files=[])
            self.assertEqual(len(errors), 1)
            self.assertIn('matched no tracked files', errors[0])

    def test_unexcluded_tests_directory_fails(self):
        with tempfile.TemporaryDirectory() as tmp:
            files = ['tests/projects/classids/Reference/unity-6000.0.71f1.jsonl']
            root = _make_repo(
                tmp,
                rules=['/*'],
                csproj_items=[
                    '<EmbeddedResource Include="../../tests/projects/classids/Reference/unity-*.jsonl" />',
                ],
                disk_files=files,
            )
            _, errors = checker.check(root, tracked_files=files)
            self.assertEqual(len(errors), 1)
            self.assertIn('includes all of tests/', errors[0])

    def test_parse_sparse_checkout_allows_cone_mode_after_rules(self):
        yaml_text = (
            '      - uses: actions/checkout@v7\n'
            '        with:\n'
            '          sparse-checkout: |\n'
            '            /*\n'
            '            !/tests/\n'
            '          sparse-checkout-cone-mode: false # non-cone\n'
        )
        self.assertEqual(checker.parse_sparse_checkout(yaml_text), ['/*', '!/tests/'])

    def test_release_csproj_paths_handles_symlinked_root(self):
        with tempfile.TemporaryDirectory() as tmp:
            real_root = Path(tmp) / 'real'
            link_root = Path(tmp) / 'link'
            _make_repo(
                real_root,
                rules=['/*', '!/tests/', '/tests/projects/classids/Reference/'],
                csproj_items=[
                    '<EmbeddedResource Include="../../tests/projects/classids/Reference/unity-*.jsonl" />',
                ],
                disk_files=['tests/projects/classids/Reference/unity-6000.0.71f1.jsonl'],
            )
            _write(real_root / 'Directory.Build.props', '<Project />\n')
            link_root.symlink_to(real_root)
            projects = checker.release_csproj_paths(link_root)
            rels = [p.relative_to(real_root.resolve()).as_posix() for p in projects]
            self.assertIn('Directory.Build.props', rels)
            self.assertIn('managed/UnityEngine/UnityEngine.csproj', rels)
            includes, errors = checker.csproj_test_includes(link_root, projects)
            self.assertEqual(errors, [])
            self.assertEqual(
                includes,
                [('managed/UnityEngine/UnityEngine.csproj',
                  'tests/projects/classids/Reference/unity-*.jsonl')],
            )

    def test_rule_evaluation_matches_git_sparse_checkout(self):
        rule_sets = [
            [
                '/*',
                '!/tests/',
                '/tests/projects/classids/Reference/',
                '!/tests/projects/classids/Reference/ignored.txt',
                '/tests/projects/propertyids/Reference/unity-6000.0.71f1/values.jsonl',
                '/tests/projects/scenesave/Reference/unity-6000.0.71f1/defaults.unity',
            ],
            # Deeper child exclusion overrides a later ancestor directory re-inclusion.
            [
                '/*',
                '!/tests/projects/classids/Reference/unity-6000.0.71f1.jsonl',
                '/tests/projects/classids/Reference/',
            ],
            [
                '/*',
                '!/tests/projects/classids/Reference/',
                '/tests/',
            ],
            # Deeper child inclusion overrides a later ancestor directory exclusion.
            [
                '/*',
                '!/tests/',
                '/tests/projects/classids/Reference/unity-6000.0.71f1.jsonl',
                '!/tests/',
            ],
        ]
        paths = [
            'Cargo.toml',
            'crates/unbound/src/main.rs',
            'tests/projects/hello/README.md',
            'tests/projects/classids/Reference/unity-6000.0.71f1.jsonl',
            'tests/projects/classids/Reference/ignored.txt',
            'tests/projects/propertyids/Reference/unity-6000.0.71f1/values.jsonl',
            'tests/projects/propertyids/Reference/other.txt',
            'tests/projects/scenesave/Reference/unity-6000.0.71f1/defaults.unity',
            'tests/projects/scenesave/Reference/unity-6000.0.71f1/known-gaps.json',
        ]
        with tempfile.TemporaryDirectory() as tmp:
            origin = Path(tmp) / 'origin'
            origin.mkdir()
            subprocess.run(['git', 'init', '-q'], check=True, cwd=origin)
            subprocess.run(['git', 'config', 'user.email', 'test@example.com'], check=True, cwd=origin)
            subprocess.run(['git', 'config', 'user.name', 'Test'], check=True, cwd=origin)
            for rel in paths:
                _write(origin / rel, rel + '\n')
            subprocess.run(['git', 'add', '.'], check=True, cwd=origin)
            subprocess.run(['git', 'commit', '-q', '-m', 'init'], check=True, cwd=origin)

            for idx, rules in enumerate(rule_sets):
                clone = Path(tmp) / f'clone-{idx}'
                subprocess.run(['git', 'clone', '-q', '--no-checkout', str(origin), str(clone)], check=True)
                subprocess.run(['git', 'sparse-checkout', 'init', '--no-cone'], check=True, cwd=clone)
                subprocess.run(['git', 'sparse-checkout', 'set', '--no-cone', *rules], check=True, cwd=clone)
                subprocess.run(['git', 'checkout', '-q', 'HEAD'], check=True, cwd=clone)

                for rel in paths:
                    expected = (clone / rel).is_file()
                    actual = checker.sparse_checkout_includes(rules, rel)
                    self.assertEqual(actual, expected, f'rule set {idx} mismatch for {rel}')
                shutil.rmtree(clone)


if __name__ == '__main__':
    unittest.main()
