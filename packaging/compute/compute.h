#pragma once
#include <cstdint>
#include <cstring>
#include <stdexcept>
#include <string>
#include <array>
#include <algorithm>
#include <limits>

// Resource pressure is recoverable: only this operation should use the CPU.
struct resource_unavailable : std::runtime_error {
    using std::runtime_error::runtime_error;
};
using BufferPlan = std::array<size_t, 11>; // device buffers, including optional readback

inline size_t plan_bytes(const BufferPlan& plan, size_t max_buffer, size_t budget) {
    // Kernels address float elements with signed 32-bit indices on both APIs.
    max_buffer = std::min(max_buffer, size_t(std::numeric_limits<int32_t>::max()) * sizeof(float));
    size_t total = 0;
    for (size_t bytes : plan) {
        if (bytes > max_buffer || bytes > budget - total)
            throw resource_unavailable("GPU working set exceeds device memory budget");
        total += bytes;
    }
    return total;
}

inline BufferPlan resize_plan(int sw, int sh, int dw, int dh, int xc, int yc, bool readback) {
    return {size_t(sw)*sh*12, size_t(dw)*sh*12, size_t(dw)*dh*12,
        size_t(xc)*4, size_t(dw)*12, size_t(yc)*4, size_t(dh)*12, 0,
        readback ? size_t(dw)*dh*12 : 0};
}

inline BufferPlan sharpen_plan(int w, int h, int count, bool readback) {
    return {size_t(w)*h*12, size_t(w)*h*4, size_t(w)*h*12,
        size_t(count)*4, 4, 0, 0, 0, readback ? size_t(w)*h*12 : 0};
}

inline BufferPlan delivery_plan(int sw, int sh, int dw, int dh, int xc, int yc, int count, bool readback) {
    auto plan = resize_plan(sw,sh,dw,dh,xc,yc,readback);
    plan[0] = std::max(plan[0],size_t(dw)*dh*12); // reuse uploaded source for final output
    plan[4] = std::max(plan[4],size_t(dw)*dh*4);  // metadata then blur intermediate
    plan[7] = size_t(count)*4;
    return plan;
}

#ifdef _WIN32
#define OR_GPU extern "C" __declspec(dllexport)
#else
#define OR_GPU extern "C" __attribute__((visibility("default")))
#endif

struct Params {
    int sw, sh, dw, dh;
    int vertical, radius;
    float amount, threshold;
    float limit;
    int reserved[3]{};
};
static_assert(sizeof(Params) == 48);

struct PreviewGrade {
    int flags;
    float luma_r, luma_g, luma_b, saturation;
};
static_assert(sizeof(PreviewGrade) == 20);

struct PreviewGrid {
    int width, height, origin, step_x, step_y;
};
static_assert(sizeof(PreviewGrid) == 20);

inline void set_error(char* error, int size, const char* message) {
    if (error && size > 0) {
        std::strncpy(error, message, size_t(size - 1));
        error[size - 1] = 0;
    }
}

// One shader source is compiled by both D3DCompile and Metal. The host computes
// resampling taps in double precision, shared with the CPU implementation.
inline constexpr char kernels[] = R"SHADER(
#ifdef __METAL_VERSION__
#include <metal_stdlib>
using namespace metal;
#pragma clang fp contract(off)
#define PRECISE
struct Params {
    int sw, sh, dw, dh;
    int vertical, radius;
    float amount, threshold;
    float limit;
    int reserved[3];
};
#define KERNEL(name) kernel void name( \
    const device float* input [[buffer(0)]], \
    const device float* auxiliary [[buffer(1)]], \
    const device float* weights [[buffer(2)]], \
    const device int* metadata [[buffer(3)]], \
    device float* output [[buffer(4)]], \
    constant Params& p [[buffer(5)]], uint2 tid [[thread_position_in_grid]])
#else
struct Params {
    int sw, sh, dw, dh;
    int vertical, radius;
    float amount, threshold;
    float limit;
    int3 reserved;
};
#define PRECISE precise
cbuffer Constants : register(b0) { Params p; }
StructuredBuffer<float> input : register(t0);
StructuredBuffer<float> auxiliary : register(t1);
StructuredBuffer<float> weights : register(t2);
StructuredBuffer<int> metadata : register(t3);
RWStructuredBuffer<float> output : register(u0);
#define KERNEL(name) [numthreads(16,16,1)] void name(uint3 tid : SV_DispatchThreadID)
#endif

#define LUMA(i) (0.2126f * input[(i)*3] + 0.7152f * input[(i)*3+1] + 0.0722f * input[(i)*3+2])
float clamp_float(float v, float lo, float hi) { return isnan(v) ? v : clamp(v, lo, hi); }

#ifdef __METAL_VERSION__
int srgb_index(float v) {
    return isnan(v) ? 0 : int(clamp(v, 0.0f, 1.0f) * 65535.0f + 0.5f);
}
#endif

