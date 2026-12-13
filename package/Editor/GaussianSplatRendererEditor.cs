// SPDX-License-Identifier: MIT

using System;
using System.IO;
using GaussianSplatting.Runtime;
using Unity.Mathematics;
using UnityEditor;
using UnityEngine;
using GaussianSplatRenderer = GaussianSplatting.Runtime.GaussianSplatRenderer;

namespace GaussianSplatting.Editor
{
    [CustomEditor(typeof(GaussianSplatRenderer))]
    [CanEditMultipleObjects]
    public class GaussianSplatRendererEditor : UnityEditor.Editor
    {
        SerializedProperty m_PropSourcePath;
        SerializedProperty m_PropSplatScale;
        SerializedProperty m_PropOpacityScale;
        SerializedProperty m_PropSHOrder;
        SerializedProperty m_PropMaterialView;
        SerializedProperty m_PropPointLights;
        SerializedProperty m_PropAmbient;
        // IC: controles de HE do ambiente e Shadow Map no Inspector
        SerializedProperty m_PropEnvSHUsePreset;
        SerializedProperty m_PropEnvSHOrder;
        SerializedProperty m_PropEnvSHRotation;
        SerializedProperty m_PropEnvSHIntensity;
        SerializedProperty m_PropEnableShadows;
        SerializedProperty m_PropShadowBias;
        // IC: controles de Radiosidade Volumetrica / Subsurface Scattering
        SerializedProperty m_PropRadiosityBounces;
        SerializedProperty m_PropSubsurfaceStrength;
        SerializedProperty m_PropSubsurfaceThroughput;
        SerializedProperty m_PropSubsurfaceExtinction;

        readonly Utils.FilePickerControl m_FilePicker = new();
        int m_CameraIndex = 0;
        bool m_WasLoading;

        public void OnEnable()
        {
            m_PropSourcePath = serializedObject.FindProperty("m_SourcePath");
            m_PropSplatScale = serializedObject.FindProperty("m_SplatScale");
            m_PropOpacityScale = serializedObject.FindProperty("m_OpacityScale");
            m_PropSHOrder = serializedObject.FindProperty("m_SHOrder");
            m_PropMaterialView = serializedObject.FindProperty("m_MaterialView");
            m_PropPointLights = serializedObject.FindProperty("m_PointLights");
            m_PropAmbient = serializedObject.FindProperty("m_Ambient");
            // IC:
            m_PropEnvSHUsePreset = serializedObject.FindProperty("m_EnvSHUsePreset");
            m_PropEnvSHOrder = serializedObject.FindProperty("m_EnvSHOrder");
            m_PropEnvSHRotation = serializedObject.FindProperty("m_EnvSHRotation");
            m_PropEnvSHIntensity = serializedObject.FindProperty("m_EnvSHIntensity");
            m_PropEnableShadows = serializedObject.FindProperty("m_EnableShadows");
            m_PropShadowBias = serializedObject.FindProperty("m_ShadowBias");
            m_PropRadiosityBounces = serializedObject.FindProperty("m_RadiosityBounces");
            m_PropSubsurfaceStrength = serializedObject.FindProperty("m_SubsurfaceStrength");
            m_PropSubsurfaceThroughput = serializedObject.FindProperty("m_SubsurfaceThroughput");
            m_PropSubsurfaceExtinction = serializedObject.FindProperty("m_SubsurfaceExtinction");
        }

        public override bool RequiresConstantRepaint() => ((GaussianSplatRenderer)target).isLoading || m_WasLoading;

