#!/usr/bin/env python3
"""Records and gates partial-take Humanoid FBX animation clip parity against
Unity 6000.0.71f1.

    run.py record --label L     one Editor capture (run cache)
    run.py publish A B          two identical captures -> Reference/unity-<release>/
    run.py gate [--label L]     Unbound compared with Reference/
"""
from pathlib import Path
import sys

PROBE = Path(__file__).resolve().parent
sys.path.insert(0, str(PROBE.parents[1]))
import value_probe  # noqa: E402

BASE = (
    PROBE.parent / 'uitk',
    ('Assets/Editor', 'Assets/Editor.meta', 'Assets/Scenes', 'Assets/Scenes.meta',
     'Assets/Scripts.meta', 'Assets/Scripts/UitkProbe.cs.meta',
     'ProjectSettings'),
)

if __name__ == '__main__':
    raise SystemExit(value_probe.main(
        PROBE,
        'ProbeRunner.Record',
        'HUMAN_PARTIAL_OUT',
        tolerance=5e-4,
        engine_args=['--frames', '60', '--size', '128x128'],
        batch=True,
        base=BASE,
    ))
