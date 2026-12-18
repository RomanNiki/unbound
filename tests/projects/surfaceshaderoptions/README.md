# Surface shader options

Unity 6000.0.71f1 reference probe for `#pragma surface` options (`nofog`, `fullforwardshadows`,
`nodirlightmap`, `nolightmap`, `nodynlightmap`, `alpha:fade`, `alpha:blend`, `noforwardadd`,
`alphatest:<var>`, `vertex:<fn>`, `keepalpha`, `addshadow`, `novertexlights`, `halfasview`,
`interpolateview`, `exclude_path:deferred`, `exclude_path:prepass`, `noshadow`, `nometa`,
`nolppv`, `noambient`, `noinstancing`, `noshadowmask`) and `multi_compile_fwdbase` (`nodirlightmap`, `nolightmap`, `noshadowmask`),
`multi_compile_fwdbase_fullshadows`, and `multi_compile_prepassfinal` (`nodirlightmap`, `noshadowmask`).

## Controls

- `Probe/SurfPlain` (no options) vs `Probe/SurfNoFog`, `Probe/SurfFullFwdShadows`,
  `Probe/SurfNoDirLightmap`, `Probe/SurfAlphaFade`, `Probe/SurfAlphaFadeFullShadows`,
  `Probe/SurfCombined`, `Probe/SurfStandardAlphaFade`, `Probe/SurfNoFwdAdd`,
  `Probe/SurfAlphaTest`, `Probe/SurfVertexMod`, `Probe/SurfKeepAlpha`, `Probe/SurfNoLightmap`,
  `Probe/SurfNoDynLightmap`, `Probe/SurfAlphaBlend`, `Probe/SurfAddShadow`,
  `Probe/SurfNoVertexLights`, `Probe/SurfHalfAsView`, `Probe/SurfInterpolateView`,
  `Probe/SurfExcludeDeferred`, `Probe/SurfNoShadow`, `Probe/SurfNoShadowNoLightmap`,
  `Probe/SurfNoShadowFullShadows`, `Probe/SurfNoMeta`, `Probe/SurfExcludeDeferredNoShadow`,
  `Probe/SurfExcludePrepass`, `Probe/SurfNoLppv`, `Probe/SurfNoAmbient`, `Probe/SurfNoInstancing`,
  `Probe/SurfNoShadowMask`, `Probe/SurfNoShadowMaskFullShadows`, `Probe/SurfNoShadowMaskExcludeDeferred`,
  `Probe/SurfCustomModel` (custom lighting model without `Lighting<Model>_Deferred`).
- Direct `#pragma multi_compile_fwdbase nodirlightmap`, `#pragma multi_compile_fwdbase_fullshadows`,
  `#pragma multi_compile_fwdbase nolightmap`, `#pragma multi_compile_fwdbase noshadowmask`,
  `#pragma multi_compile_prepassfinal nodirlightmap`, and `#pragma multi_compile_prepassfinal noshadowmask`.
- Rendered GPU controls comparing `SurfPlain` vs `SurfNoFog` under linear fog, `SurfPlain` vs
  `SurfAlphaFade` / `SurfStandardAlphaFade` / `SurfAlphaBlend` at 50% alpha over a blue background,
  `SurfCombined` under fog with alpha blending, `SurfAlphaTest` below/above `_Cutoff`,
  `SurfVertexMod` custom vertex-to-surface tint, `SurfPlain` vs `SurfKeepAlpha` output alpha
  channel (numeric channel tolerance `0.02`), and unshadowed compile/render sanity checks for
  `SurfNoDirLightmap`, `SurfFullFwdShadows`, `SurfNoLightmap`, and `SurfNoShadowMask` (other metadata-only controls
  verify pass lists and keyword spaces).

## Running

```bash
python3 tests/projects/surfaceshaderoptions/run.py record --label r1
python3 tests/projects/surfaceshaderoptions/run.py record --label r2
python3 tests/projects/surfaceshaderoptions/run.py publish r1 r2
python3 tests/projects/surfaceshaderoptions/run.py gate
```
