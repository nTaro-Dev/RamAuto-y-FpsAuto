// 1) Luma  2) Flow: motion between two real frames, seen from the frame in between  3) Interp: draws that frame
// 4) Scale: edge-following upscale  5) Final: sharpening + FPS counter + mouse pointer
cbuffer C : register(b0) { float2 Src, Dst; float T, Sharp; uint Level, Top; float2 Hud; uint Fine, Pad; float2 CurPos, CurSize; };
Texture2D<float4> A : register(t0);        // previous real frame (or the image to scale)
Texture2D<float4> B : register(t1);        // newest real frame
Texture2D<float> LA : register(t2);
Texture2D<float> LB : register(t3);
Texture2D<float2> Flow : register(t4);
Texture2D<float4> HudTex : register(t5);
Texture2D<float4> CurTex : register(t6);
SamplerState Lin : register(s0);
RWTexture2D<float> OutLuma : register(u0);
RWTexture2D<float2> OutFlow : register(u0);
RWTexture2D<unorm float4> OutColor : register(u0);

static const float3 Y = float3(0.299, 0.587, 0.114);

[numthreads(8, 8, 1)]
void CSLuma(uint2 id : SV_DispatchThreadID) { OutLuma[id] = dot(B[id].rgb, Y); }

// How badly the two frames disagree around c if things there moved by v.
float Cost(float2 c, float2 v, float s)
{
    float sum = 0;
    [loop] for (int y = 0; y < 8; y++)
        [loop] for (int x = 0; x < 8; x++)
        {
            float2 p = c + (float2(x, y) - 3.5) * 2 * s;
            sum += abs(LA.SampleLevel(Lin, (p - v * T) / Src, Level) - LB.SampleLevel(Lin, (p + v * (1 - T)) / Src, Level));
        }
    return sum / 64;
}

// Coarse to fine: each cell starts from what the coarser level found around it, then refines.
[numthreads(4, 4, 1)]
void CSFlow(uint2 id : SV_DispatchThreadID)
{
    float s = 1u << Level;
    float2 c = (id + 0.5) * 8 * s, best = 0;
    float bestCost = Cost(c, 0, s) - 0.001;       // on a tie, "did not move" wins
    int x, y;
    if (Level == Top)
    {
        [loop] for (y = -8; y <= 8; y++)
            [loop] for (x = -8; x <= 8; x++)
            {
                float2 v = float2(x, y) * s;
                float k = Cost(c, v, s) + 0.0002 * length(float2(x, y));
                if (k < bestCost) { bestCost = k; best = v; }
            }
    }
    else
    {
        uint2 size; Flow.GetDimensions(size.x, size.y);
        [loop] for (y = -1; y <= 1; y++)
            [loop] for (x = -1; x <= 1; x++)
            {
                float2 v = Flow[clamp(int2(id / 2) + int2(x, y), 0, int2(size) - 1)];
                float k = Cost(c, v, s) + 0.0005 * (abs(x) + abs(y));
                if (k < bestCost) { bestCost = k; best = v; }
            }
    }
    [loop] for (float step = s; step >= s * 0.5; step *= 0.5)
    {
        float2 from = best;
        [loop] for (y = -1; y <= 1; y++)
            [loop] for (x = -1; x <= 1; x++)
            {
                if (x == 0 && y == 0) continue;
                float2 v = from + float2(x, y) * step;
                float k = Cost(c, v, s) + 0.0002;
                if (k < bestCost) { bestCost = k; best = v; }
            }
    }
    OutFlow[id] = best;
}

float Mismatch(float2 p, float2 v)
{
    // Half-size brightness is enough to tell motions apart, and reads far less memory than colour.
    static const float2 o[5] = { float2(0, 0), float2(2, 0), float2(-2, 0), float2(0, 2), float2(0, -2) };
    float sum = 0;
    [loop] for (int i = 0; i < 5; i++)
        sum += abs(LA.SampleLevel(Lin, (p + o[i] - v * T) / Src, Fine) - LB.SampleLevel(Lin, (p + o[i] + v * (1 - T)) / Src, Fine));
    return sum;
}

[numthreads(8, 8, 1)]
void CSInterp(uint2 id : SV_DispatchThreadID)
{
    float2 p = id + 0.5, g = p / (8u << Fine) - 0.5;
    int2 i = (int2)floor(g);
    uint2 size; Flow.GetDimensions(size.x, size.y);
    float2 smoothFlow = Flow.SampleLevel(Lin, p / (8u << Fine) / size, 0), best = smoothFlow;
    float bestCost = Mismatch(p, best);
    // Each pixel picks its own motion, so edges of moving things and the still HUD stay clean.
    [loop] for (int n = 0; n < 5; n++)
    {
        float2 v = n == 4 ? 0 : Flow[clamp(i + int2(n & 1, n >> 1), 0, int2(size) - 1)];
        float k = Mismatch(p, v) + 0.01;
        if (k < bestCost) { bestCost = k; best = v; }
    }
    float3 a = A.SampleLevel(Lin, (p - best * T) / Src, 0).rgb, b = B.SampleLevel(Lin, (p + best * (1 - T)) / Src, 0).rgb;
    OutColor[id] = float4(lerp(a, b, T), 1);
}

