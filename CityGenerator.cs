using System.Collections.Generic;
using UnityEngine;

#if UNITY_EDITOR
using UnityEditor;
using UnityEngine.AI;
#endif

// ─────────────────────────────────────────────────────────────────────────────
//  CityGenerator.cs  –  Universal Procedural City Generator
//  Asset-library agnostic: auto-detects prefab sizes, scales tiles to fit.
// ─────────────────────────────────────────────────────────────────────────────

public class CityGenerator : MonoBehaviour
{
    // ─── Enums ────────────────────────────────────────────────────────────────

    public enum District { Residential, Midtown, Downtown, Industrial }

    // ─── Serialized structs ───────────────────────────────────────────────────

    [System.Serializable]
    public struct RoadPrefabs
    {
        [Tooltip("Straight road segment")]
        public GameObject straight;

        [Tooltip("4-way intersection")]
        public GameObject intersection4Way;

        [Tooltip("3-way / T-intersection")]
        public GameObject intersectionT;

        [Tooltip("90-degree corner / curve")]
        public GameObject corner;

        [Tooltip("Dead-end cap")]
        public GameObject deadEnd;
    }

    [System.Serializable]
    public struct SidewalkPrefabs
    {
        [Tooltip("Straight sidewalk (along road)")]
        public GameObject edge;

        [Tooltip("Outer corner (convex)")]
        public GameObject cornerOuter;

        [Tooltip("Inner corner (concave)")]
        public GameObject cornerInner;

        [Tooltip("Interior / middle of block sidewalk fill")]
        public GameObject fill;
    }

    [System.Serializable]
    public struct GroundPrefabs
    {
        [Tooltip("Ground tile variants (grass, dirt, concrete, etc.) for empty building spaces")]
        public GameObject[] variants;
        [Range(0f, 1f), Tooltip("Chance to spawn a ground tile on an empty building space")]
        public float spawnDensity;
    }

    [System.Serializable]
    public struct DistrictSettings
    {
        public string label;
        [Tooltip("Building prefabs used in this district")]
        public GameObject[] buildingVariants;
        [Range(0f, 1f), Tooltip("Chance a non-sidewalk interior tile spawns a building (vs empty lot)")]
        public float buildingDensity;

        [Header("Street Furniture")]
        public GameObject streetlightPrefab;
        [Range(0f, 1f)] public float streetlightDensity;
        public GameObject trafficSignalPrefab;

        [Header("Foliage (Multiple per tile)")]
        [Tooltip("Grass, bushes, and other foliage variants")]
        public GameObject[] foliagePrefabs;
        [Tooltip("Min/Max items to spawn on a single tile")]
        public Vector2Int foliagePerTile;
        [Range(0f, 1f), Tooltip("Chance the tile has foliage at all")]
        public float foliageChance;

        [Tooltip("Ground tile variants (grass, dirt, concrete) for empty building spaces")]
        public GroundPrefabs groundTiles;
    }

    [System.Serializable]
    public struct CitySettings
    {
        [Tooltip("Number of tile columns (X axis)")]
        public int columns;
        [Tooltip("Number of tile rows (Z axis)")]
        public int rows;
        [Tooltip("Tiles between roads (building block width). blockSize = 4 → road every 5th tile)")]
        public int blockSize;
        [Tooltip("Perlin noise scale for district zones. Lower = bigger zones")]
        [Range(0.01f, 0.5f)]
        public float districtNoiseScale;
        [Tooltip("Random seed. Same seed → same city. 0 = random")]
        public int seed;

        // FIX #5 — Pivot convention setting so center formula is correct for any asset pack.
        // Enable if your asset pack places tile prefab pivots at the CENTER of the tile footprint.
        // Disable if pivots are at a CORNER of the tile footprint.
        [Tooltip("Enable if prefab pivots are at the CENTER of the tile (most modern asset packs). " +
                 "Disable if pivots are at a corner. Affects building placement alignment.")]
        public bool tilePivotAtCenter;
    }

    // ─── Inspector fields ─────────────────────────────────────────────────────

    [Header("Prefabs")]
    public RoadPrefabs roads;
    public SidewalkPrefabs sidewalks;

    [Header("Districts")]
    [Tooltip("Index 0 = Residential, 1 = Midtown, 2 = Downtown, 3 = Industrial")]
    public DistrictSettings[] districts = new DistrictSettings[4];

