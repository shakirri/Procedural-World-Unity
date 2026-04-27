using UnityEngine;
using UnityEngine.Rendering;

/// <summary>
/// Creates a simple flat water plane covering the entire world.
///
/// Mesh
/// ────
/// A single subdivided quad (configurable subdivisions for wave-displacement
/// shaders). For a purely flat appearance, 1 subdivision is sufficient.
///
/// Material
/// ────────
/// Auto-detects the active render pipeline and creates a semi-transparent
/// water material using the correct shader:
///   Built-in RP → Standard (Transparent)
///   URP         → Universal Render Pipeline/Lit (Surface: Transparent)
///   HDRP        → HDRP/Lit (Surface: Transparent)
///
/// You can replace the auto-generated material by assigning a custom one
/// to the MeshRenderer after generation, or by providing a material in the
/// WaterMaterial field before Play.
///
/// Setup
/// ─────
/// TerrainChunkManager calls Initialise(settings) automatically.
/// You can also add this component manually to any GameObject and call
/// Initialise() from your own code.
/// </summary>
[RequireComponent(typeof(MeshFilter))]
[RequireComponent(typeof(MeshRenderer))]
public class WaterPlane : MonoBehaviour
{
    [Tooltip("Override the auto-generated material. Leave null to use the auto-created one.")]
    public Material waterMaterial;

    [Tooltip("Grid subdivisions per axis. 1 = 2 triangles (flat). Increase for vertex-displaced water shaders.")]
    [Range(1, 64)]
    public int subdivisions = 1;

    // ─────────────────────────────────────────────
    // Public API
    // ─────────────────────────────────────────────

    /// <summary>
    /// Called by TerrainChunkManager immediately after the component is added.
    /// Builds the mesh and assigns the material.
    /// </summary>
    public void Initialise(WorldSettings settings)
    {
        // Extend the plane slightly beyond the world boundary to avoid
        // visible edge gaps when the camera is near the world perimeter.
        float padding = Mathf.Max(settings.terrainWidth, settings.terrainLength);
        float width   = settings.WorldWidth  + padding;
        float length  = settings.WorldLength + padding;
        float halfPad = padding * 0.5f;

        transform.position = new Vector3(-halfPad, settings.waterHeight, -halfPad);

        GetComponent<MeshFilter>().sharedMesh = BuildMesh(width, length, subdivisions);

        var mr = GetComponent<MeshRenderer>();
        mr.sharedMaterial = waterMaterial != null ? waterMaterial : BuildMaterial(settings);
        mr.shadowCastingMode  = ShadowCastingMode.Off;
        mr.receiveShadows     = false;

        gameObject.name = "WaterPlane";
    }

    // ─────────────────────────────────────────────
    // Mesh construction
    // ─────────────────────────────────────────────

    static Mesh BuildMesh(float width, float length, int subs)
    {
        int vertsX = subs + 1;
        int vertsZ = subs + 1;
        int vertCount = vertsX * vertsZ;

        var verts  = new Vector3[vertCount];
        var uvs    = new Vector2[vertCount];
        var norms  = new Vector3[vertCount];
        var tris   = new int[subs * subs * 6];

        for (int z = 0; z < vertsZ; z++)
        {
            for (int x = 0; x < vertsX; x++)
            {
                int i  = z * vertsX + x;
                float u = (float)x / subs;
                float v = (float)z / subs;
                verts[i] = new Vector3(u * width, 0f, v * length);
                uvs[i]   = new Vector2(u, v);
                norms[i] = Vector3.up;
            }
        }

        int t = 0;
        for (int z = 0; z < subs; z++)
        {
            for (int x = 0; x < subs; x++)
            {
                int bl = z * vertsX + x;
                int br = bl + 1;
                int tl = bl + vertsX;
                int tr = tl + 1;

                tris[t++] = bl; tris[t++] = tl; tris[t++] = tr;
                tris[t++] = bl; tris[t++] = tr; tris[t++] = br;
            }
        }

        var mesh = new Mesh();
        mesh.name      = "WaterMesh";
        mesh.indexFormat = UnityEngine.Rendering.IndexFormat.UInt32; // supports > 65k verts
        mesh.vertices  = verts;
        mesh.uv        = uvs;
        mesh.normals   = norms;
        mesh.triangles = tris;
        mesh.RecalculateBounds();
        return mesh;
    }

