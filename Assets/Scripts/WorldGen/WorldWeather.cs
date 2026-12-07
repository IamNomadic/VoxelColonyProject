using System;
using UnityEngine;

[Serializable]
internal sealed class WorldWeather
{
    [SerializeField] private bool enabled = true;
    [SerializeField, Range(0f, 24f)] private float firstRainHour = 10f;
    [SerializeField, Range(1f, 12f)] private float rainHours = 4f;
    [SerializeField, Range(0f, 12f)] private float dailyHourShift = 7f;
    [SerializeField, Min(0f)] private float dropsPerSecond = 700f;
    [SerializeField, Range(0.1f, 6f)] private float fadeHours = 1.25f;
    [SerializeField] private Vector2 stormIntensityRange = new Vector2(0.35f, 1f);
    [SerializeField, Range(0f, 0.5f)] private float skylightReduction = 0.2f;

    private ParticleSystem rain;
    private Material rainMaterial;
    private bool unavailable;
    private Vector3 previousPosition;

    internal float GetRainIntensity(float totalHours)
    {
        if (!enabled) return 0f;
        float duration = Mathf.Clamp(rainHours, 1f, 12f);
        float day = Mathf.Floor(totalHours / 24f);
        float start = Mathf.Repeat(firstRainHour + day * dailyHourShift, 24f - duration);
        float elapsed = Mathf.Repeat(totalHours, 24f) - start;
        float fade = Mathf.Clamp(fadeHours, 0.1f, duration * 0.5f);
        return GetStormIntensity(day) * Mathf.SmoothStep(0f, 1f, Mathf.Clamp01(elapsed / fade)) *
               Mathf.SmoothStep(0f, 1f, Mathf.Clamp01((duration - elapsed) / fade));
    }

    private float GetStormIntensity(float day)
    {
        // Stable per-day variation survives reloads without touching gameplay's random state.
        uint hash;
        unchecked
        {
            hash = (uint)(int)day + 0x9e3779b9u;
            hash ^= hash >> 16;
            hash *= 0x7feb352du;
            hash ^= hash >> 15;
            hash *= 0x846ca68bu;
            hash ^= hash >> 16;
        }
        float min = Mathf.Clamp01(Mathf.Min(stormIntensityRange.x, stormIntensityRange.y));
        float max = Mathf.Clamp01(Mathf.Max(stormIntensityRange.x, stormIntensityRange.y));
        return Mathf.Lerp(min, max, (hash & 0xffffffu) / 16777215f);
    }

    internal float GetSkyBrightnessMultiplier(float intensity) =>
        1f - Mathf.Clamp01(intensity) * Mathf.Clamp(skylightReduction, 0f, 0.5f);

    internal void UpdateRain(Camera camera, float intensity, float speed)
    {
        if (camera == null)
        {
            if (rain != null) rain.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
            return;
        }

        if (intensity <= 0f)
        {
            if (rain != null)
            {
                var main = rain.main;
                main.simulationSpeed = Mathf.Max(0f, speed);
                rain.Stop(true, ParticleSystemStopBehavior.StopEmitting);
            }
            return;
        }

        if (unavailable) return;
        if (rain == null)
        {
            var shader = Resources.Load<Shader>("Rain");
            if (shader == null || !shader.isSupported)
            {
                Debug.LogWarning("Visual rain is unavailable on the current graphics device.");
                unavailable = true;
                return;
            }

            rainMaterial = new Material(shader) { hideFlags = HideFlags.HideAndDontSave };
            var root = new GameObject("Visual rain") { hideFlags = HideFlags.HideAndDontSave };
            root.SetActive(false);
            rain = root.AddComponent<ParticleSystem>();
            var main = rain.main;
            main.playOnAwake = false;
            main.simulationSpace = ParticleSystemSimulationSpace.World;
            main.startLifetime = 1.6f;
            main.startSpeed = 0f;
            main.startSize = 0.035f;
            main.startColor = new Color(0.7f, 0.8f, 0.9f, 0.5f);
            main.maxParticles = 2500;
            var shape = rain.shape;
            shape.shapeType = ParticleSystemShapeType.Box;
            shape.scale = new Vector3(32f, 0.1f, 32f);
            var velocity = rain.velocityOverLifetime;
            velocity.enabled = true;
            velocity.space = ParticleSystemSimulationSpace.World;
            velocity.x = 1.5f;
            velocity.y = -22f;
            velocity.z = 0.5f;
            var collision = rain.collision;
            collision.enabled = true;
            collision.type = ParticleSystemCollisionType.World;
            collision.mode = ParticleSystemCollisionMode.Collision3D;
            collision.quality = ParticleSystemCollisionQuality.Low;
            collision.lifetimeLoss = 1f;
            collision.colliderForce = 0f;
            collision.sendCollisionMessages = false;
            var renderer = root.GetComponent<ParticleSystemRenderer>();
            renderer.sharedMaterial = rainMaterial;
            renderer.renderMode = ParticleSystemRenderMode.Stretch;
            renderer.velocityScale = 0.025f;
            renderer.lengthScale = 4f;
            renderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            renderer.receiveShadows = false;
            root.SetActive(true);
            previousPosition = camera.transform.position;
        }

        Vector3 position = camera.transform.position;
        if ((position - previousPosition).sqrMagnitude > 256f) rain.Clear();
        previousPosition = position;
        rain.transform.position = position + Vector3.up * 16f;
        var settings = rain.main;
        settings.simulationSpeed = Mathf.Max(0f, speed);
        var emission = rain.emission;
        emission.rateOverTime = Mathf.Max(0f, dropsPerSecond) * intensity;
        if (!rain.isPlaying) rain.Play();
    }

    internal void Dispose()
    {
        if (rain != null) DestroyOwned(rain.gameObject);
        if (rainMaterial != null) DestroyOwned(rainMaterial);
        rain = null;
        rainMaterial = null;
        unavailable = false;
    }

    private static void DestroyOwned(UnityEngine.Object value)
    {
        if (Application.isPlaying) UnityEngine.Object.Destroy(value);
        else UnityEngine.Object.DestroyImmediate(value);
    }
}