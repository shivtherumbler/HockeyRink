// LightingRandomizer.cs
using UnityEngine;
using System.IO;
using System.Collections.Generic;

#if USING_URP
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
#elif USING_HDRP
using UnityEngine.Rendering;
using UnityEngine.Rendering.HighDefinition;
#endif

[DisallowMultipleComponent]
public class LightingRandomizer : MonoBehaviour
{
    [Header("Scene Refs")]
    public Camera renderCamera;
    public List<Light> arenaLights = new List<Light>();    // drag your rink lights here
    public Material iceMaterial;                            // your ice mat (Lit)
    public Texture2D[] iceNormalMaps;                       // optional: variations
    public Renderer[] glassPanels;                          // optional: glass/dasher renderers
    public Renderer[] boardsAndAds;                         // optional: boards/ad skins

    [Header("Camera Intrinsics")]
    public Vector2 fovRange = new Vector2(32f, 55f);
    public Vector2 lensShiftXRange = new Vector2(-0.01f, 0.01f);
    public Vector2 lensShiftYRange = new Vector2(-0.01f, 0.01f);

    [Header("Lighting Ranges")]
    public Vector2 intensityScaleRange = new Vector2(0.6f, 1.4f);
    public Vector2 kelvinRange = new Vector2(4200f, 7000f);
    public float perFrameFlickerPct = 0.06f;
    public Vector2 flickerHzRange = new Vector2(0.3f, 2.0f);

    [Header("Ice Material")]
    public Vector2 iceSmoothnessRange = new Vector2(0.55f, 0.95f);
    public Vector2 iceMetallicRange   = new Vector2(0.00f, 0.12f);

    [Header("Tiny Handheld Jitter (per-frame)")]
    public Vector3 jitterEulerPerFrame = new Vector3(0.02f, 0.03f, 0.02f);

#if USING_URP
    [Header("URP Volume (optional)")]
    public Volume urpVolume;
    ChromaticAberration urpChrom; FilmGrain urpGrain; Vignette urpVignette; ColorAdjustments urpColor;
#elif USING_HDRP
    [Header("HDRP Volume (optional)")]
    public Volume hdrpVolume;
    UnityEngine.Rendering.HighDefinition.ChromaticAberration hdrpChrom;
    UnityEngine.Rendering.HighDefinition.FilmGrain hdrpGrain;
    UnityEngine.Rendering.HighDefinition.Vignette hdrpVignette;
    UnityEngine.Rendering.HighDefinition.ColorAdjustments hdrpColor;
#endif

    // internals
    System.Random seqRng;
    float flickerPhase, flickerHz;
    float baseFov; Vector2 baseLensShift;

    // shader IDs
    static readonly int _Smoothness = Shader.PropertyToID("_Smoothness");
    static readonly int _Metallic   = Shader.PropertyToID("_Metallic");
    static readonly int _BumpMap    = Shader.PropertyToID("_BumpMap");
    static readonly int _BaseColor  = Shader.PropertyToID("_BaseColor");
    static readonly int _Color      = Shader.PropertyToID("_Color");

    void Awake() {
#if USING_URP
        if (urpVolume) { var p = urpVolume.profile;
            p.TryGet(out urpChrom); p.TryGet(out urpGrain); p.TryGet(out urpVignette); p.TryGet(out urpColor); }
#elif USING_HDRP
        if (hdrpVolume) { var p = hdrpVolume.profile;
            p.TryGet(out hdrpChrom); p.TryGet(out hdrpGrain); p.TryGet(out hdrpVignette); p.TryGet(out hdrpColor); }
#endif
    }

