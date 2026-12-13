// SPDX-License-Identifier: MIT
// IC: Estimativa de iluminacao (HE L2) a partir de imagem/webcam com Explicabilidade (XAI):
//     1) Mapa de calor de atribuicao por pixel (quais regioes decidiram a direcao da fonte dominante)
//     2) Extracao analitica + refinamento L2 da direcao da fonte -> alimenta o Shadow Map em tempo real
//     3) Teste contrafactual de oclusao ([M]: mascara os 10% pixels mais quentes e mede desvio angular/energia)

using System;
using UnityEngine;

namespace GaussianSplatting.Runtime
{
    [RequireComponent(typeof(GaussianSplatRenderer))]
    public class ICLightExplainability : MonoBehaviour
    {
        public enum InputSource { SyntheticRoom, Webcam, CustomTexture }

        [Tooltip("Ativa a estimativa explicavel alimentando o EnvSH e o Shadow Map")]
        public bool m_Active;

        [Tooltip("Fonte da imagem observada (Sala Sintetica com Ground Truth, Webcam ao vivo ou Textura)")]
        public InputSource m_Source = InputSource.SyntheticRoom;

        [Tooltip("Textura opcional caso InputSource = CustomTexture")]
        public Texture2D m_CustomTexture;

        [Range(1.0f, 4.0f)]
        [Tooltip("Expoente de expansao LDR -> HDR para destacar fontes luminosas saturadas na imagem")]
        public float m_HdrGamma = 2.2f;

        [Tooltip("Mascara os 10% de pixels de maior atribuicao para validar causalidade (teste contrafactual)")]
        public bool m_MaskTopAttribution;

        [Range(0.02f, 0.25f)]
        public float m_MaskFraction = 0.10f;

        const int kGridW = 96;
        const int kGridH = 48;
        const int kPixelCount = kGridW * kGridH;

        GaussianSplatRenderer m_Renderer;
        WebCamTexture m_Webcam;
        string m_WebcamError;

        Vector3[] m_PanoDirs;
        float[] m_SolidAngles;
        Color[] m_LinearImage;
        float[] m_Attribution;
        int[] m_SortIndices;
        bool[] m_OccludedMask;

        Texture2D m_TexInput;
        Texture2D m_TexHeatmap;
        Texture2D m_TexProbe;
        Color32[] m_PixelsInput;
        Color32[] m_PixelsHeatmap;
        Color32[] m_PixelsProbe;
        Color32[] m_WebcamPixels;

        readonly Vector4[] m_AmbientSH = new Vector4[9];
        readonly Vector4[] m_KeySH = new Vector4[9];
        readonly Vector4[] m_TotalSH = new Vector4[9];
        Vector3[] m_FibonacciSphere;

        // Metricas de explicabilidade expostas para HUD / relatorio
        public Vector3 estimatedLightDir { get; private set; } = Vector3.up;
        public Vector3 groundTruthLightDir { get; private set; } = Vector3.up;
        public float angularErrorDeg { get; private set; }
        public float confidencePercent { get; private set; }
        public float occlusionShiftDeg { get; private set; }
        public float occlusionEnergyDropPercent { get; private set; }
        public float syntheticSunAngleDeg { get; set; } = 35f;

        Vector3 m_UnmaskedEstDir = Vector3.up;
        float m_UnmaskedPeakEnergy = 1f;

        GUIStyle m_PanelStyle;
        GUIStyle m_HeaderStyle;
        GUIStyle m_LabelStyle;
        GUIStyle m_MetricStyle;
        Texture2D m_PanelBg;
        Texture2D m_WhiteTex;

        void Awake()
        {
            m_Renderer = GetComponent<GaussianSplatRenderer>();
            InitBuffers();
        }

