# Arm astc-encoder

The codec library sources are from [Arm astc-encoder 4.3.0](https://github.com/ARM-software/astc-encoder/tree/4.3.0), under Apache-2.0. `LICENSE.txt` contains the license. The command-line tool and image loaders are omitted.

Local changes keep separate encoder contexts independent, safe to use concurrently, and match Unity 6000.0.71f1's LDR invalid-block output:

- `astcenc_compress_symbolic.cpp` uses the current context's search threshold.
- `astcenc_entry.cpp` selects preset tables in a local variable.
- `astcenc_weight_align.cpp` initializes shared angular tables once.
- `astcenc_image.cpp` writes opaque white (`0xFF, 0xFF, 0xFF, 0xFF`) instead of magenta for invalid LDR U8 blocks (`tests/projects/texturecompression` `AndroidASTC` `write.*`).

`../unbound_astc.cpp` provides the C interface used by the texture importer and CPU pixel reads. On x86_64, `../unbound_astc_avx2.cpp` builds an isolated AVX2/SSE4.1/F16C/POPCNT variant selected via runtime CPUID dispatch alongside the baseline SSE2 build (NEON on aarch64), both with fused multiply-add contraction disabled. Encoder settings and matching block counts are recorded in `tests/projects/texturecompression`.
