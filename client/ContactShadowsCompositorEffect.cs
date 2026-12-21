using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Godot;

namespace RustToDust.Client;

/// <summary>
/// PostOpaque compute pass applying Bend-style IGN-dithered screen-space contact shadows
/// along short sun-facing rays (~0.35 m) on opaque scene geometry.
/// Runs immediately before GroundCoverCompositorEffect so grass blades are never double-darkened
/// against the terrain depth buffer.
/// </summary>
public partial class ContactShadowsCompositorEffect : CompositorEffect
{
    public const string ShaderPath = "res://shaders/contact_shadows.glsl";

    [StructLayout(LayoutKind.Sequential)]
    private struct ContactShadowUbo
    {
        public Vector4 Proj0;
        public Vector4 Proj1;
        public Vector4 Proj2;
        public Vector4 Proj3;
        public Vector4 InvProj0;
        public Vector4 InvProj1;
        public Vector4 InvProj2;
        public Vector4 InvProj3;
        public Vector4 SunDirViewEnergy;
        public Vector4 Params0; // rayLenM, baseMaxThickM, strength, maxDistM
        public Vector4 Params1; // fullW, fullH, zNear, zFar
    }

    private static readonly uint UboBytes = (uint)Marshal.SizeOf<ContactShadowUbo>();

    private readonly object _stateLock = new();
    private readonly object _rdDisposeLock = new();
    private Vector3 _sunDirWorld = new Vector3(0.45f, 0.55f, 0.70f).Normalized();
    private float _sunEnergy = 2.5f;
    private float _nightFactor;
    private bool _active = true;

    private RenderingDevice? _rd;
    private bool _rdInitialized;
    private bool _rdFailed;
    private bool _disposed;
    private Rid _shaderRid;
    private Rid _pipeRid;
    private Rid _nearestSamplerRid;
    private Rid _uboRid;
    private readonly byte[] _uboBytes = new byte[UboBytes];

    private struct CachedSetKey : IEquatable<CachedSetKey>
    {
        public Rid Depth;
        public Rid Color;
        public bool Equals(CachedSetKey other) => Depth == other.Depth && Color == other.Color;
        public override bool Equals(object? obj) => obj is CachedSetKey o && Equals(o);
        public override int GetHashCode() => HashCode.Combine(Depth.Id, Color.Id);
    }

    private readonly Dictionary<CachedSetKey, Rid> _uniformSetCache = new();
    private uint _frameCounter;
    private ulong _lastSampledTimestampFrame = ulong.MaxValue;

    public bool ProfilingEnabled { get; set; }
    public double LastGpuMs { get; private set; }

    public float RayLengthMeters { get; set; } = 0.35f;
    public float BaseMaxThicknessMeters { get; set; } = 0.24f;
    public float Strength { get; set; } = 0.48f;
    public float MaxDistanceMeters { get; set; } = 85f;

    public ContactShadowsCompositorEffect()
    {
        EffectCallbackType = EffectCallbackTypeEnum.PostOpaque;
        AccessResolvedColor = true;
        AccessResolvedDepth = true;
        Enabled = true;
    }

    public void SetSunState(Vector3 sunDirWorld, float sunEnergy, float nightFactor)
    {
        lock (_stateLock)
        {
            _sunDirWorld = sunDirWorld.LengthSquared() > 1e-6f ? sunDirWorld.Normalized() : new Vector3(0.45f, 0.55f, 0.70f).Normalized();
            _sunEnergy = float.IsFinite(sunEnergy) ? MathF.Max(0f, sunEnergy) : 0f;
            _nightFactor = Math.Clamp(nightFactor, 0f, 1f);
        }
    }

    public void SetActive(bool active)
    {
        lock (_stateLock)
        {
            _active = active;
        }
    }