    public void StartSequence(int seed)
    {
        seqRng = new System.Random(seed);
        flickerPhase = (float)seqRng.NextDouble() * 1000f;
        flickerHz = Mathf.Lerp(flickerHzRange.x, flickerHzRange.y, (float)seqRng.NextDouble());

        // Camera intrinsics
        if (renderCamera)
        {
            baseFov = Lerp(fovRange);
            renderCamera.fieldOfView = baseFov;
            baseLensShift = new Vector2(Lerp(lensShiftXRange), Lerp(lensShiftYRange));
            renderCamera.lensShift = baseLensShift;
        }

        // Ice material randomization
        if (iceMaterial)
        {
            iceMaterial.SetFloat(_Smoothness, Lerp(iceSmoothnessRange));
            iceMaterial.SetFloat(_Metallic,   Lerp(iceMetallicRange));
            if (iceNormalMaps != null && iceNormalMaps.Length > 0)
            {
                iceMaterial.SetTexture(_BumpMap, iceNormalMaps[seqRng.Next(iceNormalMaps.Length)]);
            }
        }

        // Lights
        foreach (var L in arenaLights)
        {
            if (!L) continue;
            float scale = Lerp(intensityScaleRange);
            L.intensity = Mathf.Clamp(L.intensity * scale, 0.2f, 5f);
#if USING_HDRP
            var hd = L.GetComponent<UnityEngine.Rendering.HighDefinition.HDAdditionalLightData>();
            if (hd) { hd.EnableColorTemperature(true); hd.colorTemperature = Lerp(kelvinRange); }
            else    { L.color = KelvinToRGB(Lerp(kelvinRange)); }
#else
            L.color = KelvinToRGB(Lerp(kelvinRange));
#endif
        }

        // Subtle color tints on glass/boards
        TintRenderers(glassPanels, -0.05f, 0.08f);
        TintRenderers(boardsAndAds, -0.03f, 0.05f);

        // PostFX base
#if USING_URP
        if (urpChrom)    urpChrom.intensity.value = Rand(0f, 0.25f);
        if (urpGrain)    urpGrain.intensity.value = Rand(0.02f, 0.12f);
        if (urpVignette) urpVignette.intensity.value = Rand(0.05f, 0.15f);
        if (urpColor) {
            urpColor.postExposure.value = Rand(-0.2f, 0.2f);
            urpColor.saturation.value   = Rand(-10f, 10f);
            urpColor.contrast.value     = Rand(-10f, 12f);
            urpColor.hueShift.value     = Rand(-5f, 5f);
        }
#elif USING_HDRP
        if (hdrpChrom)    hdrpChrom.intensity.value = Rand(0f, 0.25f);
        if (hdrpGrain)    hdrpGrain.intensity.value = Rand(0.02f, 0.12f);
        if (hdrpVignette) hdrpVignette.intensity.value = Rand(0.05f, 0.15f);
        if (hdrpColor) {
            hdrpColor.postExposure.value = Rand(-0.2f, 0.2f);
            hdrpColor.saturation.value   = Rand(-10f, 10f);
            hdrpColor.contrast.value     = Rand(-10f, 12f);
            hdrpColor.hueShift.value     = Rand(-5f, 5f);
        }
#endif
    }

    public void DriftPerFrame()
    {
        // tiny handheld jitter
        if (renderCamera)
        {
            var e = new Vector3(RandSigned(jitterEulerPerFrame.x),
                                RandSigned(jitterEulerPerFrame.y),
                                RandSigned(jitterEulerPerFrame.z));
            renderCamera.transform.localRotation *= Quaternion.Euler(e);
        }

        // sinusoidal light flicker
        float t = Time.time + flickerPhase;
        float scale = 1f + perFrameFlickerPct * Mathf.Sin(2f * Mathf.PI * flickerHz * t);
        foreach (var L in arenaLights)
        {
            if (!L) continue;
            L.intensity = Mathf.Clamp(L.intensity * scale, 0.2f, 5f);
        }

        // minuscule postFX wobble
#if USING_URP
        if (urpGrain)    urpGrain.intensity.value    = Mathf.Clamp01(urpGrain.intensity.value + RandSigned(0.003f));
        if (urpVignette) urpVignette.intensity.value = Mathf.Clamp01(urpVignette.intensity.value + RandSigned(0.003f));
#elif USING_HDRP
        if (hdrpGrain)    hdrpGrain.intensity.value    = Mathf.Clamp01(hdrpGrain.intensity.value + RandSigned(0.003f));
        if (hdrpVignette) hdrpVignette.intensity.value = Mathf.Clamp01(hdrpVignette.intensity.value + RandSigned(0.003f));
#endif
    }

    // helpers
    float Lerp(Vector2 r) => Mathf.Lerp(r.x, r.y, (float)seqRng.NextDouble());
    float Rand(float a, float b) => Mathf.Lerp(a, b, (float)seqRng.NextDouble());
    float RandSigned(float maxAbs) => (float)seqRng.NextDouble() * 2f * maxAbs - maxAbs;

    void TintRenderers(Renderer[] rends, float lo, float hi)
    {
        if (rends == null) return;
        foreach (var r in rends)
        {
            if (!r) continue;
            var mb = r.material;
            if (mb.HasProperty(_BaseColor)) {
                var c = mb.GetColor(_BaseColor);
                float d = Rand(lo, hi);
                mb.SetColor(_BaseColor, new Color(c.r + d, c.g + d, c.b + d, c.a));
            } else if (mb.HasProperty(_Color)) {
                var c = mb.GetColor(_Color);
                float d = Rand(lo, hi);
                mb.SetColor(_Color, new Color(c.r + d, c.g + d, c.b + d, c.a));
            }
        }
    }

    static Color KelvinToRGB(float k)
    {
        k = Mathf.Clamp(k, 1000f, 12000f) / 100f;
        float r, g, b;
        // Red
        r = (k <= 66f) ? 255f : 329.698727446f * Mathf.Pow(k - 60f, -0.1332047592f);
        // Green
        g = (k <= 66f) ? 99.4708025861f * Mathf.Log(k) - 161.1195681661f
                       : 288.1221695283f * Mathf.Pow(k - 60f, -0.0755148492f);
        // Blue
        if (k >= 66f) b = 255f;
        else if (k <= 19f) b = 0f;
        else b = 138.5177312231f * Mathf.Log(k - 10f) - 305.0447927307f;
        return new Color(Mathf.Clamp01(r/255f), Mathf.Clamp01(g/255f), Mathf.Clamp01(b/255f), 1f);
    }
}
