using UnityEngine;

/// <summary>
/// Paints a terrain's splatmap (texture blend) based on height and slope rules.
///
/// Setup
/// ─────
/// 1. Create asset: Assets > Create > ProceduralWorld > Terrain Texturer
/// 2. Add entries to the Layers array. Order matters — lower entries can override higher ones.
///    A good starter stack (bottom to top):
///      Layer 0 – Water/Sand  minH=0.00  maxH=0.15  maxSlope=10
///      Layer 1 – Grass       minH=0.10  maxH=0.50  maxSlope=35
///      Layer 2 – Rock        minH=0.20  maxH=0.80  maxSlope=90  (slope drives this)
///      Layer 3 – Snow        minH=0.65  maxH=1.00  maxSlope=45
///
/// Each TerrainLayer asset needs its Diffuse texture and tiling set up.
///
/// Blending
/// ────────
/// Each pixel computes a weight per layer based on:
///   • How close the normalised height is to the layer's [minH, maxH] window
///   • Whether the slope is below maxSlope (hard cut + 10° blend zone)
/// Weights are then normalised so they always sum to 1.
/// </summary>
[CreateAssetMenu(fileName = "TerrainTexturer", menuName = "ProceduralWorld/Terrain Texturer")]
public class TerrainTexturer : ScriptableObject
{
    // ─────────────────────────────────────────────
    // Layer definition
    // ─────────────────────────────────────────────
    [System.Serializable]
    public class TextureLayer
    {
        [Tooltip("The TerrainLayer asset (contains texture + tiling settings).")]
        public TerrainLayer terrainLayer;

        [Tooltip("Normalised height where this layer starts appearing (0 = sea level, 1 = max height).")]
        [Range(0f, 1f)] public float minHeight = 0f;

        [Tooltip("Normalised height where this layer stops appearing.")]
        [Range(0f, 1f)] public float maxHeight = 1f;

        [Tooltip("Maximum terrain slope (degrees) at which this layer appears. Rock typically uses 90.")]
        [Range(0f, 90f)] public float maxSlope = 90f;

        [Tooltip(
            "Extra height range added around minH/maxH for soft blending between adjacent layers.\n" +
            "0.05 – 0.15 avoids harsh altitude lines.")]
        [Range(0f, 0.3f)] public float blendRange = 0.08f;

        [Tooltip("Contribution multiplier. Useful to push rock to dominate steep faces.")]
        [Range(0f, 2f)] public float weight = 1f;
    }

    [Header("Texture Layers (ordered bottom to top by height)")]
    public TextureLayer[] layers;

    // ─────────────────────────────────────────────
    // Public API
    // ─────────────────────────────────────────────

    /// <summary>
    /// Paints the splatmap on <paramref name="data"/> using height and slope rules.
    /// Call this after TerrainData.SetHeights() and component assignment.
    /// </summary>
    public void Paint(Terrain terrain, TerrainData data, WorldSettings settings)
    {
        if (layers == null || layers.Length == 0)
        {
            Debug.LogWarning("[TerrainTexturer] No layers configured — skipping paint.");
            return;
        }

        // Assign terrain layers to the TerrainData
        var terrainLayers = new TerrainLayer[layers.Length];
        for (int i = 0; i < layers.Length; i++)
        {
            if (layers[i].terrainLayer == null)
                Debug.LogError($"[TerrainTexturer] Layer {i} has no TerrainLayer asset assigned.");
            terrainLayers[i] = layers[i].terrainLayer;
        }
        data.terrainLayers = terrainLayers;

        int res   = settings.alphamapResolution;
        int count = layers.Length;
        float[,,] alphas = new float[res, res, count];

        float terrainH = settings.terrainHeight;
        float[] weights = new float[count];

        for (int row = 0; row < res; row++)
        {
            for (int col = 0; col < res; col++)
            {
                // Normalised UV in [0, 1] for this alphamap texel
                float u = (float)col / (res - 1);
                float v = (float)row / (res - 1);

                // Height normalised to [0, 1]  (GetInterpolatedHeight returns world units)
                float height = data.GetInterpolatedHeight(u, v) / terrainH;

                // Slope in degrees [0, 90]
                float slope = data.GetSteepness(u, v);

                ComputeWeights(height, slope, weights, count);

                for (int i = 0; i < count; i++)
                    alphas[row, col, i] = weights[i];
            }
        }

        data.SetAlphamaps(0, 0, alphas);
    }

    // ─────────────────────────────────────────────
    // Private
    // ─────────────────────────────────────────────

    void ComputeWeights(float height, float slope, float[] weights, int count)
    {
        float total = 0f;

        for (int i = 0; i < count; i++)
        {
            var l = layers[i];

            // ── Height blend ──────────────────────────────────────────────────
            // Full weight inside [minH, maxH], fades over blendRange at each edge.
            float halfRange = (l.maxHeight - l.minHeight) * 0.5f + l.blendRange;
            float centre    = (l.minHeight + l.maxHeight) * 0.5f;
            float hDist     = Mathf.Abs(height - centre);
            float hBlend    = 1f - Mathf.Clamp01((hDist - (l.maxHeight - l.minHeight) * 0.5f) / Mathf.Max(l.blendRange, 0.001f));

            // ── Slope blend ────────────────────────────────────────────────────
            // Fades to 0 over a 10-degree transition zone above maxSlope.
            float sBlend = 1f - Mathf.Clamp01((slope - l.maxSlope) / 10f);

            weights[i] = hBlend * sBlend * l.weight;
            total     += weights[i];
        }

        // ── Normalise ──────────────────────────────────────────────────────────
        if (total > 1e-6f)
        {
            float inv = 1f / total;
            for (int i = 0; i < count; i++)
                weights[i] *= inv;
        }
        else
        {
            // No layer matched — fall back to the first layer (should be a base/sand)
            for (int i = 0; i < count; i++) weights[i] = 0f;
            weights[0] = 1f;
        }
    }
}