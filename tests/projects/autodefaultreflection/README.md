# Automatic default skybox reflection probe

Unity 6000.0.71f1 (`BuildPlayer` StandaloneLinux64), built-in render pipeline, both Gamma and
Linear colour spaces. Measures automatic default skybox reflection cubemap and ambient probe
generation for standalone scenes without a `LightingDataAsset`, plus negative and override
controls.

## Scenes

All scenes use `WarmSky.mat` (`Skybox/Procedural`) and a directional sun light restricted to
layer 0 while the test `Standard` spheres (metallic smoothness 0.95 / 0.5 / 0.0 and dielectric
smoothness 0.95) render on layer 8 so direct light is excluded and the spheres show environment
lighting alone:

- `LegacyAutoV12`: `LightmapSettings` `serializedVersion: 12`, `m_GIWorkflowMode: 0`,
  `m_LightingDataAsset: {fileID: 0}`, `m_LightingSettings: AutoLegacy.lighting`
  (`m_GIWorkflowMode: 0`), `AmbientMode.Trilight`, `DefaultReflectionMode.Skybox` (size 64).
- `LegacyAutoV12Mismatch`: same as `LegacyAutoV12`, with `LightmapSettings.m_GIWorkflowMode: 1`
  and `LightingSettings.m_GIWorkflowMode: 0` (v12 migration follows `LightingSettings`).
- `LegacyAutoV11NoAsset`: `LightmapSettings` `serializedVersion: 11`, `m_GIWorkflowMode: 0`,
  no `LightingSettings` asset (v11 migrates `m_GIWorkflowMode` directly).
- `BakeOnSceneLoad`: `LightmapSettings` `serializedVersion: 13`, `m_BakeOnSceneLoad: 1`,
  `AmbientMode.Skybox`, `DefaultReflectionMode.Skybox` (size 64).
- `ManualNoData`: `serializedVersion: 13`, `m_BakeOnSceneLoad: 0`, `Manual.lighting`
  (`m_GIWorkflowMode: 1`) — control that must not auto-bake (`UnityBlackCube`).
- `CustomOverride`: `m_BakeOnSceneLoad: 1`, `DefaultReflectionMode.Custom` with null custom
  cubemap — control returning `UnityBlackCube`.
- `ExplicitData`: `m_BakeOnSceneLoad: 0` with built-in `LightingDataAsset` (`20201`) — control
  where the explicit lighting data (`Default-Skybox-Cubemap`, size 128) provides the reflection
  instead of `WarmSky` (size 64), plus a runtime control switching `defaultReflectionMode` to
  `Custom` with null cubemap (`ExplicitDataCustomNull`).

## Commands

    python3 tests/projects/autodefaultreflection/record.py record --release 6000.0.71f1
    python3 tests/projects/autodefaultreflection/record.py publish --release 6000.0.71f1
    UNBOUND=/path/to/unbound python3 tests/projects/autodefaultreflection/run.py check
