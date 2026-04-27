using System.Collections;
using System.Collections.Generic;
using UnityEngine;
using Unity.Collections;
using Unity.Jobs;

/// <summary>
/// Orchestrates async procedural generation of a grid of terrain tiles.
///
/// Three-phase pipeline
/// ────────────────────
/// Phase A  – Burst jobs for all tiles are scheduled simultaneously and run
///            on worker threads in parallel. The main thread is fully free.
///
/// Phase B  – The coroutine yields every frame until ALL jobs complete, then
///            applies heightmaps to TerrainData one tile per frame (avoids
///            a large spike of SetHeights calls in a single frame).
///
/// Phase C  – SetNeighbors + seam StitchEdge, then WaterPlane spawned.
///
/// Setup
/// ─────
/// 1. Create an empty GameObject → add this component.
/// 2. Assign WorldSettings, TerrainTexturer, TilePrefab, and (optionally)
///    the WaterPlanePrefab (or leave blank to auto-create a water mesh).
/// 3. TilePrefab: empty GO with Terrain + TerrainCollider + TerrainGenerator.
/// 4. Hit Play.
/// </summary>
public class TerrainChunkManager : MonoBehaviour
{
    // ─────────────────────────────────────────────
    // Inspector
    // ─────────────────────────────────────────────
    [Header("References")]
    public WorldSettings   settings;
    public TerrainTexturer texturer;

    [Tooltip("Prefab with Terrain + TerrainCollider + TerrainGenerator.")]
    public GameObject tilePrefab;

    [Tooltip("Optional: assign a custom WaterPlane prefab. Leave null to auto-generate one.")]
    public GameObject waterPlanePrefab;

    [Header("Debug")]
    public bool logTiming = true;

    // ─────────────────────────────────────────────
    // Runtime
    // ─────────────────────────────────────────────
    TerrainGenerator[,] _chunks;
    bool _ready;

    public bool IsReady => _ready;

    // ─────────────────────────────────────────────
    // Unity lifecycle
    // ─────────────────────────────────────────────
    void Start()
    {
        if (settings  == null) { Debug.LogError("[ChunkManager] WorldSettings not assigned.");  return; }
        if (tilePrefab == null) { Debug.LogError("[ChunkManager] TilePrefab not assigned.");     return; }
        StartCoroutine(GenerateWorld());
    }

    void OnDestroy()
    {
        // Safety: dispose any live NativeArrays if the scene is stopped mid-generation
        if (_chunks == null) return;
        foreach (var gen in _chunks)
            gen?.DisposeNative();
    }

