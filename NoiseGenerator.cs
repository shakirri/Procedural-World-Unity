using UnityEngine;

/// <summary>
/// Pure-static noise utility. No MonoBehaviour dependency.
///
/// ═══════════════════════════════════════════════════════════════════
/// ROOT CAUSE OF SEAM HEIGHT MISMATCHES — and how it's fixed here
/// ═══════════════════════════════════════════════════════════════════
/// The previous version normalised each tile independently using its own
/// local min/max. That means:
///
///   Tile A raw noise range: [-1.8, 2.1]  →  maps 0.5 → 0.619
///   Tile B raw noise range: [-0.9, 1.6]  →  maps 0.5 → 0.560
///
/// The shared seam sample has raw value 0.5 in BOTH tiles (because we use
/// world-space coords), but after independent normalisation it becomes two
/// different heights. StitchEdge then hard-copies one over the other —
/// leaving a cliff exactly at the tile boundary.
///
/// FIX: Use a GLOBAL, DETERMINISTIC normalisation range computed purely
/// from the noise parameters (octaves + persistence). It's the same
/// number for every tile, so raw value 0.5 → the same [0,1] value everywhere.
///
/// Global amplitude range
/// ──────────────────────
/// Each octave contributes ±amplitude where amplitude halves each layer:
///   layer 0: ±1
///   layer 1: ±persistence
///   layer 2: ±persistence²
///   ...
///
/// Maximum possible raw noise = geometric series sum:
///   maxAmp = Σ persistence^i  for i = 0..octaves-1
///          = (1 - persistence^octaves) / (1 - persistence)
///
/// This gives a fixed symmetric range [-maxAmp, +maxAmp] for all tiles.
/// Normalised value = (raw + maxAmp) / (2 * maxAmp)
///
/// Seam-stitching guarantee (unchanged)
/// ─────────────────────────────────────
/// Each tile samples noise at world-space coordinates:
///   worldX = tileX * (resolution - 1) + localX
///   worldZ = tileY * (resolution - 1) + localZ
///
/// The (resolution - 1) stride means adjacent tiles share exactly one
/// edge column/row, so noise values are bit-identical at seams.
/// Combined with global normalisation, StitchEdge is now purely a
/// float-drift safety net rather than a patch for differing values.
/// </summary>
public static class NoiseGenerator
{
    // ─────────────────────────────────────────────
    // Public API
    // ─────────────────────────────────────────────

    /// <summary>
    /// Generates a normalised [0, 1] noise heightmap for a single tile.
    /// Output is indexed [row, col] = [z, x] to match Unity's SetHeights convention.
    /// </summary>
    /// <param name="resolution">Heightmap resolution (e.g. 513). Must be 2^n+1.</param>
    /// <param name="tileX">Tile column in the world grid (0-based).</param>
    /// <param name="tileY">Tile row    in the world grid (0-based).</param>
    /// <param name="settings">Shared world settings asset.</param>
    public static float[,] GenerateNoiseMap(
        int resolution, int tileX, int tileY, WorldSettings settings)
    {
        float[,] map = new float[resolution, resolution];

        // Per-octave random offsets derived from the master seed
        System.Random prng = new System.Random(settings.seed);
        Vector2[] octaveOffsets = new Vector2[settings.octaves];
        for (int i = 0; i < settings.octaves; i++)
        {
            float ox = prng.Next(-100000, 100000) + settings.noiseOffset.x;
            float oy = prng.Next(-100000, 100000) + settings.noiseOffset.y;
            octaveOffsets[i] = new Vector2(ox, oy);
        }

        // ── GLOBAL normalisation range ─────────────────────────────────────────
        // Computed once from noise params — identical for every tile.
        // Prevents per-tile drift that causes seam height mismatches.
        float maxAmplitude = ComputeMaxAmplitude(settings.octaves, settings.persistence);

        for (int row = 0; row < resolution; row++)       // row → world Z
        {
            for (int col = 0; col < resolution; col++)   // col → world X
            {
                float amplitude  = 1f;
                float frequency  = 1f;
                float noiseValue = 0f;

                // World-space sample coordinates (seam-safe — see class header)
                float worldCol = tileX * (resolution - 1) + col;
                float worldRow = tileY * (resolution - 1) + row;

                for (int o = 0; o < settings.octaves; o++)
                {
                    float sampleX = worldCol / settings.noiseScale * frequency + octaveOffsets[o].x;
                    float sampleY = worldRow / settings.noiseScale * frequency + octaveOffsets[o].y;

                    // Map Perlin [0,1] → [-1,1] so octaves can cancel as well as reinforce
                    float perlin  = Mathf.PerlinNoise(sampleX, sampleY) * 2f - 1f;
                    noiseValue   += perlin * amplitude;

                    amplitude *= settings.persistence;
                    frequency *= settings.lacunarity;
                }

                // ── Global normalisation (key fix) ────────────────────────────
                // Maps raw [-maxAmplitude, +maxAmplitude] → [0, 1] using the
                // same formula for every tile, so shared-edge samples are identical.
                map[row, col] = Mathf.Clamp01((noiseValue + maxAmplitude) / (2f * maxAmplitude));
            }
        }

        return map;
    }

    /// <summary>
    /// Generates a falloff map for one tile, centred on the entire world.
    /// Values near world edges → 1.0 (will be subtracted, lowering terrain).
    /// Centre of the world → 0.0 (no subtraction).
    /// </summary>
    public static float[,] GenerateFalloffMap(
        int resolution, int tileX, int tileY, WorldSettings settings)
    {
        float[,] map = new float[resolution, resolution];

        // Total world sample extents (shared-edge stride)
        int totalCols = settings.gridWidth  * (resolution - 1);
        int totalRows = settings.gridHeight * (resolution - 1);

        for (int row = 0; row < resolution; row++)
        {
            for (int col = 0; col < resolution; col++)
            {
                float worldCol = tileX * (resolution - 1) + col;
                float worldRow = tileY * (resolution - 1) + row;

                // Normalise world position to [-1, 1]
                float nx = (worldCol / totalCols) * 2f - 1f;
                float ny = (worldRow / totalRows) * 2f - 1f;

                // Chebyshev distance from world centre → square island shape
                float d = Mathf.Max(Mathf.Abs(nx), Mathf.Abs(ny));

                map[row, col] = EvaluateFalloff(d, settings.falloffStrength, settings.falloffShift);
            }
        }

        return map;
    }

    // ─────────────────────────────────────────────
    // Private helpers
    // ─────────────────────────────────────────────

    /// <summary>
    /// Maximum possible raw noise value for given octave/persistence settings.
    /// This is the sum of a geometric series: Σ persistence^i for i = 0..octaves-1.
    /// Using the full summation rather than the closed form handles
    /// edge cases where persistence == 1 (would cause a divide-by-zero).
    /// </summary>
    static float ComputeMaxAmplitude(int octaves, float persistence)
    {
        float maxAmp   = 0f;
        float amplitude = 1f;
        for (int i = 0; i < octaves; i++)
        {
            maxAmp    += amplitude;
            amplitude *= persistence;
        }
        return Mathf.Max(maxAmp, 1e-6f); // guard against zero
    }

    /// <summary>
    /// Smooth S-curve falloff.
    /// Produces 0 near centre and approaches 1 near edges.
    /// Formula: x^a / (x^a + (b - b*x)^a)
    /// </summary>
    static float EvaluateFalloff(float value, float a, float b)
    {
        float va = Mathf.Pow(value, a);
        float ba = Mathf.Pow(b - b * value, a);
        return va / (va + ba);
    }
}