    [Header("City Settings")]
    public CitySettings settings = new CitySettings
    {
        columns            = 20,
        rows               = 20,
        blockSize          = 4,
        districtNoiseScale = 0.12f,
        seed               = 0,
        tilePivotAtCenter  = true   // safe default for most modern packs
    };

    [Header("Prefab Rotation")]
    [Range(0, 3), Tooltip("Rotate all prefabs by 90° increments (0=0°, 1=90°, 2=180°, 3=270°). " +
                          "Adjust until straight roads run in the correct direction for your asset pack.")]
    public int prefabRotationOffset = 1;

    [Header("Performance")]
    [Tooltip("Apply static batching after generation (editor only)")]
    public bool applyStaticBatching = true;
    [Tooltip("Parent root for all spawned tiles (leave null to use this transform)")]
    public Transform cityRoot;

    // ─── Private state ────────────────────────────────────────────────────────

    private TileType[,] _grid;
    private bool[,]     _occupied;
    private float       _tileSize;
    private Transform   _root;

    // FIX #7 — Per-seed noise offset so district layout varies with seed.
    private Vector2 _noiseOffset;

    // FIX #2 — Cache prefab sizes so each unique prefab is measured only once.
    private Dictionary<GameObject, Vector3> _prefabSizeCache;

    // ─── Tile type enum ───────────────────────────────────────────────────────

    private enum TileType { Building, Sidewalk, Road, Empty }

    // ─── Unity lifecycle ──────────────────────────────────────────────────────

    void Start() => GenerateCity();

    // ─── Public entry point ───────────────────────────────────────────────────

    /// <summary>Call this to (re)generate the city. Safe to call at runtime.</summary>
    public void GenerateCity()
    {
        int usedSeed = settings.seed == 0 ? Random.Range(1, 99999) : settings.seed;
        Random.InitState(usedSeed);
        Debug.Log($"[CityGenerator] Generating with seed {usedSeed}");

        // FIX #7 — Derive a stable noise offset from the seed so district
        // layout is unique per seed. PerlinNoise ignores Random.InitState.
        _noiseOffset = new Vector2(
            (usedSeed * 0.3571f) % 97.3f,
            (usedSeed * 0.7213f) % 91.7f
        );

        // FIX #2 — Reset the size cache each generation so stale data never
        // carries over if prefab assignments change between runs.
        _prefabSizeCache = new Dictionary<GameObject, Vector3>();

        _root = cityRoot != null ? cityRoot : transform;
        ClearChildren(_root);

        // FIX #1 — MeasureTileSize now combines ALL renderers and picks the
        // dominant horizontal axis automatically.
        _tileSize = MeasureTileSize();
        if (_tileSize <= 0f)
        {
            Debug.LogError("[CityGenerator] Could not measure tile size — assign roads.straight prefab.");
            return;
        }

        _grid     = BuildGrid(settings.columns, settings.rows, settings.blockSize);
        _occupied = new bool[settings.columns, settings.rows];

        for (int x = 0; x < settings.columns; x++)
        for (int z = 0; z < settings.rows; z++)
        {
            Vector3          pos      = new Vector3(x * _tileSize, 0, z * _tileSize);
            District         district = GetDistrict(x, z);
            DistrictSettings ds       = GetDistrictSettings(district);

            switch (_grid[x, z])
            {
                case TileType.Road:
                    SpawnRoadTile(x, z, pos);
                    break;

                case TileType.Sidewalk:
                    SpawnSidewalkTile(x, z, pos, district);
                    break;

                case TileType.Building:
                    // FIX #9 — Only spawn ground/foliage when no building was placed,
                    // preventing ground tiles from Z-fighting through building floors.
                    bool buildingPlaced = TrySpawnBuilding(x, z, pos, district);
                    if (!buildingPlaced)
                    {
                        SpawnGroundTile(pos, ds);
                        SpawnScatteredFoliage(pos, ds);
                    }
                    else
                    {
                        SpawnGroundTile(pos, ds); // Optional: spawn a ground tile under the building for consistent grass/road edges
                    }
                    break;

                case TileType.Empty:
                    SpawnGroundTile(pos, ds);
                    SpawnScatteredFoliage(pos, ds);
                    break;
            }
        }

#if UNITY_EDITOR
        if (applyStaticBatching)
        {
            StaticBatchingUtility.Combine(_root.gameObject);
            Debug.Log("[CityGenerator] Static batching applied.");
        }
#endif
    }

