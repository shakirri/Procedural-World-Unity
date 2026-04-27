using UnityEngine;

/// <summary>
/// Hydraulic erosion simulation applied as a post-process to the raw noise heightmap.
///
/// This is a lightweight particle-based erosion algorithm.
/// Each "raindrop" flows downhill, picking up sediment on steep gradients
/// and depositing it in flatter areas — carving valleys and softening peaks.
///
/// Enable via WorldSettings.applyErosion = true.
/// Start with 30 000 – 80 000 iterations on a 513-res heightmap.
///
/// References
/// ──────────
/// Sebastian Lague's hydraulic erosion (MIT licence) was the inspiration
/// for the drop-based approach used here.
/// https://github.com/SebLague/Hydraulic-Erosion
/// </summary>
public static class ErosionPass
{
    // ─────────────────────────────────────────────
    // Tuning parameters (expose to WorldSettings if desired)
    // ─────────────────────────────────────────────
    const int   MaxDropLifetime   = 30;
    const float InitialWater      = 1f;
    const float InitialSpeed      = 1f;
    const float Inertia           = 0.05f;   // [0,1] — 0=always flow downhill, 1=no turn
    const float SedimentCapacity  = 4f;      // max sediment per unit of speed×water
    const float MinSedimentAmount = 0.01f;
    const float DepositSpeed      = 0.3f;
    const float ErodeSpeed        = 0.3f;
    const float EvaporateSpeed    = 0.01f;
    const float Gravity           = 4f;
    const int   ErosionRadius     = 3;

    // ─────────────────────────────────────────────
    // Public API
    // ─────────────────────────────────────────────

    /// <summary>
    /// Applies hydraulic erosion to a square normalised heightmap in-place.
    /// </summary>
    /// <param name="map">Heightmap indexed [row, col], values in [0, 1].</param>
    /// <param name="resolution">Side length of the map.</param>
    /// <param name="settings">World settings (reads seed + erosionIterations).</param>
    public static void Apply(float[,] map, int resolution, WorldSettings settings)
    {
        System.Random prng = new System.Random(settings.seed ^ 0xE0510);

        // Build a flat array for performance (avoids 2D indexing overhead)
        float[] flat = Flatten(map, resolution);

        for (int iter = 0; iter < settings.erosionIterations; iter++)
            SimulateDrop(flat, resolution, prng);

        // Write back
        Unflatten(flat, map, resolution);
    }

    // ─────────────────────────────────────────────
    // Drop simulation
    // ─────────────────────────────────────────────

    static void SimulateDrop(float[] map, int res, System.Random prng)
    {
        // Random start position
        float posX = (float)(prng.NextDouble() * (res - 1));
        float posY = (float)(prng.NextDouble() * (res - 1));
        float dirX = 0f, dirY = 0f;
        float speed    = InitialSpeed;
        float water    = InitialWater;
        float sediment = 0f;

        for (int life = 0; life < MaxDropLifetime; life++)
        {
            int nodeX = (int)posX;
            int nodeY = (int)posY;

            // Bilinear offsets within current cell
            float cellOffX = posX - nodeX;
            float cellOffY = posY - nodeY;

            // ── Gradient at current position ──────────────────────────────────
            HeightAndGradient hg = CalculateHeightAndGradient(map, res, posX, posY);

            // ── Update direction (inertia blend between old dir and gradient) ──
            dirX = dirX * Inertia - hg.gradX * (1f - Inertia);
            dirY = dirY * Inertia - hg.gradY * (1f - Inertia);

            // Normalise direction (avoid zero-length)
            float len = Mathf.Sqrt(dirX * dirX + dirY * dirY);
            if (len < 1e-6f) break;
            dirX /= len; dirY /= len;

            float newPosX = posX + dirX;
            float newPosY = posY + dirY;

            // ── Boundary check ────────────────────────────────────────────────
            if (newPosX < 0 || newPosX >= res - 1 || newPosY < 0 || newPosY >= res - 1)
                break;

            float newHeight = CalculateHeightAndGradient(map, res, newPosX, newPosY).height;
            float deltaH    = newHeight - hg.height;

            // ── Sediment capacity ─────────────────────────────────────────────
            float cap = Mathf.Max(-deltaH * speed * water * SedimentCapacity, MinSedimentAmount);

            if (sediment > cap || deltaH > 0f)
            {
                // Deposit sediment into the terrain
                float deposit = deltaH > 0f
                    ? Mathf.Min(deltaH, sediment)
                    : (sediment - cap) * DepositSpeed;

                sediment -= deposit;
                DepositAt(map, res, nodeX, nodeY, cellOffX, cellOffY, deposit);
            }
            else
            {
                // Erode terrain
                float erode = Mathf.Min((cap - sediment) * ErodeSpeed, -deltaH);
                ErodeAround(map, res, posX, posY, erode);
                sediment += erode;
            }

            // ── Update physics ────────────────────────────────────────────────
            speed  = Mathf.Sqrt(Mathf.Max(0f, speed * speed + deltaH * Gravity));
            water  = water * (1f - EvaporateSpeed);
            posX   = newPosX;
            posY   = newPosY;
        }
    }

