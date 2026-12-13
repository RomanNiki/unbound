// Isolated AVX2/SSE4.1/F16C/POPCNT build of Arm astc-encoder 4.3.0 for runtime CPUID dispatch
// on x86_64 hosts. All standard headers are included at global scope first so the codec sources
// can live inside a private namespace without colliding with the baseline SSE2 build.
#include <algorithm>
#include <array>
#include <atomic>
#include <cassert>
#include <cmath>
#include <condition_variable>
#include <cstdarg>
#include <cstddef>
#include <cstdint>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <functional>
#include <immintrin.h>
#include <limits>
#include <mutex>
#include <new>
#include <string>
#include <utility>
#include <assert.h>
#include <stdio.h>
#if !defined(__clang__) && defined(_MSC_VER)
    #ifndef WIN32_LEAN_AND_MEAN
        #define WIN32_LEAN_AND_MEAN
    #endif
    #ifndef NOMINMAX
        #define NOMINMAX
    #endif
    #include <windows.h>
    #include <intrin.h>
    #undef min
    #undef max
#else
    #include <cpuid.h>
#endif

namespace unbound_astc_avx2_impl {

using std::abs;

#include "astcenc/astcenc_averages_and_directions.cpp"
#include "astcenc/astcenc_block_sizes.cpp"
#include "astcenc/astcenc_color_quantize.cpp"
#include "astcenc/astcenc_color_unquantize.cpp"
#include "astcenc/astcenc_compress_symbolic.cpp"
#include "astcenc/astcenc_compute_variance.cpp"
#include "astcenc/astcenc_decompress_symbolic.cpp"
#include "astcenc/astcenc_diagnostic_trace.cpp"
#include "astcenc/astcenc_entry.cpp"
#include "astcenc/astcenc_find_best_partitioning.cpp"
#include "astcenc/astcenc_ideal_endpoints_and_weights.cpp"
#include "astcenc/astcenc_image.cpp"
#define write_bits astcenc_intseq_write_bits
#define read_bits astcenc_intseq_read_bits
#include "astcenc/astcenc_integer_sequence.cpp"
#undef read_bits
#undef write_bits
#include "astcenc/astcenc_mathlib.cpp"
#include "astcenc/astcenc_mathlib_softfloat.cpp"
#include "astcenc/astcenc_partition_tables.cpp"
#include "astcenc/astcenc_percentile_tables.cpp"
#include "astcenc/astcenc_pick_best_endpoint_format.cpp"
#include "astcenc/astcenc_platform_isa_detection.cpp"
#include "astcenc/astcenc_quantization.cpp"
#include "astcenc/astcenc_symbolic_physical.cpp"
#include "astcenc/astcenc_weight_align.cpp"
#include "astcenc/astcenc_weight_quant_xfer_tables.cpp"

} // namespace unbound_astc_avx2_impl

extern "C" {
void* unbound_astc_avx2_context(unsigned side, bool hdr, float quality, bool decode,
                                unsigned thread_count) {
    using namespace unbound_astc_avx2_impl;
    static std::mutex creation_mutex;
    std::lock_guard<std::mutex> guard(creation_mutex);
    astcenc_config config {};
    const auto profile = hdr ? ASTCENC_PRF_HDR : ASTCENC_PRF_LDR;
    const unsigned flags = decode ? ASTCENC_FLG_DECOMPRESS_ONLY : ASTCENC_FLG_SELF_DECOMPRESS_ONLY;
    if (astcenc_config_init(profile, side, side, 1, quality, flags, &config) != ASTCENC_SUCCESS)
        return nullptr;
    astcenc_context* context = nullptr;
    const unsigned threads = thread_count ? thread_count : 1;
    if (astcenc_context_alloc(&config, threads, &context) != ASTCENC_SUCCESS)
        return nullptr;
    return context;
}
void unbound_astc_avx2_free(void* context) {
    unbound_astc_avx2_impl::astcenc_context_free(
        static_cast<unbound_astc_avx2_impl::astcenc_context*>(context));
}
int unbound_astc_avx2_encode_slice(void* context, void* pixels, bool hdr, unsigned width,
                                   unsigned height, unsigned channel, bool opaque, uint8_t* output,
                                   size_t size, unsigned thread_index) {
    using namespace unbound_astc_avx2_impl;
    astcenc_image image { width, height, 1, hdr ? ASTCENC_TYPE_F16 : ASTCENC_TYPE_U8, &pixels };
    astcenc_swizzle swizzle { ASTCENC_SWZ_R, ASTCENC_SWZ_G, ASTCENC_SWZ_B, opaque ? ASTCENC_SWZ_1 : ASTCENC_SWZ_A };
    if (channel == 1)
        swizzle = { ASTCENC_SWZ_R, ASTCENC_SWZ_R, ASTCENC_SWZ_R, ASTCENC_SWZ_1 };
    else if (channel == 2)
        swizzle = { ASTCENC_SWZ_0, ASTCENC_SWZ_0, ASTCENC_SWZ_0, ASTCENC_SWZ_A };
    auto* ctx = static_cast<astcenc_context*>(context);
    return astcenc_compress_image(ctx, &image, &swizzle, output, size, thread_index);
}
void unbound_astc_avx2_compress_reset(void* context) {
    unbound_astc_avx2_impl::astcenc_compress_reset(
        static_cast<unbound_astc_avx2_impl::astcenc_context*>(context));
}
int unbound_astc_avx2_encode(void* context, void* pixels, bool hdr, unsigned width, unsigned height,
                             unsigned channel, bool opaque, uint8_t* output, size_t size) {
    const auto status = unbound_astc_avx2_encode_slice(
        context, pixels, hdr, width, height, channel, opaque, output, size, 0);
    unbound_astc_avx2_compress_reset(context);
    return status;
}
int unbound_astc_avx2_decode_slice(void* context, const uint8_t* blocks, size_t size,
                                   unsigned width, unsigned height, bool floats, void* output,
                                   unsigned thread_index) {
    using namespace unbound_astc_avx2_impl;
    astcenc_image image { width, height, 1, floats ? ASTCENC_TYPE_F32 : ASTCENC_TYPE_U8, &output };
    const astcenc_swizzle swizzle { ASTCENC_SWZ_R, ASTCENC_SWZ_G, ASTCENC_SWZ_B, ASTCENC_SWZ_A };
    auto* ctx = static_cast<astcenc_context*>(context);
    return astcenc_decompress_image(ctx, blocks, size, &image, &swizzle, thread_index);
}
void unbound_astc_avx2_decompress_reset(void* context) {
    unbound_astc_avx2_impl::astcenc_decompress_reset(
        static_cast<unbound_astc_avx2_impl::astcenc_context*>(context));
}
int unbound_astc_avx2_decode(void* context, const uint8_t* blocks, size_t size,
                             unsigned width, unsigned height, bool floats, void* output) {
    const auto status = unbound_astc_avx2_decode_slice(
        context, blocks, size, width, height, floats, output, 0);
    unbound_astc_avx2_decompress_reset(context);
    return status;
}
}