        void InitBuffers()
        {
            if (m_PanoDirs != null) return;

            m_PanoDirs = new Vector3[kPixelCount];
            m_SolidAngles = new float[kPixelCount];
            m_LinearImage = new Color[kPixelCount];
            m_Attribution = new float[kPixelCount];
            m_SortIndices = new int[kPixelCount];
            m_OccludedMask = new bool[kPixelCount];

            m_PixelsInput = new Color32[kPixelCount];
            m_PixelsHeatmap = new Color32[kPixelCount];
            m_PixelsProbe = new Color32[48 * 48];

            m_TexInput = new Texture2D(kGridW, kGridH, TextureFormat.RGBA32, false) { filterMode = FilterMode.Bilinear, hideFlags = HideFlags.HideAndDontSave };
            m_TexHeatmap = new Texture2D(kGridW, kGridH, TextureFormat.RGBA32, false) { filterMode = FilterMode.Bilinear, hideFlags = HideFlags.HideAndDontSave };
            m_TexProbe = new Texture2D(48, 48, TextureFormat.RGBA32, false) { filterMode = FilterMode.Bilinear, hideFlags = HideFlags.HideAndDontSave };

            float dTheta = Mathf.PI / kGridH;
            float dPhi = (2f * Mathf.PI) / kGridW;
            for (int y = 0; y < kGridH; ++y)
            {
                // y = 0 embaixo (theta = pi), y = kGridH-1 no topo (theta = 0)
                float v = (y + 0.5f) / kGridH;
                float theta = (1f - v) * Mathf.PI;
                float sinT = Mathf.Sin(theta);
                float cosT = Mathf.Cos(theta);
                float dOmega = Mathf.Max(sinT * dTheta * dPhi, 1e-6f);
                for (int x = 0; x < kGridW; ++x)
                {
                    float u = (x + 0.5f) / kGridW;
                    float phi = (u - 0.5f) * 2f * Mathf.PI;
                    int idx = y * kGridW + x;
                    m_PanoDirs[idx] = new Vector3(sinT * Mathf.Cos(phi), cosT, sinT * Mathf.Sin(phi));
                    m_SolidAngles[idx] = dOmega;
                }
            }

            // 128 direcoes em espiral de Fibonacci para encontrar o pico global de E(n) na 2a ordem
            const int kFibN = 128;
            m_FibonacciSphere = new Vector3[kFibN];
            float golden = Mathf.PI * (3f - Mathf.Sqrt(5f));
            for (int i = 0; i < kFibN; ++i)
            {
                float ny = 1f - 2f * (i + 0.5f) / kFibN;
                float r = Mathf.Sqrt(Mathf.Max(0f, 1f - ny * ny));
                float a = golden * i;
                m_FibonacciSphere[i] = new Vector3(Mathf.Cos(a) * r, ny, Mathf.Sin(a) * r);
            }
        }

        void OnDisable()
        {
            if (m_Renderer) m_Renderer.ClearExternalEnvSH();
            StopWebcam();
        }

        void OnDestroy()
        {
            StopWebcam();
            if (m_TexInput) Destroy(m_TexInput);
            if (m_TexHeatmap) Destroy(m_TexHeatmap);
            if (m_TexProbe) Destroy(m_TexProbe);
            if (m_PanelBg) Destroy(m_PanelBg);
            if (m_WhiteTex) Destroy(m_WhiteTex);
        }

        void StopWebcam()
        {
            if (m_Webcam != null)
            {
                if (m_Webcam.isPlaying) m_Webcam.Stop();
                Destroy(m_Webcam);
                m_Webcam = null;
            }
        }

        public void ToggleWebcam()
        {
            if (m_Source == InputSource.Webcam)
            {
                m_Source = InputSource.SyntheticRoom;
                StopWebcam();
            }
            else
            {
                m_Source = InputSource.Webcam;
                m_WebcamError = null;
            }
        }

        void EnsureWebcamStarted()
        {
            if (m_Webcam != null || m_WebcamError != null) return;
            try
            {
                var devices = WebCamTexture.devices;
                if (devices == null || devices.Length == 0)
                {
                    m_WebcamError = "Nenhuma webcam detectada (usando Sala Sintetica)";
                    m_Source = InputSource.SyntheticRoom;
                    return;
                }
                m_Webcam = new WebCamTexture(devices[0].name, 320, 240, 30) { hideFlags = HideFlags.HideAndDontSave };
                m_Webcam.Play();
            }
            catch (Exception e)
            {
                m_WebcamError = e.Message;
                m_Source = InputSource.SyntheticRoom;
            }
        }