KERNEL(resize_axis) {
    int x = int(tid.x), y = int(tid.y);
    if (x >= p.dw || y >= p.dh) return;
    int axis = p.vertical != 0 ? y : x;
    int start = metadata[axis*3], offset = metadata[axis*3+1], count = metadata[axis*3+2];
    float r = 0.0f, g = 0.0f, b = 0.0f;
    for (int t = 0; t < count; ++t) {
        float w = weights[offset+t];
        if (w == 0.0f) continue;
        int i = (p.vertical != 0 ? (start+t)*p.sw+x : y*p.sw+start+t)*3;
        r += input[i]*w; g += input[i+1]*w; b += input[i+2]*w;
    }
    int d = (y*p.dw+x)*3;
#ifdef __METAL_VERSION__
    if (p.reserved[0] != 0) {
        r = auxiliary[65536+srgb_index(r)];
        g = auxiliary[65536+srgb_index(g)];
        b = auxiliary[65536+srgb_index(b)];
    }
#endif
    output[d] = r; output[d+1] = g; output[d+2] = b;
}

#ifdef __METAL_VERSION__
struct PreviewGrade {
    int flags;
    float luma_r, luma_g, luma_b, saturation;
};

struct PreviewGrid {
    int width, height, origin, step_x, step_y;
};

float preview_luma(float3 rgb, constant PreviewGrade& grade) {
    return rgb.r * grade.luma_r + rgb.g * grade.luma_g + rgb.b * grade.luma_b;
}

float preview_gamut_limit(float channel, float neutral) {
    float difference = channel - neutral;
    if (difference > 1e-9f) return precise::divide(1.0f - neutral, difference);
    if (difference < -1e-9f) return precise::divide(neutral, -difference);
    return 1.0f;
}

float3 negative_display(float3 t, const device float* tables, const device float* transfers,
    constant float* negative_grade, constant PreviewGrade& grade) {
    float r = tables[srgb_index(t.r)];
    float g = tables[65536 + srgb_index(t.g)];
    float b = tables[2*65536 + srgb_index(t.b)];
    float3 rgb(negative_grade[0]*r + negative_grade[1]*g + negative_grade[2]*b,
               negative_grade[3]*r + negative_grade[4]*g + negative_grade[5]*b,
               negative_grade[6]*r + negative_grade[7]*g + negative_grade[8]*b);
    if (any(rgb < 0.0f) || any(rgb > 1.0f)) {
        float y = clamp(preview_luma(rgb, grade), 0.0f, 1.0f);
        float scale = min(1.0f, min(preview_gamut_limit(rgb.r, y),
            min(preview_gamut_limit(rgb.g, y), preview_gamut_limit(rgb.b, y))));
        rgb = y + clamp(scale, 0.0f, 1.0f) * (rgb - y);
    }
    int ri = srgb_index(rgb.r), gi = srgb_index(rgb.g), bi = srgb_index(rgb.b);
    if (grade.flags & 256)
        rgb = float3(tables[3*65536+ri], tables[4*65536+gi], tables[5*65536+bi]);
    else
        rgb = float3(transfers[65536+ri], transfers[65536+gi], transfers[65536+bi]);

    if (grade.flags & 512) {
        float lum = clamp(preview_luma(rgb, grade), 0.0f, 1.0f);
        if (lum > 1e-6f) {
            float mapped = lum;
            float shadows = negative_grade[9], highlights = negative_grade[11];
            if (shadows != 0.0f)
                mapped = (1.0f - shadows) * mapped + shadows * precise::pow(mapped, negative_grade[10]);
            if (highlights != 0.0f)
                mapped = (1.0f - highlights) * mapped + highlights * (1.0f - precise::pow(1.0f - clamp(mapped, 0.0f, 1.0f), negative_grade[12]));
            rgb *= precise::divide(mapped, lum);
        }
    }
    return rgb;
}

float preview_curve(const device float* lut, float x) {
    if (isnan(x)) return x;
    float f = x * 255.0f;
    int lo = int(clamp(f, 0.0f, 254.0f));
    float frac = f - lo;
    return lut[lo] * (1.0f - frac) + lut[lo+1] * frac;
}

