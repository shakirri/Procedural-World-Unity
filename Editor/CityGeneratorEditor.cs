using System.Collections.Generic;
using UnityEngine;

#if UNITY_EDITOR
using UnityEditor;
using UnityEngine.AI;
#endif

// ─────────────────────────────────────────────────────────────────────────────
//  CityGenerator.cs  –  Procedural city for 255 Pixel Studios City Pack
//  Works with Unity Third Person Starter Assets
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
        columns        = 20,
        rows           = 20,
        blockSize      = 4,
        districtNoiseScale = 0.12f,
        seed           = 0
    };

    [Header("Prefab Rotation")]
    [Range(0, 3), Tooltip("Rotate all prefabs by 90° increments (0=0°, 1=90°, 2=180°, 3=270°)")]
    public int prefabRotationOffset = 1; // default 1 = rotate 90° so straight roads run north-south by default

    [Header("Performance")]
    [Tooltip("Apply static batching after generation (editor only)")]
    public bool applyStaticBatching = true;
    [Tooltip("Parent root for all spawned tiles (leave null to use this transform)")]
    public Transform cityRoot;

    // ─── Private state ────────────────────────────────────────────────────────

    // Internal tile classification grid
    private TileType[,] _grid;
    private bool[,] _occupied;
    private float _tileSize;
    private Transform _root;
    private Transform _roadsRoot;
    private Transform _sidewalksRoot;
    private Transform _buildingsRoot;
    private Transform _foliageRoot;
    // Building bounds list removed — tile-fit check makes inter-building collision unnecessary

    // ─── Tile type enum ───────────────────────────────────────────────────────

    private enum TileType
    {
        Building,
        Sidewalk,
        Road,
        Empty
    }

    // ─── Unity lifecycle ──────────────────────────────────────────────────────

    void Start()
    {
        GenerateCity();
    }

    // ─── Public entry point ───────────────────────────────────────────────────

    /// <summary>Call this to (re)generate the city. Safe to call at runtime.</summary>
    public void GenerateCity()
    {
        // Seed random
        int usedSeed = settings.seed == 0 ? Random.Range(1, 99999) : settings.seed;
        Random.InitState(usedSeed);
        Debug.Log($"[CityGenerator] Generating with seed {usedSeed}");

        // Clear previous city and building bounds
        _root = cityRoot != null ? cityRoot : transform;
        ClearChildren(_root);

        // Measure tile size from straight road prefab bounds
        _tileSize = MeasureTileSize();
        if (_tileSize <= 0f)
        {
            Debug.LogError("[CityGenerator] Could not measure tile size — assign roads.straight prefab.");
            return;
        }

        // Build classification grid
        _grid = BuildGrid(settings.columns, settings.rows, settings.blockSize);

        // Occupancy grid for footprint-based building placement
        _occupied = new bool[settings.columns, settings.rows];

        // Spawn tiles
        for (int x = 0; x < settings.columns; x++)
        for (int z = 0; z < settings.rows; z++)
        {
            Vector3 pos = new Vector3(x * _tileSize, 0, z * _tileSize);
            District district = GetDistrict(x, z);

            switch (_grid[x, z])
            {
                case TileType.Road:
                    SpawnRoadTile(x, z, pos);
                    break;

                case TileType.Sidewalk:
                    SpawnSidewalkTile(x, z, pos, district);
                    break;

                case TileType.Building:
                    TrySpawnBuilding(x, z, pos, district);
                    SpawnGroundTile(pos, GetDistrictSettings(district));
                    SpawnScatteredFoliage(pos, GetDistrictSettings(district));
                    break;

                case TileType.Empty:
                    SpawnGroundTile(pos, GetDistrictSettings(district));
                    SpawnScatteredFoliage(pos, GetDistrictSettings(district));
                    break;
            }
        }

        // Static batching (editor only — at runtime StaticBatchingUtility.Combine works)
#if UNITY_EDITOR
        if (applyStaticBatching)
        {
            StaticBatchingUtility.Combine(_root.gameObject);
            Debug.Log("[CityGenerator] Static batching applied.");
        }
#endif
    }

    // ─── Grid classification ──────────────────────────────────────────────────

    /// <summary>
    /// Returns a 2D array of TileType. Roads are placed every (blockSize+1) tiles.
    /// Border rows/columns are always roads to close the city boundary.
    /// </summary>
    private TileType[,] BuildGrid(int cols, int rows, int blockSize)
    {
        var grid = new TileType[cols, rows];
        int stride = blockSize + 1; // e.g. blockSize=4 → stride=5

        for (int x = 0; x < cols; x++)
        for (int z = 0; z < rows; z++)
        {
            bool isXRoad = (x % stride == 0) || (x == cols - 1);
            bool isZRoad = (z % stride == 0) || (z == rows - 1);

            if (isXRoad || isZRoad)
            {
                grid[x, z] = TileType.Road;
            }
            else if (IsAdjacentToRoad(x, z, cols, rows, stride))
            {
                grid[x, z] = TileType.Sidewalk;
            }
            else
            {
                grid[x, z] = TileType.Building;
            }
        }

        return grid;
    }

    private bool IsAdjacentToRoad(int x, int z, int cols, int rows, int stride)
    {
        // Tile is sidewalk if it neighbours a road tile
        int lx = x % stride;
        int lz = z % stride;

        return lx == 1 || lx == stride - 1 ||
               lz == 1 || lz == stride - 1;
    }
    

    // ─── District assignment ──────────────────────────────────────────────────

    /// <summary>Uses Perlin noise to assign a district per tile.</summary>
    private District GetDistrict(int x, int z)
    {
        float nx = x * settings.districtNoiseScale;
        float nz = z * settings.districtNoiseScale;
        float n = Mathf.PerlinNoise(nx, nz); // 0..1

        if (n < 0.25f) return District.Residential;
        if (n < 0.50f) return District.Midtown;
        if (n < 0.75f) return District.Downtown;
        return District.Industrial;
    }

    // ─── Road spawning ────────────────────────────────────────────────────────

    /// <summary>
    /// Uses a 4-bit cardinal bitmask to pick the right road prefab and rotation.
    ///
    ///   Bit 0 (1) = North (z+1)
    ///   Bit 1 (2) = East  (x+1)
    ///   Bit 2 (4) = South (z-1)
    ///   Bit 3 (8) = West  (x-1)
    ///
    /// Bitmask → prefab + Y rotation table handles all 16 cases.
    /// </summary>
    private void SpawnRoadTile(int x, int z, Vector3 pos)
    {
        int mask = GetRoadNeighborMask(x, z);
        GetRoadVariant(mask, out GameObject prefab, out float rotY);

        if (prefab == null) return;
        float finalRotY = rotY + (prefabRotationOffset * 90f);
        Instantiate(prefab, pos, Quaternion.Euler(0, finalRotY, 0), _root);

        // Place traffic signal at 4-way intersections
        if (mask == 0b1111)
        {
            District district = GetDistrict(x, z);
            DistrictSettings ds = GetDistrictSettings(district);
            if (ds.trafficSignalPrefab != null)
            {
                Instantiate(ds.trafficSignalPrefab, pos, Quaternion.identity, _root);
            }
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
    /// Rotation is in degrees around Y axis.
    /// All rotations assume the straight prefab faces East (positive X) by default.
    /// Adjust base rotations below to match your specific asset orientation.
    /// </summary>
    private void GetRoadVariant(int mask, out GameObject prefab, out float rotY)
    {
        prefab = roads.straight;
        rotY   = 0f;

        switch (mask)
        {
            // ── 4-way ─────────────────────────────────────────────────────────
            case 0b1111: // N+E+S+W
                prefab = roads.intersection4Way;
                rotY   = 0f;
                break;

            // ── T-intersections ───────────────────────────────────────────────
            case 0b0111: // N+E+S (no West)
                prefab = roads.intersectionT;
                rotY   = 0f;
                break;
            case 0b1110: // N+E+W (no South)  → rotate T 90°
                prefab = roads.intersectionT;
                rotY   = 90f;
                break;
            case 0b1101: // N+S+W (no East)  → rotate T 180°
                prefab = roads.intersectionT;
                rotY   = 180f;
                break;
            case 0b1011: // E+S+W (no North) → rotate T 270°
                prefab = roads.intersectionT;
                rotY   = 270f;
                break;

            // ── Straights ─────────────────────────────────────────────────────
            case 0b0101: // N+S
                prefab = roads.straight;
                rotY   = 0f;
                break;
            case 0b1010: // E+W
                prefab = roads.straight;
                rotY   = 90f;
                break;

            // ── Corners ───────────────────────────────────────────────────────
            case 0b0011: // N+E
                prefab = roads.corner;
                rotY   = 0f;
                break;
            case 0b0110: // E+S
                prefab = roads.corner;
                rotY   = 90f;
                break;
            case 0b1100: // S+W
                prefab = roads.corner;
                rotY   = 180f;
                break;
            case 0b1001: // N+W
                prefab = roads.corner;
                rotY   = 270f;
                break;

            // ── Dead ends ─────────────────────────────────────────────────────
            case 0b0001: // North only
                prefab = roads.deadEnd;
                rotY   = 0f;
                break;
            case 0b0010: // East only
                prefab = roads.deadEnd;
                rotY   = 90f;
                break;
            case 0b0100: // South only
                prefab = roads.deadEnd;
                rotY   = 180f;
                break;
            case 0b1000: // West only
                prefab = roads.deadEnd;
                rotY   = 270f;
                break;

            // ── Isolated (no neighbors) — fallback to straight ────────────────
            case 0b0000:
            default:
                prefab = roads.straight;
                rotY   = 0f;
                break;
        }

        // Graceful fallback: if a specialised prefab isn't assigned yet,
        // fall back to whatever is available
        if (prefab == null) prefab = roads.straight;
        if (prefab == null) prefab = roads.intersection4Way;
    }

    // ─── Sidewalk spawning ────────────────────────────────────────────────────
    private Vector3 GetPrefabSize(GameObject prefab)
    {
        var r = prefab.GetComponentInChildren<Renderer>();
        if (r == null) return Vector3.one;
        return r.bounds.size;
    }

    private void SpawnSidewalkTile(int x, int z, Vector3 pos, District district)
    {
        // Determine sidewalk variant from neighbor road pattern
        bool roadN = IsRoad(x, z + 1);
        bool roadE = IsRoad(x + 1, z);
        bool roadS = IsRoad(x, z - 1);
        bool roadW = IsRoad(x - 1, z);

        int adjacentCount = (roadN ? 1 : 0) + (roadE ? 1 : 0) + (roadS ? 1 : 0) + (roadW ? 1 : 0);
        GameObject swPrefab;
        float rotY = 0f;

        if (adjacentCount >= 2 && AreOpposite(roadN, roadS, roadE, roadW))
        {
            // Two roads on opposite sides → interior sidewalk fill
            swPrefab = sidewalks.fill;
        }
        else if (adjacentCount == 2 && !AreOpposite(roadN, roadS, roadE, roadW))
        {
            // Two roads on adjacent sides → inner corner (concave)
            swPrefab = sidewalks.cornerInner;
            rotY = GetCornerRotation(roadN, roadE, roadS, roadW);
        }
        else if (adjacentCount == 1)
        {
            // One road side → straight edge sidewalk
            swPrefab = sidewalks.edge;
            rotY = GetEdgeRotation(roadN, roadE, roadS, roadW);
        }
        else if (adjacentCount == 0)
        {
            // Interior block — check if this is a block corner
            bool diagNE = IsRoad(x + 1, z + 1);
            bool diagSE = IsRoad(x + 1, z - 1);
            bool diagSW = IsRoad(x - 1, z - 1);
            bool diagNW = IsRoad(x - 1, z + 1);

            if (diagNE || diagSE || diagSW || diagNW)
            {
                swPrefab = sidewalks.cornerOuter;
                rotY = GetOuterCornerRotation(diagNE, diagSE, diagSW, diagNW);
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

        float finalRotY = rotY + (prefabRotationOffset * 90f);
        GameObject sw = Instantiate(swPrefab, pos, Quaternion.Euler(0, finalRotY, 0), _root);
        Vector3 size = GetPrefabSize(swPrefab);

        // scale so it exactly fits tile
        float scaleX = _tileSize / size.x;
        float scaleZ = _tileSize / size.z;

        sw.transform.localScale = new Vector3(scaleX, 1f, scaleZ);

        // Place streetlights on straight edges (adjacentCount == 1)
        DistrictSettings ds = GetDistrictSettings(district);
        if (adjacentCount == 1 && ds.streetlightPrefab != null)
        {
            if (Random.value < ds.streetlightDensity)
            {
                float lightRot = rotY + (prefabRotationOffset * 90f);
                Instantiate(ds.streetlightPrefab, pos, Quaternion.Euler(0, lightRot, 0), _root);
            }
        }
    }

    // ─── Building spawning ────────────────────────────────────────────────────

    /// <summary>
    /// Returns the XZ half-extents of a prefab's combined renderer bounds.
    /// Uses the prefab in its default (uninstantiated) state via a temporary
    /// instantiation at origin — ensures accurate world-space size at scale 1.
    /// </summary>
    private Vector3 GetHalfSize(GameObject prefab)
    {
        GameObject temp = Instantiate(prefab);
        temp.transform.position = Vector3.zero;

        Renderer[] renderers = temp.GetComponentsInChildren<Renderer>();
        if (renderers.Length == 0)
        {
            Destroy(temp);
            return Vector3.one * 0.5f;
        }

        Bounds bounds = renderers[0].bounds;
        foreach (var r in renderers)
            bounds.Encapsulate(r.bounds);

        Vector3 size = bounds.size;

        Destroy(temp);
        return size * 0.5f;
    }

    /// <summary>
    /// Tries every building variant in a shuffled order and returns the first one
    /// whose XZ footprint fits inside the tile with a safety margin.
    /// Placing a fitting building at tile-center guarantees it cannot cross into
    /// an adjacent road tile — no offsets or collision checks needed.
    /// </summary>
    private GameObject PickFittingBuilding(GameObject[] variants, out Vector3 halfSize)
    {
        // Allow the building footprint to use up to 90 % of the half-tile on each axis.
        float maxAllowed = _tileSize * 0.5f * 0.90f;

        // Fisher-Yates shuffle on a local index array so we try variants in random order.
        int[] idx = new int[variants.Length];
        for (int i = 0; i < idx.Length; i++) idx[i] = i;
        for (int i = idx.Length - 1; i > 0; i--)
        {
            int j = Random.Range(0, i + 1);
            int tmp = idx[i]; idx[i] = idx[j]; idx[j] = tmp;
        }

        foreach (int i in idx)
        {
            GameObject prefab = variants[i];
            if (prefab == null) continue;

            halfSize = GetHalfSize(prefab);

            // Both XZ half-extents must be within the allowed radius.
            if (halfSize.x <= maxAllowed && halfSize.z <= maxAllowed)
                return prefab;
        }

        halfSize = Vector3.zero;
        return null;
    }

    /// <summary>
    /// Spawns a ground tile scaled to exactly fill the tile.
    /// Always called when no building is placed — guaranteed coverage, no empty holes.
    /// The spawnDensity field on GroundPrefabs is intentionally ignored here;
    /// it now acts as a visual density slider only when you want partial ground coverage
    /// in addition to buildings (i.e. you can re-purpose it in future).
    /// </summary>
    private void SpawnGroundTile(Vector3 pos, DistrictSettings ds)
    {
        if (ds.groundTiles.variants == null || ds.groundTiles.variants.Length == 0) return;

        GameObject groundPrefab = ds.groundTiles.variants[
            Random.Range(0, ds.groundTiles.variants.Length)];
        if (groundPrefab == null) return;

        // Ground tiles get a random cardinal rotation so seams don't align.
        float groundRotY = Random.Range(0, 4) * 90f + (prefabRotationOffset * 90f);
        GameObject g = Instantiate(groundPrefab, pos,
            Quaternion.Euler(0, groundRotY, 0), _root);

        // Scale to fill the tile exactly.
        Vector3 groundSize = GetPrefabSize(groundPrefab);
        if (groundSize.x > 0f && groundSize.z > 0f)
        {
            float scaleX = _tileSize / groundSize.x;
            float scaleZ = _tileSize / groundSize.z;
            g.transform.localScale = new Vector3(scaleX, 1f, scaleZ);
        }
    }

    /// <summary>
    /// Spawns multiple foliage items (grass, bushes, plants) scattered randomly within a tile.
    /// Uses random offsets and scale variation for natural appearance.
    /// </summary>
    private void SpawnScatteredFoliage(Vector3 centerPos, DistrictSettings ds)
    {
        if (ds.foliagePrefabs == null || ds.foliagePrefabs.Length == 0) return;
        if (Random.value > ds.foliageChance) return;

        int count = Random.Range(ds.foliagePerTile.x, ds.foliagePerTile.y + 1);
        float spawnRadius = (_tileSize * 0.5f) * 0.8f; // Keep items within 80% of tile radius

        for (int i = 0; i < count; i++)
        {
            Vector2 randomOffset = Random.insideUnitCircle * spawnRadius;
            Vector3 spawnPos = centerPos + new Vector3(randomOffset.x, 0, randomOffset.y);

            GameObject prefab = ds.foliagePrefabs[Random.Range(0, ds.foliagePrefabs.Length)];
            if (prefab == null) continue;

            float rotY = Random.Range(0f, 360f);
            float scaleMultiplier = Random.Range(0.7f, 1.3f);

            GameObject foliage = Instantiate(prefab, spawnPos, Quaternion.Euler(0, rotY, 0), _root);
            foliage.transform.localScale *= scaleMultiplier;
        }
    }

    private Vector2Int GetFootprintTiles(Vector3 size)
    {
        int xTiles = Mathf.CeilToInt(size.x / _tileSize);
        int zTiles = Mathf.CeilToInt(size.z / _tileSize);
        xTiles = Mathf.Max(1, xTiles);
        zTiles = Mathf.Max(1, zTiles);
        return new Vector2Int(xTiles, zTiles);
    }

    private bool CanPlaceBuilding(int startX, int startZ, int width, int height)
    {
        for (int xi = 0; xi < width; xi++)
        for (int zi = 0; zi < height; zi++)
        {
            int gx = startX + xi;
            int gz = startZ + zi;

            if (gx < 0 || gx >= settings.columns || gz < 0 || gz >= settings.rows)
                return false;

            if (_grid[gx, gz] != TileType.Building)
                return false;

            if (_occupied[gx, gz])
                return false;
        }

        return true;
    }

    private void MarkOccupied(int startX, int startZ, int width, int height)
    {
        for (int xi = 0; xi < width; xi++)
        for (int zi = 0; zi < height; zi++)
        {
            _occupied[startX + xi, startZ + zi] = true;
        }
    }

    private void TrySpawnBuilding(int x, int z, Vector3 pos, District district)
    {
        if (_occupied[x, z])
            return;

        DistrictSettings ds = GetDistrictSettings(district);

        // Roll for placing a building according to district density
        if (Random.value > ds.buildingDensity || ds.buildingVariants == null || ds.buildingVariants.Length == 0)
        {
            //SpawnGroundTile(pos, ds);
            return;
        }

        // Try each variant until one fits
        for (int i = 0; i < ds.buildingVariants.Length; i++)
        {
            GameObject prefab = ds.buildingVariants[Random.Range(0, ds.buildingVariants.Length)];
            if (prefab == null) continue;

            Vector3 rawSize = GetPrefabSize(prefab);
            if (rawSize.x <= 0f || rawSize.z <= 0f) continue;

            Vector2Int footprint = GetFootprintTiles(rawSize);

            for (int r = 0; r < 2; r++)
            {
                int w = (r == 0) ? footprint.x : footprint.y;
                int h = (r == 0) ? footprint.y : footprint.x;

                if (!CanPlaceBuilding(x, z, w, h))
                    continue;

                float centerX = x + w * 0.5f;
                float centerZ = z + h * 0.5f;

                Vector3 finalPos = new Vector3(centerX * _tileSize, 0f, centerZ * _tileSize);
                float rotY = (r == 0 ? 0f : 90f) + (prefabRotationOffset * 90f);

                GameObject b = Instantiate(prefab, finalPos, Quaternion.Euler(0, rotY, 0), _root);
                b.transform.localScale = Vector3.one;

                MarkOccupied(x, z, w, h);
                return;
            }
        }

        // If no building fit, spawn ground tile to avoid holes
        //SpawnGroundTile(pos, ds);
    }
    // ─── Rotation helpers ─────────────────────────────────────────────────────

    private bool AreOpposite(bool n, bool s, bool e, bool w)
    {
        return (n && s) || (e && w);
    }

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

    // ─── Utilities ────────────────────────────────────────────────────────────

    private DistrictSettings GetDistrictSettings(District d)
    {
        int idx = (int)d;
        if (districts == null || idx >= districts.Length)
            return default;
        return districts[idx];
    }

    private float MeasureTileSize()
    {
        if (roads.straight == null) return 0f;
        var r = roads.straight.GetComponentInChildren<Renderer>();
        if (r == null) return 0f;
        return r.bounds.size.x;
    }

    private void ClearChildren(Transform parent)
    {
        // Safe for both editor and runtime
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

    // ─── Editor helper ────────────────────────────────────────────────────────
#if UNITY_EDITOR
    [ContextMenu("Generate City (Editor)")]
    private void GenerateCityEditor()
    {
        GenerateCity();
    }

    [ContextMenu("Clear City")]
    private void ClearCityEditor()
    {
        _root = cityRoot != null ? cityRoot : transform;
        ClearChildren(_root);
        Debug.Log("[CityGenerator] City cleared.");
    }
#endif
}