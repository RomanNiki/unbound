#!/usr/bin/env python3
"""Unity 6000.0.71f1 parity probe for binary LightingDataAsset (1120) and LightProbes (258).

    run.py create               # authoring: Unity Editor creates & bakes the three probe scenes
    run.py native --label L     # one independent Unity Editor Play-mode capture (values + PNGs)
    run.py publish L1 L2        # verifies two identical repeats -> Reference/unity-<version>/
    run.py engine --label L     # Unbound GPU capture (values + PNGs)
    run.py headless --label L   # Unbound headless capture (values only)
    run.py compare --candidate DIR [--values-only]
    run.py check                # runs engine + headless + compare against Reference/
"""
import argparse
import json
import math
import os
from pathlib import Path
import re
import shutil
import subprocess
import sys

PROBE = Path(__file__).resolve().parent
REPO = PROBE.parents[2]
sys.path.insert(0, str(REPO / 'tests'))
import editor_runner  # noqa: E402
from probe_paths import (  # noqa: E402
    editor_path,
    private_label,
    project_copy,
    reference_root,
    run_root,
)

WORK = run_root(PROBE, 'bakedlightingdata')
HEAVY = Path.home() / '.cache/compat/with-heavy-job'
VALUES = 'values.jsonl'
IMAGES = ('baked_left.png', 'baked_center.png', 'baked_right.png', 'unbaked.png')
FLOAT_TOL = 1e-5
IMAGE_MEAN_LIMIT = 2.0


def reference_dir():
    return reference_root(PROBE)


def editor(out, method, env, label, graphics=True, progress=None):
    job = editor_runner.EditorJob(
        out / 'project',
        out / 'editor.log',
        out,
        ['-executeMethod', method],
        batch=True,
        graphics=graphics,
        env=env,
        progress_files=[progress] if progress else [],
        progress_timeout=1200 if progress else None,
        timeout=2400,
        label='bakedlightingdata-' + label,
    )
    result = editor_runner.run(job)
    print(editor_runner.summary(result))
    return int(result.get('exit_code') != 0 or bool(result.get('forced_exit')))


def create():
    scenes = PROBE / 'Assets/Scenes'
    if scenes.exists():
        sys.exit(f'refusing to overwrite {scenes}')
    out = WORK / private_label('create')
    project_copy(PROBE, out / 'project', package_cache=False)
    tools = str(editor_path().parent / 'Data/Tools')
    env = {
        'LD_LIBRARY_PATH': tools
        + (':' + os.environ['LD_LIBRARY_PATH'] if os.environ.get('LD_LIBRARY_PATH') else '')
    }
    if editor(out, 'BakedLightingDataSetup.Create', env, 'create', graphics=True):
        return 1
    shutil.copytree(out / 'project/Assets/Scenes', scenes)
    shutil.copy2(out / 'project/Assets/Scenes.meta', PROBE / 'Assets/Scenes.meta')
    # Also copy updated EditorBuildSettings.asset and generated script .meta files.
    shutil.copy2(
        out / 'project/ProjectSettings/EditorBuildSettings.asset',
        PROBE / 'ProjectSettings/EditorBuildSettings.asset',
    )
    for folder in ('Assets/Scripts', 'Assets/Editor'):
        for meta in (out / 'project' / folder).glob('*.meta'):
            shutil.copy2(meta, PROBE / folder / meta.name)
        folder_meta = out / 'project' / f'{folder}.meta'
        if folder_meta.is_file():
            shutil.copy2(folder_meta, PROBE / f'{folder}.meta')
    return 0


def native(label):
    out = WORK / label
    if out.exists():
        sys.exit(f'refusing to overwrite {out}')
    project_copy(PROBE, out / 'project', package_cache=False)
    cap_dir = out / 'capture'
    env = {'BAKED_LIGHTING_DATA_OUT': str(cap_dir)}
    code = editor(
        out,
        'BakedLightingDataSetup.Record',
        env,
        label,
        graphics=True,
        progress=cap_dir / VALUES,
    )
    return code or int(not (cap_dir / VALUES).is_file())


def load_rows(path):
    result = {}
    for line in Path(path).read_text().splitlines():
        if not line.strip():
            continue
        row = json.loads(line)
        key = row['key']
        if key in result:
            raise ValueError(f'duplicate key {key} in {path}')
        result[key] = row['value']
    if result.get('complete') != '1':
        raise ValueError(f'incomplete capture {path}')
    return result


