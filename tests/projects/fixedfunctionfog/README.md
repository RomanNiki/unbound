# Fixed-function Fog Mode probe

Unity 6000.0.71f1 reference probe for ShaderLab `Fog { Mode ... }` (and `Color`, `Density`,
`Range`) on fixed-function passes, covering both `Shader.keywordSpace` declarations and rendered
GPU output.

## Controls

- Keyword space & rendering for `Probe/FFDefault` (no `Fog` block), `Probe/FFGlobal`
  (`Fog { Mode Global }`), `Probe/FFOff` (`Fog { Mode Off }`), `Probe/FFLinear`, `Probe/FFExp`,
  `Probe/FFExp2`, `Probe/FFCategoryOff` (inherited `Category { Fog { Mode Off } }`),
  `Probe/FFCategoryOffOverrideGlobal` (pass `Fog { Mode Global }` overriding `Category`),
  `Probe/FFColorOnly`, `Probe/FFLinearColor`, `Probe/FFExpDensity`, and `Probe/FFLinearRange`.
- GPU render controls under both `RenderSettings.fog = true` (linear green fog over a white quad
  at `z = 5` with `start = 2`, `end = 10`) and `RenderSettings.fog = false`.

## Running

```bash
python3 tests/projects/fixedfunctionfog/run.py record --label r1
python3 tests/projects/fixedfunctionfog/run.py record --label r2
python3 tests/projects/fixedfunctionfog/run.py publish r1 r2
python3 tests/projects/fixedfunctionfog/run.py gate
```