        void Update()
        {
            if (!m_Renderer) m_Renderer = GetComponent<GaussianSplatRenderer>();
            if (!m_Active)
            {
                if (m_Renderer && m_Renderer.hasExternalEnvSH)
                    m_Renderer.ClearExternalEnvSH();
                return;
            }

            InitBuffers();
            m_Renderer.m_MaterialView = GaussianSplatRenderer.MaterialView.EnvSH;

            // 1) Adquire a imagem de entrada (Sala Sintetica, Webcam ou Textura) e direcoes correspondentes
            AcquireInputField();

            // 2) Projeta imagem completa para achar a direcao base (sem mascara) e calcular atribuicao por pixel
            ProjectFieldToSH(false, m_TotalSH, null, null, Vector3.up);
            Vector3 baseDir = FindDominantDirection(m_TotalSH, m_Renderer.m_EnvSHOrder, out float basePeak, out float baseMean);
            m_UnmaskedEstDir = baseDir;
            m_UnmaskedPeakEnergy = Mathf.Max(basePeak, 1e-4f);

            // 3) Calcula o Mapa de Calor de Atribuicao (XAI): quanto cada pixel puxou a decisao para baseDir
            ComputeAttributionMap(baseDir, m_Renderer.m_EnvSHOrder);

            // 4) Se o Teste Contrafactual [M] estiver ativo, mascara os top X% pixels mais quentes e re-estima!
            Vector3 activeEstDir = baseDir;
            float activePeak = basePeak;
            float activeMean = baseMean;
            if (m_MaskTopAttribution)
            {
                BuildOcclusionMask();
                ProjectFieldToSH(true, m_TotalSH, null, null, Vector3.up);
                activeEstDir = FindDominantDirection(m_TotalSH, m_Renderer.m_EnvSHOrder, out activePeak, out activeMean);
                occlusionShiftDeg = Vector3.Angle(m_UnmaskedEstDir, activeEstDir);
                occlusionEnergyDropPercent = Mathf.Clamp01(1f - activePeak / m_UnmaskedPeakEnergy) * 100f;
            }
            else
            {
                Array.Clear(m_OccludedMask, 0, kPixelCount);
                occlusionShiftDeg = 0f;
                occlusionEnergyDropPercent = 0f;
            }

            estimatedLightDir = activeEstDir;
            confidencePercent = Mathf.Clamp01((activePeak - activeMean) / Mathf.Max(activePeak, 1e-4f)) * 100f;
            angularErrorDeg = m_Source == InputSource.SyntheticRoom
                ? Vector3.Angle(estimatedLightDir, groundTruthLightDir)
                : 0f;

            // 5) Separa o cono da fonte dominante encontrada (para receber sombra no Shadow Map) do resto do ambiente
            ProjectFieldToSH(m_MaskTopAttribution, m_TotalSH, m_AmbientSH, m_KeySH, estimatedLightDir);
            m_Renderer.SetExternalEnvSH(m_AmbientSH, m_KeySH, estimatedLightDir);

            // 6) Atualiza as 3 texturas do painel visual de explicabilidade
            UpdateVisualTextures(m_TotalSH, m_Renderer.m_EnvSHOrder);
        }