def check_controls(rows, cap_dir=None):
    """Assert that LightingDataAsset genuinely changes values and pixels across controls."""
    errors = []
    if rows.get('baked.ambientProbe') == rows.get('unbaked.ambientProbe'):
        errors.append('control: baked.ambientProbe must differ from unbaked.ambientProbe')
    if not any(abs(v) > 1e-4 for v in rows.get('baked.ambientProbe', [])):
        errors.append('control: baked.ambientProbe must be non-zero')
    if rows.get('baked.lightmapsCount', 0) <= 0:
        errors.append('control: baked.lightmapsCount must be > 0')
    if rows.get('unbaked.lightmapsCount') != 0:
        errors.append('control: unbaked.lightmapsCount must be 0')
    if rows.get('baked.probes.count', 0) <= 0 or rows.get('baked.probes.cellCount', 0) <= 0:
        errors.append('control: baked.probes must have count > 0 and cellCount > 0')
    if rows.get('unbaked.probes.exists') is not False:
        errors.append('control: unbaked.probes.exists must be false')
    for name in ('Ground', 'PrefabCubePlain', 'PrefabCubeStripped'):
        b = rows.get(f'baked.renderer.{name}')
        u = rows.get(f'unbaked.renderer.{name}')
        if not b or b[0] < 0:
            errors.append(f'control: baked.renderer.{name} must have lightmapIndex >= 0, got {b}')
        if not u or u[0] != -1:
            errors.append(f'control: unbaked.renderer.{name} must have lightmapIndex == -1, got {u}')
        if b == u:
            errors.append(f'control: baked vs unbaked renderer.{name} must differ')
    if rows.get('baked.holderTarget') != rows.get('baked.renderer.PrefabCubeStripped'):
        errors.append('control: holderTarget must match PrefabCubeStripped')
    if rows.get('baked.interp.left') == rows.get('baked.interp.right'):
        errors.append('control: interpolated LightProbes at left vs right must differ')
    if rows.get('inline_ctrl.renderer.Ground') != rows.get('baked.renderer.Ground'):
        errors.append(
            f'control: inline_ctrl.renderer.Ground ({rows.get("inline_ctrl.renderer.Ground")}) '
            f'must match baked.renderer.Ground ({rows.get("baked.renderer.Ground")})'
        )
    if cap_dir is not None:
        # Verify rendered pixels genuinely differ between baked vs unbaked and left vs right.
        for a, b, min_mean in (
            ('baked_center.png', 'unbaked.png', 5.0),
            ('baked_left.png', 'baked_right.png', 0.15),
        ):
            mean = image_mean_diff(cap_dir / a, cap_dir / b)
            if mean < min_mean:
                errors.append(f'control: {a} vs {b} mean diff {mean:.3f} < {min_mean}')
    return errors


def image_mean_diff(path_a, path_b):
    out = subprocess.check_output(
        [sys.executable, str(REPO / 'tests/projects/urp/compare.py'), str(path_a), str(path_b)],
        text=True,
    )
    m = re.search(r'mean max-channel difference\s+([0-9]+(?:\.[0-9]+)?)', out)
    if m:
        return float(m.group(1))
    raise RuntimeError(f'could not parse urp/compare.py output: {out!r}')


def publish(labels):
    if len(labels) < 2:
        sys.exit('publishing needs two independent repeats')
    dirs = [WORK / label / 'capture' for label in labels]
    for d in dirs:
        r = load_rows(d / VALUES)
        ctrl = check_controls(r, d)
        if ctrl:
            sys.exit('control check failed on native capture:\n' + '\n'.join(ctrl))
    files = (VALUES,) + IMAGES
    for name in files:
        blobs = [(d / name).read_bytes() for d in dirs]
        if any(b != blobs[0] for b in blobs[1:]):
            sys.exit(f'the repeats differ in {name}; not publishing')
    target = reference_dir()
    if target.exists():
        sys.exit(f'refusing to overwrite reference: {target}')
    target.mkdir(parents=True, exist_ok=True)
    for name in files:
        shutil.copy2(dirs[0] / name, target / name)
    print(f'published {len(files)} files to {target}')
    return 0


def find_cli():
    if os.environ.get('UNBOUND_CLI'):
        return os.environ['UNBOUND_CLI']
    if os.environ.get('UNBOUND'):
        return os.environ['UNBOUND']
    # Prefer tools/build.py private release target when newer or present.
    plain = REPO / 'target/release/unbound'
    try:
        info = json.loads(
            subprocess.check_output(
                [sys.executable, str(REPO / 'tools/build.py'), '--cache', 'none', '--print-env'],
                cwd=REPO,
                text=True,
            )
        )
        tdir = Path(info['CARGO_TARGET_DIR'])
        for candidate in (tdir / 'build/release/unbound', tdir / 'release/unbound'):
            if candidate.is_file():
                return str(candidate)
    except Exception:
        pass
    return str(plain)


