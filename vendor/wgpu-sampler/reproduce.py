#!/usr/bin/env python3
"""Recreate the pinned sampler dependency sources in a fresh directory."""
import argparse, hashlib, io, subprocess, tarfile, urllib.request
from pathlib import Path

VERSION = '30.0.1'
CHECKSUMS = {'wgpu': '527ccdf43dd5b2e8676eed9984ce00e2bbb0a1b85b70c1969dcb6cd2eb55ab9e', 'wgpu-core': '14c018fce9b6270aa203c2fdd56f3cce996713534bd757e4ea58c8560b121f14', 'wgpu-hal': 'b6b7fb58561a792bc237628ba0792e332de418fefe145f13b5ed8201e6d52f58'}
ROOT = Path(__file__).resolve().parent
# Applied in this order; PATCHES.md lists every change.
PATCHES = ['native-lod-bias.patch', 'gl-device.patch', 'native-mirror-clamp.patch', 'native-depth-state.patch', 'native-external-texture.patch', 'native-gl-mirror-clamp.patch', 'native-vulkan-attachment-usage.patch', 'native-metal-image-load.patch']

def main():
    p = argparse.ArgumentParser(description=__doc__)
    p.add_argument('--output', type=Path, required=True)
    p.add_argument('--archive-dir', type=Path)
    a = p.parse_args()
    destination = a.output.resolve()
    if destination.exists(): p.error('output must be fresh')
    destination.mkdir(parents=True)
    for name, digest in CHECKSUMS.items():
        archive_name = f'{name}-{VERSION}.crate'
        if a.archive_dir:
            data = (a.archive_dir/archive_name).read_bytes()
        else:
            url = f'https://static.crates.io/crates/{name}/{archive_name}'
            with urllib.request.urlopen(url) as response: data = response.read()
        if hashlib.sha256(data).hexdigest() != digest:
            raise SystemExit(f'archive checksum mismatch: {name}')
        with tarfile.open(fileobj=io.BytesIO(data), mode='r:gz') as archive:
            for member in archive.getmembers():
                parts = Path(member.name).parts
                if not parts or parts[0] != f'{name}-{VERSION}' or '..' in parts:
                    raise SystemExit(f'unsafe archive member: {member.name}')
                if not member.isfile():
                    if member.isdir(): continue
                    raise SystemExit(f'unsupported archive member: {member.name}')
                relative = Path(*parts[1:])
                if relative.name in {'.cargo-checksum.json', '.cargo_vcs_info.json', '.cargo-ok'}: continue
                target = destination/name/relative
                target.parent.mkdir(parents=True, exist_ok=True)
                target.write_bytes(archive.extractfile(member).read())
                target.chmod(member.mode & 0o777)
    for patch in PATCHES:
        subprocess.run(['patch','--batch','--forward','-p1','-i',str(ROOT/patch)], cwd=destination, check=True)
    print(destination)

# Publication commands are applied after the backend allocation patches.
PATCHES.append('native-vulkan-depth-pass.patch')
PATCHES.append('gl-present-wait.patch')
# Binding after pipeline layouts that leave a group out.
PATCHES.append('native-layout-gap-rebind.patch')
# Scoped EGL context pinning for multi-call OpenGL render bursts.
PATCHES.append('gl-context-pin.patch')
# Native 16-bit packed normalized Metal render targets (B5G6R5, A1BGR5, ABGR4).
PATCHES.append('native-metal-packed-formats.patch')
# Native sampled texture view channel swizzle (AlphaFromRed for 1-byte R8Unorm Alpha8 storage).
PATCHES.append('native-texture-swizzle.patch')
# Native Metal anisotropic nearest-mip filtering without sampler LOD bias.
PATCHES.append('native-metal-anisotropic-nearest-mip.patch')
# Native SPIR-V geometry/tessellation pipelines and desktop OpenGL conservative rasterization.
PATCHES.append('native-geom-tess-conservative.patch')
# Persistent sharded Metal MTLBinaryArchive PSO cache and in-memory MTLLibrary deduplication.
PATCHES.append('native-metal-pso-binary-archive.patch')
# Pre-pass skip, Metal command-buffer/compute-encoder coalescing, per-slot bind-group dirty masks, and lock-free memory-init fast paths.
PATCHES.append('native-metal-prepass-cb-coalesce.patch')
# Metal unpresented-drawable pacing (`MTLDrawable::addPresentedHandler`), Immediate timeout safety, and per-thread signal event isolation.
PATCHES.append('native-metal-present-pacing.patch')
# Metal HAL binding/pipeline state caches, `set*BufferOffset_atIndex`, concurrent compute encoders with per-resource memory barriers, and wgpu-core same-group dynamic-offset fast path.
PATCHES.append('native-metal-perf.patch')
# Vulkan single-CB pre-scan coalescing for render and compute passes, zero-copy dynamic-offset bind-group slice, lazy vertex limits/dirty-mask flush, and draw readiness caching.
PATCHES.append('native-vulkan-cb-coalesce.patch')
# Persistent DeviceShared Vulkan framebuffer cache (evicted in destroy_texture_view), O(touched) ResourceMetadata & trailing_zeros bitvec iteration, power-of-two dynamic offset alignment mask, and indexed-draw VertexLimits / ready_mask fast paths.
PATCHES.append('native-vulkan-fb-and-validation-opt.patch')

PATCHES.append('gl-float-targets.patch')
# Disk-persisted Metal MTLLibrary (.mlib) cache under the per-device binary archive directory.
PATCHES.append('native-metal-lib-disk-cache.patch')
# Make offline Metal CLI .mlib disk cache opt-in and cap Metal binary archive dirty-flush age during bursts.
PATCHES.append('native-metal-pso-flush-and-lib-optin.patch')
# Probe OpenGL ES TEXTURE_2D_MULTISAMPLE FBO completeness before advertising MSAA sample counts.
PATCHES.append('gles-msaa-texture-fbo-probe.patch')

if __name__ == '__main__': main()