        void AcquireInputField()
        {
            if (m_Source == InputSource.Webcam)
                EnsureWebcamStarted();

            if (m_Source == InputSource.Webcam && m_Webcam != null && m_Webcam.width > 16)
            {
                int w = m_Webcam.width;
                int h = m_Webcam.height;
                if (m_WebcamPixels == null || m_WebcamPixels.Length != w * h)
                    m_WebcamPixels = new Color32[w * h];
                m_Webcam.GetPixels32(m_WebcamPixels);

                Camera cam = Camera.main;
                Transform camTr = cam ? cam.transform : transform;
                const float inv255 = 1f / 255f;
                for (int y = 0; y < kGridH; ++y)
                {
                    float v = (y + 0.5f) / kGridH;
                    int sy = Mathf.Clamp((int)(v * (h - 1)), 0, h - 1);
                    for (int x = 0; x < kGridW; ++x)
                    {
                        float u = (x + 0.5f) / kGridW;
                        int sx = Mathf.Clamp((int)((1f - u) * (w - 1)), 0, w - 1);
                        int idx = y * kGridW + x;
                        // Mapeia o quadro da webcam no hemisferio frontal da camera (espelhado horizontalmente)
                        Color32 c32 = m_WebcamPixels[sy * w + sx];
                        Vector3 lin = new Vector3(
                            Mathf.Pow(c32.r * inv255, m_HdrGamma),
                            Mathf.Pow(c32.g * inv255, m_HdrGamma),
                            Mathf.Pow(c32.b * inv255, m_HdrGamma)) * 2.6f;
                        m_LinearImage[idx] = new Color(lin.x, lin.y, lin.z, 1f);

                        // Direcao 3D correspondente a cada pixel da webcam no espaco do mundo
                        Vector3 camLocalDir = new Vector3((u - 0.5f) * 1.6f, (v - 0.5f) * 1.1f, -0.85f).normalized;
                        m_PanoDirs[idx] = camTr.TransformDirection(camLocalDir);
                        m_SolidAngles[idx] = (4f * Mathf.PI) / kPixelCount;
                    }
                }
                return;
            }

            // Restaura direcoes equiretangulares completas (360 graus) para Sala Sintetica ou Textura
            float dTheta = Mathf.PI / kGridH;
            float dPhi = (2f * Mathf.PI) / kGridW;
            float rad = syntheticSunAngleDeg * Mathf.Deg2Rad;
            // Fonte principal quente (luminaria/sol) + janela azul secundaria fixa para demonstrar multiplas fontes
            groundTruthLightDir = new Vector3(Mathf.Cos(rad) * 0.82f, 0.57f, Mathf.Sin(rad) * 0.82f).normalized;
            Vector3 windowDir = new Vector3(-0.75f, 0.25f, -0.60f).normalized;

            for (int y = 0; y < kGridH; ++y)
            {
                float v = (y + 0.5f) / kGridH;
                float theta = (1f - v) * Mathf.PI;
                float sinT = Mathf.Sin(theta);
                float cosT = Mathf.Cos(theta);
                float dOmega = Mathf.Max(sinT * dTheta * dPhi, 1e-6f);
                for (int x = 0; x < kGridW; ++x)
                {
                    float u = (x + 0.5f) / kGridW;
                    float phi = (u - 0.5f) * 2f * Mathf.PI;
                    int idx = y * kGridW + x;
                    Vector3 dir = new Vector3(sinT * Mathf.Cos(phi), cosT, sinT * Mathf.Sin(phi));
                    m_PanoDirs[idx] = dir;
                    m_SolidAngles[idx] = dOmega;

                    if (m_Source == InputSource.CustomTexture && m_CustomTexture != null)
                    {
                        Color c = m_CustomTexture.GetPixelBilinear(u, v);
                        m_LinearImage[idx] = new Color(
                            Mathf.Pow(c.r, m_HdrGamma) * 2f,
                            Mathf.Pow(c.g, m_HdrGamma) * 2f,
                            Mathf.Pow(c.b, m_HdrGamma) * 2f, 1f);
                    }
                    else
                    {
                        // Sala sintetica controlada: paredes neutras + janela lateral azul + luminaria quente intensa
                        float wall = 0.05f + 0.03f * Mathf.Max(0f, dir.y);
                        Vector3 rgb = new Vector3(wall, wall * 1.02f, wall * 1.08f);

                        float winDot = Mathf.Max(0f, Vector3.Dot(dir, windowDir));
                        float winGlow = Mathf.Pow(winDot, 14f) * 2.2f;
                        rgb += new Vector3(0.20f, 0.55f, 1.0f) * winGlow;

                        float sunDot = Mathf.Max(0f, Vector3.Dot(dir, groundTruthLightDir));
                        float sunGlow = Mathf.Pow(sunDot, 28f) * 8.5f;
                        rgb += new Vector3(1.0f, 0.62f, 0.22f) * sunGlow;

                        // Pista indireta no chao (reflexo difuso abaixo da luminaria)
                        if (dir.y < -0.1f)
                        {
                            Vector3 horiz = new Vector3(dir.x, 0f, dir.z).normalized;
                            Vector3 sunHoriz = new Vector3(groundTruthLightDir.x, 0f, groundTruthLightDir.z).normalized;
                            float floorSpot = Mathf.Pow(Mathf.Max(0f, Vector3.Dot(horiz, sunHoriz)), 4f) * (-dir.y) * 0.45f;
                            rgb += new Vector3(0.85f, 0.50f, 0.20f) * floorSpot;
                        }

                        m_LinearImage[idx] = new Color(rgb.x, rgb.y, rgb.z, 1f);
                    }
                }
            }
        }