    // ─── Grid classification ──────────────────────────────────────────────────

    private TileType[,] BuildGrid(int cols, int rows, int blockSize)
    {
        var grid   = new TileType[cols, rows];
        int stride = blockSize + 1;

        for (int x = 0; x < cols; x++)
        for (int z = 0; z < rows; z++)
        {
            bool isXRoad = (x % stride == 0) || (x == cols - 1);
            bool isZRoad = (z % stride == 0) || (z == rows - 1);

            if (isXRoad || isZRoad)
                grid[x, z] = TileType.Road;
            else if (IsAdjacentToRoad(x, z, cols, rows, stride))
                grid[x, z] = TileType.Sidewalk;
            else
                grid[x, z] = TileType.Building;
        }

        return grid;
    }

    private bool IsAdjacentToRoad(int x, int z, int cols, int rows, int stride)
    {
        int lx = x % stride;
        int lz = z % stride;
        return lx == 1 || lx == stride - 1 || lz == 1 || lz == stride - 1;
    }

    // ─── District assignment ──────────────────────────────────────────────────

    /// <summary>
    /// FIX #7 — Uses _noiseOffset so each seed produces a unique district layout.
    /// Previously PerlinNoise always sampled the same world-space position regardless
    /// of seed because Random.InitState has no effect on Mathf.PerlinNoise.
    /// </summary>
    private District GetDistrict(int x, int z)
    {
        float nx = x * settings.districtNoiseScale + _noiseOffset.x;
        float nz = z * settings.districtNoiseScale + _noiseOffset.y;
        float n  = Mathf.PerlinNoise(nx, nz);

        if (n < 0.25f) return District.Residential;
        if (n < 0.50f) return District.Midtown;
        if (n < 0.75f) return District.Downtown;
        return District.Industrial;
    }

    // ─── Road spawning ────────────────────────────────────────────────────────

    /// <summary>
    /// FIX #8 — Road tiles are now scaled to _tileSize on X and Z so they fill
    /// the grid exactly regardless of native prefab dimensions. Previously roads
    /// were instantiated at scale 1, causing gaps or overlaps with asset packs
    /// whose road tiles are not exactly _tileSize units.
    ///
    /// Bitmask:  Bit 0 (1) = North (z+1) | Bit 1 (2) = East (x+1)
    ///           Bit 2 (4) = South (z-1) | Bit 3 (8) = West (x-1)
    /// </summary>
    private void SpawnRoadTile(int x, int z, Vector3 pos)
    {
        int mask = GetRoadNeighborMask(x, z);
        GetRoadVariant(mask, out GameObject prefab, out float rotY);
        if (prefab == null) return;

        float      finalRotY = rotY + (prefabRotationOffset * 90f);
        GameObject road      = Instantiate(prefab, pos, Quaternion.Euler(0, finalRotY, 0), _root);

        // FIX #8 — Scale the road tile so it fills exactly one grid cell.
        // We measure the prefab's native XZ size and compute the scale needed
        // to reach _tileSize. Y is kept at 1 (road height stays native).
        Vector3 nativeSize = GetPrefabSize(prefab);
        if (nativeSize.x > 0f && nativeSize.z > 0f)
        {
            // When the tile is rotated 90°/270° the local X maps to world Z —
            // swap the scale components so scaling remains correct in world space.
            float sX, sZ;
            bool axisSwapped = IsRotationAxisSwapped(finalRotY);
            if (axisSwapped)
            {
                sX = _tileSize / nativeSize.z;
                sZ = _tileSize / nativeSize.x;
            }
            else
            {
                sX = _tileSize / nativeSize.x;
                sZ = _tileSize / nativeSize.z;
            }
            road.transform.localScale = new Vector3(sX, 1f, sZ);
        }

        // Traffic signal at 4-way intersections
        if (mask == 0b1111)
        {
            DistrictSettings ds = GetDistrictSettings(GetDistrict(x, z));
            if (ds.trafficSignalPrefab != null)
                Instantiate(ds.trafficSignalPrefab, pos, Quaternion.identity, _root);
        }
    }

    private int GetRoadNeighborMask(int x, int z)
    {
        int mask = 0;
        if (IsRoad(x,     z + 1)) mask |= 1;  // North
        if (IsRoad(x + 1, z    )) mask |= 2;  // East
        if (IsRoad(x,     z - 1)) mask |= 4;  // South
        if (IsRoad(x - 1, z    )) mask |= 8;  // West
        return mask;
    }