    // ─────────────────────────────────────────────
    // Main pipeline coroutine
    // ─────────────────────────────────────────────
    IEnumerator GenerateWorld()
    {
        float t0 = Time.realtimeSinceStartup;
        int gw = settings.gridWidth;
        int gh = settings.gridHeight;
        _chunks = new TerrainGenerator[gw, gh];

        // ══════════════════════════════════════════════════════════════════
        // PHASE A — Schedule all Burst jobs simultaneously.
        //           Worker threads do all noise + falloff computation.
        //           Main thread returns to Unity immediately after this loop.
        // ══════════════════════════════════════════════════════════════════
        if (logTiming) Debug.Log($"[ChunkManager] Phase A — scheduling {gw * gh} tile jobs...");

        // Collect handles for all tiles so we can combine them into one wait
        var allHandles = new List<JobHandle>(gw * gh);

        for (int ty = 0; ty < gh; ty++)
        {
            for (int tx = 0; tx < gw; tx++)
            {
                GameObject go = Instantiate(tilePrefab, transform);
                var gen = go.GetComponent<TerrainGenerator>();

                if (gen == null)
                {
                    Debug.LogError("[ChunkManager] TilePrefab is missing TerrainGenerator.");
                    yield break;
                }

                gen.Initialise(settings, texturer, tx, ty);
                allHandles.Add(gen.ScheduleCompute());
                _chunks[tx, ty] = gen;
            }
        }

        // Combine all tile handles into one — we wait on this single handle
        // NativeArray<JobHandle> version works on Unity 2019.3+
        var handlesNative = new NativeArray<JobHandle>(allHandles.Count, Allocator.Temp);
        for (int i = 0; i < allHandles.Count; i++) handlesNative[i] = allHandles[i];
        JobHandle combined = JobHandle.CombineDependencies(handlesNative);
        handlesNative.Dispose();

        // ══════════════════════════════════════════════════════════════════
        // PHASE B — Yield every frame until all worker threads finish.
        //           Main thread stays completely responsive during this wait.
        // ══════════════════════════════════════════════════════════════════
        if (logTiming) Debug.Log("[ChunkManager] Phase B — waiting for worker threads...");

        while (!combined.IsCompleted)
            yield return null;

        combined.Complete(); // required even when IsCompleted is true

        float tJobs = Time.realtimeSinceStartup;
        if (logTiming)
            Debug.Log($"[ChunkManager] All Burst jobs done in {tJobs - t0:F2}s. Applying heights...");

        // Apply heightmaps one tile per frame (avoids a single-frame spike)
        for (int ty = 0; ty < gh; ty++)
        {
            for (int tx = 0; tx < gw; tx++)
            {
                _chunks[tx, ty].ApplyHeightmap();  // managed array + SetHeights
                _chunks[tx, ty].Finalise();        // shader, textures, LOD
                yield return null;
            }
        }

        // ══════════════════════════════════════════════════════════════════
        // PHASE C — Unity neighbour links + seam stitching
        // ══════════════════════════════════════════════════════════════════
        if (logTiming) Debug.Log("[ChunkManager] Phase C — linking neighbours and stitching seams...");

        for (int ty = 0; ty < gh; ty++)
        {
            for (int tx = 0; tx < gw; tx++)
            {
                Terrain t      = _chunks[tx, ty].TerrainComponent;
                Terrain left   = tx > 0     ? _chunks[tx-1, ty  ].TerrainComponent : null;
                Terrain top    = ty < gh-1  ? _chunks[tx,   ty+1].TerrainComponent : null;
                Terrain right  = tx < gw-1  ? _chunks[tx+1, ty  ].TerrainComponent : null;
                Terrain bottom = ty > 0     ? _chunks[tx,   ty-1].TerrainComponent : null;
                t.SetNeighbors(left, top, right, bottom);
            }
        }

        yield return null;

        for (int ty = 0; ty < gh; ty++)
        {
            for (int tx = 0; tx < gw; tx++)
            {
                if (tx < gw - 1)
                    _chunks[tx, ty].StitchEdge(_chunks[tx+1, ty], TerrainGenerator.EdgeDirection.Right);
                if (ty < gh - 1)
                    _chunks[tx, ty].StitchEdge(_chunks[tx, ty+1], TerrainGenerator.EdgeDirection.Top);
            }
        }

        // ══════════════════════════════════════════════════════════════════
        // PHASE D — Water plane
        // ══════════════════════════════════════════════════════════════════
        if (settings.enableWater)
        {
            SpawnWater();
            yield return null;
        }

        _ready = true;
        float elapsed = Time.realtimeSinceStartup - t0;
        if (logTiming)
            Debug.Log($"[ChunkManager] World ready in {elapsed:F2}s — {gw * gh} tiles.");
    }

    // ─────────────────────────────────────────────
    // Water
    // ─────────────────────────────────────────────

    void SpawnWater()
    {
        if (waterPlanePrefab != null)
        {
            var go = Instantiate(waterPlanePrefab, transform);
            go.transform.position = new Vector3(0f, settings.waterHeight, 0f);
            go.name = "WaterPlane";
            if (logTiming) Debug.Log("[ChunkManager] Water prefab spawned.");
            return;
        }

        // Auto-generate a water plane
        var water = new GameObject("WaterPlane");
        water.transform.SetParent(transform);
        water.AddComponent<WaterPlane>().Initialise(settings);
    }

    // ─────────────────────────────────────────────
    // Public query API (used by future phases)
    // ─────────────────────────────────────────────

    /// <summary>Returns the TerrainGenerator at a world XZ position, or null.</summary>
    public TerrainGenerator GetChunkAt(Vector3 worldPos)
    {
        int cx = Mathf.FloorToInt(worldPos.x / settings.terrainWidth);
        int cy = Mathf.FloorToInt(worldPos.z / settings.terrainLength);
        if (cx < 0 || cy < 0 || cx >= settings.gridWidth || cy >= settings.gridHeight) return null;
        return _chunks[cx, cy];
    }

    /// <summary>Samples terrain height (world Y) at a world XZ position.</summary>
    public float GetHeightAt(Vector3 worldPos)
    {
        var chunk = GetChunkAt(worldPos);
        return chunk == null ? 0f : chunk.TerrainComponent.SampleHeight(worldPos);
    }

    /// <summary>Returns the terrain normal at a world XZ position.</summary>
    public Vector3 GetNormalAt(Vector3 worldPos)
    {
        var chunk = GetChunkAt(worldPos);
        if (chunk == null) return Vector3.up;
        Vector3 origin = chunk.transform.position;
        float u = (worldPos.x - origin.x) / settings.terrainWidth;
        float v = (worldPos.z - origin.z) / settings.terrainLength;
        return chunk.TerrainData.GetInterpolatedNormal(u, v);
    }

    /// <summary>
    /// Returns the normalised height [0,1] at worldPos.
    /// Used by Phase 2 biome classifier and Phase 3 city site selection.
    /// </summary>
    public float GetNormalisedHeightAt(Vector3 worldPos)
    {
        return GetHeightAt(worldPos) / settings.terrainHeight;
    }
}