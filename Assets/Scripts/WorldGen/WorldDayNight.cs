using System;
using UnityEngine;
using UnityEngine.Rendering;

[Serializable]
internal sealed class WorldDayNight
{
    [SerializeField] private bool enabled = true;
    [SerializeField] private Light sun;
    [SerializeField, Range(0f, 24f)] private float startHour = 8f;
    [SerializeField, Min(1f)] private float secondsPerDay = 1200f;
    [SerializeField] private Color twilightFog = new Color(0.65f, 0.39f, 0.32f);
    [SerializeField] private Color nightFog = new Color(0.065f, 0.09f, 0.16f);
    [SerializeField] private Color dayAmbient = new Color(0.46f, 0.49f, 0.54f);
    [SerializeField] private Color nightAmbient = new Color(0.09f, 0.12f, 0.21f);
    [SerializeField] private Color daySky = new Color(0.18f, 0.42f, 0.78f);
    [SerializeField] private Color nightSky = new Color(0.008f, 0.016f, 0.045f);
    [SerializeField, Range(0.1f, 5f)] private float sunAngularRadius = 0.8f;
    [SerializeField, Range(0.1f, 5f)] private float moonAngularRadius = 1.2f;

    private bool applied;
    private Light activeSun;
    private Light originalSceneSun;
    private Quaternion originalRotation;
    private float originalIntensity;
    private Color originalSunColor, originalAmbient;
    private AmbientMode originalAmbientMode;
    private Material originalSkybox, skybox;
    private Color clearAmbient;
    private float clearSunIntensity;
    private static readonly int SunDirectionId = Shader.PropertyToID("_SunDirection");
    private static readonly int SunColorId = Shader.PropertyToID("_SunColor");
    private static readonly int HorizonColorId = Shader.PropertyToID("_HorizonColor");
    private static readonly int ZenithColorId = Shader.PropertyToID("_ZenithColor");
    private static readonly int DaylightId = Shader.PropertyToID("_Daylight");
    private static readonly int SunRadiusId = Shader.PropertyToID("_SunRadius");
    private static readonly int MoonRadiusId = Shader.PropertyToID("_MoonRadius");

    internal float GetTotalHours(float simulationSeconds) =>
        startHour + simulationSeconds / Mathf.Max(1f, secondsPerDay) * 24f;

    internal float SecondsPerDay => Mathf.Max(1f, secondsPerDay);

    internal float GetHour(float simulationSeconds) => Mathf.Repeat(GetTotalHours(simulationSeconds), 24f);

    internal Color ApplyWeather(Color fog, float rain, float simulationSeconds, float skyBrightness)
    {
        if (applied)
        {
            RenderSettings.ambientLight = clearAmbient * skyBrightness;
            if (activeSun != null) activeSun.intensity = clearSunIntensity * skyBrightness;
        }
        float daylight = skybox != null ? skybox.GetFloat(DaylightId) : 1f;
        Color overcast = Color.Lerp(new Color(0.04f, 0.05f, 0.075f), new Color(0.32f, 0.36f, 0.4f), daylight);
        if (skybox != null)
        {
            skybox.SetFloat("_RainIntensity", rain);
            skybox.SetFloat("_WeatherTime", simulationSeconds);
            skybox.SetVector("_CloudColor", CoreUtils.ConvertSRGBToActiveColorSpace(overcast));
        }

        return Color.Lerp(fog, overcast, rain * 0.65f);
    }

    internal float GetDaylight(float hour) =>
        !enabled ? 1f : SmoothRange(-0.15f, 0.35f, Mathf.Sin((hour - 6f) * 15f * Mathf.Deg2Rad));

    private Quaternion GetSunRotation(float hour) =>
        Quaternion.Euler((hour - 6f) * 15f, originalRotation.eulerAngles.y, 0f);

    internal Color Apply(float hour, Color dayFog)
    {
        if (!enabled)
        {
            Restore();
            return dayFog;
        }

        if (!applied)
        {
            originalSceneSun = RenderSettings.sun;
            originalAmbient = RenderSettings.ambientLight;
            originalAmbientMode = RenderSettings.ambientMode;
            originalSkybox = RenderSettings.skybox;
            activeSun = sun != null ? sun : originalSceneSun;
            if (activeSun != null)
            {
                originalRotation = activeSun.transform.rotation;
                originalIntensity = activeSun.intensity;
                originalSunColor = activeSun.color;
                RenderSettings.sun = activeSun;
            }

            var shader = Resources.Load<Shader>("DayNightSky");
            if (shader == null || !shader.isSupported)
                Debug.LogWarning("Day/night sky is unavailable on the current graphics device.");
            else
            {
                skybox = new Material(shader) { name = "Day/night sky", hideFlags = HideFlags.HideAndDontSave };
                RenderSettings.skybox = skybox;
            }

            applied = true;
        }

        float angle = (hour - 6f) * 15f;
        float elevation = Mathf.Sin(angle * Mathf.Deg2Rad);
        float daylight = SmoothRange(-0.15f, 0.35f, elevation);
        float twilight = SmoothRange(-0.24f, -0.02f, elevation) * (1f - daylight);
        RenderSettings.ambientMode = AmbientMode.Flat;
        RenderSettings.ambientLight = Color.Lerp(nightAmbient, dayAmbient, daylight);
        clearAmbient = RenderSettings.ambientLight;
        if (activeSun != null)
        {
            activeSun.transform.rotation = GetSunRotation(hour);
            activeSun.intensity = originalIntensity * SmoothRange(0f, 0.45f, elevation);
            clearSunIntensity = activeSun.intensity;
            activeSun.color = Color.Lerp(new Color(1f, 0.59f, 0.38f), originalSunColor, daylight);
        }

        Color fog = Color.Lerp(nightFog, dayFog, daylight);
        fog = Color.Lerp(fog, twilightFog, twilight);
        if (skybox != null)
        {
            skybox.SetVector(SunDirectionId, GetSunRotation(hour) * Vector3.back);
            skybox.SetVector(SunColorId, CoreUtils.ConvertSRGBToActiveColorSpace(
                Color.Lerp(new Color(1f, 0.59f, 0.38f), Color.white, daylight)));
            skybox.SetVector(HorizonColorId, CoreUtils.ConvertSRGBToActiveColorSpace(fog));
            skybox.SetVector(ZenithColorId, CoreUtils.ConvertSRGBToActiveColorSpace(
                Color.Lerp(nightSky, daySky, daylight)));
            skybox.SetFloat(DaylightId, daylight);
            skybox.SetFloat(SunRadiusId, Mathf.Clamp(sunAngularRadius, 0.1f, 5f) * Mathf.Deg2Rad);
            skybox.SetFloat(MoonRadiusId, Mathf.Clamp(moonAngularRadius, 0.1f, 5f) * Mathf.Deg2Rad);
        }

        return fog;
    }

    private static float SmoothRange(float min, float max, float value) =>
        Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(min, max, value));

    internal void Restore()
    {
        if (!applied) return;
        if (activeSun != null)
        {
            activeSun.transform.rotation = originalRotation;
            activeSun.intensity = originalIntensity;
            activeSun.color = originalSunColor;
        }

        RenderSettings.sun = originalSceneSun;
        RenderSettings.ambientMode = originalAmbientMode;
        RenderSettings.ambientLight = originalAmbient;
        if (skybox != null)
        {
            if (RenderSettings.skybox == skybox) RenderSettings.skybox = originalSkybox;
            if (Application.isPlaying) UnityEngine.Object.Destroy(skybox);
            else UnityEngine.Object.DestroyImmediate(skybox);
            skybox = null;
        }

        applied = false;
    }
}