        public override void OnInspectorGUI()
        {
            var gs = target as GaussianSplatRenderer;
            if (!gs)
                return;

            serializedObject.Update();
            var source = m_PropSourcePath;
            string sourcePath = source.stringValue;
            GUILayout.Label("Source File", EditorStyles.boldLabel);
            Rect rect = EditorGUILayout.GetControlRect();
            EditorGUI.showMixedValue = source.hasMultipleDifferentValues;
            string path = m_FilePicker.PathFieldGUI(rect, new GUIContent("PLY / SPZ"), sourcePath);
            EditorGUI.showMixedValue = false;
            if (path != sourcePath)
            {
                sourcePath = path;
                source.stringValue = sourcePath;
            }
            if (!source.hasMultipleDifferentValues && string.IsNullOrWhiteSpace(sourcePath))
                EditorGUILayout.HelpBox("Gaussian Splat source file is not assigned", MessageType.Error);
            else if (!source.hasMultipleDifferentValues)
            {
                try
                {
                    string full = GaussianSplatReader.ResolvePath(Application.streamingAssetsPath, sourcePath);
                    if (!GaussianSplatPaths.IsUrl(full) && !File.Exists(full)) EditorGUILayout.HelpBox("Source file is missing: " + full, MessageType.Warning);
                }
                catch (Exception e) { EditorGUILayout.HelpBox(e.Message, MessageType.Error); }
            }

            EditorGUILayout.Space();
            GUILayout.Label("Render Options", EditorStyles.boldLabel);
            EditorGUILayout.PropertyField(m_PropSplatScale);
            EditorGUILayout.PropertyField(m_PropOpacityScale);
            EditorGUILayout.PropertyField(m_PropSHOrder);
            EditorGUILayout.PropertyField(m_PropMaterialView);
            // IC: controles especificos de PointLights, EnvSH, Sombras e Radiosidade Volumetrica (SSS)
            if (m_PropMaterialView.enumValueIndex == (int)GaussianSplatRenderer.MaterialView.PointLights ||
                m_PropMaterialView.enumValueIndex == (int)GaussianSplatRenderer.MaterialView.EnvSH)
            {
                EditorGUILayout.PropertyField(m_PropEnableShadows);
                if (m_PropEnableShadows.boolValue)
                    EditorGUILayout.PropertyField(m_PropShadowBias);

                EditorGUILayout.PropertyField(m_PropRadiosityBounces, new GUIContent("Radiosity Bounces (SSS)"));
                if (m_PropRadiosityBounces.intValue > 0)
                {
                    EditorGUILayout.PropertyField(m_PropSubsurfaceStrength);
                    EditorGUILayout.PropertyField(m_PropSubsurfaceThroughput);
                    EditorGUILayout.PropertyField(m_PropSubsurfaceExtinction);
                }
            }
            if (m_PropMaterialView.enumValueIndex == (int)GaussianSplatRenderer.MaterialView.PointLights)
            {
                EditorGUILayout.PropertyField(m_PropPointLights, true);
                EditorGUILayout.PropertyField(m_PropAmbient);
            }
            else if (m_PropMaterialView.enumValueIndex == (int)GaussianSplatRenderer.MaterialView.EnvSH)
            {
                EditorGUILayout.PropertyField(m_PropEnvSHUsePreset, new GUIContent("Use Studio SH Preset"));
                EditorGUILayout.PropertyField(m_PropEnvSHOrder);
                if (m_PropEnvSHUsePreset.boolValue)
                    EditorGUILayout.PropertyField(m_PropEnvSHRotation);
                else if (GUILayout.Button("IC: Atualizar HE do Skybox"))
                    DynamicGI.UpdateEnvironment();
                EditorGUILayout.PropertyField(m_PropEnvSHIntensity);
                EditorGUILayout.PropertyField(m_PropPointLights, true);
            }

            EditorGUILayout.Space();
            bool validAndEnabled = gs && gs.enabled && gs.gameObject.activeInHierarchy && !string.IsNullOrWhiteSpace(sourcePath);
            if (validAndEnabled && !gs.HasValidRenderResources)
            {
                EditorGUILayout.HelpBox("Shader resources are not set up", MessageType.Error);
                validAndEnabled = false;
            }

            bool sourceChanged = false;
            foreach (var obj in targets)
                sourceChanged |= !source.hasMultipleDifferentValues && ((GaussianSplatRenderer)obj).m_SourcePath != sourcePath;
            serializedObject.ApplyModifiedProperties();
            if (GUILayout.Button("Reload") || sourceChanged)
                foreach (var obj in targets) ((GaussianSplatRenderer)obj).Reload();
            // IC: botao rapido para adicionar o controlador de demonstracao (teclas 1-6 + rotacao das luzes)
            if (targets.Length == 1 && gs.GetComponent<ICRelightDemo>() == null)
            {
                if (GUILayout.Button("IC: Ativar Modo Demo (Teclas 1-6 + Animacao)"))
                    Undo.AddComponent<ICRelightDemo>(gs.gameObject);
            }
            if (validAndEnabled && targets.Length == 1)
            {
                if (gs.isLoading) EditorGUILayout.LabelField("Loading...");
                else if (!string.IsNullOrEmpty(gs.loadError)) EditorGUILayout.HelpBox(gs.loadError, MessageType.Error);
                else if (gs.HasValidRenderSetup)
                {
                    EditCameras(gs);
                    EditorGUILayout.Space();
                    EditorGUILayout.LabelField("Splats", $"{gs.splatCount:N0}");
                    EditorGUILayout.LabelField("SH Degree", gs.sourceSHDegree.ToString());
                    EditorGUILayout.LabelField("Material", gs.hasMaterial ? "normal, albedo, roughness" : "none");
                    int coefficients = (gs.sourceSHDegree + 1) * (gs.sourceSHDegree + 1) - 1;
                    int stride = 28 + GaussianUtils.GetSHDataSize(coefficients);
                    EditorGUILayout.LabelField("Splat Data", $"{stride} bytes/splat ({(long)stride * gs.splatCount / (1024.0 * 1024):N1} MiB)");
                }
            }
            // Keep requesting a repaint until the completed state has replaced "Loading...".
            if (Event.current.type == EventType.Repaint)
                m_WasLoading = gs.isLoading;
        }


