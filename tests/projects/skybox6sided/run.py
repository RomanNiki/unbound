#!/usr/bin/env python3
"""Skybox/6 Sided face placement, UV orientation, _Rotation, depth, ambient SH, cubemap, and SRP parity."""
from pathlib import Path
import sys

sys.path.insert(0, str(Path(__file__).resolve().parents[2]))
import value_probe  # noqa: E402

if __name__ == '__main__':
    sys.exit(value_probe.main(Path(__file__).resolve().parent, 'ProbeRunner.Record', 'SKYBOX_6_SIDED_OUT',
                              tolerance=1e-3, engine_args=['--frames', '10', '--size', '160x90']))