        // IC: projeta imagem nos 9 coeficientes de irradiancia E(n)/pi (Ramamoorthi & Hanrahan, 2001)
        void ProjectFieldToSH(bool applyMask, Vector4[] totalOut, Vector4[] ambientOut, Vector4[] keyOut, Vector3 keyDir)
        {
            Array.Clear(totalOut, 0, 9);
            if (ambientOut != null) Array.Clear(ambientOut, 0, 9);
            if (keyOut != null) Array.Clear(keyOut, 0, 9);

            const float kInvPi = 1f / Mathf.PI;
            const float c0 = 0.25f * kInvPi;           // 1 / (4 pi)
            const float c1 = 0.5f * kInvPi;            // 1 / (2 pi)
            const float c2a = (15f / 16f) * kInvPi;    // xy, yz, xz
            const float c2b = (5f / 64f) * kInvPi;     // 3z^2 - 1
            const float c2c = (15f / 64f) * kInvPi;    // x^2 - y^2

            Span<float> w = stackalloc float[9];
            for (int i = 0; i < kPixelCount; ++i)
            {
                if (applyMask && m_OccludedMask[i])
                    continue;

                Color col = m_LinearImage[i];
                float dOmega = m_SolidAngles[i];
                Vector3 d = m_PanoDirs[i];
                Vector4 rgb = new Vector4(col.r * dOmega, col.g * dOmega, col.b * dOmega, 0f);

                w[0] = c0;
                w[1] = c1 * d.y;
                w[2] = c1 * d.z;
                w[3] = c1 * d.x;
                w[4] = c2a * (d.x * d.y);
                w[5] = c2a * (d.y * d.z);
                w[6] = c2b * (3f * d.z * d.z - 1f);
                w[7] = c2a * (d.x * d.z);
                w[8] = c2c * (d.x * d.x - d.y * d.y);

                bool isKeyCone = ambientOut != null && Vector3.Dot(d, keyDir) > 0.65f;
                for (int j = 0; j < 9; ++j)
                {
                    Vector4 term = rgb * w[j];
                    totalOut[j] += term;
                    if (ambientOut != null)
                    {
                        if (isKeyCone) keyOut[j] += term;
                        else ambientOut[j] += term;
                    }
                }
            }
        }

        static Vector3 EvalSH(Vector4[] sh, Vector3 n, int order)
        {
            Vector3 irr = new Vector3(sh[0].x, sh[0].y, sh[0].z);
            if (order >= 1)
            {
                irr += new Vector3(sh[1].x, sh[1].y, sh[1].z) * n.y
                     + new Vector3(sh[2].x, sh[2].y, sh[2].z) * n.z
                     + new Vector3(sh[3].x, sh[3].y, sh[3].z) * n.x;
            }
            if (order >= 2)
            {
                irr += new Vector3(sh[4].x, sh[4].y, sh[4].z) * (n.x * n.y)
                     + new Vector3(sh[5].x, sh[5].y, sh[5].z) * (n.y * n.z)
                     + new Vector3(sh[6].x, sh[6].y, sh[6].z) * (3f * n.z * n.z - 1f)
                     + new Vector3(sh[7].x, sh[7].y, sh[7].z) * (n.x * n.z)
                     + new Vector3(sh[8].x, sh[8].y, sh[8].z) * (n.x * n.x - n.y * n.y);
            }
            return Vector3.Max(irr, Vector3.zero);
        }

        static float Luminance(Vector3 rgb) => 0.2126f * rgb.x + 0.7152f * rgb.y + 0.0722f * rgb.z;

        Vector3 FindDominantDirection(Vector4[] sh, int order, out float peakLum, out float meanLum)
        {
            meanLum = Mathf.Max(Luminance(new Vector3(sh[0].x, sh[0].y, sh[0].z)), 1e-5f);
            if (order == 0)
            {
                peakLum = meanLum;
                return Vector3.up;
            }

            // Gradiente linear analitico (1a ordem) + busca na esfera de Fibonacci (captura foco de 2a ordem)
            Vector3 linGrad = new Vector3(
                Luminance(new Vector3(sh[3].x, sh[3].y, sh[3].z)),
                Luminance(new Vector3(sh[1].x, sh[1].y, sh[1].z)),
                Luminance(new Vector3(sh[2].x, sh[2].y, sh[2].z)));

            Vector3 bestDir = linGrad.sqrMagnitude > 1e-8f ? linGrad.normalized : Vector3.up;
            peakLum = Luminance(EvalSH(sh, bestDir, order));

            for (int i = 0; i < m_FibonacciSphere.Length; ++i)
            {
                Vector3 candidate = m_FibonacciSphere[i];
                float lum = Luminance(EvalSH(sh, candidate, order));
                if (lum > peakLum)
                {
                    peakLum = lum;
                    bestDir = candidate;
                }
            }
            return bestDir;
        }

