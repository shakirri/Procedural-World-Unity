using UnityEngine;
using UnityEngine.Rendering;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;

/// <summary>
/// Generates one terrain tile using a three-phase async pipeline:
///
///   Phase A  ScheduleCompute()   → schedules Burst jobs on worker threads
///                                   returns JobHandle — caller MUST wait for it
///   Phase B  ApplyHeightmap()    → main thread: copies computed heights into TerrainData
///   Phase C  Finalise()          → main thread: assigns shader, textures, LOD settings
///
/// TerrainChunkManager drives all three phases across the entire tile grid.
/// Call Generate() only for a standalone single tile (blocks main thread for that tile).
///
/// Memory lifecycle
/// ────────────────
/// ScheduleCompute allocates NativeArrays (Persistent allocator).
/// ApplyHeightmap disposes them after copying into the managed float[,].
/// If generation is cancelled before ApplyHeightmap, call DisposeNative() manually.
/// </summary>
[RequireComponent(typeof(Terrain))]
[RequireComponent(typeof(TerrainCollider))]
public class TerrainGenerator : MonoBehaviour
{
    // ─────────────────────────────────────────────
    // Inspector
    // ─────────────────────────────────────────────
    [Header("References")]
    public WorldSettings   settings;
    public TerrainTexturer texturer;

    [Header("Grid Position")]
    public int tileX;
    public int tileY;

    // ─────────────────────────────────────────────
    // State
    // ─────────────────────────────────────────────
    Terrain    _terrain;
    TerrainData _data;
    bool       _generated;

    // NativeArrays live from ScheduleCompute → ApplyHeightmap
    NativeArray<float>  _heights;
    NativeArray<float>  _falloff;

    public Terrain     TerrainComponent => _terrain;
    public TerrainData TerrainData      => _data;
    public bool        IsGenerated      => _generated;

    // ─────────────────────────────────────────────
    // Public API
    // ─────────────────────────────────────────────

    public void Initialise(WorldSettings ws, TerrainTexturer tex, int tx, int ty)
    {
        settings = ws;
        texturer = tex;
        tileX    = tx;
        tileY    = ty;
    }

    /// <summary>
    /// Phase A — Schedules Burst jobs on worker threads.
    /// Creates TerrainData and positions the GameObject (main-thread safe, instant).
    /// Returns a JobHandle — TerrainChunkManager yields until it completes.
    /// </summary>
    public JobHandle ScheduleCompute(JobHandle dependency = default)
    {
        _terrain = GetComponent<Terrain>();
        var col  = GetComponent<TerrainCollider>();

        _data = new TerrainData();
        _data.heightmapResolution = settings.heightmapResolution;
        _data.size = new Vector3(settings.terrainWidth, settings.terrainHeight, settings.terrainLength);
        _data.alphamapResolution  = settings.alphamapResolution;

        transform.position = new Vector3(
            tileX * settings.terrainWidth, 0f, tileY * settings.terrainLength);
        gameObject.name = $"Terrain_{tileX}_{tileY}";

        // Assign data immediately so collider is ready during generation
        _terrain.terrainData = _data;
        col.terrainData      = _data;

        int res   = settings.heightmapResolution;
        int total = res * res;

        _heights = new NativeArray<float>(total, Allocator.Persistent);

        // ── Build per-octave offsets from seed (deterministic) ────────────────
        var prng    = new System.Random(settings.seed);
        var offsets = new NativeArray<float2>(settings.octaves, Allocator.TempJob);
        for (int i = 0; i < settings.octaves; i++)
        {
            offsets[i] = new float2(
                prng.Next(-100000, 100000) + settings.noiseOffset.x,
                prng.Next(-100000, 100000) + settings.noiseOffset.y);
        }

        // ── Schedule noise job ────────────────────────────────────────────────
        var noiseJob = new NoiseComputeJob
        {
            resolution    = res,
            tileX         = tileX,
            tileY         = tileY,
            noiseScale    = settings.noiseScale,
            octaves       = settings.octaves,
            persistence   = settings.persistence,
            lacunarity    = settings.lacunarity,
            maxAmplitude  = ComputeMaxAmplitude(settings.octaves, settings.persistence),
            octaveOffsets = offsets,
            heights       = _heights
        };

        // innerloopBatchCount: 64 is a good balance for heightmap work
        JobHandle noiseHandle = noiseJob.Schedule(total, 64, dependency);

        // TempJob array auto-disposed when noiseHandle completes
        offsets.Dispose(noiseHandle);

        // ── Optionally chain falloff jobs ─────────────────────────────────────
        if (!settings.useFalloff)
            return noiseHandle;

        _falloff = new NativeArray<float>(total, Allocator.Persistent);

        var falloffJob = new FalloffComputeJob
        {
            resolution      = res,
            tileX           = tileX,
            tileY           = tileY,
            totalCols       = settings.gridWidth  * (res - 1),
            totalRows       = settings.gridHeight * (res - 1),
            falloffStrength = settings.falloffStrength,
            falloffShift    = settings.falloffShift,
            falloff         = _falloff
        };

        // Falloff is independent of noise, so run in parallel with noiseJob
        JobHandle falloffHandle = falloffJob.Schedule(total, 64, dependency);

        // Combine: ApplyFalloffJob needs BOTH to finish first
        JobHandle bothDone = JobHandle.CombineDependencies(noiseHandle, falloffHandle);

        var applyJob = new ApplyFalloffJob { falloff = _falloff, heights = _heights };
        JobHandle applyHandle = applyJob.Schedule(total, 64, bothDone);

        // Schedule falloff array disposal after ApplyFalloffJob finishes
        _falloff.Dispose(applyHandle);

        return applyHandle;
    }

