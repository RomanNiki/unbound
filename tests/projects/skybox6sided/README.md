# skybox6sided

Verifies `Skybox/6 Sided` rendering against the Unity 6000.0.71f1 Editor across:
- All 6 cube faces (`+Z` Front, `-Z` Back, `+X` Left, `-X` Right, `+Y` Up, `-Y` Down) with face-unique R and exact `(u, v)` in `(G, B)` sampled at center and all 4 quadrants.
- `_Rotation` at `0`, `45` (edge seam and rotation direction), and `90` (face wrap).
- `_Tint` and `_Exposure` scaling.
- Far-plane depth ordering with an opaque quad at `0.85 * farClipPlane`.
- Orthographic camera rendering.
- `DynamicGI.UpdateEnvironment()` ambient spherical harmonics and `Camera.RenderToCubemap` capture.
- SRP `ScriptableRenderContext.DrawSkybox` and `CreateSkyboxRendererList` paths.

Tolerance: `1e-3` (all 116 measured values match within `1e-4`; `1e-3` leaves headroom for GPU/driver rounding while catching any single 8-bit channel error).