    public override void _RenderCallback(int effectCallbackType, RenderData renderData)
    {
        if (effectCallbackType != (int)EffectCallbackTypeEnum.PostOpaque || _rdFailed || !Enabled)
        {
            return;
        }

        Vector3 sunDirWorld;
        float sunEnergy;
        float nightFactor;
        bool active;
        lock (_stateLock)
        {
            sunDirWorld = _sunDirWorld;
            sunEnergy = _sunEnergy;
            nightFactor = _nightFactor;
            active = _active;
        }

        if (!active || sunEnergy < 0.04f || nightFactor > 0.90f)
        {
            LastGpuMs = 0.0;
            return;
        }

        RenderingDevice? rd = RenderingServer.GetRenderingDevice();
        if (rd is null || renderData is null)
        {
            return;
        }

        using RenderSceneBuffers? rawBuffers = renderData.GetRenderSceneBuffers();
        if (rawBuffers is not RenderSceneBuffersRD sceneBuffers)
        {
            return;
        }

        using RenderSceneData? sceneData = renderData.GetRenderSceneData();
        if (sceneData is null)
        {
            return;
        }

        Vector2I fullSize = sceneBuffers.GetInternalSize();
        if (fullSize.X < 2 || fullSize.Y < 2)
        {
            return;
        }

        lock (_rdDisposeLock)
        {
            if (_disposed)
            {
                return;
            }
            if (!_rdInitialized)
            {
                if (!TryInitializeRd(rd))
                {
                    _rdFailed = true;
                    return;
                }
            }
        }

        if (ProfilingEnabled)
        {
            TrySampleTimestamps(rd);
        }

        Transform3D camXf = sceneData.GetCamTransform();
        const uint view = 0u;
        Projection rawProj = sceneData.GetViewProjection(view);
        Projection proj = BuildVulkanReverseZProj(rawProj);
        Projection invProj = proj.Inverse();

        Vector4 nearView = invProj * new Vector4(0f, 0f, 1f, 1f);
        Vector4 farView = invProj * new Vector4(0f, 0f, 0f, 1f);
        float zNear = MathF.Max(0.01f, MathF.Abs(nearView.W) > 1e-6f ? -nearView.Z / nearView.W : 0.05f);
        float zFar = MathF.Abs(farView.W) > 1e-6f && (-farView.Z / farView.W) > zNear + 1f
            ? -farView.Z / farView.W
            : 4800f;

        Vector3 sunDirView = camXf.Basis.Inverse() * sunDirWorld;
        if (sunDirView.LengthSquared() > 1e-6f)
        {
            sunDirView = sunDirView.Normalized();
        }
        else
        {
            sunDirView = new Vector3(0f, 1f, 0f);
        }

        float effEnergy = sunEnergy * (1f - nightFactor);
        var ubo = new ContactShadowUbo
        {
            Proj0 = proj.X,
            Proj1 = proj.Y,
            Proj2 = proj.Z,
            Proj3 = proj.W,
            InvProj0 = invProj.X,
            InvProj1 = invProj.Y,
            InvProj2 = invProj.Z,
            InvProj3 = invProj.W,
            SunDirViewEnergy = new Vector4(sunDirView.X, sunDirView.Y, sunDirView.Z, effEnergy),
            Params0 = new Vector4(RayLengthMeters, BaseMaxThicknessMeters, Strength, MaxDistanceMeters),
            Params1 = new Vector4(fullSize.X, fullSize.Y, zNear, zFar)
        };
        MemoryMarshal.Write(_uboBytes, in ubo);
        rd.BufferUpdate(_uboRid, 0, UboBytes, _uboBytes);

        _frameCounter++;
        uint viewCount = Math.Max(1u, sceneData.GetViewCount());
        bool captureThisFrame = ProfilingEnabled && (_frameCounter & 7u) == 0u && _frameCounter >= 24u && rd.GetCapturedTimestampsCount() < 180;

        if (captureThisFrame)
        {
            rd.CaptureTimestamp("Cut48b_CsStart");
        }

        long computeList = rd.ComputeListBegin();
        uint gx = (uint)((fullSize.X + 7) / 8);
        uint gy = (uint)((fullSize.Y + 7) / 8);
        for (uint v = 0; v < viewCount; v++)
        {
            Rid colorLayer = sceneBuffers.GetColorLayer(v, false);
            Rid depthLayer = sceneBuffers.GetDepthLayer(v, false);
            if (!colorLayer.IsValid || !depthLayer.IsValid)
            {
                continue;
            }
            Rid uniformSet = GetUniformSet(rd, depthLayer, colorLayer);
            rd.ComputeListBindComputePipeline(computeList, _pipeRid);
            rd.ComputeListBindUniformSet(computeList, uniformSet, 0);
            rd.ComputeListDispatch(computeList, gx, gy, 1);
        }
        rd.ComputeListEnd();

        if (captureThisFrame)
        {
            rd.CaptureTimestamp("Cut48b_CsEnd");
        }
    }

    private Rid GetUniformSet(RenderingDevice rd, Rid depthRid, Rid colorRid)
    {
        var key = new CachedSetKey { Depth = depthRid, Color = colorRid };
        if (_uniformSetCache.TryGetValue(key, out Rid existing) && existing.IsValid && rd.UniformSetIsValid(existing))
        {
            return existing;
        }
        if (_uniformSetCache.Count > 24)
        {
            foreach (Rid oldRid in _uniformSetCache.Values)
            {
                if (oldRid.IsValid && rd.UniformSetIsValid(oldRid))
                {
                    rd.FreeRid(oldRid);
                }
            }
            _uniformSetCache.Clear();
        }

        var ubo = new RDUniform
        {
            UniformType = RenderingDevice.UniformType.UniformBuffer,
            Binding = 0
        };
        ubo.AddId(_uboRid);

        var depth = new RDUniform
        {
            UniformType = RenderingDevice.UniformType.SamplerWithTexture,
            Binding = 1
        };
        depth.AddId(_nearestSamplerRid);
        depth.AddId(depthRid);

        var color = new RDUniform
        {
            UniformType = RenderingDevice.UniformType.Image,
            Binding = 2
        };
        color.AddId(colorRid);

        var set = rd.UniformSetCreate(new Godot.Collections.Array<RDUniform> { ubo, depth, color }, _shaderRid, 0);
        _uniformSetCache[key] = set;
        return set;
    }