float3 preview_tone(float3 rgb, const device float* curves, constant PreviewGrade& grade) {
    if (grade.flags & 15) {
        float3 bounded(clamp_float(rgb.r,0.0f,1.0f), clamp_float(rgb.g,0.0f,1.0f), clamp_float(rgb.b,0.0f,1.0f));
        if (grade.flags & 1) {
            if (grade.flags & 16) {
                float lum = preview_luma(bounded, grade);
                float target = preview_curve(curves, lum);
                float scale = lum > 1e-6f ? precise::divide(target, lum) : 1.0f;
                bounded = clamp(bounded * scale, 0.0f, 1.0f);
            } else {
                bounded = float3(preview_curve(curves, bounded.r), preview_curve(curves, bounded.g),
                    preview_curve(curves, bounded.b));
            }
        }
        for (int c = 0; c < 3; ++c) {
            if (grade.flags & (2 << c)) bounded[c] = preview_curve(curves + (c+1)*256, bounded[c]);
            if (!(rgb[c] > 1.0f)) rgb[c] = bounded[c] < 0.0f ? 0.0f : bounded[c];
        }
    }
    if (grade.flags & 32) {
        float lum = preview_luma(rgb, grade);
        rgb = lum + (rgb - lum) * grade.saturation;
    }
    for (int c = 0; c < 3; ++c) if (rgb[c] < 0.0f) rgb[c] = 0.0f;
    float peak = max(rgb.r, max(rgb.g, rgb.b));
    if (peak > 1.0f) {
        float scale = precise::divide(1.0f, peak);
        for (int c = 0; c < 3; ++c) rgb[c] = rgb[c] == peak ? 1.0f : min(rgb[c] * scale, 1.0f);
    }
    return rgb;
}

float preview_hsl_amount(float value, float amount) {
    return clamp(value + (amount >= 0.0f ? 1.0f - value : value) * amount, 0.0f, 1.0f);
}

// HslMixer.Apply after SDR normalization, before decoding for resampling.
// The host supplies the same per-degree table used in the CPU renderer.
float3 preview_hsl(float3 rgb, const device packed_float3* table) {
    float low = min(rgb.r, min(rgb.g, rgb.b));
    float high = max(rgb.r, max(rgb.g, rgb.b));
    float chroma = high - low;
    if (!(chroma > 1e-6f) || !isfinite(chroma)) return rgb;

    float hue = high == rgb.r ? precise::divide(rgb.g - rgb.b, chroma)
        : high == rgb.g ? precise::divide(rgb.b - rgb.r, chroma) + 2.0f
        : precise::divide(rgb.r - rgb.g, chroma) + 4.0f;
    if (hue < 0.0f) hue += 6.0f;
    float degrees = min(hue * 60.0f, 360.0f);
    int index = min(int(degrees), 359);
    float3 adjustment = float3(table[index]);
    adjustment += (float3(table[index+1]) - adjustment) * (degrees - float(index));
    if (all(adjustment == 0.0f)) return rgb;

    float lightness = (high + low) * 0.5f;
    float saturation = clamp(precise::divide(chroma, max(1.0f - abs(2.0f * lightness - 1.0f), 1e-6f)), 0.0f, 1.0f);
    float strength = clamp(precise::divide(chroma, 0.025f), 0.0f, 1.0f);
    strength *= strength * (3.0f - 2.0f * strength);
    hue += adjustment.r * 0.5f * strength;
    if (hue < 0.0f) hue += 6.0f;
    if (hue >= 6.0f) hue -= 6.0f;
    saturation = preview_hsl_amount(saturation, adjustment.g * strength);
    lightness = preview_hsl_amount(lightness, adjustment.b * strength);

    float c = (1.0f - abs(2.0f * lightness - 1.0f)) * saturation;
    float x = c * (1.0f - abs((hue - 2.0f * floor(hue * 0.5f)) - 1.0f));
    float3 color;
    switch (int(hue)) {
        case 0: color = float3(c,x,0); break;
        case 1: color = float3(x,c,0); break;
        case 2: color = float3(0,c,x); break;
        case 3: color = float3(0,x,c); break;
        case 4: color = float3(x,0,c); break;
        default: color = float3(c,0,x); break;
    }
    return color + (lightness - c * 0.5f);
}

// Grade and decode while accumulating horizontal taps. Only the horizontal
// linear-light intermediate is written to device memory.
kernel void preview_horizontal(const device float* input [[buffer(0)]],
    const device float* transfers [[buffer(1)]], const device float* weights [[buffer(2)]],
    const device int* metadata [[buffer(3)]], device float* output [[buffer(4)]],
    constant Params& p [[buffer(5)]], const device float* curves [[buffer(6)]],
    const device uchar* fill [[buffer(7)]], constant PreviewGrade& grade [[buffer(8)]],
    const device float* negative [[buffer(9)]], constant float* negative_grade [[buffer(10)]],
    constant PreviewGrid& grid [[buffer(11)]],
    uint2 tid [[thread_position_in_grid]]) {
    int x = int(tid.x), y = int(tid.y);
    if (x >= p.dw || y >= p.dh) return;
    int start = metadata[x*3], offset = metadata[x*3+1], count = metadata[x*3+2];
    float3 sum(0.0f);
    for (int t = 0; t < count; ++t) {
        float w = weights[offset+t];
        if (w == 0.0f) continue;
        int pixel = grid.origin + y*grid.step_y + (start+t)*grid.step_x;
        float3 linear(1.0f);
        if (!(grade.flags & 64) || !fill[pixel]) {
            int i = pixel*3;
            float3 rgb(input[i],input[i+1],input[i+2]);
            if (grade.flags & 128) rgb = negative_display(rgb, negative, transfers, negative_grade, grade);
            rgb = preview_tone(rgb, curves, grade);
            if (grade.flags & 1024) rgb = preview_hsl(rgb, reinterpret_cast<const device packed_float3*>(curves + 4*256));
            linear = float3(transfers[srgb_index(rgb.r)], transfers[srgb_index(rgb.g)], transfers[srgb_index(rgb.b)]);
        }
        sum += linear*w;
    }
    int dst = (y*p.dw+x)*3;
    output[dst] = sum.r; output[dst+1] = sum.g; output[dst+2] = sum.b;
}
#endif

