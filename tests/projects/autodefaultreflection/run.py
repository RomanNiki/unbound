#!/usr/bin/env python3
"""Engine check for autodefaultreflection: runs Unbound in both Gamma and Linear colour spaces
and compares records and rendered PNGs against Reference/unity-<release>/."""
import argparse
import json
import math
import os
from pathlib import Path
import shutil
import subprocess
import sys

sys.dont_write_bytecode = True

PROBE = Path(__file__).resolve().parent
sys.path.insert(0, str(PROBE.parents[1]))
from probe_paths import cache_artifact_path, private_label, reference_root, run_root  # noqa: E402
from value_probe import image_difference  # noqa: E402

COLOR_SPACES = ('Gamma', 'Linear')
AMBIENT_TOL = 2e-3
DECODE_TOL = 1e-4
MEAN_BOUND = 0.75
OVER_BOUND = 0.015
REFERENCE_PIXELS = 256 * 144


SCENES = (
    'LegacyAutoV12',
    'LegacyAutoV12Mismatch',
    'LegacyAutoV11NoAsset',
    'BakeOnSceneLoad',
    'ManualNoData',
    'CustomOverride',
    'ExplicitData',
)


def set_color_space(project, color_space):
    ps = project / 'ProjectSettings/ProjectSettings.asset'
    val = '0' if color_space == 'Gamma' else '1'
    lines = [
        f'  m_ActiveColorSpace: {val}\n' if line.strip().startswith('m_ActiveColorSpace:') else line
        for line in ps.read_text().splitlines(keepends=True)
    ]
    ps.write_text(''.join(lines))


def vec_close(a, b, tol):
    return (
        isinstance(a, list)
        and isinstance(b, list)
        and len(a) == len(b)
        and all(
            not isinstance(x, bool)
            and not isinstance(y, bool)
            and isinstance(x, (int, float))
            and isinstance(y, (int, float))
            and math.isfinite(x)
            and math.isfinite(y)
            and abs(x - y) <= tol
            for x, y in zip(a, b)
        )
    )


def compare_record(want, got):
    errors = []
    if want.get('colorSpace') != got.get('colorSpace') or want.get('scene') != got.get('scene'):
        errors.append(
            f"scene/colorSpace expected {want.get('colorSpace')}/{want.get('scene')}, "
            f"got {got.get('colorSpace')}/{got.get('scene')}"
        )
    if want.get('isBlack') != got.get('isBlack') or want.get('size') != got.get('size'):
        errors.append(
            f"expected isBlack={want.get('isBlack')} size={want.get('size')}, "
            f"got isBlack={got.get('isBlack')} size={got.get('size')}"
        )
    if 'decode' in want and not vec_close(want['decode'], got.get('decode'), DECODE_TOL):
        errors.append(f"decode expected {want['decode']} actual {got.get('decode')}")
    if 'ambient' in want and not vec_close(want['ambient'], got.get('ambient'), AMBIENT_TOL):
        errors.append(f"ambient expected {want['ambient']} actual {got.get('ambient')}")
    return '; '.join(errors) if errors else None


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('command', choices=['check'])
    parser.add_argument('--label', help='run directory name')
    args = parser.parse_args()
    cli = os.environ.get('UNBOUND') or os.environ.get('UNBOUND_CLI')
    if not cli:
        parser.error('set UNBOUND or UNBOUND_CLI')
    reference = reference_root(PROBE)
    work = cache_artifact_path(run_root(PROBE, args.label or private_label())).resolve()
    if work.exists():
        shutil.rmtree(work)
    out = work / 'out'
    out.mkdir(parents=True)

    for cs in COLOR_SPACES:
        project = work / f'project-{cs}'
        for part in ('Assets', 'Packages', 'ProjectSettings'):
            shutil.copytree(PROBE / part, project / part)
        set_color_space(project, cs)
        for scene in SCENES:
            env = dict(os.environ, AUTO_DEFAULT_REFLECTION_OUT=str(out), AUTO_DEFAULT_REFLECTION_SINGLE_SCENE=scene)
            command = [
                str(Path.home() / '.cache/compat/with-heavy-job'), cli, 'run',
                '-p', str(project), '--scene', f'Assets/Scenes/{scene}.unity',
                '--frames', '20', '--size', '256x144', '--no-watch',
            ]
            with (work / f'engine-{cs}-{scene}.log').open('w') as log:
                rc = subprocess.run(command, env=env, stdout=log, stderr=subprocess.STDOUT, timeout=1800).returncode
            if rc != 0:
                print(f'autodefaultreflection: {cs}/{scene} engine failed (rc={rc}); log {work / f"engine-{cs}-{scene}.log"}')
                return 1

    rec_total = rec_match = 0
    rec_failed = False
    for cs in COLOR_SPACES:
        want_rows = [json.loads(line) for line in (reference / f'{cs}.jsonl').read_text().splitlines()]
        got_path = out / f'{cs}.jsonl'
        got_rows = [json.loads(line) for line in got_path.read_text().splitlines()] if got_path.is_file() else []
        got_by_scene = {r['scene']: r for r in got_rows}
        want_scenes = {r['scene'] for r in want_rows}
        for want in want_rows:
            rec_total += 1
            got = got_by_scene.get(want['scene'])
            if got is None:
                print(f'autodefaultreflection: {cs}/{want["scene"]}: MISSING record')
                rec_failed = True
                continue
            err = compare_record(want, got)
            if err:
                print(f'autodefaultreflection: {cs}/{want["scene"]}: {err}')
                rec_failed = True
            else:
                rec_match += 1
        for got in got_rows:
            if got.get('scene') not in want_scenes:
                print(f'autodefaultreflection: {cs}/{got.get("scene")}: EXTRA record {json.dumps(got)}')
                rec_failed = True
        if len(got_rows) != len(got_by_scene):
            print(f'autodefaultreflection: {cs}: duplicate scene records ({len(got_rows)} rows, {len(got_by_scene)} unique)')
            rec_failed = True

    images = sorted(reference.glob('*.png'))
    failing = 0
    for image in images:
        candidate = out / image.name
        if not candidate.is_file():
            print(f'autodefaultreflection: {image.stem}: MISSING')
            failing += 1
            continue
        result = image_difference(image, candidate)
        if result is None:
            print(f'autodefaultreflection: {image.stem}: size differs')
            failing += 1
            continue
        mean, worst, over = result
        over /= REFERENCE_PIXELS
        bad = mean > MEAN_BOUND or over > OVER_BOUND
        failing += bad
        print(f'autodefaultreflection: {image.stem}: mean {mean:.2f} (bound {MEAN_BOUND}), worst {worst}, '
              f'over 8: {100 * over:.2f}% (bound {100 * OVER_BOUND:.1f}%){" FAIL" if bad else ""}')
    print(f'autodefaultreflection: {rec_match}/{rec_total} records, {len(images) - failing}/{len(images)} images')
    return int(rec_failed or failing > 0)


if __name__ == '__main__':
    sys.exit(main())