    private bool IsRoad(int x, int z)
    {
        if (x < 0 || x >= settings.columns || z < 0 || z >= settings.rows) return false;
        return _grid[x, z] == TileType.Road;
    }

    /// <summary>
    /// Maps all 16 bitmask values to a prefab + rotation.
    /// All base rotations assume the straight prefab faces East (+X) at 0°.
    /// The global prefabRotationOffset is then added on top in the caller.
    /// </summary>
    private void GetRoadVariant(int mask, out GameObject prefab, out float rotY)
    {
        prefab = roads.straight;
        rotY   = 0f;

        switch (mask)
        {
            case 0b1111: prefab = roads.intersection4Way; rotY =   0f; break;

            case 0b0111: prefab = roads.intersectionT;    rotY =   0f; break;
            case 0b1110: prefab = roads.intersectionT;    rotY =  90f; break;
            case 0b1101: prefab = roads.intersectionT;    rotY = 180f; break;
            case 0b1011: prefab = roads.intersectionT;    rotY = 270f; break;

            case 0b0101: prefab = roads.straight;         rotY =   0f; break;
            case 0b1010: prefab = roads.straight;         rotY =  90f; break;

            case 0b0011: prefab = roads.corner;           rotY =   0f; break;
            case 0b0110: prefab = roads.corner;           rotY =  90f; break;
            case 0b1100: prefab = roads.corner;           rotY = 180f; break;
            case 0b1001: prefab = roads.corner;           rotY = 270f; break;

            case 0b0001: prefab = roads.deadEnd;          rotY =   0f; break;
            case 0b0010: prefab = roads.deadEnd;          rotY =  90f; break;
            case 0b0100: prefab = roads.deadEnd;          rotY = 180f; break;
            case 0b1000: prefab = roads.deadEnd;          rotY = 270f; break;

            case 0b0000:
            default:     prefab = roads.straight;         rotY =   0f; break;
        }

        // Graceful fallback
        if (prefab == null) prefab = roads.straight ?? roads.intersection4Way;
    }

    // ─── Sidewalk spawning ────────────────────────────────────────────────────

    private void SpawnSidewalkTile(int x, int z, Vector3 pos, District district)
    {
        bool roadN = IsRoad(x, z + 1);
        bool roadE = IsRoad(x + 1, z);
        bool roadS = IsRoad(x, z - 1);
        bool roadW = IsRoad(x - 1, z);

        int        adjacentCount = (roadN ? 1 : 0) + (roadE ? 1 : 0) + (roadS ? 1 : 0) + (roadW ? 1 : 0);
        GameObject swPrefab;
        float      rotY = 0f;

        if (adjacentCount >= 2 && AreOpposite(roadN, roadS, roadE, roadW))
        {
            swPrefab = sidewalks.fill;
        }
        else if (adjacentCount == 2 && !AreOpposite(roadN, roadS, roadE, roadW))
        {
            swPrefab = sidewalks.cornerInner;
            rotY     = GetCornerRotation(roadN, roadE, roadS, roadW);
        }
        else if (adjacentCount == 1)
        {
            swPrefab = sidewalks.edge;
            rotY     = GetEdgeRotation(roadN, roadE, roadS, roadW);
        }
        else if (adjacentCount == 0)
        {
            bool diagNE = IsRoad(x + 1, z + 1);
            bool diagSE = IsRoad(x + 1, z - 1);
            bool diagSW = IsRoad(x - 1, z - 1);
            bool diagNW = IsRoad(x - 1, z + 1);

            if (diagNE || diagSE || diagSW || diagNW)
            {
                swPrefab = sidewalks.cornerOuter;
                rotY     = GetOuterCornerRotation(diagNE, diagSE, diagSW, diagNW);
            }
            else
            {
                swPrefab = sidewalks.fill;
            }
        }
        else
        {
            swPrefab = sidewalks.fill;
        }

        if (swPrefab == null) swPrefab = sidewalks.fill;
        if (swPrefab == null) return;

        float      finalRotY = rotY + (prefabRotationOffset * 90f);
        GameObject sw        = Instantiate(swPrefab, pos, Quaternion.Euler(0, finalRotY, 0), _root);

        // FIX #3 — Scale with axis-swap correction.
        // After rotating by finalRotY, the object's local X may point in the world Z
        // direction (and vice versa).  Scaling local X by (tileSize / nativeSize.x)
        // would then shrink/stretch the wrong world axis.  We detect the 90°/270°
        // cases and swap X↔Z scale components accordingly.
        Vector3 size = GetPrefabSize(swPrefab);
        if (size.x > 0f && size.z > 0f)
        {
            float sX, sZ;
            if (IsRotationAxisSwapped(finalRotY))
            {
                sX = _tileSize / size.z;
                sZ = _tileSize / size.x;
            }
            else
            {
                sX = _tileSize / size.x;
                sZ = _tileSize / size.z;
            }
            sw.transform.localScale = new Vector3(sX, 1f, sZ);
        }

        // Streetlights on straight edge sidewalks
        DistrictSettings ds = GetDistrictSettings(district);
        if (adjacentCount == 1 && ds.streetlightPrefab != null && Random.value < ds.streetlightDensity)
        {
            float lightRot = rotY + (prefabRotationOffset * 90f);
            Instantiate(ds.streetlightPrefab, pos, Quaternion.Euler(0, lightRot, 0), _root);
        }
    }