    /// <summary>
    /// Phase B — Main thread only. Call AFTER the JobHandle from ScheduleCompute is complete.
    /// Copies the computed heights from the NativeArray into TerrainData.
    /// Runs erosion synchronously if enabled (will be moved to Jobs in Phase 5).
    /// </summary>
    public void ApplyHeightmap()
    {
        int res = settings.heightmapResolution;

        // Convert flat NativeArray → float[row, col] that SetHeights expects
        float[,] heights2D = new float[res, res];
        for (int i = 0; i < res * res; i++)
            heights2D[i / res, i % res] = _heights[i];

        _heights.Dispose();

        // Erosion runs here on the managed array (main thread — Phase 5 will job-ify this)
        if (settings.applyErosion)
            ErosionPass.Apply(heights2D, res, settings);

        _data.SetHeights(0, 0, heights2D);
    }

    /// <summary>
    /// Phase C — Main thread. Assigns the render pipeline shader, LOD settings,
    /// and paints the texture splatmap.
    /// Call AFTER ApplyHeightmap().
    /// </summary>
    public void Finalise()
    {
        AssignTerrainMaterial();

        _terrain.heightmapPixelError = 8f;
        _terrain.basemapDistance     = 1200f;
        _terrain.drawInstanced       = true;
        _terrain.shadowCastingMode   = ShadowCastingMode.TwoSided;

        if (texturer != null)
            texturer.Paint(_terrain, _data, settings);
        else
            ApplyFallbackTexture();

        _generated = true;
    }

    /// <summary>
    /// Convenience method for single-tile use. Blocks the calling thread.
    /// Do NOT use in TerrainChunkManager — that drives the async pipeline.
    /// </summary>
    public void Generate()
    {
        JobHandle handle = ScheduleCompute();
        handle.Complete();      // block until worker threads finish
        ApplyHeightmap();
        Finalise();
    }

    /// <summary>
    /// Safety disposal — call if generation is interrupted before ApplyHeightmap().
    /// </summary>
    public void DisposeNative()
    {
        if (_heights.IsCreated) _heights.Dispose();
        if (_falloff.IsCreated) _falloff.Dispose();
    }

    // ─────────────────────────────────────────────
    // Seam stitching
    // ─────────────────────────────────────────────

    public enum EdgeDirection { Right, Top }

    /// <summary>
    /// Copies the touching edge of <paramref name="neighbour"/> into this tile's
    /// heightmap. Call after ApplyHeightmap() on both tiles.
    ///
    /// GetHeights(xBase, yBase, width, height) → float[height, width]
    ///   width  = column count (X axis)
    ///   height = row    count (Z axis)
    /// yBase=0 = south edge; yBase=res-1 = north edge.
    /// </summary>
    public void StitchEdge(TerrainGenerator neighbour, EdgeDirection dir)
    {
        if (!_generated || !neighbour.IsGenerated)
        {
            Debug.LogError("[TerrainGenerator] StitchEdge called before both tiles are generated.");
            return;
        }

        int res = settings.heightmapResolution;

        switch (dir)
        {
            case EdgeDirection.Right:
            {
                // Their left column (x=0, width=1, height=res) → our right column (x=res-1)
                float[,] theirLeftColumn = neighbour._data.GetHeights(0, 0, 1, res);
                _data.SetHeights(res - 1, 0, theirLeftColumn);
                break;
            }
            case EdgeDirection.Top:
            {
                // Their bottom row (y=0, width=res, height=1) → our top row (y=res-1)
                float[,] theirBottomRow = neighbour._data.GetHeights(0, 0, res, 1);
                _data.SetHeights(0, res - 1, theirBottomRow);
                break;
            }
        }
    }

    // ─────────────────────────────────────────────
    // Private helpers
    // ─────────────────────────────────────────────

    static float ComputeMaxAmplitude(int octaves, float persistence)
    {
        float maxAmp = 0f, amplitude = 1f;
        for (int i = 0; i < octaves; i++) { maxAmp += amplitude; amplitude *= persistence; }
        return Mathf.Max(maxAmp, 1e-6f);
    }

    void AssignTerrainMaterial()
    {
        if (GraphicsSettings.currentRenderPipeline == null) return;

        string pipeline = GraphicsSettings.currentRenderPipeline.GetType().Name;
        string shaderName = pipeline.Contains("Universal") || pipeline.Contains("URP")
            ? "Universal Render Pipeline/Terrain/Lit"
            : pipeline.Contains("HighDefinition") || pipeline.Contains("HDRP")
                ? "HDRP/TerrainLit"
                : null;

        if (shaderName == null)
        {
            Debug.LogWarning($"[TerrainGenerator] Unknown pipeline '{pipeline}'. Assign material manually.");
            return;
        }

        Shader shader = Shader.Find(shaderName);
        if (shader == null)
        {
            Debug.LogError($"[TerrainGenerator] Shader '{shaderName}' not found.\n" +
                           "Add it to Project Settings > Graphics > Always Included Shaders.");
            return;
        }

        _terrain.materialTemplate = new Material(shader);
    }

    void ApplyFallbackTexture()
    {
        Texture2D tex    = new Texture2D(4, 4, TextureFormat.RGBA32, false);
        Color[]   pixels = new Color[16];
        for (int i = 0; i < 16; i++) pixels[i] = new Color(0.45f, 0.55f, 0.35f);
        tex.SetPixels(pixels);
        tex.Apply();

        _data.terrainLayers = new TerrainLayer[]
        {
            new TerrainLayer { diffuseTexture = tex, tileSize = new Vector2(15f, 15f) }
        };
    }
}