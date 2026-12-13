// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Profiling;
using Unity.Profiling.LowLevel;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using UnityEngine.XR;

namespace GaussianSplatting.Runtime
{
#if UNITY_6000_5_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    class GaussianSplatRenderSystem
    {
        // ReSharper disable MemberCanBePrivate.Global - used by HDRP/URP features that are not always compiled
        internal static readonly ProfilerMarker s_ProfDraw = new(ProfilerCategory.Render, "GaussianSplat.Draw", MarkerFlags.SampleGPU);
        internal static readonly ProfilerMarker s_ProfCompose = new(ProfilerCategory.Render, "GaussianSplat.Compose", MarkerFlags.SampleGPU);
        internal static readonly ProfilerMarker s_ProfCalcView = new(ProfilerCategory.Render, "GaussianSplat.CalcView", MarkerFlags.SampleGPU);
        // ReSharper restore MemberCanBePrivate.Global

        public static GaussianSplatRenderSystem instance => ms_Instance ??= new GaussianSplatRenderSystem();
        static GaussianSplatRenderSystem ms_Instance;

        readonly Dictionary<GaussianSplatRenderer, MaterialPropertyBlock> m_Splats = new();
        readonly HashSet<Camera> m_CameraCommandBuffersDone = new();
        readonly List<(GaussianSplatRenderer, MaterialPropertyBlock)> m_ActiveSplats = new();
        readonly RenderTargetIdentifier[] m_ReprojectionTargets =
        {
            new(GaussianSplatRenderer.Props.GaussianSplatRT),
            new(GaussianSplatRenderer.Props.GaussianSplatDepthRT)
        };

        CommandBuffer m_CommandBuffer;
        GraphicsBuffer m_QuadIndexBuffer;
        GraphicsBuffer m_GlobalUniforms;
        Material m_MatSplats, m_MatComposite, m_MatDebugPoints;
        uint m_FrameOffset;
        GraphicsBuffer m_GpuView, m_GpuSortDistances, m_GpuSortKeys;
        GpuSorting m_Sorter;
        GpuSorting.Args m_SorterArgs;
        readonly MaterialPropertyBlock m_DrawProperties = new();
        int m_SplatCount;
        string m_BufferError;
        const int kGpuViewDataSize = 28;
        GaussianSplatTemporalAccumulator m_TemporalAccumulator;
        int m_SceneVersion;
#if UNITY_EDITOR
        readonly HashSet<Camera> m_RenderedSceneViews = new();
#endif

        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential, Size = 16)]
        struct SplatGlobalUniforms // match cbuffer SplatGlobalUniforms in shaders
        {
            // ReSharper disable once NotAccessedField.Local - used on shader side
            public uint transparencyMode;
            // ReSharper disable once NotAccessedField.Local - used on shader side
            public uint frameOffset;
        }

        public void RegisterSplat(GaussianSplatRenderer r)
        {
            if (m_Splats.Count == 0)
            {
                if (GraphicsSettings.currentRenderPipeline == null)
                    Camera.onPreCull += OnPreCullCamera;
#if UNITY_EDITOR
                UnityEditor.ObjectChangeEvents.changesPublished += OnSceneChanged;
                UnityEditor.SceneView.beforeSceneGui += OnBeforeSceneGUI;
#endif
            }

            m_Splats.Add(r, new MaterialPropertyBlock());
            InvalidateTemporalHistory();
        }

        public void UnregisterSplat(GaussianSplatRenderer r)
        {
            if (!m_Splats.ContainsKey(r))
                return;
            m_Splats.Remove(r);
            InvalidateTemporalHistory();
            if (m_Splats.Count == 0)
                CleanupAfterAllSplatsDeleted();
        }

        void CleanupAfterAllSplatsDeleted()
        {
            if (m_CameraCommandBuffersDone != null)
            {
                if (m_CommandBuffer != null)
                {
                    foreach (var cam in m_CameraCommandBuffersDone)
                    {
                        if (cam)
                            cam.RemoveCommandBuffer(CameraEvent.BeforeForwardAlpha, m_CommandBuffer);
                    }
                }
                m_CameraCommandBuffersDone.Clear();
            }

            m_ActiveSplats.Clear();
            DisposeSplatBuffers();
            m_Sorter = null;
            m_QuadIndexBuffer?.Dispose();
            m_QuadIndexBuffer = null;
            m_CommandBuffer?.Dispose();
            m_CommandBuffer = null;
            m_GlobalUniforms?.Dispose();
            m_GlobalUniforms = null;
            UnityEngine.Object.DestroyImmediate(m_MatSplats);
            UnityEngine.Object.DestroyImmediate(m_MatComposite);
            UnityEngine.Object.DestroyImmediate(m_MatDebugPoints);
            Camera.onPreCull -= OnPreCullCamera;
            m_TemporalAccumulator?.Dispose();
            m_TemporalAccumulator = null;
#if UNITY_EDITOR
            UnityEditor.ObjectChangeEvents.changesPublished -= OnSceneChanged;
            UnityEditor.SceneView.beforeSceneGui -= OnBeforeSceneGUI;
            m_RenderedSceneViews.Clear();
#endif
        }

        public void InvalidateTemporalHistory() => ++m_SceneVersion;

        void DisposeSplatBuffers()
        {
            m_GpuView?.Dispose(); m_GpuView = null;
            m_GpuSortDistances?.Dispose(); m_GpuSortDistances = null;
            m_GpuSortKeys?.Dispose(); m_GpuSortKeys = null;
            m_SorterArgs.resources.Dispose();
            m_SorterArgs = default;
        }

        void EnsureSplatBuffers()
        {
            bool sorting = GaussianSplatRenderingOptions.instance.needSorting;
            // note: view compute kernel still needs valid bindings,
            // even when it does not write sort keys
            int sortCount = sorting ? m_SplatCount : 1;
            if (m_GpuView != null && m_GpuView.count == m_SplatCount &&
                m_GpuSortKeys.count == sortCount && (m_SorterArgs.resources.altBuffer != null) == sorting)
                return;
            DisposeSplatBuffers();
            try
            {
                m_GpuView = new GraphicsBuffer(GraphicsBuffer.Target.Structured, m_SplatCount, kGpuViewDataSize) {name = "GaussianSplatViewData"};
                m_GpuSortDistances = new GraphicsBuffer(GraphicsBuffer.Target.Structured, sortCount, 4) {name = "GaussianSplatSortDistances"};
                m_GpuSortKeys = new GraphicsBuffer(GraphicsBuffer.Target.Structured, sortCount, 4) {name = "GaussianSplatSortIndices"};
                if (!sorting)
                    return;
                m_Sorter ??= new GpuSorting(GaussianSplatRenderingOptions.instance.csUtilities);
                m_SorterArgs = new GpuSorting.Args
                {
                    count = (uint)m_SplatCount,
                    inputKeys = m_GpuSortDistances,
                    inputValues = m_GpuSortKeys,
                    resources = GpuSorting.SupportResources.Load((uint)m_SplatCount)
                };
            }
            catch
            {
                DisposeSplatBuffers();
                throw;
            }
        }

#if UNITY_EDITOR
        // Invalidate temporal history upon scene edits. Ignore camera changes,
        // since e.g. reprojected temporal filtering can handle camera movement; for
        // non-reprojected case this will be handled elsewhere.
        void OnSceneChanged(ref UnityEditor.ObjectChangeEventStream stream)
        {
            for (int i = 0; i < stream.length; ++i)
            {
                if (stream.GetEventType(i) == UnityEditor.ObjectChangeKind.ChangeGameObjectOrComponentProperties)
                {
                    stream.GetChangeGameObjectOrComponentPropertiesEvent(i, out var change);
#if UNITY_6000_6_OR_NEWER
                    var obj = UnityEditor.EditorUtility.EntityIdToObject(change.entityId);
#elif UNITY_6000_3_OR_NEWER
                    var obj = UnityEditor.EditorUtility.EntityIdToObject(change.instanceId);
#else
                    var obj = UnityEditor.EditorUtility.InstanceIDToObject(change.instanceId);
#endif
                    if (obj is Camera || obj is Transform tr && tr.GetComponent<Camera>() != null)
                        continue;
                }
                InvalidateTemporalHistory();
                break;
            }
        }
        void OnBeforeSceneGUI(UnityEditor.SceneView view) => m_RenderedSceneViews.Remove(view.camera);