        // IC: Atribuicao de cada pixel para a decisao da fonte dominante (Input x Kernel direcional de HE)
        void ComputeAttributionMap(Vector3 targetDir, int order)
        {
            for (int i = 0; i < kPixelCount; ++i)
            {
                Color c = m_LinearImage[i];
                float lum = 0.2126f * c.r + 0.7152f * c.g + 0.0722f * c.b;
                float cosA = Vector3.Dot(m_PanoDirs[i], targetDir);

                float dirKernel;
                if (order == 0)
                    dirKernel = 0.25f;
                else if (order == 1)
                    dirKernel = Mathf.Max(0f, cosA);
                else
                    dirKernel = Mathf.Max(0f, 0.5f * cosA + (5f / 32f) * (3f * cosA * cosA - 1f));

                m_Attribution[i] = lum * dirKernel * m_SolidAngles[i];
                m_SortIndices[i] = i;
            }
        }

        void BuildOcclusionMask()
        {
            Array.Clear(m_OccludedMask, 0, kPixelCount);
            Array.Sort(m_SortIndices, (a, b) => m_Attribution[b].CompareTo(m_Attribution[a]));
            int countToMask = Mathf.Clamp(Mathf.RoundToInt(kPixelCount * m_MaskFraction), 1, kPixelCount - 1);
            for (int k = 0; k < countToMask; ++k)
                m_OccludedMask[m_SortIndices[k]] = true;
        }

        static Color32 TurboColormap(float t)
        {
            t = Mathf.Clamp01(t);
            // Paleta fria -> quente de alto contraste (azul escuro -> ciano -> verde -> amarelo -> vermelho)
            float r = Mathf.Clamp01(1.5f - Mathf.Abs(4f * t - 3f));
            float g = Mathf.Clamp01(1.5f - Mathf.Abs(4f * t - 2f));
            float b = Mathf.Clamp01(1.5f - Mathf.Abs(4f * t - 1f));
            if (t < 0.15f) b = Mathf.Lerp(0.35f, b, t / 0.15f);
            return new Color32((byte)(r * 255f), (byte)(g * 255f), (byte)(b * 255f), 255);
        }

        void UpdateVisualTextures(Vector4[] sh, int order)
        {
            float maxAttr = 1e-6f;
            for (int i = 0; i < kPixelCount; ++i)
                if (m_Attribution[i] > maxAttr) maxAttr = m_Attribution[i];

            for (int i = 0; i < kPixelCount; ++i)
            {
                if (m_MaskTopAttribution && m_OccludedMask[i])
                {
                    m_PixelsInput[i] = new Color32(18, 18, 22, 255);
                    m_PixelsHeatmap[i] = new Color32(35, 10, 35, 255);
                    continue;
                }

                Color c = m_LinearImage[i];
                // Tone-mapping simples para exibir HDR no painel
                float r = Mathf.Pow(Mathf.Clamp01(c.r / (1f + c.r)), 1f / 2.2f);
                float g = Mathf.Pow(Mathf.Clamp01(c.g / (1f + c.g)), 1f / 2.2f);
                float b = Mathf.Pow(Mathf.Clamp01(c.b / (1f + c.b)), 1f / 2.2f);
                m_PixelsInput[i] = new Color32((byte)(r * 255f), (byte)(g * 255f), (byte)(b * 255f), 255);

                float normAttr = Mathf.Pow(Mathf.Clamp01(m_Attribution[i] / maxAttr), 0.55f);
                m_PixelsHeatmap[i] = TurboColormap(normAttr);
            }

            // Desenha mira (+) sobre a direcao encontrada na imagem equiretangular
            if (m_Source != InputSource.Webcam)
            {
                DrawCrosshairOnGrid(m_PixelsInput, estimatedLightDir, new Color32(255, 255, 255, 255));
                DrawCrosshairOnGrid(m_PixelsHeatmap, estimatedLightDir, new Color32(255, 255, 255, 255));
            }

            m_TexInput.SetPixels32(m_PixelsInput);
            m_TexInput.Apply(false);
            m_TexHeatmap.SetPixels32(m_PixelsHeatmap);
            m_TexHeatmap.Apply(false);

            // Esfera-sonda 2D mostrando a irradiancia reconstruida pelos 9 coeficientes
            Camera cam = Camera.main;
            Transform camTr = cam ? cam.transform : transform;
            for (int py = 0; py < 48; ++py)
            {
                float ny = (py + 0.5f) / 24f - 1f;
                for (int px = 0; px < 48; ++px)
                {
                    float nx = (px + 0.5f) / 24f - 1f;
                    float r2 = nx * nx + ny * ny;
                    int pIdx = py * 48 + px;
                    if (r2 > 1f)
                    {
                        m_PixelsProbe[pIdx] = new Color32(0, 0, 0, 0);
                        continue;
                    }
                    float nz = -Mathf.Sqrt(1f - r2);
                    Vector3 worldN = camTr.TransformDirection(new Vector3(nx, ny, nz)).normalized;
                    Vector3 irr = EvalSH(sh, worldN, order);
                    float sr = Mathf.Pow(Mathf.Clamp01(irr.x / (1f + irr.x)), 1f / 2.2f);
                    float sg = Mathf.Pow(Mathf.Clamp01(irr.y / (1f + irr.y)), 1f / 2.2f);
                    float sb = Mathf.Pow(Mathf.Clamp01(irr.z / (1f + irr.z)), 1f / 2.2f);
                    m_PixelsProbe[pIdx] = new Color32((byte)(sr * 255f), (byte)(sg * 255f), (byte)(sb * 255f), 255);
                }
            }
            m_TexProbe.SetPixels32(m_PixelsProbe);
            m_TexProbe.Apply(false);
        }

