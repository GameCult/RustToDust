using System;
using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using Godot;
using RustToDust.Core;

namespace RustToDust.Client;

/// <summary>
/// Renders the offline-baked 36 km x 36 km Swisstopo Valais Alps outer horizon skirt
/// (<c>assets/maps/sion/alpine_horizon.bin</c> + <c>alpine_horizon_albedo.png</c>),
/// welded seamlessly to Sion's +-1536 m perimeter with valley-height aerial perspective.
/// </summary>
public partial class AlpineHorizonRenderer : Node3D
{
    private const uint HorzMagic = 0x5A524F48u; // "HORZ" LE
    private const uint HorzVersion = 1u;
    private const int HeaderBytes = 24;
    private const int VertexStrideBytes = 16;

    private MeshInstance3D? _meshInstance;
    private ShaderMaterial? _material;
    private ImageTexture? _albedoTex;
    private bool _loadAttempted;
    private bool _loadedOk;

    public bool IsLoaded => _loadedOk;
    public int VertexCount { get; private set; }
    public int TriangleCount { get; private set; }

    public void Sync(ArenaMapKind mapKind, AtmosphereLutBaker.BakedAtmosphere? baked)
    {
        if (mapKind != ArenaMapKind.Sion)
        {
            if (_meshInstance is not null)
            {
                _meshInstance.Visible = false;
            }
            Visible = false;
            return;
        }

        EnsureLoaded();
        Visible = _loadedOk;
        if (_meshInstance is not null)
        {
            _meshInstance.Visible = _loadedOk;
        }

        if (_material is not null && baked is not null)
        {
            _material.SetShaderParameter("skyview_lut", baked.SkyViewTexture);
            _material.SetShaderParameter("sun_dir", baked.SunDirection);
            _material.SetShaderParameter("sun_transmittance", baked.SunTransmittance);
            _material.SetShaderParameter("horizon_elev", baked.HorizonElevationRad);
        }
    }

