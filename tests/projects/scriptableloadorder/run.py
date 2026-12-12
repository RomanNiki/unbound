#!/usr/bin/env python3
"""Record and verify ScriptableObject OnValidate/Awake/OnEnable load and reload order."""
from pathlib import Path
import sys

PROBE = Path(__file__).resolve().parent
sys.path.insert(0, str(PROBE.parents[1]))
sys.dont_write_bytecode = True
import value_probe  # noqa: E402

BASE = (PROBE.parent / 'video', ('Assets/Editor', 'Assets/Scenes', 'Packages', 'ProjectSettings'))

if __name__ == '__main__':
    raise SystemExit(value_probe.main(
        PROBE,
        'ProbeRunner.Record',
        'SCRIPTABLE_LOAD_ORDER_OUT',
        tolerance=0,
        engine_args=['--frames', '10', '--size', '64x64'],
        batch=True,
        record_timeout=240,
        base=BASE,
    ))
