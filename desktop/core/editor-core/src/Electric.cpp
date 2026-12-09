//
//  Electric.cpp - effort-slider electric-arc VFX.
//
//  A full pixel grid that fades from almost invisible at "Faster" to bright
//  lavender at "Smarter", with arcs of current running across it left to right.
//
//  The field is the slider's identity and does not move; the arcs are the
//  animation. Each arc is a zig-zag path whose head races along the track,
//  igniting the pixels it passes and leaving a decaying afterglow behind it.
//  Everything else - flicker, the hue shift to white-hot - hangs off that one
//  idea.
//

#include "Electric.h"

#include <algorithm>
#include <cmath>
#include <cstdint>
#include <ctime>
#include <vector>

namespace {

// -- Deterministic PRNG ------------------------------------------------------
// xorshift32 rather than <random>: the scatter must be reproducible from a seed
// across builds, and the standard distributions are not specified to be.
struct Rng
{
    uint32_t s;

    explicit Rng(uint32_t seed) : s(seed ? seed : 0x9E3779B9u) {}

    uint32_t Next()
    {
        s ^= s << 13;
        s ^= s >> 17;
        s ^= s << 5;
        return s;
    }

    float Unit() { return (Next() >> 8) * (1.0f / 16777216.0f); }

    float Range(float lo, float hi) { return lo + (hi - lo) * Unit(); }
};

// Smooth 1-D value noise. This is what bends an arc into a zig-zag instead of a
// straight line: sampled along the track it gives a continuous but wandering
// offset, so the path looks drawn rather than computed.
float Hash1(int x, uint32_t seed)
{
    uint32_t h = static_cast<uint32_t>(x) * 0x9E3779B9u ^ seed * 0x85EBCA6Bu;
    h ^= h >> 15;
    h *= 0x2C1B3C6Du;
    h ^= h >> 12;
    return (h >> 8) * (1.0f / 16777216.0f) * 2.0f - 1.0f; // -1..1
}

float Noise1(float x, uint32_t seed)
{
    int   i = static_cast<int>(std::floor(x));
    float f = x - static_cast<float>(i);
    float u = f * f * (3.0f - 2.0f * f);          // smoothstep
    return Hash1(i, seed) * (1.0f - u) + Hash1(i + 1, seed) * u;
}

inline float Clamp01(float v) { return v < 0.0f ? 0.0f : (v > 1.0f ? 1.0f : v); }

// -- Arc ---------------------------------------------------------------------
struct Arc
{
    float    Head;       // 0..1 along the track; >1 once it has left
    float    Speed;      // tracks per second
    float    Tail;       // afterglow length, in track units
    float    Thickness;  // vertical falloff, in rows
    float    Intensity;  // 0..1 overall brightness of this arc
    float    Wander;     // vertical swing, in rows
    float    Freq;       // zig-zag frequency along the track
    uint32_t Seed;       // path noise seed
};

struct Pixel
{
    float X, Y, Size;
    float T;       // 0..1 position along the track
    float Row;     // row index as a float, for distance maths
    float Base;    // resting alpha
    float Phase;   // fixed offset so idle pixels do not breathe in unison
    float Charge;  // current arc energy, decays every frame
    float BoltLight = 0.0f; // light cast by the lightning strike, decays fast
};

// -- Lightning bolt ------------------------------------------------------------
// A discrete strike, separate from the shimmer arcs above. Modelled on real strike
// footage rather than on the arcs:
//   - one thin, connected, jagged channel from end to end (midpoint displacement)
//   - braids that split off the channel and rejoin it, and short dead-end forks
//   - stepped in time at 24 fps: the shape re-rolls discontinuously every step or
//     two. Smooth motion is exactly what makes an arc read as shimmer instead.
//   - leader (grows in), sustain (crawls and flickers), decay (strands drop first)

enum class BoltPhase { Leader, Sustain, Decay };

struct BoltStrand
{
    std::vector<float> X, Y;
    float Dim  = 1.0f;  // brightness relative to the main channel
    int   Kind = 0;     // 0 = main / braid, 1 = fork
};

struct Bolt
{
    bool      Live        = false;
    BoltPhase Phase       = BoltPhase::Leader;
    float     PhaseTime   = 0.0f;
    float     PhaseLen    = 0.0f;
    float     StepAccum   = 0.0f;
    float     StepLen     = 0.0f;
    float     X0 = 0, X1 = 0, Y0 = 0, Y1 = 0;
    float     Peak        = 1.0f;   // this strike's brightness
    float     Intensity   = 0.0f;   // this step's brightness, flicker included
    float     Head        = 0.0f;   // leader reveal, canvas x
    std::vector<BoltStrand> Strands; // [0] is always the main channel
};

struct Field
{
    std::vector<Pixel> Pixels;
    std::vector<Arc>   Arcs;
    Rng                Rand{0};
    float              Time      = 0.0f;
    float              NextSpawn = 0.0f;
    int                Rows      = 0;   // set by HideElectric_Create
    float              CanvasW   = 0.0f;
    float              CanvasH   = 0.0f;