    // ─── Building spawning ────────────────────────────────────────────────────

    /// <summary>
    /// FIX #9 — Returns true when a building was successfully placed so the
    /// caller knows whether to fill the tile with ground/foliage instead.
    ///
    /// FIX #5 — Building center position now accounts for whether the asset
    /// pack uses center-pivoted or corner-pivoted tile prefabs (tilePivotAtCenter).
    ///
    /// FIX #6 — Variant selection shuffles the array before iterating so every
    /// variant is tried exactly once, not randomly with possible repetition.
    /// </summary>
    private bool TrySpawnBuilding(int x, int z, Vector3 pos, District district)
    {
        if (_occupied[x, z]) return false;

        DistrictSettings ds = GetDistrictSettings(district);

        if (Random.value > ds.buildingDensity ||
            ds.buildingVariants == null ||
            ds.buildingVariants.Length == 0)
            return false;

        // FIX #6 — Shuffle a copy of the array so each variant is attempted
        // in a different random order, but every variant is tried at most once.
        GameObject[] shuffled = ShuffledCopy(ds.buildingVariants);

        for (int i = 0; i < shuffled.Length; i++)
        {
            GameObject prefab = shuffled[i];
            if (prefab == null) continue;

            Vector3    rawSize  = GetPrefabSize(prefab);
            if (rawSize.x <= 0f || rawSize.z <= 0f) continue;

            Vector2Int footprint = GetFootprintTiles(rawSize);

            // Try both orientations (original + 90° rotated)
            for (int r = 0; r < 2; r++)
            {
                int w = (r == 0) ? footprint.x : footprint.y;
                int h = (r == 0) ? footprint.y : footprint.x;

                if (!CanPlaceBuilding(x, z, w, h)) continue;

                // FIX #5 — Pivot-aware center calculation.
                //
                // Corner-pivoted tiles:  tile (x) occupies [x*ts, (x+1)*ts]
                //   → block center = (x + w/2) * ts
                //
                // Center-pivoted tiles:  tile (x) occupies [(x-0.5)*ts, (x+0.5)*ts]
                //   → block center = (x + (w-1)/2) * ts
                float cx, cz;
                if (settings.tilePivotAtCenter)
                {
                    cx = (x + (w - 1) * 0.5f) * _tileSize;
                    cz = (z + (h - 1) * 0.5f) * _tileSize;
                }
                else
                {
                    cx = (x + w * 0.5f) * _tileSize;
                    cz = (z + h * 0.5f) * _tileSize;
                }

                Vector3 finalPos  = new Vector3(cx, 0f, cz);
                float   rotY      = (r == 0 ? 0f : 90f) + (prefabRotationOffset * 90f);

                GameObject b = Instantiate(prefab, finalPos, Quaternion.Euler(0, rotY, 0), _root);
                b.transform.localScale = Vector3.one; // Buildings keep their native scale

                MarkOccupied(x, z, w, h);
                return true; // FIX #9 — Signal success to caller
            }
        }

        return false; // No building could be placed; caller spawns ground tile
    }

    // ─── Ground tile spawning ─────────────────────────────────────────────────