    private void EnsureLoaded()
    {
        if (_loadAttempted)
        {
            return;
        }
        _loadAttempted = true;

        string assetsDir = ClientAssets.LocateAssetsDirectory();
        string sionDir = Path.Combine(assetsDir, "maps", "sion");
        string binPath = Path.Combine(sionDir, "alpine_horizon.bin");
        string albPath = Path.Combine(sionDir, "alpine_horizon_albedo.png");
        if (!File.Exists(binPath) || !File.Exists(albPath))
        {
            GD.PrintErr($"AlpineHorizonRenderer: missing horizon assets at '{sionDir}'.");
            return;
        }

        byte[] raw = File.ReadAllBytes(binPath);
        if (raw.Length < HeaderBytes)
        {
            throw new InvalidDataException($"alpine_horizon.bin truncated ({raw.Length} bytes).");
        }

        ReadOnlySpan<byte> hdr = raw.AsSpan(0, HeaderBytes);
        uint magic = BinaryPrimitives.ReadUInt32LittleEndian(hdr[0..4]);
        uint ver = BinaryPrimitives.ReadUInt32LittleEndian(hdr[4..8]);
        int vCount = (int)BinaryPrimitives.ReadUInt32LittleEndian(hdr[8..12]);
        int iCount = (int)BinaryPrimitives.ReadUInt32LittleEndian(hdr[12..16]);
        float outerHalf = BinaryPrimitives.ReadSingleLittleEndian(hdr[20..24]);
        if (magic != HorzMagic || ver != HorzVersion || vCount <= 0 || iCount <= 0 || (iCount % 3) != 0)
        {
            throw new InvalidDataException($"Invalid HORZ header in '{binPath}' (magic=0x{magic:X8}, ver={ver}, v={vCount}, i={iCount}).");
        }

        int expectedPayload = vCount * VertexStrideBytes + iCount * 4;
        byte[] payload = new byte[expectedPayload];
        using (var ms = new MemoryStream(raw, HeaderBytes, raw.Length - HeaderBytes))
        using (var zs = new ZLibStream(ms, CompressionMode.Decompress))
        {
            int read = 0;
            while (read < expectedPayload)
            {
                int n = zs.Read(payload, read, expectedPayload - read);
                if (n <= 0)
                {
                    throw new InvalidDataException($"Truncated zlib payload in '{binPath}' ({read}/{expectedPayload}).");
                }
                read += n;
            }
        }

        var positions = new Vector3[vCount];
        var normals = new Vector3[vCount];
        var uvs = new Vector2[vCount];
        var colors = new Color[vCount];
        float invSpan = 1f / MathF.Max(1f, 2f * outerHalf);

        ReadOnlySpan<byte> vSpan = payload.AsSpan(0, vCount * VertexStrideBytes);
        for (int v = 0; v < vCount; v++)
        {
            ReadOnlySpan<byte> rec = vSpan.Slice(v * VertexStrideBytes, VertexStrideBytes);
            float x = BinaryPrimitives.ReadSingleLittleEndian(rec[0..4]);
            float y = BinaryPrimitives.ReadSingleLittleEndian(rec[4..8]);
            float z = BinaryPrimitives.ReadSingleLittleEndian(rec[8..12]);
            float nx = (rec[12] / 255f) * 2f - 1f;
            float ny = (rec[13] / 255f) * 2f - 1f;
            float nz = (rec[14] / 255f) * 2f - 1f;
            float snow = rec[15] / 255f;

            Vector3 nrm = new Vector3(nx, ny, nz);
            if (nrm.LengthSquared() < 1e-4f) nrm = Vector3.Up;
            else nrm = nrm.Normalized();

            positions[v] = new Vector3(x, y, z);
            normals[v] = nrm;
            uvs[v] = new Vector2((x + outerHalf) * invSpan, (z + outerHalf) * invSpan);
            colors[v] = new Color(snow, 1f - snow, 0f, 1f);
        }

        var indices = new int[iCount];
        ReadOnlySpan<byte> iSpan = payload.AsSpan(vCount * VertexStrideBytes, iCount * 4);
        for (int i = 0; i < iCount; i++)
        {
            indices[i] = (int)BinaryPrimitives.ReadUInt32LittleEndian(iSpan.Slice(i * 4, 4));
        }

        var arrays = new Godot.Collections.Array();
        arrays.Resize((int)Mesh.ArrayType.Max);
        arrays[(int)Mesh.ArrayType.Vertex] = positions;
        arrays[(int)Mesh.ArrayType.Normal] = normals;
        arrays[(int)Mesh.ArrayType.TexUV] = uvs;
        arrays[(int)Mesh.ArrayType.Color] = colors;
        arrays[(int)Mesh.ArrayType.Index] = indices;

        var mesh = new ArrayMesh();
        mesh.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arrays);

        var img = Image.LoadFromFile(albPath);
        if (img is null)
        {
            throw new InvalidOperationException($"Failed to load '{albPath}'.");
        }
        img.GenerateMipmaps();
        _albedoTex = ImageTexture.CreateFromImage(img);

        Shader shader = GD.Load<Shader>("res://alpine_horizon.gdshader")
            ?? throw new InvalidOperationException("Failed to load res://alpine_horizon.gdshader");
        _material = new ShaderMaterial { Shader = shader };
        _material.SetShaderParameter("albedo_tex", _albedoTex);
        _material.SetShaderParameter("outer_half_extent", outerHalf);
        _material.SetShaderParameter("sea_floor_y", 0f);

        _meshInstance = new MeshInstance3D
        {
            Name = "ValaisAlpsHorizonSkirt",
            Mesh = mesh,
            MaterialOverride = _material,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            IgnoreOcclusionCulling = true,
            CustomAabb = new Aabb(
                new Vector3(-outerHalf - 100f, -150f, -outerHalf - 100f),
                new Vector3((outerHalf + 100f) * 2f, 3600f, (outerHalf + 100f) * 2f))
        };
        AddChild(_meshInstance);

        VertexCount = vCount;
        TriangleCount = iCount / 3;
        _loadedOk = true;
    }
}
