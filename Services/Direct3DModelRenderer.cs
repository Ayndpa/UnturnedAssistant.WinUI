using System.Numerics;
using System.Runtime.InteropServices;
using Vortice.D3DCompiler;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace UnturnedAssistant.WinUI.Services;

/// <summary>
/// Renders extracted 3D Unturned item/vehicle meshes with Unity albedo textures
/// using Windows native Direct3D 11 (d3d11.dll) with full GPU resource reuse.
/// </summary>
public sealed class Direct3DModelRenderer : IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    private struct CameraConstants
    {
        public Matrix4x4 WorldViewProj;
        public Matrix4x4 World;
        public Vector4 CameraPos;
        public Vector4 KeyLightDir;
        public Vector4 FillLightDir;
    }

    private const string HlslSource = """
        cbuffer CameraCB : register(b0)
        {
            float4x4 WorldViewProj;
            float4x4 World;
            float4 CameraPos;
            float4 KeyLightDir;
            float4 FillLightDir;
        };

        Texture2D AlbedoTex : register(t0);
        SamplerState LinearSampler : register(s0);

        struct VSInput
        {
            float3 Position : POSITION;
            float3 Normal   : NORMAL;
            float2 TexCoord : TEXCOORD0;
            float4 Color    : COLOR;
        };

        struct PSInput
        {
            float4 Position : SV_POSITION;
            float3 WorldPos : TEXCOORD0;
            float3 Normal   : TEXCOORD1;
            float2 TexCoord : TEXCOORD2;
            float4 Color    : COLOR;
        };

        PSInput VSMain(VSInput input)
        {
            PSInput output;
            float4 worldPos = mul(float4(input.Position, 1.0f), World);
            output.Position = mul(float4(input.Position, 1.0f), WorldViewProj);
            output.WorldPos = worldPos.xyz;
            output.Normal   = normalize(mul(float4(input.Normal, 0.0f), World).xyz);
            output.TexCoord = input.TexCoord;
            output.Color    = input.Color;
            return output;
        }

        float4 PSMain(PSInput input) : SV_TARGET
        {
            float3 N = normalize(input.Normal);
            float3 V = normalize(CameraPos.xyz - input.WorldPos);

            float3 L1 = normalize(KeyLightDir.xyz);
            float3 L2 = normalize(FillLightDir.xyz);

            float ndl1 = saturate(dot(N, L1));
            float ndl2 = saturate(dot(N, L2));

            float3 H1 = normalize(L1 + V);
            float spec = pow(saturate(dot(N, H1)), 28.0f) * 0.16f;
            float rim = pow(1.0f - saturate(dot(N, V)), 3.0f) * 0.14f;

            float hemi = N.y * 0.5f + 0.5f;
            float3 ambient = lerp(float3(0.28f, 0.30f, 0.34f), float3(0.48f, 0.50f, 0.54f), hemi);

            float4 texSample = AlbedoTex.Sample(LinearSampler, input.TexCoord);
            float3 baseColor = texSample.rgb * input.Color.rgb;
            float3 lit = baseColor * (ambient + ndl1 * 0.68f + ndl2 * 0.24f) + float3(1.0f, 1.0f, 1.0f) * (spec + rim);

            return float4(saturate(lit), 1.0f);
        }
        """;

    private readonly object _renderLock = new();
    private ID3D11Device? _device;
    private ID3D11DeviceContext? _context;
    private ID3D11VertexShader? _vertexShader;
    private ID3D11PixelShader? _pixelShader;
    private ID3D11InputLayout? _inputLayout;
    private ID3D11Buffer? _constantBuffer;
    private ID3D11RasterizerState? _rasterizerState;
    private ID3D11DepthStencilState? _depthStencilState;
    private ID3D11SamplerState? _linearSampler;
    private ID3D11SamplerState? _pointSampler;
    private ID3D11Texture2D? _whiteFallbackTex;
    private ID3D11ShaderResourceView? _whiteFallbackSrv;
    private bool _initialized;

    // Reusable render-target resources
    private int _rtWidth;
    private int _rtHeight;
    private uint _sampleCount = 1;
    private ID3D11Texture2D? _msaaColorTex;
    private ID3D11RenderTargetView? _rtv;
    private ID3D11Texture2D? _depthTex;
    private ID3D11DepthStencilView? _dsv;
    private ID3D11Texture2D? _resolveTex;
    private ID3D11Texture2D? _stagingTex;

    // Cached GPU buffers for the currently bound model (zero allocation while rotating/zooming!)
    private ExtractedModel? _boundModel;
    private ID3D11Buffer? _boundVb;
    private ID3D11Buffer? _boundIb;
    private readonly Dictionary<ExtractedTexture, (ID3D11Texture2D Tex, ID3D11ShaderResourceView Srv)> _boundTextures = [];

    private void EnsureInitialized()
    {
        if (_initialized) return;

        FeatureLevel[] levels = [FeatureLevel.Level_11_1, FeatureLevel.Level_11_0, FeatureLevel.Level_10_1];

        var hr = D3D11.D3D11CreateDevice(
            null,
            DriverType.Hardware,
            DeviceCreationFlags.BgraSupport,
            levels,
            out _device,
            out _context);

        if (hr.Failure || _device is null || _context is null)
        {
            D3D11.D3D11CreateDevice(
                null,
                DriverType.Warp,
                DeviceCreationFlags.BgraSupport,
                levels,
                out _device,
                out _context).CheckError();
        }

        var vsBlob = Compiler.Compile(HlslSource, "VSMain", "model.hlsl", "vs_4_0");
        var psBlob = Compiler.Compile(HlslSource, "PSMain", "model.hlsl", "ps_4_0");

        _vertexShader = _device!.CreateVertexShader(vsBlob.Span);
        _pixelShader = _device.CreatePixelShader(psBlob.Span);

        InputElementDescription[] inputElements =
        [
            new("POSITION", 0, Format.R32G32B32_Float, 0, 0),
            new("NORMAL", 0, Format.R32G32B32_Float, 12, 0),
            new("TEXCOORD", 0, Format.R32G32_Float, 24, 0),
            new("COLOR", 0, Format.R32G32B32A32_Float, 32, 0),
        ];
        _inputLayout = _device.CreateInputLayout(inputElements, vsBlob.Span);

        _constantBuffer = _device.CreateBuffer(
            (uint)Marshal.SizeOf<CameraConstants>(),
            BindFlags.ConstantBuffer,
            ResourceUsage.Dynamic,
            CpuAccessFlags.Write);

        _rasterizerState = _device.CreateRasterizerState(new RasterizerDescription
        {
            FillMode = FillMode.Solid,
            CullMode = CullMode.None,
            FrontCounterClockwise = false,
            DepthClipEnable = true,
            MultisampleEnable = true,
        });

        _depthStencilState = _device.CreateDepthStencilState(new DepthStencilDescription
        {
            DepthEnable = true,
            DepthWriteMask = DepthWriteMask.All,
            DepthFunc = ComparisonFunction.Less,
        });

        _linearSampler = _device.CreateSamplerState(new SamplerDescription
        {
            Filter = Filter.Anisotropic,
            AddressU = TextureAddressMode.Wrap,
            AddressV = TextureAddressMode.Wrap,
            AddressW = TextureAddressMode.Wrap,
            MaxAnisotropy = 8,
            MinLOD = 0,
            MaxLOD = float.MaxValue,
        });

        _pointSampler = _device.CreateSamplerState(new SamplerDescription
        {
            Filter = Filter.MinMagMipPoint,
            AddressU = TextureAddressMode.Wrap,
            AddressV = TextureAddressMode.Wrap,
            AddressW = TextureAddressMode.Wrap,
            MinLOD = 0,
            MaxLOD = float.MaxValue,
        });

        byte[] whitePixel = [255, 255, 255, 255];
        _whiteFallbackTex = CreateBgraTexture(_device, 1, 1, whitePixel);
        _whiteFallbackSrv = _device.CreateShaderResourceView(_whiteFallbackTex);

        _initialized = true;
    }

    private void EnsureRenderTargets(int width, int height)
    {
        if (_rtWidth == width && _rtHeight == height && _msaaColorTex is not null)
            return;

        DisposeRenderTargets();

        var device = _device!;
        _sampleCount = device.CheckMultisampleQualityLevels(Format.B8G8R8A8_UNorm, 2) > 0 ? 2u : 1u;

        _msaaColorTex = device.CreateTexture2D(new Texture2DDescription
        {
            Width = (uint)width,
            Height = (uint)height,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.B8G8R8A8_UNorm,
            SampleDescription = new SampleDescription(_sampleCount, 0),
            Usage = ResourceUsage.Default,
            BindFlags = BindFlags.RenderTarget,
        });
        _rtv = device.CreateRenderTargetView(_msaaColorTex);

        _depthTex = device.CreateTexture2D(new Texture2DDescription
        {
            Width = (uint)width,
            Height = (uint)height,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.D24_UNorm_S8_UInt,
            SampleDescription = new SampleDescription(_sampleCount, 0),
            Usage = ResourceUsage.Default,
            BindFlags = BindFlags.DepthStencil,
        });
        _dsv = device.CreateDepthStencilView(_depthTex);

        _resolveTex = device.CreateTexture2D(new Texture2DDescription
        {
            Width = (uint)width,
            Height = (uint)height,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.B8G8R8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default,
            BindFlags = BindFlags.None,
        });

        _stagingTex = device.CreateTexture2D(new Texture2DDescription
        {
            Width = (uint)width,
            Height = (uint)height,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.B8G8R8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Staging,
            BindFlags = BindFlags.None,
            CPUAccessFlags = CpuAccessFlags.Read,
        });

        _rtWidth = width;
        _rtHeight = height;
    }

    public void ReleaseModelResources()
    {
        lock (_renderLock)
        {
            DisposeBoundModel();
        }
    }

    private void EnsureBoundModel(ExtractedModel model)
    {
        if (ReferenceEquals(_boundModel, model))
            return;

        DisposeBoundModel();

        var device = _device!;
        _boundVb = device.CreateBuffer(model.Vertices, BindFlags.VertexBuffer);
        _boundIb = device.CreateBuffer(model.Indices, BindFlags.IndexBuffer);

        foreach (var sm in model.SubMeshes)
        {
            if (sm.AlbedoTexture is not null && !_boundTextures.ContainsKey(sm.AlbedoTexture))
            {
                var t2d = CreateBgraTexture(device, sm.AlbedoTexture.Width, sm.AlbedoTexture.Height, sm.AlbedoTexture.BgraPixels);
                var srv = device.CreateShaderResourceView(t2d);
                _boundTextures[sm.AlbedoTexture] = (t2d, srv);
            }
        }

        _boundModel = model;
    }

    private void DisposeRenderTargets()
    {
        _stagingTex?.Dispose(); _stagingTex = null;
        _resolveTex?.Dispose(); _resolveTex = null;
        _dsv?.Dispose(); _dsv = null;
        _depthTex?.Dispose(); _depthTex = null;
        _rtv?.Dispose(); _rtv = null;
        _msaaColorTex?.Dispose(); _msaaColorTex = null;
        _rtWidth = 0;
        _rtHeight = 0;
    }

    private void DisposeBoundModel()
    {
        foreach (var entry in _boundTextures.Values)
        {
            entry.Srv.Dispose();
            entry.Tex.Dispose();
        }
        _boundTextures.Clear();
        _boundIb?.Dispose(); _boundIb = null;
        _boundVb?.Dispose(); _boundVb = null;
        _boundModel = null;
    }

    private static ID3D11Texture2D CreateBgraTexture(ID3D11Device device, int width, int height, byte[] bgraPixels)
    {
        var handle = GCHandle.Alloc(bgraPixels, GCHandleType.Pinned);
        try
        {
            var initData = new SubresourceData(handle.AddrOfPinnedObject(), (uint)(width * 4));
            return device.CreateTexture2D(
                new Texture2DDescription
                {
                    Width = (uint)width,
                    Height = (uint)height,
                    MipLevels = 1,
                    ArraySize = 1,
                    Format = Format.B8G8R8A8_UNorm,
                    SampleDescription = new SampleDescription(1, 0),
                    Usage = ResourceUsage.Immutable,
                    BindFlags = BindFlags.ShaderResource,
                },
                [initData]);
        }
        finally
        {
            handle.Free();
        }
    }

    public void RenderToBgra(
        ExtractedModel model,
        byte[] destinationBgra,
        int width = 440,
        int height = 320,
        float yawRadians = 0f,
        float pitchRadians = 0f,
        float zoom = 1.0f,
        bool orthographic = true)
    {
        lock (_renderLock)
        {
            EnsureInitialized();
            EnsureRenderTargets(width, height);
            EnsureBoundModel(model);

            var ctx = _context!;

            // Align model to Unturned's in-game Icon camera orientation (+Z forward, +Y up).
            // For models without an Icon camera (e.g. vehicles facing +Z), rotate to an elevated front-3/4 view.
            var alignRot = model.HasIconCamera
                ? Matrix4x4.CreateLookAtLeftHanded(Vector3.Zero, model.IconForward, model.IconUp)
                : Matrix4x4.CreateRotationY(MathF.PI - 0.65f) * Matrix4x4.CreateRotationX(-0.38f);

            var userRot = Matrix4x4.CreateRotationY(yawRadians) * Matrix4x4.CreateRotationX(pitchRadians);
            var rotMat = alignRot * userRot;

            // Compute tight bounds in aligned space so the icon fills the frame cleanly like in-game
            var minA = new Vector3(float.MaxValue);
            var maxA = new Vector3(float.MinValue);
            foreach (var v in model.Vertices)
            {
                var p = Vector3.Transform(v.Position - model.Center, alignRot);
                minA = Vector3.Min(minA, p);
                maxA = Vector3.Max(maxA, p);
            }
            var alignedCenter = (minA + maxA) * 0.5f;
            var extentX = Math.Max(0.001f, maxA.X - minA.X);
            var extentY = Math.Max(0.001f, maxA.Y - minA.Y);
            var extentZ = Math.Max(0.001f, maxA.Z - minA.Z);

            var world = Matrix4x4.CreateTranslation(-model.Center)
                      * alignRot
                      * Matrix4x4.CreateTranslation(-alignedCenter)
                      * userRot;

            var aspect = (float)width / height;
            var clampedZoom = Math.Clamp(zoom, 0.4f, 3.0f);
            var maxDim = Math.Max(extentX, Math.Max(extentY, extentZ));

            Matrix4x4 view;
            Matrix4x4 proj;
            Vector3 camPos;

            if (orthographic)
            {
                // Fit tight orthographic box (15% padding) matching Unturned's inventory icon camera
                var pad = 1.18f / clampedZoom;
                var halfH = Math.Max(extentY * 0.5f, (extentX * 0.5f) / aspect) * pad;
                var halfW = halfH * aspect;
                var camDist = maxDim * 2.5f + 1.0f;
                camPos = new Vector3(0f, 0f, -camDist);
                view = Matrix4x4.CreateLookAtLeftHanded(camPos, Vector3.Zero, Vector3.UnitY);
                proj = Matrix4x4.CreateOrthographicLeftHanded(halfW * 2f, halfH * 2f, 0.05f, camDist * 4f);
            }
            else
            {
                var camDist = (maxDim * 1.45f) / clampedZoom;
                camPos = new Vector3(0f, 0.05f * maxDim, -camDist);
                view = Matrix4x4.CreateLookAtLeftHanded(camPos, Vector3.Zero, Vector3.UnitY);
                proj = Matrix4x4.CreatePerspectiveFieldOfViewLeftHanded(MathF.PI / 4.5f, aspect, 0.05f, camDist * 8f);
            }

            var cbData = new CameraConstants
            {
                WorldViewProj = Matrix4x4.Transpose(world * view * proj),
                World = Matrix4x4.Transpose(world),
                CameraPos = new Vector4(camPos, 1f),
                KeyLightDir = new Vector4(Vector3.Normalize(new Vector3(0.45f, 0.70f, -0.80f)), 0f),
                FillLightDir = new Vector4(Vector3.Normalize(new Vector3(-0.60f, 0.30f, -0.50f)), 0f),
            };

            var mappedCb = ctx.Map(_constantBuffer!, MapMode.WriteDiscard);
            Marshal.StructureToPtr(cbData, mappedCb.DataPointer, false);
            ctx.Unmap(_constantBuffer!, 0);

            ctx.ClearRenderTargetView(_rtv!, new Color4(0f, 0f, 0f, 0f));
            ctx.ClearDepthStencilView(_dsv!, DepthStencilClearFlags.Depth, 1.0f, 0);

            ctx.OMSetRenderTargets(_rtv!, _dsv!);
            ctx.OMSetDepthStencilState(_depthStencilState);
            ctx.RSSetState(_rasterizerState);
            ctx.RSSetViewport(new Viewport(0, 0, width, height, 0f, 1f));

            ctx.IASetInputLayout(_inputLayout);
            ctx.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
            ctx.IASetVertexBuffer(0, _boundVb!, (uint)Marshal.SizeOf<ModelVertex>());
            ctx.IASetIndexBuffer(_boundIb!, Format.R32_UInt, 0);

            ctx.VSSetShader(_vertexShader);
            ctx.VSSetConstantBuffer(0, _constantBuffer);
            ctx.PSSetShader(_pixelShader);
            ctx.PSSetConstantBuffer(0, _constantBuffer);

            foreach (var sm in model.SubMeshes)
            {
                var usePoint = sm.AlbedoTexture?.UsePointFilter == true;
                ctx.PSSetSampler(0, usePoint ? _pointSampler : _linearSampler);
                var srv = sm.AlbedoTexture is not null && _boundTextures.TryGetValue(sm.AlbedoTexture, out var entry)
                    ? entry.Srv
                    : _whiteFallbackSrv!;
                ctx.PSSetShaderResource(0, srv);
                ctx.DrawIndexed((uint)sm.IndexCount, (uint)sm.StartIndex, 0);
            }
            ctx.PSSetShaderResource(0, null!);

            if (_sampleCount > 1)
            {
                ctx.ResolveSubresource(_resolveTex!, 0, _msaaColorTex!, 0, Format.B8G8R8A8_UNorm);
                ctx.CopyResource(_stagingTex!, _resolveTex!);
            }
            else
            {
                ctx.CopyResource(_stagingTex!, _msaaColorTex!);
            }

            var mapped = ctx.Map(_stagingTex!, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
            try
            {
                var rowBytes = width * 4;
                for (var y = 0; y < height; y++)
                {
                    Marshal.Copy(mapped.DataPointer + y * (int)mapped.RowPitch, destinationBgra, y * rowBytes, rowBytes);
                }
            }
            finally
            {
                ctx.Unmap(_stagingTex!, 0);
            }
        }
    }

    public void Dispose()
    {
        lock (_renderLock)
        {
            DisposeBoundModel();
            DisposeRenderTargets();
            _whiteFallbackSrv?.Dispose();
            _whiteFallbackTex?.Dispose();
            _linearSampler?.Dispose();
            _pointSampler?.Dispose();
            _depthStencilState?.Dispose();
            _rasterizerState?.Dispose();
            _constantBuffer?.Dispose();
            _inputLayout?.Dispose();
            _pixelShader?.Dispose();
            _vertexShader?.Dispose();
            _context?.Dispose();
            _device?.Dispose();
            _initialized = false;
        }
    }
}
