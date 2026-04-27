using UnityEngine;

/// <summary>
/// ScriptableObject that holds every world-generation parameter.
/// Create via: Assets > Create > ProceduralWorld > World Settings
/// </summary>
[CreateAssetMenu(fileName = "WorldSettings", menuName = "ProceduralWorld/World Settings")]
public class WorldSettings : ScriptableObject
{
    // ─────────────────────────────────────────────
    // World grid
    // ─────────────────────────────────────────────
    [Header("World Grid")]
    [Tooltip("Number of terrain tiles along X.")]
    public int gridWidth  = 4;

    [Tooltip("Number of terrain tiles along Z.")]
    public int gridHeight = 4;

    [Tooltip("Heightmap samples per tile side. MUST be 2^n+1 (e.g. 65, 129, 257, 513).")]
    public int heightmapResolution = 513;

    [Tooltip("Splatmap resolution per tile.")]
    public int alphamapResolution  = 512;

    [Tooltip("World-unit width of each tile along X.")]
    public float terrainWidth  = 512f;

    [Tooltip("Maximum terrain height in world units.")]
    public float terrainHeight = 250f;

    [Tooltip("World-unit depth of each tile along Z.")]
    public float terrainLength = 512f;

    // ─────────────────────────────────────────────
    // Noise
    // ─────────────────────────────────────────────
    [Header("Noise")]
    [Tooltip("Master seed. Same seed → identical world every run.")]
    public int seed = 42;

    [Tooltip("Scale of the noise sample space. Larger = zoomed-out gentler features.")]
    public float noiseScale = 300f;

    [Tooltip("Number of noise octaves stacked.")]
    [Range(1, 10)]
    public int octaves = 6;

    [Tooltip("How much each successive octave contributes. 0.5 = each halves in strength.")]
    [Range(0f, 1f)]
    public float persistence = 0.5f;

    [Tooltip("How much each successive octave increases in frequency.")]
    [Range(1f, 4f)]
    public float lacunarity = 2f;

    [Tooltip("Global offset applied to the noise sample space.")]
    public Vector2 noiseOffset = Vector2.zero;

    // ─────────────────────────────────────────────
    // Falloff
    // ─────────────────────────────────────────────
    [Header("Falloff (Island Shape)")]
    public bool useFalloff = true;

    [Range(1f, 10f)]
    public float falloffStrength = 3f;

    [Range(1f, 5f)]
    public float falloffShift = 2.2f;

    // ─────────────────────────────────────────────
    // Erosion
    // ─────────────────────────────────────────────
    [Header("Erosion (optional — runs synchronously)")]
    public bool applyErosion = false;

    [Tooltip("Erosion drop count. 50 000 is a cheap starting point for 513-res tiles.")]
    public int erosionIterations = 50000;

    // ─────────────────────────────────────────────
    // Water
    // ─────────────────────────────────────────────
    [Header("Water")]
    [Tooltip("Enable a flat water plane across the whole world.")]
    public bool enableWater = true;

    [Tooltip(
        "Water surface height in world units (absolute Y).\n" +
        "A good starting value is terrainHeight * 0.12 (≈ 30 for terrainHeight=250).")]
    public float waterHeight = 30f;

    [Tooltip("Tiling of the water texture in world units per tile repeat.")]
    public float waterTextureTiling = 64f;

    [Tooltip("Water colour and alpha (A controls transparency, 0=fully transparent).")]
    public Color waterColor = new Color(0.15f, 0.38f, 0.65f, 0.78f);

    // ─────────────────────────────────────────────
    // Computed helpers
    // ─────────────────────────────────────────────
    public float WorldWidth  => gridWidth  * terrainWidth;
    public float WorldLength => gridHeight * terrainLength;

    void OnValidate()
    {
        noiseScale    = Mathf.Max(noiseScale,   1f);
        terrainWidth  = Mathf.Max(terrainWidth,  1f);
        terrainHeight = Mathf.Max(terrainHeight, 1f);
        terrainLength = Mathf.Max(terrainLength, 1f);
        gridWidth     = Mathf.Max(gridWidth,  1);
        gridHeight    = Mathf.Max(gridHeight, 1);
        waterHeight   = Mathf.Max(waterHeight, 0f);
    }
}