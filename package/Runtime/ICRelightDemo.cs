// SPDX-License-Identifier: MIT
// IC: Controlador interativo de demonstracao (Play Mode) para gravar video e apresentar resultados.

using UnityEngine;

namespace GaussianSplatting.Runtime
{
    [RequireComponent(typeof(GaussianSplatRenderer))]
    public class ICRelightDemo : MonoBehaviour
    {
        [Tooltip("Gira automaticamente as luzes pontuais e o sol do EnvSH durante o Play Mode")]
        public bool m_AutoRotate = true;

        [Range(5f, 180f)]
        [Tooltip("Velocidade de rotacao das luzes em graus por segundo")]
        public float m_RotationSpeed = 45f;

        [Tooltip("Mostra painel discreto com modo atual, FPS e atalhos no canto da tela")]
        public bool m_ShowHUD = true;

        GaussianSplatRenderer m_Renderer;
        Vector3[] m_InitialLightObjPos;
        bool[] m_InitialLightEnabled;
        float m_Angle;
        float m_SmoothedDt = 1f / 60f;
        bool m_PointLightsActiveInEnvSH;
        Texture2D m_BgTex;
        GUIStyle m_BoxStyle;
        GUIStyle m_TitleStyle;
        GUIStyle m_BodyStyle;

        void Start()
        {
            m_Renderer = GetComponent<GaussianSplatRenderer>();
            m_Angle = m_Renderer.m_EnvSHRotation;
            CacheInitialLights();
        }

        void CacheInitialLights()
        {
            var lights = m_Renderer.m_PointLights;
            if (lights == null) return;
            m_InitialLightObjPos = new Vector3[lights.Length];
            m_InitialLightEnabled = new bool[lights.Length];
            for (int i = 0; i < lights.Length; ++i)
            {
                if (!lights[i]) continue;
                m_InitialLightObjPos[i] = transform.InverseTransformPoint(lights[i].transform.position);
                m_InitialLightEnabled[i] = lights[i].gameObject.activeSelf && lights[i].enabled;
            }
        }

        void SetPointLightsEnabled(bool enable)
        {
            var lights = m_Renderer.m_PointLights;
            if (lights == null) return;
            for (int i = 0; i < lights.Length; ++i)
            {
                if (!lights[i]) continue;
                lights[i].gameObject.SetActive(enable);
                lights[i].enabled = enable;
            }
        }

        void Update()
        {
            if (!m_Renderer) return;
            if (m_InitialLightObjPos == null || m_InitialLightObjPos.Length != m_Renderer.m_PointLights.Length)
                CacheInitialLights();

            m_SmoothedDt = Mathf.Lerp(m_SmoothedDt, Mathf.Max(Time.unscaledDeltaTime, 1e-5f), 0.08f);

            // IC: atalhos 1..6 para percorrer a escada completa da pesquisa ao vivo
            if (Input.GetKeyDown(KeyCode.Alpha1) || Input.GetKeyDown(KeyCode.Keypad1))
            {
                m_Renderer.m_MaterialView = GaussianSplatRenderer.MaterialView.Off;
            }
            else if (Input.GetKeyDown(KeyCode.Alpha2) || Input.GetKeyDown(KeyCode.Keypad2))
            {
                m_Renderer.m_MaterialView = GaussianSplatRenderer.MaterialView.Albedo;
            }
            else if (Input.GetKeyDown(KeyCode.Alpha3) || Input.GetKeyDown(KeyCode.Keypad3))
            {
                m_Renderer.m_MaterialView = GaussianSplatRenderer.MaterialView.Normal;
            }
            else if (Input.GetKeyDown(KeyCode.Alpha4) || Input.GetKeyDown(KeyCode.Keypad4))
            {
                SetPointLightsEnabled(true);
                m_Renderer.m_MaterialView = GaussianSplatRenderer.MaterialView.PointLights;
            }
            else if (Input.GetKeyDown(KeyCode.Alpha5) || Input.GetKeyDown(KeyCode.Keypad5))
            {
                m_PointLightsActiveInEnvSH = false;
                SetPointLightsEnabled(false);
                m_Renderer.m_EnvSHUsePreset = true;
                m_Renderer.m_MaterialView = GaussianSplatRenderer.MaterialView.EnvSH;
            }
            else if (Input.GetKeyDown(KeyCode.Alpha6) || Input.GetKeyDown(KeyCode.Keypad6))
            {
                m_PointLightsActiveInEnvSH = true;
                SetPointLightsEnabled(true);
                m_Renderer.m_EnvSHUsePreset = true;
                m_Renderer.m_MaterialView = GaussianSplatRenderer.MaterialView.EnvSH;
            }

            if (Input.GetKeyDown(KeyCode.S))
                m_Renderer.m_EnableShadows = !m_Renderer.m_EnableShadows;

            if (Input.GetKeyDown(KeyCode.O))
                m_Renderer.m_EnvSHOrder = (m_Renderer.m_EnvSHOrder + 1) % 3;

            if (Input.GetKeyDown(KeyCode.Space))
                m_AutoRotate = !m_AutoRotate;

            if (Input.GetKeyDown(KeyCode.H))
                m_ShowHUD = !m_ShowHUD;

            if (m_AutoRotate)
            {
                float deltaDeg = m_RotationSpeed * Time.deltaTime;
                m_Angle = Mathf.Repeat(m_Angle + deltaDeg, 360f);
                m_Renderer.m_EnvSHRotation = m_Angle;

                float rad = m_Angle * Mathf.Deg2Rad;
                float c = Mathf.Cos(rad);
                float s = Mathf.Sin(rad);
                var lights = m_Renderer.m_PointLights;
                if (lights != null && m_InitialLightObjPos != null)
                {
                    for (int i = 0; i < lights.Length && i < m_InitialLightObjPos.Length; ++i)
                    {
                        if (!lights[i]) continue;
                        Vector3 p0 = m_InitialLightObjPos[i];
                        Vector3 rotatedObj = new Vector3(p0.x * c - p0.y * s, p0.x * s + p0.y * c, p0.z);
                        lights[i].transform.position = transform.TransformPoint(rotatedObj);
                    }
                }
            }
        }