    private void SpawnGroundTile(Vector3 pos, DistrictSettings ds)
    {
        if (ds.groundTiles.variants == null || ds.groundTiles.variants.Length == 0) return;

        GameObject groundPrefab = ds.groundTiles.variants[Random.Range(0, ds.groundTiles.variants.Length)];
        if (groundPrefab == null) return;

        float      groundRotY = Random.Range(0, 4) * 90f + (prefabRotationOffset * 90f);
        GameObject g          = Instantiate(groundPrefab, pos, Quaternion.Euler(0, groundRotY, 0), _root);

        // Scale to fill the tile exactly.
        Vector3 groundSize = GetPrefabSize(groundPrefab);
        if (groundSize.x > 0f && groundSize.z > 0f)
        {
            // FIX #3 applied here too — respect axis swap from rotation.
            float sX, sZ;
            if (IsRotationAxisSwapped(groundRotY))
            {
                sX = _tileSize / groundSize.z;
                sZ = _tileSize / groundSize.x;
            }
            else
            {
                sX = _tileSize / groundSize.x;
                sZ = _tileSize / groundSize.z;
            }
            g.transform.localScale = new Vector3(sX, 1f, sZ);
        }
    }

    // ─── Foliage spawning ─────────────────────────────────────────────────────

    private void SpawnScatteredFoliage(Vector3 centerPos, DistrictSettings ds)
    {
        if (ds.foliagePrefabs == null || ds.foliagePrefabs.Length == 0) return;
        if (Random.value > ds.foliageChance) return;

        int   count       = Random.Range(ds.foliagePerTile.x, ds.foliagePerTile.y + 1);
        float spawnRadius = (_tileSize * 0.5f) * 0.8f;

        for (int i = 0; i < count; i++)
        {
            Vector2    offset   = Random.insideUnitCircle * spawnRadius;
            Vector3    spawnPos = centerPos + new Vector3(offset.x, 0, offset.y);
            GameObject prefab   = ds.foliagePrefabs[Random.Range(0, ds.foliagePrefabs.Length)];
            if (prefab == null) continue;

            float rotY           = Random.Range(0f, 360f);
            float scaleMultiplier = Random.Range(0.7f, 1.3f);
            GameObject foliage   = Instantiate(prefab, spawnPos, Quaternion.Euler(0, rotY, 0), _root);
            foliage.transform.localScale *= scaleMultiplier;
        }
    }

    // ─── Prefab size measurement ──────────────────────────────────────────────

    /// <summary>
    /// FIX #1 + #2 — Returns the combined world-space XYZ extents of a prefab by
    /// temporarily instantiating it at the origin (the only reliable way to get
    /// accurate multi-renderer world-space bounds). Results are cached per prefab
    /// so each unique asset is measured at most once per generation.
    ///
    /// Previously: used GetComponentInChildren (first renderer only) and read
    /// .bounds on the prefab asset — which returns (0,0,0) for uninstantiated
    /// renderers, making every size measurement silently wrong.
    /// </summary>
    private Vector3 GetPrefabSize(GameObject prefab)
    {
        if (_prefabSizeCache == null)
            _prefabSizeCache = new Dictionary<GameObject, Vector3>();

        if (_prefabSizeCache.TryGetValue(prefab, out Vector3 cached))
            return cached;

        // Instantiate at origin with no rotation so world-space == local-space
        GameObject temp      = Instantiate(prefab, Vector3.zero, Quaternion.identity);
        Renderer[] renderers = temp.GetComponentsInChildren<Renderer>();

        Vector3 size = Vector3.one; // Safe fallback
        if (renderers.Length > 0)
        {
            Bounds combined = renderers[0].bounds;
            for (int i = 1; i < renderers.Length; i++)
                combined.Encapsulate(renderers[i].bounds);
            size = combined.size;
        }

        DestroyImmediate(temp); // Use DestroyImmediate to avoid one-frame leaks in editor calls

        _prefabSizeCache[prefab] = size;
        return size;
    }

    /// <summary>
    /// FIX #1 — MeasureTileSize now combines ALL renderers and uses the larger
    /// of the X and Z extents so Z-forward prefabs are handled correctly.
    ///
    /// Previously: used GetComponentInChildren (first renderer only) and hardcoded
    /// .bounds.size.x, which returned wrong values for Z-forward or multi-mesh assets.
    /// </summary>
    private float MeasureTileSize()
    {
        if (roads.straight == null) return 0f;
        Vector3 size = GetPrefabSize(roads.straight);
        // Use the larger horizontal axis; a square tile returns the same value either way.
        return Mathf.Max(size.x, size.z);
    }

    // ─── Occupancy helpers ────────────────────────────────────────────────────