        void EditCameras(GaussianSplatRenderer gs)
        {
            var cameras = gs.cameras;
            if (cameras != null && cameras.Length != 0)
            {
                EditorGUILayout.Space();
                GUILayout.Label("Cameras", EditorStyles.boldLabel);
                var camIndex = EditorGUILayout.IntSlider("Camera", m_CameraIndex, 0, cameras.Length - 1);
                camIndex = math.clamp(camIndex, 0, cameras.Length - 1);
                if (camIndex != m_CameraIndex)
                {
                    m_CameraIndex = camIndex;
                    gs.ActivateCamera(camIndex);
                }
            }
        }

        bool HasFrameBounds()
        {
            return true;
        }

        Bounds OnGetFrameBounds()
        {
            var gs = target as GaussianSplatRenderer;
            if (!gs || !gs.HasValidRenderSetup)
                return new Bounds(Vector3.zero, Vector3.one);
            Bounds bounds = gs.localBounds;
            bounds.extents *= 0.7f;
            return TransformBounds(gs.transform, bounds);
        }

        static Bounds TransformBounds(Transform tr, Bounds bounds)
        {
            var center = tr.TransformPoint(bounds.center);

            var ext = bounds.extents;
            var axisX = tr.TransformVector(ext.x, 0, 0);
            var axisY = tr.TransformVector(0, ext.y, 0);
            var axisZ = tr.TransformVector(0, 0, ext.z);

            // sum their absolute value to get the world extents
            ext.x = Mathf.Abs(axisX.x) + Mathf.Abs(axisY.x) + Mathf.Abs(axisZ.x);
            ext.y = Mathf.Abs(axisX.y) + Mathf.Abs(axisY.y) + Mathf.Abs(axisZ.y);
            ext.z = Mathf.Abs(axisX.z) + Mathf.Abs(axisY.z) + Mathf.Abs(axisZ.z);

            return new Bounds { center = center, extents = ext };
        }
    }
}