        static void DrawCrosshairOnGrid(Color32[] buf, Vector3 dir, Color32 col)
        {
            float theta = Mathf.Acos(Mathf.Clamp(dir.y, -1f, 1f));
            float phi = Mathf.Atan2(dir.z, dir.x);
            int cx = Mathf.Clamp(Mathf.RoundToInt(((phi / (2f * Mathf.PI)) + 0.5f) * kGridW), 0, kGridW - 1);
            int cy = Mathf.Clamp(Mathf.RoundToInt((1f - theta / Mathf.PI) * kGridH), 0, kGridH - 1);
            for (int d = -2; d <= 2; ++d)
            {
                buf[cy * kGridW + Mathf.Clamp(cx + d, 0, kGridW - 1)] = col;
                buf[Mathf.Clamp(cy + d, 0, kGridH - 1) * kGridW + cx] = col;
            }
        }

        void EnsureGuiStyles()
        {
            if (m_PanelStyle != null && m_PanelBg != null && m_WhiteTex != null) return;
            m_PanelBg = new Texture2D(1, 1) { hideFlags = HideFlags.HideAndDontSave };
            m_PanelBg.SetPixel(0, 0, new Color(0.06f, 0.07f, 0.10f, 0.88f));
            m_PanelBg.Apply();

            m_WhiteTex = new Texture2D(1, 1) { hideFlags = HideFlags.HideAndDontSave };
            m_WhiteTex.SetPixel(0, 0, Color.white);
            m_WhiteTex.Apply();

            m_PanelStyle = new GUIStyle(GUI.skin.box)
            {
                normal = { background = m_PanelBg },
                padding = new RectOffset(12, 12, 10, 10)
            };
            m_HeaderStyle = new GUIStyle(GUI.skin.label)
            {
                fontSize = 14,
                fontStyle = FontStyle.Bold,
                normal = { textColor = new Color(0.45f, 0.88f, 1f) }
            };
            m_LabelStyle = new GUIStyle(GUI.skin.label)
            {
                fontSize = 11,
                alignment = TextAnchor.MiddleCenter,
                normal = { textColor = new Color(0.88f, 0.90f, 0.95f) }
            };
            m_MetricStyle = new GUIStyle(GUI.skin.label)
            {
                fontSize = 12,
                normal = { textColor = new Color(0.95f, 0.96f, 0.98f) }
            };
        }

        void DrawLine2D(Vector2 a, Vector2 b, Color col, float width)
        {
            Vector2 delta = b - a;
            float len = delta.magnitude;
            if (len < 1f) return;
            float angle = Mathf.Atan2(delta.y, delta.x) * Mathf.Rad2Deg;
            Matrix4x4 prev = GUI.matrix;
            Color prevCol = GUI.color;
            GUI.color = col;
            GUIUtility.RotateAroundPivot(angle, a);
            GUI.DrawTexture(new Rect(a.x, a.y - width * 0.5f, len, width), m_WhiteTex);
            GUI.matrix = prev;
            GUI.color = prevCol;
        }