        void OnDestroy()
        {
            if (m_BgTex != null) Destroy(m_BgTex);
        }

        void EnsureStyles()
        {
            if (m_BoxStyle != null && m_BgTex != null) return;
            m_BgTex = new Texture2D(1, 1) { hideFlags = HideFlags.HideAndDontSave };
            m_BgTex.SetPixel(0, 0, new Color(0.06f, 0.07f, 0.09f, 0.82f));
            m_BgTex.Apply();

            m_BoxStyle = new GUIStyle(GUI.skin.box)
            {
                normal = { background = m_BgTex },
                padding = new RectOffset(14, 14, 10, 10)
            };
            m_TitleStyle = new GUIStyle(GUI.skin.label)
            {
                fontSize = 15,
                fontStyle = FontStyle.Bold,
                normal = { textColor = new Color(1f, 0.86f, 0.35f) }
            };
            m_BodyStyle = new GUIStyle(GUI.skin.label)
            {
                fontSize = 13,
                normal = { textColor = new Color(0.92f, 0.94f, 0.98f) }
            };
        }

        string DescribeCurrentMode()
        {
            return m_Renderer.m_MaterialView switch
            {
                GaussianSplatRenderer.MaterialView.Off => "[1] 3DGS Original (luz congelada no treino)",
                GaussianSplatRenderer.MaterialView.Albedo => "[2] Albedo desacoplado (cor base PBR)",
                GaussianSplatRenderer.MaterialView.Normal => "[3] Normais por Gaussiana",
                GaussianSplatRenderer.MaterialView.Roughness => "Rugosidade PBR",
                GaussianSplatRenderer.MaterialView.PointLights => $"[4] 3 Luzes Pontuais RGB + GGX | Sombras: {(m_Renderer.m_EnableShadows ? "ON" : "OFF")}",
                GaussianSplatRenderer.MaterialView.EnvSH => m_PointLightsActiveInEnvSH
                    ? $"[6] HE Ordem {m_Renderer.m_EnvSHOrder} + 3 Luzes RGB | Sombras: {(m_Renderer.m_EnableShadows ? "ON" : "OFF")}"
                    : $"[5] Harmonicos Esfericos (Ordem {m_Renderer.m_EnvSHOrder}) | Sombras: {(m_Renderer.m_EnableShadows ? "ON" : "OFF")}",
                _ => m_Renderer.m_MaterialView.ToString()
            };
        }

        void OnGUI()
        {
            if (!m_ShowHUD || !m_Renderer) return;
            EnsureStyles();

            float fps = 1f / m_SmoothedDt;
            float ms = m_SmoothedDt * 1000f;

            GUILayout.BeginArea(new Rect(16, 16, 540, 115), m_BoxStyle);
            GUILayout.Label(DescribeCurrentMode(), m_TitleStyle);
            GUILayout.Label($"Splats: {m_Renderer.splatCount:N0}   |   {fps:F1} FPS ({ms:F2} ms)   |   Rotacao: {(m_AutoRotate ? "ON" : "PAUSADA")}", m_BodyStyle);
            GUILayout.Space(4);
            GUILayout.Label("Teclas: [1-6] Modos   [S] Sombra   [O] Ordem HE (0/1/2)   [Espaco] Pausar   [H] Esconder HUD", m_BodyStyle);
            GUILayout.EndArea();
        }
    }
}
