#pragma once
//
//  Electric.h — effort-slider electric-arc VFX kernel.
//
//  Flat extern "C" interface, same convention as EditorApi.h, so the WPF host can
//  P/Invoke it directly.
//
//  The managed side owns nothing but a handle and an array of Rectangles. Layout
//  (position, size) is fetched ONCE at Create; after that the only thing crossing
//  the boundary each frame is a flat array of packed colours. That is deliberate:
//  re-marshalling a struct array every frame would cost more than the effect itself.
//
//  Colour is produced here rather than in the host because the arc needs to shift
//  hue as it heats — dim violet field, white-hot core — and splitting that across
//  the boundary would mean shipping two arrays to say one thing.
//

#ifdef EDITORCORE_EXPORTS
  #define ELECTRIC_API __declspec(dllexport)
#else
  #define ELECTRIC_API __declspec(dllimport)
#endif

extern "C" {

typedef void* HideElectricHandle;

// Static per-pixel layout. Never changes after HideElectric_Create.
// Must stay layout-compatible with the [StructLayout(LayoutKind.Sequential)]
// mirror in the managed host.
typedef struct HideElectricPixel
{
    float X;     // canvas-space left, px
    float Y;     // canvas-space top, px
    float Size;  // square edge, px
} HideElectricPixel;

// Builds the dithered pixel field for a track of the given size and arms the
// arc simulation. `seed` makes the scatter reproducible; pass 0 to seed from
// the clock. Returns null only if the canvas is degenerate.
ELECTRIC_API HideElectricHandle HideElectric_Create(float canvasW, float canvasH, unsigned int seed);

ELECTRIC_API void HideElectric_Destroy(HideElectricHandle h);

// Number of pixels the field actually generated. Density rises toward the
// "Smarter" end, so this is not simply cols*rows.
ELECTRIC_API int HideElectric_GetCount(HideElectricHandle h);

// Copies the static layout out. Returns the number written (<= capacity).
ELECTRIC_API int HideElectric_GetPixels(HideElectricHandle h, HideElectricPixel* out, int capacity);

// Advances the simulation by `dtSeconds` and writes one 0xAARRGGBB per pixel.
// Time-based rather than tick-based so the arcs travel at the same speed
// regardless of how often the host manages to call it.
ELECTRIC_API void HideElectric_Step(HideElectricHandle h, float dtSeconds, unsigned int* argb, int count);

// Light the field is currently giving off, for the host's glow layers. Valid after a Step.
//   energy  - 0..1, how much current is on the track right now (smoothed, never flickers)
//   centerT - 0..1, where along the track that light is centred; drifts back to the
//             bright Smarter end when the field is idle, since that is where the resting
//             pixels are brightest
ELECTRIC_API void HideElectric_GetGlow(HideElectricHandle h, float* energy, float* centerT);

// -- Lightning bolt ----------------------------------------------------------
// A second effect layered over the shimmer: an occasional discrete strike, drawn by
// the host as vector strokes rather than as grid cells - a 3 px cell cannot carry a
// hairline core.
//
// The bolt is stepped at 24 fps like real footage, so its shape only changes on
// steps. Version increments exactly when it does; the host rebuilds its geometry on a
// version change and does nothing otherwise.

typedef struct HideElectricStrand
{
    int   Start;      // first point index in the xy buffer
    int   Count;      // number of points (>= 2)
    float Intensity;  // 0..1 for this step, flicker included
    int   Kind;       // 0 = main channel or braid, 1 = fork
} HideElectricStrand;

// Returns the strand count (0 when no bolt is live). xy receives x,y pairs in canvas
// space; xyCapacity is the number of pairs it can hold.
ELECTRIC_API int HideElectric_GetBolt(HideElectricHandle h,
                                      float* xy, int xyCapacity,
                                      HideElectricStrand* strands, int strandCapacity,
                                      int* version);

} // extern "C"