    // ─────────────────────────────────────────────
    // Material construction
    // ─────────────────────────────────────────────

    static Material BuildMaterial(WorldSettings settings)
    {
        if (GraphicsSettings.currentRenderPipeline == null)
            return BuildBuiltInMaterial(settings);

        string pipeline = GraphicsSettings.currentRenderPipeline.GetType().Name;

        if (pipeline.Contains("Universal") || pipeline.Contains("URP"))
            return BuildURPMaterial(settings);

        if (pipeline.Contains("HighDefinition") || pipeline.Contains("HDRP"))
            return BuildHDRPMaterial(settings);

        Debug.LogWarning("[WaterPlane] Unknown render pipeline — falling back to Built-in material.");
        return BuildBuiltInMaterial(settings);
    }

    // ── Built-in render pipeline ──────────────────────────────────────────

    static Material BuildBuiltInMaterial(WorldSettings settings)
    {
        var mat = new Material(Shader.Find("Standard"));

        // Transparent rendering mode (set via keywords + properties)
        mat.SetFloat("_Mode", 3f);               // Transparent mode
        mat.SetInt("_SrcBlend",  (int)BlendMode.SrcAlpha);
        mat.SetInt("_DstBlend",  (int)BlendMode.OneMinusSrcAlpha);
        mat.SetInt("_ZWrite", 0);
        mat.EnableKeyword("_ALPHABLEND_ON");
        mat.renderQueue = 3000;

        mat.color     = settings.waterColor;
        mat.SetFloat("_Smoothness", 0.85f);
        mat.SetFloat("_Metallic",   0.1f);
        SetTiling(mat, settings);
        return mat;
    }

    // ── Universal Render Pipeline ─────────────────────────────────────────

    static Material BuildURPMaterial(WorldSettings settings)
    {
        Shader shader = Shader.Find("Universal Render Pipeline/Lit");
        if (shader == null)
        {
            Debug.LogError("[WaterPlane] URP Lit shader not found. " +
                           "Add it to Always Included Shaders or assign a water material manually.");
            return new Material(Shader.Find("Hidden/InternalErrorShader"));
        }

        var mat = new Material(shader);

        // URP Lit surface type: 1 = Transparent
        mat.SetFloat("_Surface",  1f);
        mat.SetFloat("_Blend",    0f);  // Alpha blend
        mat.SetInt("_SrcBlend",   (int)BlendMode.SrcAlpha);
        mat.SetInt("_DstBlend",   (int)BlendMode.OneMinusSrcAlpha);
        mat.SetInt("_ZWrite", 0);
        mat.EnableKeyword("_SURFACE_TYPE_TRANSPARENT");
        mat.renderQueue = 3000;

        mat.SetColor("_BaseColor",  settings.waterColor);
        mat.SetFloat("_Smoothness", 0.88f);
        mat.SetFloat("_Metallic",   0.0f);
        SetTiling(mat, settings);
        return mat;
    }

    // ── High Definition Render Pipeline ───────────────────────────────────

    static Material BuildHDRPMaterial(WorldSettings settings)
    {
        Shader shader = Shader.Find("HDRP/Lit");
        if (shader == null)
        {
            Debug.LogError("[WaterPlane] HDRP Lit shader not found. Assign a water material manually.");
            return new Material(Shader.Find("Hidden/InternalErrorShader"));
        }

        var mat = new Material(shader);

        // HDRP: Surface type Transparent = 1
        mat.SetFloat("_SurfaceType",     1f);
        mat.SetFloat("_BlendMode",       0f);  // Alpha
        mat.SetInt("_ZWrite", 0);
        mat.renderQueue = 3000;

        mat.SetColor("_BaseColor",       settings.waterColor);
        mat.SetFloat("_Smoothness",      0.9f);
        mat.SetFloat("_Metallic",        0.0f);
        SetTiling(mat, settings);
        return mat;
    }

    // ── Shared helper ─────────────────────────────────────────────────────

    static void SetTiling(Material mat, WorldSettings settings)
    {
        // Compute UV scale so one texture tile = waterTextureTiling world units
        float scaleX = settings.WorldWidth  / settings.waterTextureTiling;
        float scaleZ = settings.WorldLength / settings.waterTextureTiling;
        mat.mainTextureScale = new Vector2(scaleX, scaleZ);
    }
}