        void Draw3DLightDirectionIndicator()
        {
            Camera cam = Camera.main;
            if (!cam || !m_Renderer) return;

            Vector3 objCenter = transform.TransformPoint(m_Renderer.localBounds.center);
            float radius = Mathf.Max(m_Renderer.localBounds.extents.magnitude, 0.5f);
            Vector3 tipWorld = objCenter + estimatedLightDir * (radius * 1.15f);

            Vector3 s0 = cam.WorldToScreenPoint(objCenter);
            Vector3 s1 = cam.WorldToScreenPoint(tipWorld);
            if (s0.z <= 0f || s1.z <= 0f) return;

            Vector2 p0 = new Vector2(s0.x, Screen.height - s0.y);
            Vector2 p1 = new Vector2(s1.x, Screen.height - s1.y);
            DrawLine2D(p0, p1, new Color(1f, 0.85f, 0.25f, 0.95f), 3f);
            GUI.color = new Color(1f, 0.85f, 0.25f, 1f);
            GUI.DrawTexture(new Rect(p1.x - 5f, p1.y - 5f, 10f, 10f), m_WhiteTex);
            GUI.color = Color.white;
            GUI.Label(new Rect(p1.x + 8f, p1.y - 10f, 180f, 22f), "Fonte Estimada (HE)", m_HeaderStyle);
        }

        void OnGUI()
        {
            if (!m_Active || m_TexInput == null) return;
            EnsureGuiStyles();
            Draw3DLightDirectionIndicator();

            float panelW = 470f;
            float panelH = 235f;
            Rect area = new Rect(Screen.width - panelW - 16f, 16f, panelW, panelH);
            GUILayout.BeginArea(area, m_PanelStyle);

            string srcName = m_Source == InputSource.Webcam ? "Webcam ao Vivo" :
                             m_Source == InputSource.CustomTexture ? "Textura" : "Sala Sintetica (c/ Ground Truth)";
            GUILayout.Label($"Explicabilidade da Fonte de Luz (XAI) — {srcName}", m_HeaderStyle);
            GUILayout.Space(4);

            Rect row = GUILayoutUtility.GetRect(446f, 92f);
            GUI.DrawTexture(new Rect(row.x, row.y, 168f, 84f), m_TexInput, ScaleMode.StretchToFill, false);
            GUI.DrawTexture(new Rect(row.x + 178f, row.y, 168f, 84f), m_TexHeatmap, ScaleMode.StretchToFill, false);
            GUI.DrawTexture(new Rect(row.x + 358f, row.y + 2f, 80f, 80f), m_TexProbe, ScaleMode.ScaleToFit, true);

            Rect cap = GUILayoutUtility.GetRect(446f, 18f);
            GUI.Label(new Rect(cap.x, cap.y, 168f, 18f), "1. Imagem Observada (+ pico)", m_LabelStyle);
            GUI.Label(new Rect(cap.x + 178f, cap.y, 168f, 18f), "2. Atribuicao XAI (frio->quente)", m_LabelStyle);
            GUI.Label(new Rect(cap.x + 352f, cap.y, 92f, 18f), "3. Sonda HE", m_LabelStyle);

            float azim = Mathf.Repeat(Mathf.Atan2(estimatedLightDir.z, estimatedLightDir.x) * Mathf.Rad2Deg, 360f);
            float elev = Mathf.Asin(Mathf.Clamp(estimatedLightDir.y, -1f, 1f)) * Mathf.Rad2Deg;
            string gtText = m_Source == InputSource.SyntheticRoom ? $"   |   Erro vs. Real: {angularErrorDeg:F1}°" : "";
            GUILayout.Label($"Direcao encontrada: Az {azim:F0}°, El {elev:F0}°   |   Confianca: {confidencePercent:F0}%{gtText}", m_MetricStyle);

            string maskText = m_MaskTopAttribution
                ? $"ATIVA (top {m_MaskFraction * 100f:F0}% apagado -> queda {occlusionEnergyDropPercent:F0}%, desvio {occlusionShiftDeg:F1}°)"
                : "OFF (aperte [M] para apagar pixels quentes e testar causalidade)";
            GUILayout.Label($"Oclusao contrafactual [M]: {maskText}", m_MetricStyle);
            GUILayout.Label("Atalhos XAI: [X] Liga/Desliga   [W] Webcam vs. Sala   [M] Mascara Top 10%   [O] Ordem HE", m_MetricStyle);

            GUILayout.EndArea();
        }
    }
}