    Bolt               Strike;
    float              NextStrike  = 0.05f;   // first strike almost as soon as it opens
    int                BoltVersion = 0;

    // Glow output, smoothed across frames. Raw per-frame charge flickers by design (the
    // flicker term below); a light source doing the same reads as a faulty bulb.
    float              GlowEnergy  = 0.0f;
    float              GlowCenterT = 0.85f;
};

// Arc count is capped rather than unbounded: on a 146 px track more than a few
// at once stops reading as lightning and starts reading as static.
constexpr int   MAX_ARCS   = 3;
constexpr int   PIXEL_SIZE = 3;
constexpr int   PIXEL_GAP  = 1;
constexpr int   ROWS       = 5;
constexpr float LEFT_PAD   = 8.0f;

void SpawnArc(Field* f)
{
    if (static_cast<int>(f->Arcs.size()) >= MAX_ARCS) return;

    Arc a;
    a.Head      = -0.15f;                        // start off the left edge
    a.Speed     = f->Rand.Range(0.55f, 1.25f);
    a.Tail      = f->Rand.Range(0.10f, 0.26f);
    a.Thickness = f->Rand.Range(0.55f, 1.15f);
    a.Intensity = f->Rand.Range(0.65f, 1.0f);
    a.Wander    = f->Rand.Range(0.8f, 1.9f);
    a.Freq      = f->Rand.Range(5.0f, 11.0f);
    a.Seed      = f->Rand.Next();
    f->Arcs.push_back(a);
}

// Where the arc sits vertically at position t, as a fractional row.
float ArcRow(const Arc& a, float t, int rows)
{
    float centre = (rows - 1) * 0.5f;
    return centre + Noise1(t * a.Freq, a.Seed) * a.Wander;
}

inline uint32_t Pack(float alpha, float r, float g, float b)
{
    uint32_t A = static_cast<uint32_t>(Clamp01(alpha) * 255.0f + 0.5f);
    uint32_t R = static_cast<uint32_t>(Clamp01(r) * 255.0f + 0.5f);
    uint32_t G = static_cast<uint32_t>(Clamp01(g) * 255.0f + 0.5f);
    uint32_t B = static_cast<uint32_t>(Clamp01(b) * 255.0f + 0.5f);
    return (A << 24) | (R << 16) | (G << 8) | B;
}

// Fills Y[lo..hi] between its already-set ends. Amplitude shrinks each level, which
// is what gives the channel large bends with fine crackle on top rather than noise.
void Displace(std::vector<float>& y, int lo, int hi, float amp, Rng& r)
{
    if (hi - lo < 2) return;
    const int mid = (lo + hi) / 2;
    y[mid] = (y[lo] + y[hi]) * 0.5f + r.Range(-amp, amp);
    Displace(y, lo, mid, amp * 0.72f, r);
    Displace(y, mid, hi, amp * 0.72f, r);
}

constexpr int   BOLT_SEGMENTS = 32;              // points = segments + 1
constexpr float BOLT_STEP     = 1.0f / 24.0f;    // footage frame rate

float BoltTop(const Field* f)    { return (f->CanvasH - ROWS * (PIXEL_SIZE + PIXEL_GAP)) * 0.5f + 1.0f; }
float BoltBottom(const Field* f) { return f->CanvasH - BoltTop(f); }

float ClampY(const Field* f, float y)
{
    const float lo = BoltTop(f), hi = BoltBottom(f);
    if (y < lo) y = lo + (lo - y);
    if (y > hi) y = hi - (y - hi);
    return y < lo ? lo : (y > hi ? hi : y);
}

BoltStrand MakeChannel(Field* f, const Bolt& b)
{
    BoltStrand s;
    s.Kind = 0;
    s.Dim  = 1.0f;
    s.X.resize(BOLT_SEGMENTS + 1);
    s.Y.resize(BOLT_SEGMENTS + 1);
    for (int i = 0; i <= BOLT_SEGMENTS; ++i)
        s.X[i] = b.X0 + (b.X1 - b.X0) * (static_cast<float>(i) / BOLT_SEGMENTS);
    s.Y[0] = b.Y0;
    s.Y[BOLT_SEGMENTS] = b.Y1;
    Displace(s.Y, 0, BOLT_SEGMENTS, (BoltBottom(f) - BoltTop(f)) * 0.34f, f->Rand);

    // Kinks. Real channels turn sharply at almost every step, which displacement alone
    // smooths away. Mostly alternating, but not strictly: a strict alternation reads
    // as a sawtooth. Now and then a much harder kink.
    float sign = 1.0f;
    for (int i = 1; i < BOLT_SEGMENTS; ++i)
    {
        if (f->Rand.Unit() < 0.7f) sign = -sign;
        const float mag = f->Rand.Unit() < 0.12f ? f->Rand.Range(2.0f, 3.2f)
                                                 : f->Rand.Range(0.3f, 1.4f);
        s.Y[i] += sign * mag;
    }

    for (float& y : s.Y) y = ClampY(f, y);
    return s;
}

// Regenerates every strand. Endpoints are kept, so the strike crawls in place instead
// of jumping around the track.
void RollBolt(Field* f, Bolt& b, bool withBranches)
{
    b.Strands.clear();
    b.Strands.push_back(MakeChannel(f, b));

    if (!withBranches) return;

    // Copied, not referenced: push_back below can reallocate the vector.
    const std::vector<float> mx = b.Strands[0].X;
    const std::vector<float> my = b.Strands[0].Y;

    // Braids: leave the channel, run beside it, and rejoin it.
    const int braids = f->Rand.Unit() < 0.75f ? 1 + (f->Rand.Unit() < 0.4f ? 1 : 0) : 0;
    for (int k = 0; k < braids; ++k)
    {
        const int len = 6 + static_cast<int>(f->Rand.Unit() * 12.0f);
        const int a   = static_cast<int>(f->Rand.Unit() * (BOLT_SEGMENTS - len));
        const float side = f->Rand.Unit() < 0.5f ? -1.0f : 1.0f;
        const float gap  = f->Rand.Range(1.6f, 3.4f);

        BoltStrand s;
        s.Kind = 0;
        s.Dim  = f->Rand.Range(0.45f, 0.75f);
        for (int i = 0; i <= len; ++i)
        {
            const float u   = static_cast<float>(i) / len;
            const float bow = std::sin(u * 3.14159265f);          // 0 at both ends
            s.X.push_back(mx[a + i]);
            s.Y.push_back(ClampY(f, my[a + i] + side * gap * bow + f->Rand.Range(-0.9f, 0.9f) * bow));
        }
        b.Strands.push_back(std::move(s));
    }

    // Forks: branch off and die out.
    const int forks = static_cast<int>(f->Rand.Unit() * 2.6f);
    for (int k = 0; k < forks; ++k)
    {
        const int a   = 2 + static_cast<int>(f->Rand.Unit() * (BOLT_SEGMENTS - 6));
        const int len = 2 + static_cast<int>(f->Rand.Unit() * 4.0f);
        const float dir   = f->Rand.Unit() < 0.5f ? -1.0f : 1.0f;
        const float slope = f->Rand.Range(1.2f, 2.8f);
        const float dx    = (b.X1 - b.X0) / BOLT_SEGMENTS * f->Rand.Range(0.7f, 1.1f);

        BoltStrand s;
        s.Kind = 1;
        s.Dim  = f->Rand.Range(0.35f, 0.6f);
        float x = mx[a], y = my[a];
        s.X.push_back(x); s.Y.push_back(y);
        for (int i = 0; i < len; ++i)
        {
            x += dx;
            y += dir * slope + f->Rand.Range(-1.2f, 1.2f);
            // Forks may run off the band; the canvas clips them, which reads as the
            // branch leaving the track rather than bouncing off an invisible wall.
            s.X.push_back(x);
            s.Y.push_back(y);
        }
        b.Strands.push_back(std::move(s));
    }
}

void StartBolt(Field* f)
{
    Bolt& b = f->Strike;
    b = Bolt{};
    b.Live = true;

    // Past both edges, not at the grid's LEFT_PAD: starting 8 px in made the strike
    // look like it spawned inside the track. Overshooting lets the host's rounded clip
    // cut it, so it reads as current entering from outside and leaving the far end.
    const float left  = -4.0f;
    const float right = f->CanvasW + 4.0f;

    // Every strike spans the full track, Faster to Smarter. Partial strikes that
    // started mid-track read as a glitch rather than as current crossing the slider.
    b.X0 = left;
    b.X1 = right;

    const float band = BoltBottom(f) - BoltTop(f);
    b.Y0 = BoltTop(f) + band * f->Rand.Range(0.2f, 0.8f);
    b.Y1 = BoltTop(f) + band * f->Rand.Range(0.2f, 0.8f);

    b.Phase     = BoltPhase::Leader;
    b.PhaseLen  = f->Rand.Range(0.08f, 0.16f);
    b.StepLen   = BOLT_STEP;
    b.Peak      = f->Rand.Range(0.8f, 1.0f);
    b.Intensity = b.Peak;
    b.Head      = b.X0 + (b.X1 - b.X0) * 0.2f;

    RollBolt(f, b, true);
    ++f->BoltVersion;
}

// Called once per 24 fps step. Everything visible about the bolt changes here, and
// only here.
void StepBolt(Field* f, Bolt& b)
{
    const float u = b.PhaseLen > 0 ? b.PhaseTime / b.PhaseLen : 1.0f;

    switch (b.Phase)
    {
    case BoltPhase::Leader:
        // The shape is fixed while it grows; only the head moves.
        b.Head = b.X0 + (b.X1 - b.X0) * Clamp01(u + 0.2f);
        b.Intensity = b.Peak;
        break;

    case BoltPhase::Sustain:
        b.Head = b.X1;
        if (f->Rand.Unit() < 0.7f) RollBolt(f, b, true);
        // Discrete flicker: now and then a step goes nearly dark, which is what real
        // strikes do between return strokes.
        b.Intensity = f->Rand.Unit() < 0.16f ? b.Peak * 0.12f
                                            : b.Peak * f->Rand.Range(0.7f, 1.0f);
        b.StepLen = BOLT_STEP * (f->Rand.Unit() < 0.3f ? 2.0f : 1.0f);
        break;

    case BoltPhase::Decay:
        b.Head = b.X1;
        if (f->Rand.Unit() < 0.4f) RollBolt(f, b, u < 0.4f);   // strands drop out first
        b.Intensity = b.Peak * std::pow(1.0f - Clamp01(u), 1.5f) * f->Rand.Range(0.6f, 1.0f);
        break;
    }

    ++f->BoltVersion;
}

void AdvanceBolt(Field* f, float dt)
{
    Bolt& b = f->Strike;

    if (!b.Live)
    {
        f->NextStrike -= dt;
        if (f->NextStrike <= 0.0f) StartBolt(f);
        return;
    }

    b.PhaseTime += dt;
    if (b.PhaseTime >= b.PhaseLen)
    {
        b.PhaseTime = 0.0f;
        if (b.Phase == BoltPhase::Leader)
        {
            b.Phase    = BoltPhase::Sustain;
            b.PhaseLen = f->Rand.Range(0.14f, 0.38f);
            b.StepAccum = b.StepLen;   // step immediately so the head snaps to full length
        }
        else if (b.Phase == BoltPhase::Sustain)
        {
            b.Phase    = BoltPhase::Decay;
            b.PhaseLen = f->Rand.Range(0.10f, 0.20f);
        }
        else
        {
            b.Live = false;
            b.Strands.clear();
            // Short, irregular gaps so the track stays alive; still long enough that
            // each strike reads as its own event.
            f->NextStrike = f->Rand.Range(0.12f, 0.45f);
            ++f->BoltVersion;
            return;
        }
    }

    b.StepAccum += dt;
    if (b.StepAccum >= b.StepLen)
    {
        b.StepAccum = 0.0f;
        StepBolt(f, b);
    }
}

// Squared distance from (px,py) to segment a-b.
float DistSq(float px, float py, float ax, float ay, float bx, float by)
{
    const float vx = bx - ax, vy = by - ay;
    const float wx = px - ax, wy = py - ay;
    const float len = vx * vx + vy * vy;
    float t = len > 0 ? (wx * vx + wy * vy) / len : 0.0f;
    t = Clamp01(t);
    const float dx = wx - vx * t, dy = wy - vy * t;
    return dx * dx + dy * dy;
}

} // namespace

