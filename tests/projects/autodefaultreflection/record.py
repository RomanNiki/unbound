#!/usr/bin/env python3
"""Editor + StandaloneLinux64 BuildPlayer recorder for autodefaultreflection.

    record.py record  --release 6000.0.71f1   # two independent Gamma + Linear BuildPlayer captures
    record.py publish --release 6000.0.71f1   # write Reference/unity-<release>/ when both agree
"""
import argparse
import os
from pathlib import Path
import shutil
import subprocess
import sys

PROBE = Path(__file__).resolve().parent
sys.path.insert(0, str(PROBE.parents[1]))
from probe_paths import cache_artifact_path, reference_root, run_root  # noqa: E402
from editor_runner import EditorJob, LAUNCHER, differences, result_problem, run  # noqa: E402

COLOR_SPACES = ('Gamma', 'Linear')
SCENES = (
    'LegacyAutoV12',
    'LegacyAutoV12Mismatch',
    'LegacyAutoV11NoAsset',
    'BakeOnSceneLoad',
    'ManualNoData',
    'CustomOverride',
    'ExplicitData',
)


def copy_project(destination, release, color_space):
    if destination.exists():
        raise SystemExit(f'refusing to overwrite project: {destination}')
    for part in ('Assets', 'Packages', 'ProjectSettings'):
        shutil.copytree(PROBE / part, destination / part)
    (destination / 'ProjectSettings/ProjectVersion.txt').write_text(f'm_EditorVersion: {release}\n')
    ps = destination / 'ProjectSettings/ProjectSettings.asset'
    val = '0' if color_space == 'Gamma' else '1'
    text = ps.read_text()
    assert 'm_ActiveColorSpace:' in text
    lines = [
        f'  m_ActiveColorSpace: {val}\n' if line.strip().startswith('m_ActiveColorSpace:') else line
        for line in text.splitlines(keepends=True)
    ]
    ps.write_text(''.join(lines))
    return destination


def outputs(directory):
    return sorted(
        p.name for p in Path(directory).iterdir()
        if p.suffix in ('.jsonl', '.png')
    )


def complete(directory):
    for cs in COLOR_SPACES:
        jsonl = directory / f'{cs}.jsonl'
        if not jsonl.is_file():
            return f'missing {cs}.jsonl'
        lines = jsonl.read_text().splitlines()
        if len(lines) != len(SCENES) + 1:
            return f'{cs}.jsonl has {len(lines)} lines, expected {len(SCENES) + 1}'
        for scene in SCENES:
            if not (directory / f'{cs}_{scene}.png').is_file():
                return f'missing {cs}_{scene}.png'
    return None


def run_player(player_bin, out_dir, log_path):
    env = dict(os.environ, AUTO_DEFAULT_REFLECTION_OUT=str(out_dir))
    cmd = [
        str(LAUNCHER), '--kind', 'engine-gpu',
        'timeout', '300',
        sys.executable, str(PROBE.parents[1] / 'private_display.py'), '--gpu', '--',
        str(player_bin),
        '-batchmode',
        '-logFile', str(log_path),
    ]
    return subprocess.run(cmd, env=env, timeout=360).returncode


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument('command', choices=['record', 'publish'])
    parser.add_argument('--release', required=True)
    parser.add_argument('--label', default='record')
    args = parser.parse_args()
    os.environ['UNBOUND_PROBE_UNITY_VERSION'] = args.release
    work = cache_artifact_path(run_root(PROBE, args.label)).resolve()
    work.mkdir(parents=True, exist_ok=True)
    repeats = [work / 'repeat1', work / 'repeat2']

    if args.command == 'record':
        for rep in repeats:
            out = rep / 'out'
            out.mkdir(parents=True, exist_ok=True)
            for cs in COLOR_SPACES:
                stage = rep / cs
                project = copy_project(stage / 'project', args.release, cs)
                player = stage / 'player/probe.x86_64'
                result = run(EditorJob(
                    project, stage / 'editor.log', stage / 'editor-meta',
                    batch=True,
                    args=['-executeMethod', 'BuildProbePlayer.Build'],
                    env={
                        'AUTO_DEFAULT_REFLECTION_COLOR_SPACE': cs,
                        'AUTO_DEFAULT_REFLECTION_BUILD_OUT': str(player),
                    },
                    timeout=900,
                    label=f'autodefaultreflection-{rep.name}-{cs}',
                ))
                reason = result_problem(stage / 'editor-meta', gpu=True)
                if reason or result.get('exit_code') != 0 or not player.is_file():
                    print(f'{rep.name}/{cs} build failed: {reason or result}', file=sys.stderr)
                    return 1
                rc = run_player(player, out, stage / 'player.log')
                if rc != 0:
                    print(f'{rep.name}/{cs} player exited {rc}; log {stage / "player.log"}', file=sys.stderr)
                    return 1
            reason = complete(out)
            if reason:
                print(f'{rep.name} incomplete: {reason}', file=sys.stderr)
                return 1
        return 0

    for rep in repeats:
        for cs in COLOR_SPACES:
            reason = result_problem(rep / cs / 'editor-meta', gpu=True)
            if reason:
                sys.exit(f'{rep.name}/{cs}: {reason}; not publishing')
        reason = complete(rep / 'out')
        if reason:
            sys.exit(f'{rep.name}: {reason}; not publishing')
    problems = differences([rep / 'out' for rep in repeats], outputs)
    if problems:
        sys.exit('the captures differ (' + '; '.join(problems) + '); not publishing')
    target = reference_root(PROBE)
    if target.exists():
        sys.exit(f'{target} exists; not publishing over a reference')
    target.mkdir(parents=True)
    names = outputs(repeats[0] / 'out')
    for name in names:
        shutil.copyfile(repeats[0] / 'out' / name, target / name)
    print(f'published {len(names)} files to {target}')
    return 0


if __name__ == '__main__':
    sys.exit(main())
