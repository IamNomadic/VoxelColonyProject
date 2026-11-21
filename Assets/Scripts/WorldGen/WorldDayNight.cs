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

    private bool applied;
    private Light activeSun;
    private Light originalSceneSun;
    private Quaternion originalRotation;
    private float originalIntensity;
    private Color originalSunColor, originalAmbient;
    private AmbientMode originalAmbientMode;

    internal float GetHour(float simulationSeconds) =>
        Mathf.Repeat(startHour + simulationSeconds / Mathf.Max(1f, secondsPerDay) * 24f, 24f);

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
            activeSun = sun != null ? sun : originalSceneSun;
            if (activeSun != null)
            {
                originalRotation = activeSun.transform.rotation;
                originalIntensity = activeSun.intensity;
                originalSunColor = activeSun.color;
                RenderSettings.sun = activeSun;
            }
            applied = true;
        }

        float angle = (hour - 6f) * 15f;
        float elevation = Mathf.Sin(angle * Mathf.Deg2Rad);
        float daylight = SmoothRange(-0.15f, 0.35f, elevation);
        float twilight = SmoothRange(-0.24f, -0.02f, elevation) * (1f - daylight);
        RenderSettings.ambientMode = AmbientMode.Flat;
        RenderSettings.ambientLight = Color.Lerp(nightAmbient, dayAmbient, daylight);
        if (activeSun != null)
        {
            activeSun.transform.rotation = Quaternion.Euler(angle, originalRotation.eulerAngles.y, 0f);
            activeSun.intensity = originalIntensity * SmoothRange(0f, 0.45f, elevation);
            activeSun.color = Color.Lerp(new Color(1f, 0.59f, 0.38f), originalSunColor, daylight);
        }
        Color fog = Color.Lerp(nightFog, dayFog, daylight);
        return Color.Lerp(fog, twilightFog, twilight);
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
        applied = false;
    }
}