    private bool TryInitializeRd(RenderingDevice rd)
    {
        _rd = rd;
        string glsl = ComputeShaderLoader.LoadGlslSource(ShaderPath);
        if (string.IsNullOrWhiteSpace(glsl))
        {
            GD.PrintErr($"ContactShadowsCompositorEffect: missing shader {ShaderPath}");
            return false;
        }
        using var src = new RDShaderSource
        {
            Language = RenderingDevice.ShaderLanguage.Glsl,
            SourceCompute = glsl
        };
        using RDShaderSpirV spirv = rd.ShaderCompileSpirVFromSource(src);
        string err = spirv.CompileErrorCompute;
        if (!string.IsNullOrEmpty(err))
        {
            GD.PrintErr($"ContactShadowsCompositorEffect: shader compile error:\n{err}");
            return false;
        }

        _shaderRid = rd.ShaderCreateFromSpirV(spirv, "contact_shadows");
        if (!_shaderRid.IsValid)
        {
            GD.PrintErr("ContactShadowsCompositorEffect: ShaderCreateFromSpirV failed.");
            return false;
        }
        _pipeRid = rd.ComputePipelineCreate(_shaderRid);
        if (!_pipeRid.IsValid)
        {
            GD.PrintErr("ContactShadowsCompositorEffect: ComputePipelineCreate failed.");
            return false;
        }

        _nearestSamplerRid = rd.SamplerCreate(new RDSamplerState
        {
            MinFilter = RenderingDevice.SamplerFilter.Nearest,
            MagFilter = RenderingDevice.SamplerFilter.Nearest,
            RepeatU = RenderingDevice.SamplerRepeatMode.ClampToEdge,
            RepeatV = RenderingDevice.SamplerRepeatMode.ClampToEdge,
            RepeatW = RenderingDevice.SamplerRepeatMode.ClampToEdge
        });

        _uboRid = rd.UniformBufferCreate(UboBytes, new byte[UboBytes]);
        _rdInitialized = true;
        return true;
    }

    private void TrySampleTimestamps(RenderingDevice rd)
    {
        uint count = rd.GetCapturedTimestampsCount();
        if (count < 2)
        {
            return;
        }
        ulong frame = rd.GetCapturedTimestampsFrame();
        if (frame == _lastSampledTimestampFrame)
        {
            return;
        }

        ulong tStart = 0;
        ulong tEnd = 0;
        bool hasStart = false;
        bool hasEnd = false;
        for (uint i = 0; i < count; i++)
        {
            string name = rd.GetCapturedTimestampName(i);
            if (name == "Cut48b_CsStart")
            {
                tStart = rd.GetCapturedTimestampGpuTime(i);
                hasStart = true;
            }
            else if (name == "Cut48b_CsEnd")
            {
                tEnd = rd.GetCapturedTimestampGpuTime(i);
                hasEnd = true;
            }
        }
        if (hasStart && hasEnd && tEnd >= tStart)
        {
            LastGpuMs = (tEnd - tStart) / 1_000_000.0;
            _lastSampledTimestampFrame = frame;
        }
    }

    private static Projection BuildVulkanReverseZProj(Projection rawProj)
    {
        Vector4 testNear = rawProj * new Vector4(0f, 0f, -0.05f, 1f);
        Projection revProj = (testNear.W != 0f && (testNear.Z / testNear.W) < 0f)
            ? Projection.CreateDepthCorrection(flipY: false) * rawProj
            : rawProj;

        Vector4 testTop = revProj * new Vector4(0f, 1f, -2f, 1f);
        if (MathF.Abs(testTop.W) > 1e-6f && (testTop.Y / testTop.W) > 0f)
        {
            revProj.X = new Vector4(revProj.X.X, -revProj.X.Y, revProj.X.Z, revProj.X.W);
            revProj.Y = new Vector4(revProj.Y.X, -revProj.Y.Y, revProj.Y.Z, revProj.Y.W);
            revProj.Z = new Vector4(revProj.Z.X, -revProj.Z.Y, revProj.Z.Z, revProj.Z.W);
            revProj.W = new Vector4(revProj.W.X, -revProj.W.Y, revProj.W.Z, revProj.W.W);
        }

        return revProj;
    }

    public void DisposeRdResources()
    {
        lock (_rdDisposeLock)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            if (_rd is null)
            {
                return;
            }
            foreach (Rid setRid in _uniformSetCache.Values)
            {
                if (setRid.IsValid && _rd.UniformSetIsValid(setRid))
                {
                    _rd.FreeRid(setRid);
                }
            }
            _uniformSetCache.Clear();

            if (_uboRid.IsValid) _rd.FreeRid(_uboRid);
            if (_nearestSamplerRid.IsValid) _rd.FreeRid(_nearestSamplerRid);
            if (_pipeRid.IsValid) _rd.FreeRid(_pipeRid);
            if (_shaderRid.IsValid) _rd.FreeRid(_shaderRid);

            _uboRid = new Rid();
            _nearestSamplerRid = new Rid();
            _pipeRid = new Rid();
            _shaderRid = new Rid();
            _rd = null;
        }
    }
}
