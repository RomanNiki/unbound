# Baked LightingDataAsset & LightProbes parity probe

Built-in render pipeline, linear color space, Unity `6000.0.71f1`.

Verifies binary `LightingDataAsset` (class `1120`) and embedded `LightProbes` (class `258`)
decoding and runtime binding across three scenes:

1. **`Baked.unity`** — warm procedural skybox (`AmbientMode.Skybox`), baked directional sun,
   left warm orange point light and right cool cyan point light, direct static `Ground`, plain
   `PrefabInstance` static cube (`PrefabCubePlain`), stripped `PrefabInstance` static cube
   referenced by `RendererHolder` (`PrefabCubeStripped`), 18-probe `LightProbeGroup`, dynamic
   probe-lit `Dynamic Sphere` moved across three positions spanning distinct tetrahedra (`left`,
   `center`, `right`), and a baked `ReflectionProbe` with `Mirror Sphere`.
2. **`UnbakedControl.unity`** — identical scene with `m_LightingDataAsset: {fileID: 0}` (control
   proving `LightingDataAsset` changes `RenderSettings.ambientProbe`, `LightmapSettings.lightmaps`,
   `LightmapSettings.lightProbes`, renderer `lightmapIndex`/`lightmapScaleOffset`,
   `Light.bakingOutput`, `ReflectionProbe.bakedTexture`, and rendered pixels).
3. **`InlineOverrideControl.unity`** — baked scene with sentinel inline `m_LightmapIndex` /
   `m_LightmapTilingOffset` on `Ground` (control proving `LightingDataAsset` takes precedence over
   inline scene fields).

## Usage

```bash
python3 tests/projects/bakedlightingdata/run.py create
python3 tests/projects/bakedlightingdata/run.py native --label rep1
python3 tests/projects/bakedlightingdata/run.py native --label rep2
python3 tests/projects/bakedlightingdata/run.py publish rep1 rep2
python3 tests/projects/bakedlightingdata/run.py check
```

The canonical reference under `Reference/unity-6000.0.71f1/` was published from two byte-identical
independent Unity `6000.0.71f1` Editor captures (`Metal: Apple M2 Pro`).