def run_engine(label, headless=False):
    out = WORK / label
    if out.exists():
        sys.exit(f'refusing to overwrite {out}')
    project = project_copy(PROBE, out / 'project')
    cap_dir = out / 'capture'
    cli = find_cli()
    env = dict(os.environ, BAKED_LIGHTING_DATA_OUT=str(cap_dir))
    if headless:
        env['BAKED_LIGHTING_DATA_HEADLESS'] = '1'
        args = [cli, 'run', '-p', str(project), '--headless', '60', '--no-watch']
    else:
        args = [cli, 'run', '-p', str(project), '--frames', '60', '--size', '320x180', '--no-watch']
    if HEAVY.is_file() and sys.platform != 'darwin':
        kind = 'engine-cpu' if headless else 'engine-gpu'
        command = [str(HEAVY), '--kind', kind, 'timeout', '300', *args]
    else:
        command = args
    with (out / 'engine.log').open('w') as log:
        code = subprocess.run(command, cwd=REPO, env=env, stdout=log, stderr=subprocess.STDOUT, timeout=300).returncode
    print(f'engine ({"headless" if headless else "gpu"}) exit {code} log {out / "engine.log"}')
    if code or not (cap_dir / VALUES).is_file():
        return code or 1
    load_rows(cap_dir / VALUES)
    return 0


def values_equal(expected, actual):
    if type(expected) is list and type(actual) is list:
        if len(expected) != len(actual):
            return False, f'len {len(expected)} vs {len(actual)}'
        worst = 0.0
        for i, (e, a) in enumerate(zip(expected, actual)):
            if isinstance(e, (int, float)) and isinstance(a, (int, float)):
                if isinstance(e, int) and isinstance(a, int):
                    if e != a:
                        return False, f'[{i}] {e} vs {a}'
                else:
                    if math.isnan(e) and math.isnan(a):
                        continue
                    diff = abs(float(e) - float(a))
                    worst = max(worst, diff)
                    if diff > FLOAT_TOL:
                        return False, f'[{i}] {e} vs {a} (diff {diff:.3e})'
            elif e != a:
                return False, f'[{i}] {e!r} vs {a!r}'
        return True, f'max_diff={worst:.2e}'
    if expected == actual:
        return True, ''
    return False, f'{expected!r} vs {actual!r}'


def compare(candidate_dir, values_only=False):
    ref = reference_dir()
    expected = load_rows(ref / VALUES)
    actual = load_rows(Path(candidate_dir) / VALUES)
    failed = 0
    for key in sorted(expected.keys() | actual.keys()):
        if key not in expected:
            print(f'FAIL extra key {key}: {actual[key]!r}')
            failed += 1
        elif key not in actual:
            print(f'FAIL missing key {key}: expected {expected[key]!r}')
            failed += 1
        else:
            ok, detail = values_equal(expected[key], actual[key])
            if not ok:
                print(f'FAIL {key}: {detail}')
                failed += 1
    ctrl = check_controls(actual, None if values_only else Path(candidate_dir))
    for err in ctrl:
        print('FAIL', err)
        failed += 1

    img_summary = []
    if not values_only:
        for img in IMAGES:
            mean = image_mean_diff(ref / img, Path(candidate_dir) / img)
            img_summary.append(f'{img}={mean:.2f}')
            if mean > IMAGE_MEAN_LIMIT:
                print(f'FAIL image {img}: mean diff {mean:.3f} > {IMAGE_MEAN_LIMIT}')
                failed += 1

    matched = len(expected) - sum(
        1 for k in expected if k not in actual or not values_equal(expected[k], actual[k])[0]
    )
    suffix = (' | images ' + ' '.join(img_summary)) if img_summary else ' | headless'
    print(f'bakedlightingdata: {matched}/{len(expected)} records match; {failed} fail{suffix}')
    return int(failed != 0)


def main():
    parser = argparse.ArgumentParser(
        description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter
    )
    parser.add_argument(
        'mode', choices=['create', 'native', 'engine', 'headless', 'publish', 'compare', 'check']
    )
    parser.add_argument('labels', nargs='*')
    parser.add_argument('--label')
    parser.add_argument('--candidate', type=Path)
    parser.add_argument('--values-only', action='store_true')
    args = parser.parse_args()
    labels = args.labels + ([args.label] if args.label else [])
    if any(Path(label).name != label or label in ('.', '..') for label in labels):
        sys.exit('labels are plain names')
    if args.mode == 'create':
        return create()
    if args.mode == 'native':
        return native(labels[0] if labels else private_label('native'))
    if args.mode == 'engine':
        return run_engine(labels[0] if labels else private_label('engine'), headless=False)
    if args.mode == 'headless':
        return run_engine(labels[0] if labels else private_label('headless'), headless=True)
    if args.mode == 'publish':
        return publish(labels)
    if args.mode == 'compare':
        return compare(args.candidate, values_only=args.values_only)
    gpu_label = private_label('check-gpu')
    code = run_engine(gpu_label, headless=False)
    if code:
        return code
    code = compare(WORK / gpu_label / 'capture', values_only=False)
    if code:
        return code
    hl_label = private_label('check-headless')
    code = run_engine(hl_label, headless=True)
    if code:
        return code
    return compare(WORK / hl_label / 'capture', values_only=True)


if __name__ == '__main__':
    sys.exit(main())