#endif

        internal int GetTemporalSceneHash()
        {
            var hash = new HashCode();
            hash.Add(m_SceneVersion);
            var options = GaussianSplatRenderingOptions.instance;
            hash.Add(options.m_SHOnly);
            foreach (var (gs, _) in m_ActiveSplats)
            {
                hash.Add(gs);
                hash.Add(gs.transform.localToWorldMatrix);
                hash.Add(gs.m_SplatScale);
                hash.Add(gs.m_OpacityScale);
                hash.Add(gs.m_SHOrder);
            }
            return hash.ToHashCode();
        }

        // ReSharper disable once MemberCanBePrivate.Global - used by HDRP/URP features that are not always compiled
        public bool GatherSplatsForCamera(Camera cam)
        {
            if (cam.cameraType == CameraType.Preview)
                return false;
            // gather all active & valid splat objects
            m_ActiveSplats.Clear();
            foreach (var kvp in m_Splats)
            {
                var gs = kvp.Key;
                if (gs == null || !gs.isActiveAndEnabled || !gs.HasValidRenderSetup)
                    continue;
                m_ActiveSplats.Add((kvp.Key, kvp.Value));
            }
            if (m_ActiveSplats.Count == 0)
                return false;

            // points read source buffers directly; no need for shared view/sort buffers
            if (GaussianSplatRenderingOptions.instance.m_RenderMode == RenderMode.DebugPoints)
                return true;

            long count = 0;
            string error = null;
            foreach (var (gs, _) in m_ActiveSplats)
            {
                count += gs.splatCount;
                
                // view preparation dispatch is 1D, with 1024 group size
                int splatLimit = 65535 * 1024;
                if (gs.splatCount > splatLimit)
                    error = $"Can't render '{gs.name}': view preparation supports at most {splatLimit:N0} splats per object";
            }

            // check view data buffer against maximum supported by system
            long bytes = count * kGpuViewDataSize;
            long limit = SystemInfo.maxGraphicsBufferSize;
            if (count > int.MaxValue || bytes > limit)
                error = $"Cannot render all {count:N0} splats: shared view buffer needs {bytes:N0} bytes (max graphics buffer size {limit:N0})";
            
            // radix sort dispatches one group per 3840 keys
            var options = GaussianSplatRenderingOptions.instance;
            int sortLimit = 65535 * 3840;
            if (options.m_RenderMode == RenderMode.Splats && options.needSorting && count > sortLimit)
                error = $"Cannot sort all {count:N0} splats: we support at most {sortLimit:N0} splats";
            if (error != null)
            {
                if (m_BufferError != error) Debug.LogError(error);
                m_BufferError = error;
                return false;
            }
            m_BufferError = null;
            m_SplatCount = (int)count;
            EnsureSplatBuffers();

            return true;
        }

        // ReSharper disable once MemberCanBePrivate.Global - used by HDRP/URP features that are not always compiled
        public void SortAllSplats(Camera cam, CommandBuffer cmb)
        {
            if (cam.cameraType == CameraType.Preview)
                return;
            if (!GaussianSplatRenderingOptions.instance.needSorting)
                return;
            cmb.BeginSample(GaussianSplatRenderer.s_ProfSort);
            m_SorterArgs.count = (uint)m_SplatCount;
            m_Sorter.Dispatch(cmb, m_SorterArgs);
            cmb.EndSample(GaussianSplatRenderer.s_ProfSort);
        }

        // ReSharper disable once MemberCanBePrivate.Global - used by HDRP/URP features that are not always compiled
        public void CacheViewDataForAllSplats(Camera cam, CommandBuffer cmb, Matrix4x4 projection, Matrix4x4 view, int width, int height)
        {
            var options = GaussianSplatRenderingOptions.instance;
            if (options.m_RenderMode == RenderMode.DebugPoints)
                return;
            int offset = 0;
            foreach (var (gs, _) in m_ActiveSplats)
            {
                cmb.BeginSample(s_ProfCalcView);
                gs.CalcViewData(cmb, cam, m_GpuView, m_GpuSortDistances, m_GpuSortKeys, offset, options.needSorting, projection, view, width, height);
                cmb.EndSample(s_ProfCalcView);
                offset += gs.splatCount;
            }
        }

        // ReSharper disable once MemberCanBePrivate.Global - used by HDRP/URP features that are not always compiled
        public void RenderAllSplats(Camera cam, CommandBuffer cmb, Matrix4x4 projection, Matrix4x4 view, int width, int height)
        {
            EnsureMaterials();
            GaussianSplatRenderingOptions settings = GaussianSplatRenderingOptions.instance;
            if (m_MatSplats == null)
                return;

            EnsureQuadIndexBuffer();
            if (settings.m_RenderMode == RenderMode.DebugPoints)
            {
                RenderDebugPoints(cmb, settings, projection * view, width, height);
                return;
            }

            bool stochastic = settings.m_Transparency == TransparencyMode.Stochastic;
            bool reprojected = stochastic && settings.m_RenderMode == RenderMode.Splats &&
                               settings.m_TemporalFilter == StochasticTemporalFilter.Reprojected;
            if (reprojected) m_MatSplats.EnableKeyword("SPLAT_REPROJECTED");
            else m_MatSplats.DisableKeyword("SPLAT_REPROJECTED");

            m_GlobalUniforms ??= new GraphicsBuffer(GraphicsBuffer.Target.Constant, 1, UnsafeUtility.SizeOf<SplatGlobalUniforms>());
            NativeArray<SplatGlobalUniforms> sgu = new(1, Allocator.Temp);
            sgu[0] = new SplatGlobalUniforms
            {
                transparencyMode = (uint)settings.m_Transparency,
                frameOffset = m_FrameOffset
            };
            using (sgu)
                cmb.SetBufferData(m_GlobalUniforms, sgu);
            m_FrameOffset++;

            m_MatSplats.SetInt(GaussianSplatRenderer.Props.SrcBlend, (int)(stochastic ? BlendMode.One : BlendMode.OneMinusDstAlpha));
            m_MatSplats.SetInt(GaussianSplatRenderer.Props.DstBlend, (int)(stochastic ? BlendMode.Zero : BlendMode.One));
            m_MatSplats.SetInt(GaussianSplatRenderer.Props.ZWrite, stochastic ? 1 : 0);

            var mpb = m_DrawProperties;
            mpb.Clear();
            mpb.SetVector(GaussianSplatRenderer.Props.SplatScreenSize, new Vector4(width, height, 0, 0));
            mpb.SetBuffer(GaussianSplatRenderer.Props.SplatViewData, m_GpuView);
            mpb.SetBuffer(GaussianSplatRenderer.Props.OrderBuffer, m_GpuSortKeys);
            mpb.SetConstantBuffer(GaussianSplatRenderer.Props.SplatGlobalUniforms, m_GlobalUniforms, 0, m_GlobalUniforms.stride);
            cmb.BeginSample(s_ProfDraw);
            cmb.DrawProcedural(m_QuadIndexBuffer, Matrix4x4.identity, m_MatSplats, 0, MeshTopology.Triangles, 6, m_SplatCount, mpb);
            cmb.EndSample(s_ProfDraw);
        }

        void RenderDebugPoints(CommandBuffer cmb, GaussianSplatRenderingOptions settings, Matrix4x4 viewProjection, int width, int height)
        {
            foreach (var (gs, mpb) in m_ActiveSplats)
            {
                mpb.Clear();
                gs.SetDataOnMaterial(mpb);
                mpb.SetMatrix(GaussianSplatRenderer.Props.SplatMatrixVP, viewProjection);
                mpb.SetVector(GaussianSplatRenderer.Props.SplatScreenSize, new Vector4(width, height, 0, 0));
                mpb.SetFloat(GaussianSplatRenderer.Props.SplatSize, settings.m_PointDisplaySize);
                cmb.BeginSample(s_ProfDraw);
                cmb.DrawProcedural(m_QuadIndexBuffer, gs.transform.localToWorldMatrix, m_MatDebugPoints, 0,
                    MeshTopology.Triangles, 6, gs.splatCount, mpb);
                cmb.EndSample(s_ProfDraw);
            }
        }

        public Material SortAndRenderSplats(Camera cam, CommandBuffer cmb, Matrix4x4? projection = null, int width = 0, int height = 0, Matrix4x4? view = null)
        {
            Matrix4x4 gpuProjection = projection ?? GL.GetGPUProjectionMatrix(cam.projectionMatrix, true);
            Matrix4x4 viewMatrix = view ?? cam.worldToCameraMatrix;
            width = width > 0 ? width : (XRSettings.eyeTextureWidth != 0 ? XRSettings.eyeTextureWidth : cam.pixelWidth);
            height = height > 0 ? height : (XRSettings.eyeTextureHeight != 0 ? XRSettings.eyeTextureHeight : cam.pixelHeight);
            CacheViewDataForAllSplats(cam, cmb, gpuProjection, viewMatrix, width, height);
            SortAllSplats(cam, cmb);
            RenderAllSplats(cam, cmb, gpuProjection, viewMatrix, width, height);
            return m_MatComposite;
        }

        void EnsureQuadIndexBuffer()
        {
            if (m_QuadIndexBuffer != null)
                return;
            m_QuadIndexBuffer = new GraphicsBuffer(GraphicsBuffer.Target.Index, 6, 2);
            m_QuadIndexBuffer.SetData(new ushort[] {0, 1, 2, 1, 3, 2});
        }

        void EnsureMaterials()
        {
            GaussianSplatRenderingOptions settings = GaussianSplatRenderingOptions.instance;
            if (m_MatSplats == null && settings.resourcesFound)
            {
                m_MatSplats = new Material(settings.shaderSplats) {name = "GaussianSplats"};
                m_MatComposite = new Material(settings.shaderComposite) {name = "GaussianClearDstAlpha"};
                m_MatDebugPoints = new Material(settings.shaderDebugPoints) {name = "GaussianDebugPoints"};
            }
        }

        // ReSharper disable once MemberCanBePrivate.Global - used by HDRP/URP features that are not always compiled
        // ReSharper disable once UnusedMethodReturnValue.Global - used by HDRP/URP features that are not always compiled
        public CommandBuffer InitialClearCmdBuffer(Camera cam)
        {
            m_CommandBuffer ??= new CommandBuffer {name = "RenderGaussianSplats"};
            if (GraphicsSettings.currentRenderPipeline == null && cam != null && !m_CameraCommandBuffersDone.Contains(cam))
            {
                cam.AddCommandBuffer(CameraEvent.BeforeForwardAlpha, m_CommandBuffer);
                m_CameraCommandBuffersDone.Add(cam);
            }

            // get render target for all splats
            m_CommandBuffer.Clear();
            return m_CommandBuffer;
        }

        void OnPreCullCamera(Camera cam)
        {
#if UNITY_EDITOR
            // camera callbacks are also invoked for outline passes etc.; only advance
            // temporal history once per actual repaint
            if (cam.cameraType == CameraType.SceneView &&
                GaussianSplatRenderingOptions.instance.temporalFilter != StochasticTemporalFilter.None &&
                !m_RenderedSceneViews.Add(cam))
                return;
#endif
            if (!GatherSplatsForCamera(cam))
            {
                m_CommandBuffer?.Clear();
                m_TemporalAccumulator?.Reset(cam);
                return;
            }

            InitialClearCmdBuffer(cam);

            var options = GaussianSplatRenderingOptions.instance;
            bool temporal = options.temporalFilter != StochasticTemporalFilter.None;
            bool reprojected = options.temporalFilter == StochasticTemporalFilter.Reprojected;
            m_CommandBuffer.GetTemporaryRT(GaussianSplatRenderer.Props.GaussianSplatRT, -1, -1, 0, FilterMode.Point, GraphicsFormat.R16G16B16A16_SFloat);
            if (reprojected)
            {
                // reprojection also writes splat's depth into another MRT target
                m_CommandBuffer.GetTemporaryRT(GaussianSplatRenderer.Props.GaussianSplatDepthRT, -1, -1, 0, FilterMode.Point, GraphicsFormat.R32_SFloat);
                m_CommandBuffer.SetRenderTarget(m_ReprojectionTargets, BuiltinRenderTextureType.CurrentActive);
            }
            else
                m_CommandBuffer.SetRenderTarget(GaussianSplatRenderer.Props.GaussianSplatRT, BuiltinRenderTextureType.CurrentActive);
            m_CommandBuffer.ClearRenderTarget(RTClearFlags.Color, new Color(0, 0, 0, 0), 0, 0);

            // We only need this to determine whether we're rendering into backbuffer or not. However, detection this
            // way only works in BiRP so only do it here.
            m_CommandBuffer.SetGlobalTexture(GaussianSplatRenderer.Props.CameraTargetTexture, BuiltinRenderTextureType.CameraTarget);

            // Prepare per-object ranges, then globally sort and draw.
            Material matComposite = SortAndRenderSplats(cam, m_CommandBuffer);

            // compose
            m_CommandBuffer.BeginSample(s_ProfCompose);
            if (temporal)
            {
                m_TemporalAccumulator ??= new GaussianSplatTemporalAccumulator();
                var filtered = m_TemporalAccumulator.Accumulate(m_CommandBuffer, cam, matComposite, GetTemporalSceneHash(),
                    options.m_TemporalFilter, cam.pixelWidth, cam.pixelHeight,
                    GL.GetGPUProjectionMatrix(cam.projectionMatrix, true) * cam.worldToCameraMatrix);
                m_CommandBuffer.SetGlobalTexture(GaussianSplatRenderer.Props.GaussianSplatRT, filtered);
            }
            else
            {
                m_TemporalAccumulator?.Dispose();
                m_TemporalAccumulator = null;
            }
            m_CommandBuffer.SetRenderTarget(BuiltinRenderTextureType.CameraTarget);
            m_CommandBuffer.DrawProcedural(Matrix4x4.identity, matComposite, 0, MeshTopology.Triangles, 3, 1);
            m_CommandBuffer.EndSample(s_ProfCompose);
            m_CommandBuffer.ReleaseTemporaryRT(GaussianSplatRenderer.Props.GaussianSplatRT);
            if (reprojected)
                m_CommandBuffer.ReleaseTemporaryRT(GaussianSplatRenderer.Props.GaussianSplatDepthRT);
        }
    }

    [ExecuteInEditMode]
    public class GaussianSplatRenderer : MonoBehaviour
    {
        [Tooltip("Path relative to StreamingAssets or current directory, an absolute path, or a URL") ]
        public string m_SourcePath;

        // Call after any runtime changes that affect splat visibility / history
        public void InvalidateTemporalHistory() => GaussianSplatRenderSystem.instance.InvalidateTemporalHistory();

        [Range(0.1f, 2.0f)] [Tooltip("Additional scaling factor for the splats")]
        public float m_SplatScale = 1.0f;
        [Range(0.05f, 20.0f)]
        [Tooltip("Additional scaling factor for opacity")]
        public float m_OpacityScale = 1.0f;
        [Range(0, 3)] [Tooltip("Spherical Harmonics order to use")]
                public int m_SHOrder = 3;

        // mostra um dos atributos de material no lugar da cor (so para conferir o que foi carregado)
        public enum MaterialView { Off, Albedo, Normal, Roughness, PointLights, EnvSH } // IC: adicionado EnvSH
        [Tooltip("Show a material attribute instead of the trained color (needs a Relightable 3D Gaussian PLY)")]
        public MaterialView m_MaterialView = MaterialView.Off;
        GraphicsBuffer m_GpuMaterialData;
        bool m_HasMaterial;
        public bool hasMaterial => m_HasMaterial;
        
        // luzes pontuais (porta do relight_points.py). Na formula, I * cor = Light.intensity * Light.color
        public const int kMaxPointLights = 8;
        [Tooltip("Point lights used by the PointLights / EnvSH views (max 8)")]
        public Light[] m_PointLights = Array.Empty<Light>();
        [Range(0f, 1f)] [Tooltip("Ambient term: ambient * albedo (relight_points.py --ambient)")]
        public float m_Ambient = 0.03f;
        readonly Vector4[] m_LightPos = new Vector4[kMaxPointLights];
        readonly Vector4[] m_LightColor = new Vector4[kMaxPointLights];

        // IC: irradiancia difusa do ambiente por Harmonicos Esfericos (preset de teste ou RenderSettings.ambientProbe)
        public bool m_EnvSHUsePreset = true;
        [Range(0, 2)] [Tooltip("Ordem dos Harmonicos Esfericos da luz ambiente: 0 (1 coef), 1 (4 coef) ou 2 (9 coef)")]
        public int m_EnvSHOrder = 2;
        [Range(0f, 360f)] [Tooltip("Gira o ambiente HE ao redor do eixo vertical para ver a luz mudando")]
        public float m_EnvSHRotation = 35f;
        [Range(0f, 5f)] [Tooltip("Multiplicador de exposicao para a irradiancia HE do ambiente")]
        public float m_EnvSHIntensity = 1.2f;
        readonly Vector4[] m_EnvSH = new Vector4[9];
        readonly Vector4[] m_EnvKeySH = new Vector4[9];

        // IC: injecao direta de HE estimados por imagem/webcam/CNN + direcao da fonte dominante para sombra e explicabilidade
        bool m_HasExternalEnvSH;
        readonly Vector4[] m_ExternalAmbientSH = new Vector4[9];
        readonly Vector4[] m_ExternalKeySH = new Vector4[9];
        Vector3 m_ExternalKeyDirWorld = Vector3.up;

        public void SetExternalEnvSH(Vector4[] ambientSH9, Vector4[] keySH9, Vector3 keyDirWorld)
        {
            if (ambientSH9 == null || ambientSH9.Length < 9) return;
            m_HasExternalEnvSH = true;
            Array.Copy(ambientSH9, m_ExternalAmbientSH, 9);
            if (keySH9 != null && keySH9.Length >= 9) Array.Copy(keySH9, m_ExternalKeySH, 9);
            else Array.Clear(m_ExternalKeySH, 0, 9);
            m_ExternalKeyDirWorld = keyDirWorld.sqrMagnitude > 1e-6f ? keyDirWorld.normalized : Vector3.up;
        }

        public void ClearExternalEnvSH() => m_HasExternalEnvSH = false;
        public bool hasExternalEnvSH => m_HasExternalEnvSH;

        // IC: Shadow Map de Gaussianas em tempo real (512x512 por luz ativa, compute shader)
        public const int kShadowRes = 512;
        public const int kMaxShadowSlices = kMaxPointLights + 1;
        [Tooltip("Ativa sombras projetadas pelas Gaussianas (Shadow Map em compute shader)")]
        public bool m_EnableShadows = true;
        [Range(0.005f, 0.15f)] [Tooltip("Offset para evitar auto-sombra nos proprios splats (~0.035 na lego, analogo ao 0.05 do R3DG)")]
        public float m_ShadowBias = 0.035f;
        GraphicsBuffer m_GpuShadowMap;
        readonly Vector4[] m_ShadowOrigin = new Vector4[kMaxShadowSlices];
        readonly Vector4[] m_ShadowFwd = new Vector4[kMaxShadowSlices];
        readonly Vector4[] m_ShadowRight = new Vector4[kMaxShadowSlices];
        readonly Vector4[] m_ShadowUp = new Vector4[kMaxShadowSlices];
        int m_KernelClearShadow = -1;
        int m_KernelRasterShadow = -1;

        // IC: Radiosidade Volumetrica / Subsurface Scattering em Watts entre Gaussianas (24^3 celulas)
        public const int kRadRes = 24;
        public const int kRadTotalCells = kRadRes * kRadRes * kRadRes;
        [Range(0, 24)] [Tooltip("Numero de saltos de propagacao de Watts entre Gaussianas internas (0 = desligado, 16 = atravessa o volume)")]
        public int m_RadiosityBounces = 0;
        [Range(0f, 6f)] [Tooltip("Intensidade da luz transmitida/espalhada por Subsurface Scattering")]
        public float m_SubsurfaceStrength = 2.4f;
        [Range(0.2f, 1.5f)] [Tooltip("Eficiencia de transmissao entre bolinhas vizinhas")]
        public float m_SubsurfaceThroughput = 1.18f;
        [Range(0.5f, 20f)] [Tooltip("Coeficiente de extincao da penetracao direta na casca (Beer-Lambert)")]
        public float m_SubsurfaceExtinction = 6.0f;
        GraphicsBuffer m_GpuRadDirectAccum;
        GraphicsBuffer m_GpuRadMediumAccum;
        GraphicsBuffer m_GpuRadPing;
        GraphicsBuffer m_GpuRadPong;
        ComputeShader m_CsRadiosity;
        int m_KernelClearRad = -1;
        int m_KernelInjectRad = -1;
        int m_KernelBounceRad = -1;

        int m_SplatCount;
        GraphicsBuffer m_GpuPosData;
        GraphicsBuffer m_GpuOtherData;
        GraphicsBuffer m_GpuSHData;
        GraphicsBuffer m_GpuColorData;
        string m_PrevSourcePath;
        GaussianSplatLoadOperation m_LoadOperation;
        int m_SHCoefficients;
        bool m_Registered;

        public bool isLoading { get; private set; }
        public string loadError { get; private set; }
        public Bounds localBounds { get; private set; }
        public int sourceSHDegree { get; private set; }
        public GaussianSplatCameras.CameraInfo[] cameras { get; private set; } = Array.Empty<GaussianSplatCameras.CameraInfo>();

        internal static readonly ProfilerMarker s_ProfSort = new(ProfilerCategory.Render, "GaussianSplat.Sort", MarkerFlags.SampleGPU);

        internal static class Props
        {
            public static readonly int SrcBlend = Shader.PropertyToID("_SrcBlend");
            public static readonly int DstBlend = Shader.PropertyToID("_DstBlend");
            public static readonly int ZWrite = Shader.PropertyToID("_ZWrite");
            public static readonly int SplatGlobalUniforms = Shader.PropertyToID("SplatGlobalUniforms");
            public static readonly int SplatPos = Shader.PropertyToID("_SplatPos");
            public static readonly int SplatOther = Shader.PropertyToID("_SplatOther");
            public static readonly int SplatSH = Shader.PropertyToID("_SplatSH");
            public static readonly int SplatColor = Shader.PropertyToID("_SplatColor");
            public static readonly int SplatMaterial = Shader.PropertyToID("_SplatMaterial");
            public static readonly int MaterialView = Shader.PropertyToID("_MaterialView");
            public static readonly int LightPos = Shader.PropertyToID("_LightPos");
            public static readonly int LightColor = Shader.PropertyToID("_LightColor");
            public static readonly int LightCount = Shader.PropertyToID("_LightCount");
            public static readonly int Ambient = Shader.PropertyToID("_Ambient");
            // IC: propriedades de HE do ambiente e Shadow Map
            public static readonly int EnvSH = Shader.PropertyToID("_EnvSH");
            public static readonly int EnvKeySH = Shader.PropertyToID("_EnvKeySH");
            public static readonly int EnvKeyDirWorld = Shader.PropertyToID("_EnvKeyDirWorld");
            public static readonly int EnvSHOrder = Shader.PropertyToID("_EnvSHOrder");
            public static readonly int EnvSHIntensity = Shader.PropertyToID("_EnvSHIntensity");
            public static readonly int EnvSHHasKeyShadow = Shader.PropertyToID("_EnvSHHasKeyShadow");
            public static readonly int EnvSunShadowSlice = Shader.PropertyToID("_EnvSunShadowSlice");
            public static readonly int ShadowMap = Shader.PropertyToID("_ShadowMap");
            public static readonly int ShadowOrigin = Shader.PropertyToID("_ShadowOrigin");
            public static readonly int ShadowFwd = Shader.PropertyToID("_ShadowFwd");
            public static readonly int ShadowRight = Shader.PropertyToID("_ShadowRight");
            public static readonly int ShadowUp = Shader.PropertyToID("_ShadowUp");
            public static readonly int EnableShadows = Shader.PropertyToID("_EnableShadows");
            public static readonly int ShadowClearCount = Shader.PropertyToID("_ShadowClearCount");
            public static readonly int ShadowBias = Shader.PropertyToID("_ShadowBias");
            // IC: propriedades de Radiosidade Volumetrica / SSS em Watts
            public static readonly int RadDirectAccum = Shader.PropertyToID("_RadDirectAccum");
            public static readonly int RadMediumAccum = Shader.PropertyToID("_RadMediumAccum");
            public static readonly int RadFieldSrc = Shader.PropertyToID("_RadFieldSrc");
            public static readonly int RadFieldDst = Shader.PropertyToID("_RadFieldDst");
            public static readonly int RadFieldRead = Shader.PropertyToID("_RadFieldRead");
            public static readonly int ShadowMapRead = Shader.PropertyToID("_ShadowMapRead");
            public static readonly int RadGridMin = Shader.PropertyToID("_RadGridMin");
            public static readonly int RadGridInvSize = Shader.PropertyToID("_RadGridInvSize");
            public static readonly int RadiosityBounces = Shader.PropertyToID("_RadiosityBounces");
            public static readonly int RadBounceStep = Shader.PropertyToID("_RadBounceStep");
            public static readonly int SubsurfaceStrength = Shader.PropertyToID("_SubsurfaceStrength");
            public static readonly int SubsurfaceThroughput = Shader.PropertyToID("_SubsurfaceThroughput");
            public static readonly int SubsurfaceExtinction = Shader.PropertyToID("_SubsurfaceExtinction");
            public static readonly int SHCoefficients = Shader.PropertyToID("_SHCoefficients");
            public static readonly int SplatViewData = Shader.PropertyToID("_SplatViewData");
            public static readonly int SplatOffset = Shader.PropertyToID("_SplatOffset");
            public static readonly int WriteSortKeys = Shader.PropertyToID("_WriteSortKeys");
            public static readonly int OrderBuffer = Shader.PropertyToID("_OrderBuffer");
            public static readonly int SplatScale = Shader.PropertyToID("_SplatScale");
            public static readonly int SplatOpacityScale = Shader.PropertyToID("_SplatOpacityScale");
            public static readonly int SplatSize = Shader.PropertyToID("_SplatSize");
            public static readonly int SplatCount = Shader.PropertyToID("_SplatCount");
            public static readonly int SHOrder = Shader.PropertyToID("_SHOrder");
            public static readonly int SHOnly = Shader.PropertyToID("_SHOnly");
            public static readonly int GaussianSplatRT = Shader.PropertyToID("_GaussianSplatRT");
            public static readonly int GaussianSplatDepthRT = Shader.PropertyToID("_GaussianSplatDepthRT");
            public static readonly int SplatSortKeys = Shader.PropertyToID("_SplatSortKeys");
            public static readonly int SplatSortDistances = Shader.PropertyToID("_SplatSortDistances");
            public static readonly int SplatScreenSize = Shader.PropertyToID("_SplatScreenSize");
            public static readonly int SplatMatrixVP = Shader.PropertyToID("_SplatMatrixVP");
            public static readonly int CameraTargetTextureTexelSize = Shader.PropertyToID("_CameraTargetTexture_TexelSize");
            public static readonly int MatrixP = Shader.PropertyToID("_MatrixP");
            public static readonly int MatrixVP = Shader.PropertyToID("_MatrixVP");
            public static readonly int MatrixMV = Shader.PropertyToID("_MatrixMV");
            public static readonly int MatrixObjectToWorld = Shader.PropertyToID("_MatrixObjectToWorld");
            public static readonly int MatrixWorldToObject = Shader.PropertyToID("_MatrixWorldToObject");
            public static readonly int VecScreenParams = Shader.PropertyToID("_VecScreenParams");
            public static readonly int VecWorldSpaceCameraPos = Shader.PropertyToID("_VecWorldSpaceCameraPos");
            public static readonly int CameraTargetTexture = Shader.PropertyToID("_CameraTargetTexture");
        }

        public int splatCount => m_SplatCount;

        const int kKernelCalcViewData = 0;

        public bool HasValidRenderResources => resourcesAreSetUp;
        public bool HasValidRenderSetup => m_SplatCount > 0 && m_GpuPosData != null && m_GpuColorData != null;

        static GraphicsBuffer Upload(NativeArray<uint> data, string name)
        {
            var buffer = new GraphicsBuffer(GraphicsBuffer.Target.Raw, data.Length, 4) { name = name };
            try { buffer.SetData(data); return buffer; }
            catch { buffer.Dispose(); throw; }
        }

        void CreateResources(GaussianSplatData data)
        {
            m_SplatCount = data.count;
            sourceSHDegree = data.shDegree;
            m_SHCoefficients = data.shCoefficients;
            localBounds = data.bounds;
            m_GpuPosData = Upload(data.positions, "GaussianPosData");
            m_GpuOtherData = Upload(data.geometry, "GaussianOtherData");
            m_GpuColorData = Upload(data.colors, "GaussianColorData");
            m_GpuSHData = Upload(data.sh, "GaussianSHData");
            m_GpuMaterialData = Upload(data.material, "GaussianMaterialData");
            m_GpuShadowMap = new GraphicsBuffer(GraphicsBuffer.Target.Structured, kMaxShadowSlices * kShadowRes * kShadowRes, 4) { name = "GaussianShadowMap" };
            m_HasMaterial = data.hasMaterial;
            EnsureRegistered();
            GaussianSplatRenderSystem.instance.InvalidateTemporalHistory();
        }

        bool resourcesAreSetUp => GaussianSplatRenderingOptions.instance.resourcesFound;

        public void EnsureRegistered()
        {
            if (!m_Registered && resourcesAreSetUp)
            {
                GaussianSplatRenderSystem.instance.RegisterSplat(this);
                m_Registered = true;
            }
        }

        public void OnEnable()
        {
            Reload();
        }

        public void Reload()
        {
            FinishLoading();
            m_PrevSourcePath = m_SourcePath;
            DisposeResources();
            loadError = null;
            cameras = Array.Empty<GaussianSplatCameras.CameraInfo>();
            if (!isActiveAndEnabled || string.IsNullOrWhiteSpace(m_SourcePath)) return;
            try
            {
                if (!resourcesAreSetUp) throw new InvalidOperationException("Shader resources are missing or compute shaders are unsupported");
                EnsureRegistered();
                m_LoadOperation = new GaussianSplatLoadOperation(Application.streamingAssetsPath, m_SourcePath);
                isLoading = true;
#if UNITY_EDITOR
                UnityEditor.EditorApplication.update += EditorUpdateLoading;
#endif
            }
            catch (Exception e) { LoadFailed(e); }
        }

        void LoadFailed(Exception e)
        {
            DisposeResources();
            loadError = e.Message;
            Debug.LogError($"Cannot load splats '{m_SourcePath}': {e.Message}", this);
            FinishLoading();
        }

        void FinishLoading()
        {
#if UNITY_EDITOR
            UnityEditor.EditorApplication.update -= EditorUpdateLoading;
#endif
            m_LoadOperation?.Dispose();
            m_LoadOperation = null;
            isLoading = false;
#if UNITY_EDITOR
            UnityEditor.EditorApplication.QueuePlayerLoopUpdate();
            UnityEditor.SceneView.RepaintAll();
#endif
        }

        void SetDataOnCS(CommandBuffer cmb)
        {
            ComputeShader cs = GaussianSplatRenderingOptions.instance.csUtilities;
            int kernelIndex = kKernelCalcViewData;
            cmb.SetComputeBufferParam(cs, kernelIndex, Props.SplatPos, m_GpuPosData);
            cmb.SetComputeBufferParam(cs, kernelIndex, Props.SplatOther, m_GpuOtherData);
            cmb.SetComputeBufferParam(cs, kernelIndex, Props.SplatSH, m_GpuSHData);
            cmb.SetComputeBufferParam(cs, kernelIndex, Props.SplatColor, m_GpuColorData);
            cmb.SetComputeBufferParam(cs, kernelIndex, Props.SplatMaterial, m_GpuMaterialData);
            cmb.SetComputeIntParam(cs, Props.MaterialView, m_HasMaterial ? (int)m_MaterialView : 0);

            cmb.SetComputeIntParam(cs, Props.SHCoefficients, m_SHCoefficients);
            cmb.SetComputeIntParam(cs, Props.SplatCount, m_SplatCount);
        }

        internal void SetDataOnMaterial(MaterialPropertyBlock mat)
        {
            mat.SetBuffer(Props.SplatPos, m_GpuPosData);
            mat.SetBuffer(Props.SplatOther, m_GpuOtherData);
            mat.SetBuffer(Props.SplatSH, m_GpuSHData);
            mat.SetBuffer(Props.SplatColor, m_GpuColorData);
            mat.SetInteger(Props.SHCoefficients, m_SHCoefficients);
        }

        static void DisposeBuffer(ref GraphicsBuffer buf)
        {
            buf?.Dispose();
            buf = null;
        }

        void DisposeResources()
        {
            DisposeBuffer(ref m_GpuColorData);

            DisposeBuffer(ref m_GpuPosData);
            DisposeBuffer(ref m_GpuOtherData);
            DisposeBuffer(ref m_GpuSHData);
            DisposeBuffer(ref m_GpuMaterialData);
            DisposeBuffer(ref m_GpuShadowMap);
            DisposeBuffer(ref m_GpuRadDirectAccum);
            DisposeBuffer(ref m_GpuRadMediumAccum);
            DisposeBuffer(ref m_GpuRadPing);
            DisposeBuffer(ref m_GpuRadPong);
            m_HasMaterial = false;

            m_SplatCount = 0;
        }

        public void OnDisable()
        {
            FinishLoading();
            DisposeResources();
            GaussianSplatRenderSystem.instance.UnregisterSplat(this);
            m_Registered = false;

        }

        internal void CalcViewData(CommandBuffer cmb, Camera cam, GraphicsBuffer view, GraphicsBuffer distances,
            GraphicsBuffer indices, int offset, bool writeSortKeys, Matrix4x4 projection, Matrix4x4 matView, int width, int height)
        {
            if (cam.cameraType == CameraType.Preview)
                return;

            var tr = transform;

            Matrix4x4 matO2W = tr.localToWorldMatrix;
            Matrix4x4 matW2O = tr.worldToLocalMatrix;
            Vector4 screenPar = new Vector4(width, height, 0, 0);
            Vector4 camPos = matView.inverse.GetColumn(3);

            // calculate view dependent data for each splat
            SetDataOnCS(cmb);

            GaussianSplatRenderingOptions options = GaussianSplatRenderingOptions.instance;
            ComputeShader cs = options.csUtilities;
            cmb.SetComputeBufferParam(cs, kKernelCalcViewData, Props.SplatViewData, view);
            cmb.SetComputeBufferParam(cs, kKernelCalcViewData, Props.SplatSortDistances, distances);
            cmb.SetComputeBufferParam(cs, kKernelCalcViewData, Props.SplatSortKeys, indices);
            cmb.SetComputeIntParam(cs, Props.SplatOffset, offset);
            cmb.SetComputeIntParam(cs, Props.WriteSortKeys, writeSortKeys ? 1 : 0);
            cmb.SetComputeMatrixParam(cs, Props.MatrixMV, matView * matO2W);
            cmb.SetComputeMatrixParam(cs, Props.MatrixP, projection);
            cmb.SetComputeMatrixParam(cs, Props.MatrixVP, projection * matView);
            cmb.SetComputeMatrixParam(cs, Props.MatrixObjectToWorld, matO2W);
            cmb.SetComputeMatrixParam(cs, Props.MatrixWorldToObject, matW2O);

            cmb.SetComputeVectorParam(cs, Props.VecScreenParams, screenPar);
            cmb.SetComputeVectorParam(cs, Props.VecWorldSpaceCameraPos, camPos);
            cmb.SetComputeFloatParam(cs, Props.SplatScale, m_SplatScale);
            cmb.SetComputeFloatParam(cs, Props.SplatOpacityScale, m_OpacityScale);
            cmb.SetComputeIntParam(cs, Props.SHOrder, m_SHOrder);
            cmb.SetComputeIntParam(cs, Props.SHOnly, options.m_SHOnly ? 1 : 0);
            
            // posicao das luzes no espaco do objeto (o mesmo do PLY e das normais), recalculada
            // a cada quadro: mover uma luz na cena muda a iluminacao na hora
            Vector3 boundsCenter = localBounds.center;
            float boundsRadius = Mathf.Max(localBounds.extents.magnitude, 0.1f);
            bool isRelighting = m_HasMaterial && (m_MaterialView == MaterialView.PointLights || m_MaterialView == MaterialView.EnvSH);
            bool useShadows = isRelighting && m_EnableShadows;

            int lightCount = 0;
            foreach (var l in m_PointLights)
            {
                if (lightCount == kMaxPointLights) break;
                if (!l || !l.isActiveAndEnabled) continue;
                Vector3 p = matW2O.MultiplyPoint3x4(l.transform.position);
                Color c = l.color.linear * l.intensity;
                m_LightPos[lightCount] = new Vector4(p.x, p.y, p.z, 0);
                m_LightColor[lightCount] = new Vector4(c.r, c.g, c.b, 0);
                if (useShadows)
                    SetupPointShadowSlice(lightCount, p, boundsCenter, boundsRadius);
                ++lightCount;
            }
            cmb.SetComputeVectorArrayParam(cs, Props.LightPos, m_LightPos);
            cmb.SetComputeVectorArrayParam(cs, Props.LightColor, m_LightColor);
            cmb.SetComputeIntParam(cs, Props.LightCount, lightCount);
            cmb.SetComputeFloatParam(cs, Props.Ambient, m_Ambient);

            // IC: extrai os 9 coeficientes RGB (L0, L1, L2) de estimador externo (XAI/camera), preset ou RenderSettings.ambientProbe
            int activeShadowSlices = lightCount;
            bool hasKeyShadow = false;
            Vector3 keyDirWorld = Vector3.up;
            if (m_HasExternalEnvSH)
            {
                Array.Copy(m_ExternalAmbientSH, m_EnvSH, 9);
                Array.Copy(m_ExternalKeySH, m_EnvKeySH, 9);
                keyDirWorld = m_ExternalKeyDirWorld;
                hasKeyShadow = true;
                if (useShadows && m_MaterialView == MaterialView.EnvSH)
                {
                    Vector3 keyDirObj = matW2O.MultiplyVector(keyDirWorld).normalized;
                    SetupDirShadowSlice(activeShadowSlices, keyDirObj, boundsCenter, boundsRadius);
                    ++activeShadowSlices;
                }
            }
            else
            {
                SphericalHarmonicsL2 envProbe;
                SphericalHarmonicsL2 envKeyProbe = new SphericalHarmonicsL2();
                if (m_EnvSHUsePreset)
                {
                    envProbe = new SphericalHarmonicsL2();
                    float rad = m_EnvSHRotation * Mathf.Deg2Rad;
                    keyDirWorld = new Vector3(Mathf.Cos(rad) * 0.85f, 0.52f, Mathf.Sin(rad) * 0.85f).normalized;
                    Vector3 fillDir = new Vector3(-Mathf.Cos(rad) * 0.85f, -0.35f, -Mathf.Sin(rad) * 0.85f).normalized;
                    envProbe.AddAmbientLight(new Color(0.06f, 0.07f, 0.10f));
                    envProbe.AddDirectionalLight(fillDir, new Color(0.15f, 0.55f, 1.0f), 0.7f);  // contra-luz azul fria oposta
                    envKeyProbe.AddDirectionalLight(keyDirWorld, new Color(1.0f, 0.55f, 0.15f), 1.3f); // sol quente separado para receber sombra
                    hasKeyShadow = true;
                    if (useShadows && m_MaterialView == MaterialView.EnvSH)
                    {
                        Vector3 keyDirObj = matW2O.MultiplyVector(keyDirWorld).normalized;
                        SetupDirShadowSlice(activeShadowSlices, keyDirObj, boundsCenter, boundsRadius);
                        ++activeShadowSlices;
                    }
                }
                else
                {
                    envProbe = RenderSettings.ambientProbe;
                }
                for (int i = 0; i < 9; ++i)
                {
                    m_EnvSH[i] = new Vector4(envProbe[0, i], envProbe[1, i], envProbe[2, i], 0f);
                    m_EnvKeySH[i] = new Vector4(envKeyProbe[0, i], envKeyProbe[1, i], envKeyProbe[2, i], 0f);
                }
            }
            cmb.SetComputeVectorArrayParam(cs, Props.EnvSH, m_EnvSH);
            cmb.SetComputeVectorArrayParam(cs, Props.EnvKeySH, m_EnvKeySH);
            cmb.SetComputeVectorParam(cs, Props.EnvKeyDirWorld, new Vector4(keyDirWorld.x, keyDirWorld.y, keyDirWorld.z, 0f));
            cmb.SetComputeIntParam(cs, Props.EnvSHOrder, m_EnvSHOrder);
            cmb.SetComputeFloatParam(cs, Props.EnvSHIntensity, m_EnvSHIntensity);
            cmb.SetComputeIntParam(cs, Props.EnvSHHasKeyShadow, hasKeyShadow ? 1 : 0);
            cmb.SetComputeIntParam(cs, Props.EnvSunShadowSlice, lightCount);

            // IC: despacha o passe de Shadow Map (limpa + projeta Gaussianas vistas pelas luzes ativas) antes do CSCalcViewData
            m_GpuShadowMap ??= new GraphicsBuffer(GraphicsBuffer.Target.Structured, kMaxShadowSlices * kShadowRes * kShadowRes, 4) { name = "GaussianShadowMap" };
            if (useShadows && activeShadowSlices > 0)
            {
                if (m_KernelClearShadow < 0) m_KernelClearShadow = cs.FindKernel("CSClearShadowMap");
                if (m_KernelRasterShadow < 0) m_KernelRasterShadow = cs.FindKernel("CSRasterShadowMap");

                int clearCount = activeShadowSlices * kShadowRes * kShadowRes;
                cmb.SetComputeIntParam(cs, Props.EnableShadows, 1);
                cmb.SetComputeIntParam(cs, Props.ShadowClearCount, clearCount);
                cmb.SetComputeFloatParam(cs, Props.ShadowBias, m_ShadowBias);
                cmb.SetComputeVectorArrayParam(cs, Props.ShadowOrigin, m_ShadowOrigin);
                cmb.SetComputeVectorArrayParam(cs, Props.ShadowFwd, m_ShadowFwd);
                cmb.SetComputeVectorArrayParam(cs, Props.ShadowRight, m_ShadowRight);
                cmb.SetComputeVectorArrayParam(cs, Props.ShadowUp, m_ShadowUp);

                cmb.SetComputeBufferParam(cs, m_KernelClearShadow, Props.ShadowMap, m_GpuShadowMap);
                cmb.DispatchCompute(cs, m_KernelClearShadow, (clearCount + 1023) / 1024, 1, 1);

                cmb.SetComputeBufferParam(cs, m_KernelRasterShadow, Props.SplatPos, m_GpuPosData);
                cmb.SetComputeBufferParam(cs, m_KernelRasterShadow, Props.SplatOther, m_GpuOtherData);
                cmb.SetComputeBufferParam(cs, m_KernelRasterShadow, Props.ShadowMap, m_GpuShadowMap);
                cmb.DispatchCompute(cs, m_KernelRasterShadow, (m_SplatCount + 255) / 256, activeShadowSlices, 1);
            }
            else
            {
                cmb.SetComputeIntParam(cs, Props.EnableShadows, 0);
            }
            cmb.SetComputeBufferParam(cs, kKernelCalcViewData, Props.ShadowMap, m_GpuShadowMap);

            // IC: despacha Radiosidade Volumetrica no shader dedicado ICRadiosity (respeita limite de 8 UAVs)
            m_GpuRadPing ??= new GraphicsBuffer(GraphicsBuffer.Target.Structured, kRadTotalCells, 16) { name = "GaussianRadPing" };
            GraphicsBuffer finalRadBuf = m_GpuRadPing;
            if (!m_CsRadiosity) m_CsRadiosity = Resources.Load<ComputeShader>("ICRadiosity");
            if (isRelighting && m_RadiosityBounces > 0 && m_CsRadiosity != null)
            {
                m_GpuRadDirectAccum ??= new GraphicsBuffer(GraphicsBuffer.Target.Structured, kRadTotalCells * 4, 4) { name = "GaussianRadDirect" };
                m_GpuRadMediumAccum ??= new GraphicsBuffer(GraphicsBuffer.Target.Structured, kRadTotalCells * 4, 4) { name = "GaussianRadMedium" };
                m_GpuRadPong ??= new GraphicsBuffer(GraphicsBuffer.Target.Structured, kRadTotalCells, 16) { name = "GaussianRadPong" };

                if (m_KernelClearRad < 0) m_KernelClearRad = m_CsRadiosity.FindKernel("CSClearRadiosity");
                if (m_KernelInjectRad < 0) m_KernelInjectRad = m_CsRadiosity.FindKernel("CSInjectRadiosity");
                if (m_KernelBounceRad < 0) m_KernelBounceRad = m_CsRadiosity.FindKernel("CSBounceRadiosity");

                Vector3 bSize = Vector3.Max(localBounds.size, Vector3.one * 0.1f);
                Vector3 margin = bSize * 0.06f;
                Vector3 gMin = localBounds.min - margin;
                Vector3 gSize = bSize + margin * 2f;
                Vector4 gMin4 = new Vector4(gMin.x, gMin.y, gMin.z, 0f);
                Vector4 gInv4 = new Vector4(1f / gSize.x, 1f / gSize.y, 1f / gSize.z, 0f);

                cmb.SetComputeVectorParam(cs, Props.RadGridMin, gMin4);
                cmb.SetComputeVectorParam(cs, Props.RadGridInvSize, gInv4);
                cmb.SetComputeIntParam(cs, Props.RadiosityBounces, m_RadiosityBounces);
                cmb.SetComputeFloatParam(cs, Props.SubsurfaceStrength, m_SubsurfaceStrength);

                cmb.SetComputeIntParam(m_CsRadiosity, Props.SplatCount, m_SplatCount);
                cmb.SetComputeFloatParam(m_CsRadiosity, Props.SplatOpacityScale, m_OpacityScale);
                cmb.SetComputeMatrixParam(m_CsRadiosity, Props.MatrixWorldToObject, matW2O);
                cmb.SetComputeIntParam(m_CsRadiosity, Props.MaterialView, (int)m_MaterialView);
                cmb.SetComputeVectorArrayParam(m_CsRadiosity, Props.LightPos, m_LightPos);
                cmb.SetComputeVectorArrayParam(m_CsRadiosity, Props.LightColor, m_LightColor);
                cmb.SetComputeIntParam(m_CsRadiosity, Props.LightCount, lightCount);
                cmb.SetComputeVectorArrayParam(m_CsRadiosity, Props.EnvKeySH, m_EnvKeySH);
                cmb.SetComputeVectorParam(m_CsRadiosity, Props.EnvKeyDirWorld, new Vector4(keyDirWorld.x, keyDirWorld.y, keyDirWorld.z, 0f));
                cmb.SetComputeIntParam(m_CsRadiosity, Props.EnvSHOrder, m_EnvSHOrder);
                cmb.SetComputeFloatParam(m_CsRadiosity, Props.EnvSHIntensity, m_EnvSHIntensity);
                cmb.SetComputeIntParam(m_CsRadiosity, Props.EnvSHHasKeyShadow, hasKeyShadow ? 1 : 0);
                cmb.SetComputeIntParam(m_CsRadiosity, Props.EnvSunShadowSlice, lightCount);
                cmb.SetComputeIntParam(m_CsRadiosity, Props.EnableShadows, useShadows ? 1 : 0);
                cmb.SetComputeFloatParam(m_CsRadiosity, Props.ShadowBias, m_ShadowBias);
                cmb.SetComputeVectorArrayParam(m_CsRadiosity, Props.ShadowOrigin, m_ShadowOrigin);
                cmb.SetComputeVectorArrayParam(m_CsRadiosity, Props.ShadowFwd, m_ShadowFwd);
                cmb.SetComputeVectorArrayParam(m_CsRadiosity, Props.ShadowRight, m_ShadowRight);
                cmb.SetComputeVectorArrayParam(m_CsRadiosity, Props.ShadowUp, m_ShadowUp);
                cmb.SetComputeVectorParam(m_CsRadiosity, Props.RadGridMin, gMin4);
                cmb.SetComputeVectorParam(m_CsRadiosity, Props.RadGridInvSize, gInv4);
                cmb.SetComputeFloatParam(m_CsRadiosity, Props.SubsurfaceThroughput, m_SubsurfaceThroughput);
                cmb.SetComputeFloatParam(m_CsRadiosity, Props.SubsurfaceExtinction, m_SubsurfaceExtinction);

                int radGroups = (kRadTotalCells + 255) / 256;
                cmb.SetComputeBufferParam(m_CsRadiosity, m_KernelClearRad, Props.RadDirectAccum, m_GpuRadDirectAccum);
                cmb.SetComputeBufferParam(m_CsRadiosity, m_KernelClearRad, Props.RadMediumAccum, m_GpuRadMediumAccum);
                cmb.SetComputeBufferParam(m_CsRadiosity, m_KernelClearRad, Props.RadFieldSrc, m_GpuRadPing);
                cmb.SetComputeBufferParam(m_CsRadiosity, m_KernelClearRad, Props.RadFieldDst, m_GpuRadPong);
                cmb.DispatchCompute(m_CsRadiosity, m_KernelClearRad, radGroups, 1, 1);

                cmb.SetComputeBufferParam(m_CsRadiosity, m_KernelInjectRad, Props.SplatPos, m_GpuPosData);
                cmb.SetComputeBufferParam(m_CsRadiosity, m_KernelInjectRad, Props.SplatOther, m_GpuOtherData);
                cmb.SetComputeBufferParam(m_CsRadiosity, m_KernelInjectRad, Props.SplatMaterial, m_GpuMaterialData);
                cmb.SetComputeBufferParam(m_CsRadiosity, m_KernelInjectRad, Props.ShadowMapRead, m_GpuShadowMap);
                cmb.SetComputeBufferParam(m_CsRadiosity, m_KernelInjectRad, Props.RadDirectAccum, m_GpuRadDirectAccum);
                cmb.SetComputeBufferParam(m_CsRadiosity, m_KernelInjectRad, Props.RadMediumAccum, m_GpuRadMediumAccum);
                cmb.DispatchCompute(m_CsRadiosity, m_KernelInjectRad, (m_SplatCount + 255) / 256, 1, 1);

                cmb.SetComputeBufferParam(m_CsRadiosity, m_KernelBounceRad, Props.RadDirectAccum, m_GpuRadDirectAccum);
                cmb.SetComputeBufferParam(m_CsRadiosity, m_KernelBounceRad, Props.RadMediumAccum, m_GpuRadMediumAccum);
                for (int step = 0; step <= m_RadiosityBounces; ++step)
                {
                    bool even = (step % 2) == 0;
                    GraphicsBuffer srcBuf = even ? m_GpuRadPong : m_GpuRadPing;
                    GraphicsBuffer dstBuf = even ? m_GpuRadPing : m_GpuRadPong;
                    cmb.SetComputeIntParam(m_CsRadiosity, Props.RadBounceStep, step);
                    cmb.SetComputeBufferParam(m_CsRadiosity, m_KernelBounceRad, Props.RadFieldSrc, srcBuf);
                    cmb.SetComputeBufferParam(m_CsRadiosity, m_KernelBounceRad, Props.RadFieldDst, dstBuf);
                    cmb.DispatchCompute(m_CsRadiosity, m_KernelBounceRad, radGroups, 1, 1);
                    finalRadBuf = dstBuf;
                }
            }
            else
            {
                cmb.SetComputeIntParam(cs, Props.RadiosityBounces, 0);
            }
            cmb.SetComputeBufferParam(cs, kKernelCalcViewData, Props.RadFieldRead, finalRadBuf);

            cs.GetKernelThreadGroupSizes(kKernelCalcViewData, out uint gsX, out _, out _);
            cmb.DispatchCompute(cs, kKernelCalcViewData, (m_SplatCount + (int)gsX - 1)/(int)gsX, 1, 1);
        }

        // IC: monta projecao em perspectiva de uma luz pontual olhando para o centro do objeto
        void SetupPointShadowSlice(int slice, Vector3 lightPosObj, Vector3 boundsCenter, float boundsRadius)
        {
            Vector3 toCenter = boundsCenter - lightPosObj;
            float dist = toCenter.magnitude;
            Vector3 fwd = dist > 1e-4f ? toCenter / dist : new Vector3(0f, 0f, -1f);
            Vector3 upRef = Mathf.Abs(fwd.z) < 0.9f ? new Vector3(0f, 0f, 1f) : new Vector3(0f, 1f, 0f);
            Vector3 right = Vector3.Cross(upRef, fwd).normalized;
            Vector3 up = Vector3.Cross(fwd, right).normalized;

            float tanHalfFov = Mathf.Clamp((boundsRadius * 1.08f) / Mathf.Max(dist - boundsRadius, 0.25f), 0.05f, 2.5f);
            float texelScale = (kShadowRes * 0.5f) / tanHalfFov;
            m_ShadowOrigin[slice] = new Vector4(lightPosObj.x, lightPosObj.y, lightPosObj.z, 1f);
            m_ShadowFwd[slice] = new Vector4(fwd.x, fwd.y, fwd.z, texelScale);
            m_ShadowRight[slice] = right / tanHalfFov;
            m_ShadowUp[slice] = up / tanHalfFov;
        }

        // IC: monta projecao ortografica para luz direcional (ex.: sol do preset EnvSH)
        void SetupDirShadowSlice(int slice, Vector3 lightDirObj, Vector3 boundsCenter, float boundsRadius)
        {
            Vector3 fwd = (-lightDirObj).normalized;
            Vector3 upRef = Mathf.Abs(fwd.z) < 0.9f ? new Vector3(0f, 0f, 1f) : new Vector3(0f, 1f, 0f);
            Vector3 right = Vector3.Cross(upRef, fwd).normalized;
            Vector3 up = Vector3.Cross(fwd, right).normalized;

            float halfSize = Mathf.Max(boundsRadius * 1.08f, 0.1f);
            Vector3 origin = boundsCenter - fwd * (boundsRadius * 1.5f);
            float texelScale = (kShadowRes * 0.5f) / halfSize;
            m_ShadowOrigin[slice] = new Vector4(origin.x, origin.y, origin.z, 0f);
            m_ShadowFwd[slice] = new Vector4(fwd.x, fwd.y, fwd.z, texelScale);
            m_ShadowRight[slice] = right / halfSize;
            m_ShadowUp[slice] = up / halfSize;
        }

        public void Update()
        {
            if (m_PrevSourcePath != m_SourcePath) Reload();
#if UNITY_EDITOR
            if (!Application.isPlaying) return;
#endif
            UpdateLoading();
        }

#if UNITY_EDITOR
        void EditorUpdateLoading()
        {
            if (!Application.isPlaying) UpdateLoading();
        }
#endif

        void UpdateLoading()
        {
            if (m_LoadOperation == null) return;
            try
            {
                m_LoadOperation.Update();
                using var data = m_LoadOperation.TakeData();
                if (data != null)
                {
                    CreateResources(data);
#if UNITY_EDITOR
                    UnityEditor.SceneView.RepaintAll();
#endif
                }
                if (m_LoadOperation.isDone)
                {
                    cameras = m_LoadOperation.cameras;
                    if (m_LoadOperation.cameraError != null) Debug.LogWarning(m_LoadOperation.cameraError, this);
                    FinishLoading();
                }
            }
            catch (Exception e) { LoadFailed(e); }
        }
                // IC: cria as tres luzes RGB padrao do relight_points.py (DEFAULT_LIGHTS: raio 4, altura 3,
        // angulos 330/90/210, I = 60) como filhas deste objeto. A posicao local de um filho esta no
        // espaco do objeto, entao e a mesma coordenada do R3DG (z para cima).
        [ContextMenu("IC: Criar luzes RGB padrao")]
        void CreateDefaultRGBLights()
        {
            var cfg = new (string name, Color color, float angleDeg)[]
            {
                ("Luz R", Color.red, 330f), ("Luz G", Color.green, 90f), ("Luz B", Color.blue, 210f)
            };
#if UNITY_EDITOR
            UnityEditor.Undo.RecordObject(this, "IC: Criar luzes RGB padrao");
#endif
            var lights = new Light[cfg.Length];
            for (int i = 0; i < cfg.Length; ++i)
            {
                var go = new GameObject(cfg[i].name);
#if UNITY_EDITOR
                UnityEditor.Undo.RegisterCreatedObjectUndo(go, "IC: Criar luzes RGB padrao");
#endif
                go.transform.SetParent(transform, false);
                float a = cfg[i].angleDeg * Mathf.Deg2Rad;
                go.transform.localPosition = new Vector3(4f * Mathf.Cos(a), 4f * Mathf.Sin(a), 3f);
                var l = go.AddComponent<Light>();
                l.type = LightType.Point;
                l.color = cfg[i].color;
                l.intensity = 60f;
                l.range = 20f;
                lights[i] = l;
            }
            m_PointLights = lights;
            m_MaterialView = MaterialView.PointLights;
        }
        
        public void ActivateCamera(int index)
        {
            Camera mainCam = Camera.main;
            if (!mainCam)
                return;
            if (cameras == null || index < 0 || index >= cameras.Length)
                return;

            var selfTr = transform;
            var camTr = mainCam.transform;
            var prevParent = camTr.parent;
            var cam = cameras[index];
            camTr.parent = selfTr;
            camTr.localPosition = cam.position;
            camTr.localRotation = cam.rotation;
            camTr.parent = prevParent;
            camTr.localScale = Vector3.one;
#if UNITY_EDITOR
            UnityEditor.EditorUtility.SetDirty(camTr);
#endif
        }
    }
}