KERNEL(sharpen_horizontal) {
    int x = int(tid.x), y = int(tid.y);
    if (x >= p.sw || y >= p.sh) return;
    float sum = 0.0f;
    for (int k = -p.radius; k <= p.radius; ++k) {
        int i = y*p.sw + clamp(x+k, 0, p.sw-1);
        sum += LUMA(i) * weights[k+p.radius];
    }
    output[y*p.sw+x] = sum;
}

KERNEL(sharpen_vertical) {
    int x = int(tid.x), y = int(tid.y);
    if (x >= p.sw || y >= p.sh) return;
    int i = y*p.sw+x;
    float blurred = 0.0f;
    for (int k = -p.radius; k <= p.radius; ++k)
        blurred += auxiliary[clamp(y+k, 0, p.sh-1)*p.sw+x] * weights[k+p.radius];
    float delta = LUMA(i) - blurred;
    bool unchanged = delta > -p.threshold && delta < p.threshold;
    float add = 0.0f;
    if (!unchanged) {
        delta -= delta > 0.0f ? p.threshold : -p.threshold;
        add = clamp_float(delta*p.amount, -p.limit, p.limit);
    }
    // Below threshold the CPU leaves the original samples untouched, including
    // any nonfinite/out-of-range value. Preserve that branch explicitly.
    for (int c = 0; c < 3; ++c)
        output[i*3+c] = unchanged ? input[i*3+c] : clamp_float(input[i*3+c]+add, 0.0f, 1.0f);
}

// Red-fastest tetrahedral interpolation, using the CPU's expression order.
// weights: domain scales followed by biases. auxiliary: RGB cube.
KERNEL(film_lut) {
    int pixel = int(tid.y)*p.sw + int(tid.x);
    if (int(tid.x) >= p.sw || pixel >= p.dw) return;
    int last = p.radius - 1;
    PRECISE float fr = clamp(input[pixel*3]*weights[0]+weights[3], 0.0f, float(last));
    PRECISE float fg = clamp(input[pixel*3+1]*weights[1]+weights[4], 0.0f, float(last));
    PRECISE float fb = clamp(input[pixel*3+2]*weights[2]+weights[5], 0.0f, float(last));
    int r0 = min(int(fr), last-1), g0 = min(int(fg), last-1), b0 = min(int(fb), last-1);
    PRECISE float dr = fr-r0, dg = fg-g0, db = fb-b0;
    int sg = p.radius*3, sb = p.radius*p.radius*3;
    int base = r0*3 + g0*sg + b0*sb;
    int ca, cb;
    PRECISE float w0, wa, wb, w1;
    if (dr >= dg) {
        if (dg >= db) { ca=base+3; cb=base+3+sg; w0=1.0f-dr; wa=dr-dg; wb=dg-db; w1=db; }
        else if (dr >= db) { ca=base+3; cb=base+3+sb; w0=1.0f-dr; wa=dr-db; wb=db-dg; w1=dg; }
        else { ca=base+sb; cb=base+3+sb; w0=1.0f-db; wa=db-dr; wb=dr-dg; w1=dg; }
    } else {
        if (db >= dg) { ca=base+sb; cb=base+sg+sb; w0=1.0f-db; wa=db-dg; wb=dg-dr; w1=dr; }
        else if (db >= dr) { ca=base+sg; cb=base+sg+sb; w0=1.0f-dg; wa=dg-db; wb=db-dr; w1=dr; }
        else { ca=base+sg; cb=base+3+sg; w0=1.0f-dg; wa=dg-dr; wb=dr-db; w1=db; }
    }
    int end = base+3+sg+sb;
    for (int c=0; c<3; ++c) {
        PRECISE float value = w0*auxiliary[base+c] + wa*auxiliary[ca+c] + wb*auxiliary[cb+c] + w1*auxiliary[end+c];
        output[pixel*3+c] = value;
    }
}
)SHADER";
