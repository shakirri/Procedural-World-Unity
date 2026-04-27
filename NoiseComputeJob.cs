// ═══════════════════════════════════════════════════════════════════════════
// Required packages (add via Window > Package Manager if not already present):
//   • com.unity.burst       (1.6 or newer)
//   • com.unity.mathematics (1.2 or newer)
//   • com.unity.collections (1.0 or newer)
//
// All three are included by default in Unity 2021 LTS and later.
// ═══════════════════════════════════════════════════════════════════════════

using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;

/// <summary>
/// Burst-compiled parallel jobs that move all noise and falloff computation
/// off the main thread onto Unity's worker thread pool.
///
/// Execution model
/// ───────────────
/// 1. NoiseComputeJob    – fills heights[] with layered simplex noise.
/// 2. FalloffComputeJob  – fills falloff[] with a radial falloff map.
/// 3. ApplyFalloffJob    – subtracts falloff[] from heights[] in-place.
///    (steps 2+3 only scheduled when WorldSettings.useFalloff is true)
///
/// The caller (TerrainGenerator.ScheduleCompute) chains these with
/// JobHandle dependencies so they execute in the correct order and in
/// parallel with other tiles' job chains.
///
/// Simplex noise vs Perlin
/// ───────────────────────
/// Unity.Mathematics.noise.snoise is Burst-compilable; Mathf.PerlinNoise
/// is not. Simplex also avoids the axis-aligned banding artefacts that
/// appear in Perlin on large, flat terrain at certain noise scales.
/// </summary>

// ─────────────────────────────────────────────────────────────────────────
// Job 1: Layered simplex noise → flat heights array
// ─────────────────────────────────────────────────────────────────────────
[BurstCompile]
public struct NoiseComputeJob : IJobParallelFor
{
    // ── Grid config ──────────────────────────────────────────────
    public int   resolution;      // heightmap side length (e.g. 513)
    public int   tileX;           // tile column in world grid
    public int   tileY;           // tile row    in world grid

    // ── Noise params ─────────────────────────────────────────────
    public float noiseScale;
    public int   octaves;
    public float persistence;
    public float lacunarity;
    public float maxAmplitude;    // pre-computed geometric series sum

    [ReadOnly]
    public NativeArray<float2> octaveOffsets; // one per octave

    // ── Output ───────────────────────────────────────────────────
    [WriteOnly]
    public NativeArray<float> heights; // flat [row * resolution + col]

    public void Execute(int index)
    {
        int row = index / resolution;
        int col = index % resolution;

        // World-space coordinates — ensures adjacent tiles share identical
        // values at their shared edge without any post-process patching.
        float worldCol = tileX * (resolution - 1) + col;
        float worldRow = tileY * (resolution - 1) + row;

        float amplitude  = 1f;
        float frequency  = 1f;
        float noiseValue = 0f;

        for (int o = 0; o < octaves; o++)
        {
            float2 sample = new float2(
                worldCol / noiseScale * frequency + octaveOffsets[o].x,
                worldRow / noiseScale * frequency + octaveOffsets[o].y);

            // snoise returns approx [-1, 1]
            noiseValue += noise.snoise(sample) * amplitude;

            amplitude *= persistence;
            frequency *= lacunarity;
        }

        // Global normalisation — same formula for every tile, so seam
        // edge samples are bit-identical across tile boundaries.
        heights[index] = math.saturate((noiseValue + maxAmplitude) / (2f * maxAmplitude));
    }
}

// ─────────────────────────────────────────────────────────────────────────
// Job 2: Radial falloff map (island shaping)
// ─────────────────────────────────────────────────────────────────────────
[BurstCompile]
public struct FalloffComputeJob : IJobParallelFor
{
    public int   resolution;
    public int   tileX;
    public int   tileY;
    public int   totalCols;        // gridWidth  * (resolution - 1)
    public int   totalRows;        // gridHeight * (resolution - 1)
    public float falloffStrength;
    public float falloffShift;

    [WriteOnly]
    public NativeArray<float> falloff;

    public void Execute(int index)
    {
        int row = index / resolution;
        int col = index % resolution;

        float worldCol = tileX * (resolution - 1) + col;
        float worldRow = tileY * (resolution - 1) + row;

        float nx = (worldCol / totalCols) * 2f - 1f;
        float ny = (worldRow / totalRows) * 2f - 1f;

        // Chebyshev distance → square island silhouette
        float d = math.max(math.abs(nx), math.abs(ny));

        // S-curve: 0 at centre, 1 at edges
        float va = math.pow(d, falloffStrength);
        float ba = math.pow(falloffShift - falloffShift * d, falloffStrength);
        falloff[index] = va / (va + ba);
    }
}

// ─────────────────────────────────────────────────────────────────────────
// Job 3: Subtract falloff from heights
// ─────────────────────────────────────────────────────────────────────────
[BurstCompile]
public struct ApplyFalloffJob : IJobParallelFor
{
    [ReadOnly]
    public NativeArray<float> falloff;

    // Read-write: result written back into the same array
    public NativeArray<float> heights;

    public void Execute(int index)
    {
        heights[index] = math.saturate(heights[index] - falloff[index]);
    }
}