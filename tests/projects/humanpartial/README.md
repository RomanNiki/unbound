# Partial-take Humanoid FBX clips probe

Unity 6000.0.71f1 reference probe for Humanoid FBX animation clips whose `firstFrame`/`lastFrame`
range covers a subset of (or extends past) their take, verifying clip metadata, sampled muscle
poses, root body motion, and extra non-humanoid transform curves.

## Controls

- `PartialOff` (compression Off): whole take (`0..20`) vs interior slice (`5..15`, with an
  animation event), fractional bounds (`4.5..14.5`), range extending past take end (`10..30`),
  body-masked partial clip (`MaskedMid`, arms off), and looping/cycle-offset partial clip
  (`LoopMid`).
- `PartialReduced` (KeyframeReduction, Position Error 0.5): `Whole`, `Mid`, `Frac`.
- `PartialOptimal` (Optimal, Position Error 5): `Whole`, `Mid`.
- `PartialLate` (take starting at frame 1..31): `Whole` (`1..31`) vs `Mid` (`6..20`).
- `PartialTwist` (animated non-humanoid twist bone with `maskType: 0`): `Whole` vs `Mid`.

## Running

```bash
python3 tests/projects/humanpartial/run.py record --label r1
python3 tests/projects/humanpartial/run.py record --label r2
python3 tests/projects/humanpartial/run.py publish r1 r2
python3 tests/projects/humanpartial/run.py gate
```