    // ─────────────────────────────────────────────
    // Height / gradient helpers
    // ─────────────────────────────────────────────

    struct HeightAndGradient
    {
        public float height, gradX, gradY;
    }

    static HeightAndGradient CalculateHeightAndGradient(float[] map, int res, float x, float y)
    {
        int xi = (int)x;
        int yi = (int)y;
        float fx = x - xi;
        float fy = y - yi;

        float h00 = map[Index(xi,     yi,     res)];
        float h10 = map[Index(xi + 1, yi,     res)];
        float h01 = map[Index(xi,     yi + 1, res)];
        float h11 = map[Index(xi + 1, yi + 1, res)];

        float gradX = (h10 - h00) * (1f - fy) + (h11 - h01) * fy;
        float gradY = (h01 - h00) * (1f - fx) + (h11 - h10) * fx;
        float height = h00 * (1-fx)*(1-fy) + h10 * fx*(1-fy) + h01 * (1-fx)*fy + h11 * fx*fy;

        return new HeightAndGradient { height = height, gradX = gradX, gradY = gradY };
    }

    static void DepositAt(float[] map, int res, int nx, int ny, float ox, float oy, float amount)
    {
        SafeAdd(map, res, nx,     ny,     amount * (1-ox) * (1-oy));
        SafeAdd(map, res, nx + 1, ny,     amount * ox     * (1-oy));
        SafeAdd(map, res, nx,     ny + 1, amount * (1-ox) * oy    );
        SafeAdd(map, res, nx + 1, ny + 1, amount * ox     * oy    );
    }

    static void ErodeAround(float[] map, int res, float px, float py, float amount)
    {
        int cx = (int)px, cy = (int)py;
        float wTotal = 0f;
        float[,] ws  = new float[ErosionRadius * 2, ErosionRadius * 2];

        for (int dy = -ErosionRadius; dy < ErosionRadius; dy++)
        {
            for (int dx = -ErosionRadius; dx < ErosionRadius; dx++)
            {
                float d = Mathf.Sqrt(dx * dx + dy * dy);
                if (d >= ErosionRadius) continue;
                float w = Mathf.Max(0f, ErosionRadius - d);
                ws[dy + ErosionRadius, dx + ErosionRadius] = w;
                wTotal += w;
            }
        }

        if (wTotal < 1e-6f) return;

        for (int dy = -ErosionRadius; dy < ErosionRadius; dy++)
        {
            for (int dx = -ErosionRadius; dx < ErosionRadius; dx++)
            {
                float w = ws[dy + ErosionRadius, dx + ErosionRadius];
                if (w < 1e-6f) continue;
                SafeAdd(map, res, cx + dx, cy + dy, -amount * (w / wTotal));
            }
        }
    }

    // ─────────────────────────────────────────────
    // Utility
    // ─────────────────────────────────────────────

    static int Index(int x, int y, int res) => y * res + x;

    static void SafeAdd(float[] map, int res, int x, int y, float v)
    {
        if (x < 0 || x >= res || y < 0 || y >= res) return;
        map[y * res + x] = Mathf.Clamp01(map[y * res + x] + v);
    }

    static float[] Flatten(float[,] src, int res)
    {
        float[] dst = new float[res * res];
        for (int row = 0; row < res; row++)
            for (int col = 0; col < res; col++)
                dst[row * res + col] = src[row, col];
        return dst;
    }

    static void Unflatten(float[] src, float[,] dst, int res)
    {
        for (int row = 0; row < res; row++)
            for (int col = 0; col < res; col++)
                dst[row, col] = src[row * res + col];
    }
}