extern "C" {

ELECTRIC_API HideElectricHandle HideElectric_Create(float canvasW, float canvasH, unsigned int seed)
{
    if (canvasW <= LEFT_PAD + 4.0f || canvasH <= 4.0f) return nullptr;

    Field* f = new Field();
    f->Rand  = Rng(seed ? seed : static_cast<uint32_t>(std::time(nullptr)));
    f->Rows  = ROWS;
    f->CanvasW = canvasW;
    f->CanvasH = canvasH;

    const int step = PIXEL_SIZE + PIXEL_GAP;
    const int cols = static_cast<int>((canvasW - LEFT_PAD) / step);
    if (cols < 2) { delete f; return nullptr; }

    const float top = (canvasH - ROWS * step) * 0.5f;

    for (int col = 0; col < cols; ++col)
    {
        const float t = col / static_cast<float>(cols - 1);

        for (int row = 0; row < ROWS; ++row)
        {
            Pixel p;
            p.X      = LEFT_PAD + col * step;
            p.Y      = top + row * step;
            p.Size   = static_cast<float>(PIXEL_SIZE);
            p.T      = t;
            p.Row    = static_cast<float>(row);

            // Every cell of the grid exists; the gradient is carried by alpha, not by
            // which cells are present. Dropping cells instead made the left half read as
            // scattered dots rather than as a field fading out.
            //
            // The per-cell multiplier is the dither: without it the ramp is a clean
            // gradient and the grid stops looking pixelated.
            p.Base   = (0.04f + std::pow(t, 1.35f) * 0.78f) * f->Rand.Range(0.62f, 1.28f);
            if (p.Base > 0.95f) p.Base = 0.95f;

            p.Phase  = f->Rand.Unit() * 6.2831853f;
            p.Charge = 0.0f;
            f->Pixels.push_back(p);
        }
    }

    f->NextSpawn = 0.0f;
    return static_cast<HideElectricHandle>(f);
}

ELECTRIC_API void HideElectric_Destroy(HideElectricHandle h)
{
    delete static_cast<Field*>(h);
}

ELECTRIC_API int HideElectric_GetCount(HideElectricHandle h)
{
    Field* f = static_cast<Field*>(h);
    return f ? static_cast<int>(f->Pixels.size()) : 0;
}

ELECTRIC_API int HideElectric_GetPixels(HideElectricHandle h, HideElectricPixel* out, int capacity)
{
    Field* f = static_cast<Field*>(h);
    if (!f || !out || capacity <= 0) return 0;

    int n = static_cast<int>(f->Pixels.size());
    if (n > capacity) n = capacity;

    for (int i = 0; i < n; ++i)
    {
        out[i].X    = f->Pixels[i].X;
        out[i].Y    = f->Pixels[i].Y;
        out[i].Size = f->Pixels[i].Size;
    }
    return n;
}

ELECTRIC_API void HideElectric_Step(HideElectricHandle h, float dtSeconds, unsigned int* argb, int count)
{
    Field* f = static_cast<Field*>(h);
    if (!f || !argb || count <= 0) return;

    // A clamp, not a guard: if the host stalls (a breakpoint, a slow layout pass)
    // an uncapped dt would teleport every arc off the end of the track in one
    // frame, and the effect would visibly skip rather than slow down.
    if (dtSeconds < 0.0f)  dtSeconds = 0.0f;
    if (dtSeconds > 0.08f) dtSeconds = 0.08f;

    f->Time += dtSeconds;

    AdvanceBolt(f, dtSeconds);

    // -- Advance and retire arcs ---------------------------------------------
    for (size_t i = 0; i < f->Arcs.size();)
    {
        Arc& a = f->Arcs[i];
        a.Head += a.Speed * dtSeconds;
        if (a.Head - a.Tail > 1.2f)
            f->Arcs.erase(f->Arcs.begin() + static_cast<std::ptrdiff_t>(i));
        else
            ++i;
    }

    // -- Spawn ----------------------------------------------------------------
    f->NextSpawn -= dtSeconds;
    if (f->NextSpawn <= 0.0f)
    {
        SpawnArc(f);
        // Irregular spacing. An even cadence reads as a machine; lightning
        // should feel like it is deciding when to strike.
        f->NextSpawn = f->Rand.Range(0.18f, 0.85f);
    }

    // -- Shade ----------------------------------------------------------------
    const int n = static_cast<int>(f->Pixels.size()) < count
                      ? static_cast<int>(f->Pixels.size())
                      : count;

    // Exponential afterglow rather than linear, so the trail has a hot head and
    // a long faint tail - what makes it look like discharge rather than a
    // moving stripe.
    const float decay = std::exp(-dtSeconds * 7.0f);

    float chargeSum  = 0.0f;
    float chargeSumT = 0.0f;
    float peak       = 0.0f;

    // The strike's light on the cells under it. Only the main channel casts it: the
    // braids sit within a few px of it anyway, and skipping them keeps this a single
    // pass of pixels x segments.
    const Bolt& strike = f->Strike;
    const bool  lit    = strike.Live && !strike.Strands.empty() && strike.Intensity > 0.02f;
    const float halfCell = PIXEL_SIZE * 0.5f;
    float boltLightSum  = 0.0f;
    float boltLightSumT = 0.0f;

    for (int i = 0; i < n; ++i)
    {
        Pixel& p = f->Pixels[i];

        p.Charge *= decay;

        for (const Arc& a : f->Arcs)
        {
            // Nothing ahead of the head is lit: current has not reached it yet.
            const float behind = a.Head - p.T;
            if (behind < 0.0f || behind > a.Tail) continue;

            const float along  = 1.0f - behind / a.Tail;        // 1 at the head
            const float dy     = p.Row - ArcRow(a, p.T, f->Rows);
            const float radial = std::exp(-(dy * dy) / (2.0f * a.Thickness * a.Thickness));

            // Cubed so the leading edge is a tight bright front rather than an
            // even wash across the whole tail.
            const float e = along * along * along * radial * a.Intensity;
            if (e > p.Charge) p.Charge = e;
        }

        // Flicker applies to the charge only. Applying it to the resting field
        // as well would make the whole track buzz, which looks like a rendering
        // fault rather than an effect.
        const float flicker = 0.82f + 0.18f * std::sin(f->Time * 47.0f + p.Phase);
        const float charge  = Clamp01(p.Charge * flicker);

        float boltLight = 0.0f;
        if (lit)
        {
            const BoltStrand& ch = strike.Strands[0];
            const float cx = p.X + halfCell, cy = p.Y + halfCell;
            if (cx <= strike.Head + 1.0f)
            {
                float best = 1e9f;
                for (size_t k = 1; k < ch.X.size(); ++k)
                {
                    if (ch.X[k - 1] > strike.Head) break;
                    const float d = DistSq(cx, cy, ch.X[k - 1], ch.Y[k - 1], ch.X[k], ch.Y[k]);
                    if (d < best) best = d;
                }
                // ~2 px falloff: the cells the bolt crosses light up, their
                // neighbours catch a little, and the rest of the field is untouched.
                boltLight = strike.Intensity * 0.6f * std::exp(-best / (2.0f * 1.8f * 1.8f));
            }
        }
        p.BoltLight = boltLight > p.BoltLight ? boltLight : p.BoltLight * std::exp(-dtSeconds * 16.0f);
        boltLightSum  += p.BoltLight;
        boltLightSumT += p.BoltLight * p.T;

        // Unflickered charge feeds the glow; see GlowEnergy.
        chargeSum  += p.Charge;
        chargeSumT += p.Charge * p.T;
        if (p.Charge > peak) peak = p.Charge;

        // Idle breathing: barely there, just enough that the field is never
        // completely dead between strikes.
        const float idle = p.Base * (0.88f + 0.12f * std::sin(f->Time * 2.1f + p.Phase));

        // Neutral grey at the "Faster" end, lavender at "Smarter", white-hot under
        // current. The rest hue has to travel with the ramp: a single violet at 4 %
        // alpha just reads as noise against the track.
        const float rr = 0.46f + p.T * 0.16f;
        const float rg = 0.46f + p.T * 0.10f;
        const float rb = 0.52f + p.T * 0.32f;

        const float r = rr + charge * (1.0f - rr);
        const float g = rg + charge * (1.0f - rg);
        const float b = rb + charge * (1.0f - rb);

        float alpha = Clamp01(idle + charge * (0.55f + p.T * 0.45f));

        // Bolt light tints the cell toward the strike's cyan, and brightens it.
        float fr = r, fg = g, fb = b;
        if (p.BoltLight > 0.003f)
        {
            const float k = Clamp01(p.BoltLight * 0.9f);
            fr += (0.62f - fr) * k;
            fg += (0.88f - fg) * k;
            fb += (1.00f - fb) * k;
            alpha = Clamp01(alpha + p.BoltLight * 0.5f);
        }

        argb[i] = Pack(alpha, fr, fg, fb);
    }

    // -- Glow ---------------------------------------------------------------
    // Energy blends coverage (how much of the field is lit) with peak (how hot the
    // brightest point is). Coverage alone makes a thin hot bolt look dim; peak alone
    // makes a single stray pixel light up the whole track.
    const float coverage = n > 0 ? chargeSum / (static_cast<float>(n) * 0.12f) : 0.0f;
    // A strike is far brighter than the shimmer, so it dominates the light while live.
    const float strikeLight = lit ? strike.Intensity : 0.0f;
    const float target   = Clamp01(std::max(coverage * 0.55f + peak * 0.45f, strikeLight));

    // Fast attack, slow release: a strike lights the track at once and fades out
    // like phosphor, rather than snapping off.
    const float rate = target > f->GlowEnergy ? 18.0f : 3.5f;
    f->GlowEnergy += (target - f->GlowEnergy) * (1.0f - std::exp(-dtSeconds * rate));

    // With no current the light falls back to the resting brightness, which is
    // concentrated at the Smarter end.
    const float lightSum  = chargeSum + boltLightSum * 3.0f;
    const float lightSumT = chargeSumT + boltLightSumT * 3.0f;
    const float targetT = lightSum > 0.02f ? lightSumT / lightSum : 0.85f;
    f->GlowCenterT += (targetT - f->GlowCenterT) * (1.0f - std::exp(-dtSeconds * 6.0f));
}

ELECTRIC_API int HideElectric_GetBolt(HideElectricHandle h,
                                      float* xy, int xyCapacity,
                                      HideElectricStrand* strands, int strandCapacity,
                                      int* version)
{
    Field* f = static_cast<Field*>(h);
    if (version) *version = f ? f->BoltVersion : 0;
    if (!f || !xy || !strands || xyCapacity <= 0 || strandCapacity <= 0) return 0;

    const Bolt& b = f->Strike;
    if (!b.Live) return 0;

    int used = 0, count = 0;
    for (const BoltStrand& s : b.Strands)
    {
        if (count >= strandCapacity) break;

        const int start = used;
        for (size_t i = 0; i < s.X.size() && used < xyCapacity; ++i)
        {
            // The leader only exists up to its head; cut the strand there, with the
            // last point interpolated so the tip lands exactly on the head.
            if (s.X[i] > b.Head)
            {
                if (i > 0 && s.X[i] > s.X[i - 1])
                {
                    const float t = (b.Head - s.X[i - 1]) / (s.X[i] - s.X[i - 1]);
                    xy[used * 2]     = b.Head;
                    xy[used * 2 + 1] = s.Y[i - 1] + (s.Y[i] - s.Y[i - 1]) * t;
                    ++used;
                }
                break;
            }
            xy[used * 2]     = s.X[i];
            xy[used * 2 + 1] = s.Y[i];
            ++used;
        }

        if (used - start < 2) { used = start; continue; }

        strands[count].Start     = start;
        strands[count].Count     = used - start;
        strands[count].Intensity = Clamp01(b.Intensity * s.Dim);
        strands[count].Kind      = s.Kind;
        ++count;
    }
    return count;
}

ELECTRIC_API void HideElectric_GetGlow(HideElectricHandle h, float* energy, float* centerT)
{
    Field* f = static_cast<Field*>(h);
    if (energy)  *energy  = f ? f->GlowEnergy  : 0.0f;
    if (centerT) *centerT = f ? f->GlowCenterT : 0.85f;
}

} // extern "C"