    private Vector2Int GetFootprintTiles(Vector3 size)
    {
        int xTiles = Mathf.Max(1, Mathf.CeilToInt(size.x / _tileSize));
        int zTiles = Mathf.Max(1, Mathf.CeilToInt(size.z / _tileSize));
        return new Vector2Int(xTiles, zTiles);
    }

    private bool CanPlaceBuilding(int startX, int startZ, int width, int height)
    {
        for (int xi = 0; xi < width; xi++)
        for (int zi = 0; zi < height; zi++)
        {
            int gx = startX + xi;
            int gz = startZ + zi;
            if (gx < 0 || gx >= settings.columns || gz < 0 || gz >= settings.rows) return false;
            if (_grid[gx, gz] != TileType.Building)                                 return false;
            if (_occupied[gx, gz])                                                   return false;
        }
        return true;
    }

    private void MarkOccupied(int startX, int startZ, int width, int height)
    {
        for (int xi = 0; xi < width; xi++)
        for (int zi = 0; zi < height; zi++)
            _occupied[startX + xi, startZ + zi] = true;
    }

    // ─── Rotation helpers ─────────────────────────────────────────────────────

    /// <summary>
    /// Returns true when a Y rotation of the given angle (in degrees) causes the
    /// prefab's local X axis to point along the world Z axis (and vice versa).
    /// This happens at 90° and 270° (i.e., odd multiples of 90°).
    /// Used to swap X↔Z scale components so tile-fit scaling stays correct.
    /// </summary>
    private bool IsRotationAxisSwapped(float rotYDegrees)
    {
        // Normalise to 0-360 and check for 90° / 270°
        int steps = Mathf.RoundToInt(rotYDegrees / 90f) & 3; // 0,1,2,3
        return steps == 1 || steps == 3;
    }

    private bool AreOpposite(bool n, bool s, bool e, bool w) => (n && s) || (e && w);

    private float GetEdgeRotation(bool n, bool e, bool s, bool w)
    {
        if (n) return 0f;
        if (e) return 90f;
        if (s) return 180f;
        if (w) return 270f;
        return 0f;
    }

    private float GetCornerRotation(bool n, bool e, bool s, bool w)
    {
        if (n && e) return 0f;
        if (e && s) return 90f;
        if (s && w) return 180f;
        if (w && n) return 270f;
        return 0f;
    }

    private float GetOuterCornerRotation(bool ne, bool se, bool sw, bool nw)
    {
        if (ne) return 0f;
        if (se) return 90f;
        if (sw) return 180f;
        if (nw) return 270f;
        return 0f;
    }

    // ─── Array utilities ──────────────────────────────────────────────────────

    /// <summary>
    /// FIX #6 — Returns a shallow copy of the array with elements in a new
    /// random order (Fisher-Yates). Used so every building variant is tried
    /// exactly once in a random sequence, rather than picking randomly with
    /// replacement (which could miss variants entirely).
    /// </summary>
    private T[] ShuffledCopy<T>(T[] source)
    {
        T[] copy = new T[source.Length];
        System.Array.Copy(source, copy, source.Length);
        for (int i = copy.Length - 1; i > 0; i--)
        {
            int j = Random.Range(0, i + 1);
            T   tmp = copy[i];
            copy[i] = copy[j];
            copy[j] = tmp;
        }
        return copy;
    }

    // ─── General utilities ────────────────────────────────────────────────────

    private DistrictSettings GetDistrictSettings(District d)
    {
        int idx = (int)d;
        if (districts == null || idx >= districts.Length) return default;
        return districts[idx];
    }

    private void ClearChildren(Transform parent)
    {
        var toDelete = new List<GameObject>();
        foreach (Transform child in parent)
            toDelete.Add(child.gameObject);

        foreach (var go in toDelete)
        {
#if UNITY_EDITOR
            if (!Application.isPlaying)
                DestroyImmediate(go);
            else
#endif
                Destroy(go);
        }
    }

    // ─── Editor helpers ───────────────────────────────────────────────────────

#if UNITY_EDITOR
    [ContextMenu("Generate City (Editor)")]
    private void GenerateCityEditor() => GenerateCity();

    [ContextMenu("Clear City")]
    private void ClearCityEditor()
    {
        _root = cityRoot != null ? cityRoot : transform;
        ClearChildren(_root);
        Debug.Log("[CityGenerator] City cleared.");
    }
#endif
}