struct V { float4 pos : SV_Position; float2 uv : TEXCOORD; };
V VSMain(uint i : SV_VertexID)
{
    V o; o.uv = float2((i << 1) & 2, i & 2);
    o.pos = float4(o.uv * float2(2, -2) + float2(-1, 1), 0, 1);
    return o;
}

float Lanczos(float x2)
{
    // Polynomial that follows Lanczos-2 closely without any sine. x2 is the distance squared.
    x2 = min(x2, 4);
    float a = 0.4 * x2 - 1, b = 0.25 * x2 - 1;
    return (1.5625 * a * a - 0.5625) * b * b;
}

// Lanczos turned along the local edge: smooth along it, sharp across it. Clamped so it leaves no halos.
float4 PSScale(V i) : SV_Target
{
    float2 q = i.uv * Src - 0.5, f = frac(q);
    int2 o = (int2)floor(q), hi = int2(Src) - 1;
    float3 px[16]; float l[16];
    int x, y;
    [unroll] for (y = 0; y < 4; y++)
        [unroll] for (x = 0; x < 4; x++)
        {
            px[y * 4 + x] = A[clamp(o + int2(x, y) - 1, 0, hi)].rgb;
            l[y * 4 + x] = dot(px[y * 4 + x], Y);
        }
    float3 J = 0;
    [unroll] for (y = 1; y < 3; y++)
        [unroll] for (x = 1; x < 3; x++)
        {
            int k = y * 4 + x;
            float gx = l[k + 1] - l[k - 1], gy = l[k + 4] - l[k - 4];
            float w = (x == 1 ? 1 - f.x : f.x) * (y == 1 ? 1 - f.y : f.y);
            J += w * float3(gx * gx, gy * gy, gx * gy);
        }
    float along = length(float2(J.x - J.y, 2 * J.z)), edge = saturate(along / (J.x + J.y + 0.0005));
    float c2 = along > 1e-6 ? (J.x - J.y) / along : 1;
    float2 n = float2(sqrt(0.5 + 0.5 * c2), J.z < 0 ? -sqrt(0.5 - 0.5 * c2) : sqrt(0.5 - 0.5 * c2));
    float stretch = lerp(1, 0.6, edge);
    float3 sum = 0; float total = 0;
    [unroll] for (y = 0; y < 4; y++)
        [unroll] for (x = 0; x < 4; x++)
        {
            float2 d = float2(x, y) - 1 - f;
            float2 e = float2(dot(d, n), dot(d, float2(-n.y, n.x)) * stretch);
            float w = Lanczos(dot(e, e));
            sum += w * px[y * 4 + x]; total += w;
        }
    float3 lo = min(min(px[5], px[6]), min(px[9], px[10])), top = max(max(px[5], px[6]), max(px[9], px[10]));
    return float4(clamp(sum / total, lo, top), 1);
}

// Contrast-adaptive sharpening: strong on soft detail, gentle where contrast is already high.
float4 PSFinal(V i) : SV_Target
{
    int2 p = int2(i.uv * Dst), hi = int2(Dst) - 1;
    float3 c = A[p].rgb;
    if (Sharp > 0)
    {
        float3 n = A[clamp(p + int2(0, -1), 0, hi)].rgb, s = A[clamp(p + int2(0, 1), 0, hi)].rgb;
        float3 w = A[clamp(p + int2(-1, 0), 0, hi)].rgb, e = A[clamp(p + int2(1, 0), 0, hi)].rgb;
        float3 lo = min(c, min(min(n, s), min(w, e))), top = max(c, max(max(n, s), max(w, e)));
        float3 k = -sqrt(saturate(min(lo, 1 - top) / max(top, 0.001))) * 0.2 * Sharp;
        c = saturate((c + k * (n + s + w + e)) / (1 + 4 * k));
    }
    if (all(p < int2(Hud))) { float4 h = HudTex[p]; c = lerp(c, h.rgb, h.a); }
    int2 q = p - int2(CurPos);
    if (all(q >= 0) && all(q < int2(CurSize))) { float4 h = CurTex[q]; c = lerp(c, h.rgb, h.a); }
    return float4(c, 1);
}
