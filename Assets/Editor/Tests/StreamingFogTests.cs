using NUnit.Framework;
using System.Reflection;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;

public class StreamingFogTests
{
    private struct Slot
    {
        public int x, y, z, occupied;
        public Vector4 transition;
    }

    [Test]
    public void TerrainProvidesDeferredForwardAndDepthNormalsPasses()
    {
        Shader shader = Resources.Load<Shader>("TileLighting");
        Assert.That(shader, Is.Not.Null);
        Assert.That(ShaderUtil.ShaderHasError(shader), Is.False);
        var material = new Material(shader);
        try
        {
            int forward = material.FindPass("Forward");
            int normals = material.FindPass("DepthNormals");
            Assert.That(forward, Is.GreaterThanOrEqualTo(0));
            Assert.That(normals, Is.GreaterThanOrEqualTo(0));
            Assert.That(shader.FindPassTagValue(forward, new ShaderTagId("LightMode")),
                Is.EqualTo(new ShaderTagId("UniversalForwardOnly")));
            Assert.That(shader.FindPassTagValue(normals, new ShaderTagId("LightMode")),
                Is.EqualTo(new ShaderTagId("DepthNormalsOnly")));
            Assert.That(material.FindPass("DepthOnly"), Is.GreaterThanOrEqualTo(0));
        }
        finally
        {
            Object.DestroyImmediate(material);
        }
    }

    [TestCase(-4f, true, true, 0f)]
    [TestCase(-4f, false, true, 0f)]
    [TestCase(4f, false, false, 0f)]
    [TestCase(-4f, true, false, 0.5f)]
    [TestCase(4f, true, false, 0.5f)]
    [TestCase(-4f, false, true, 0.5f)]
    [TestCase(4f, true, true, -0.5f)]
    [TestCase(4f, true, true, 0.03f)]
    [TestCase(4f, true, false, 0.22f)]
    public void FogCoversUnloadedBoundaryButNotInteriorForegroundOrUpperSky(
        float nearZ, bool background, bool covered, float rise)
    {
        Shader shader = Resources.Load<Shader>("StreamingFog");
        Assert.That(shader, Is.Not.Null);
        Assert.That(ShaderUtil.ShaderHasError(shader), Is.False);
        var material = new Material(shader);
        var buffer = new ComputeBuffer(2, 32);
        var depth = new Texture2D(1, 1, TextureFormat.RFloat, false, true);
        var target = new RenderTexture(32, 32, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear);
        var pixels = new Texture2D(32, 32, TextureFormat.RGBA32, false, true);
        var quad = new Mesh();
        var commands = new CommandBuffer();
        RenderTexture previous = RenderTexture.active;
        Matrix4x4 previousInverse = Shader.GetGlobalMatrix("unity_MatrixInvVP");
        Vector4 previousScreen = Shader.GetGlobalVector("_ScaledScreenParams");
        Texture previousDepth = Shader.GetGlobalTexture("_CameraDepthTexture");
        try
        {
            buffer.SetData(new[] { new Slot { occupied = 1 }, default });
            material.SetBuffer("_LoadedChunks", buffer);
            material.SetFloat("_ChunkMask", 1);
            material.SetFloat("_ChunkSize", 8);
            material.SetFloat("_Encroachment", 0);
            material.SetFloat("_OpaqueDepth", 0);
            material.SetVector("_ChunkBoundsMin", Vector3.zero);
            material.SetVector("_ChunkBoundsMax", Vector3.one);
            material.SetVector("_FogColor", new Vector4(1, 0, 0, 1));
            bool reversed = SystemInfo.usesReversedZBuffer;
            float distance = nearZ >= 0f ? 0.05f : 0.5f;
            float rawDepth = background ? (reversed ? 0f : 1f) : (reversed ? 1f - distance : distance);
            depth.SetPixel(0, 0, new Color(rawDepth, 0, 0));
            depth.Apply();
            var inverse = Matrix4x4.identity;
            inverse.m03 = inverse.m13 = 4f;
            bool openGL = SystemInfo.graphicsDeviceType == GraphicsDeviceType.OpenGLCore ||
                          SystemInfo.graphicsDeviceType == GraphicsDeviceType.OpenGLES3;
            inverse.m22 = reversed ? -16f : openGL ? 8f : 16f;
            inverse.m23 = reversed ? nearZ + 16f : openGL ? nearZ + 8f : nearZ;
            inverse.m12 = inverse.m22 * rise;
            inverse.m13 = 4f + (inverse.m23 - nearZ) * rise;
            quad.vertices = new[]
            {
                new Vector3(-1, -1), new Vector3(-1, 1),
                new Vector3(1, -1), new Vector3(1, 1)
            };
            quad.triangles = new[] { 0, 1, 2, 2, 1, 3 };
            target.Create();
            commands.SetRenderTarget(target);
            commands.ClearRenderTarget(false, true, Color.black);
            commands.SetGlobalMatrix("unity_MatrixInvVP", inverse);
            commands.SetGlobalVector("_ScaledScreenParams", new Vector4(32, 32, 1.03125f, 1.03125f));
            commands.SetGlobalTexture("_CameraDepthTexture", depth);
            commands.DrawMesh(quad, Matrix4x4.identity, material);
            Graphics.ExecuteCommandBuffer(commands);
            RenderTexture.active = target;
            pixels.ReadPixels(new Rect(0, 0, 32, 32), 0, 0);
            pixels.Apply();
            Assert.That(pixels.GetPixel(16, 16).r, covered ? Is.GreaterThan(0.9f) : Is.LessThan(0.1f));
        }
        finally
        {
            Shader.SetGlobalMatrix("unity_MatrixInvVP", previousInverse);
            Shader.SetGlobalVector("_ScaledScreenParams", previousScreen);
            Shader.SetGlobalTexture("_CameraDepthTexture", previousDepth);
            RenderTexture.active = previous;
            commands.Release();
            buffer.Release();
            target.Release();
            Object.DestroyImmediate(target);
            Object.DestroyImmediate(pixels);
            Object.DestroyImmediate(depth);
            Object.DestroyImmediate(quad);
            Object.DestroyImmediate(material);
        }
    }

    [TestCase(0f, -1f, 0f)]
    [TestCase(6f, 0f, 0.216f)]
    [TestCase(12f, 1f, 1f)]
    [TestCase(18f, 0f, 0.216f)]
    public void CelestialSkyFollowsClockAndRestoresScene(float hour, float elevation, float daylight)
    {
        Shader shader = Resources.Load<Shader>("DayNightSky");
        Assert.That(shader, Is.Not.Null);
        Assert.That(ShaderUtil.ShaderHasError(shader), Is.False);
        var type = typeof(VoxelWorld).Assembly.GetType("WorldDayNight", true);
        var cycle = System.Activator.CreateInstance(type, true);
        var apply = type.GetMethod("Apply", BindingFlags.Instance | BindingFlags.NonPublic);
        var restore = type.GetMethod("Restore", BindingFlags.Instance | BindingFlags.NonPublic);
        var root = new GameObject("Celestial sky test");
        var light = root.AddComponent<Light>();
        light.type = LightType.Directional;
        light.transform.rotation = Quaternion.Euler(30f, 42f, 0f);
        Quaternion rotation = light.transform.rotation;
        Material originalSky = RenderSettings.skybox;
        Light originalSun = RenderSettings.sun;
        Color originalAmbient = RenderSettings.ambientLight;
        AmbientMode originalMode = RenderSettings.ambientMode;
        type.GetField("sun", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(cycle, light);
        try
        {
            apply.Invoke(cycle, new object[] { hour, Color.gray });
            Material sky = RenderSettings.skybox;
            Assert.That(sky.shader, Is.EqualTo(shader));
            Vector3 direction = sky.GetVector("_SunDirection");
            Assert.That(direction.y, Is.EqualTo(elevation).Within(0.001f));
            Assert.That(Vector3.Distance(direction, -light.transform.forward), Is.LessThan(0.001f));
            Assert.That(sky.GetFloat("_Daylight"), Is.EqualTo(daylight).Within(0.001f));
            Assert.That(sky.GetFloat("_SunRadius"), Is.EqualTo(0.8f * Mathf.Deg2Rad).Within(0.0001f));
            Assert.That(sky.GetFloat("_MoonRadius"), Is.EqualTo(1.2f * Mathf.Deg2Rad).Within(0.0001f));
            Color ambient = RenderSettings.ambientLight;
            float sunIntensity = light.intensity;
            type.GetMethod("ApplyWeather", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(cycle, new object[] { Color.gray, 1f, 123f, 0.8f });
            Assert.That(sky.GetFloat("_RainIntensity"), Is.EqualTo(1f));
            Assert.That(sky.GetFloat("_WeatherTime"), Is.EqualTo(123f));
            Assert.That(RenderSettings.ambientLight, Is.EqualTo(ambient * 0.8f));
            Assert.That(light.intensity, Is.EqualTo(sunIntensity * 0.8f));
            type.GetMethod("ApplyWeather", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(cycle, new object[] { Color.gray, 0f, 123f, 1f });
            Assert.That(RenderSettings.ambientLight, Is.EqualTo(ambient));
            Assert.That(light.intensity, Is.EqualTo(sunIntensity));
            type.GetField("enabled", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(cycle, false);
            apply.Invoke(cycle, new object[] { hour, Color.gray });
            Assert.That(RenderSettings.skybox, Is.EqualTo(originalSky));
            Assert.That(RenderSettings.sun, Is.EqualTo(originalSun));
            Assert.That(RenderSettings.ambientLight, Is.EqualTo(originalAmbient));
            Assert.That(RenderSettings.ambientMode, Is.EqualTo(originalMode));
            Assert.That(Quaternion.Angle(light.transform.rotation, rotation), Is.LessThan(0.001f));
        }
        finally
        {
            restore.Invoke(cycle, null);
            Object.DestroyImmediate(root);
        }
    }

    [TestCase(true, false)]
    [TestCase(false, false)]
    [TestCase(true, true)]
    [TestCase(false, true)]
    public void SkyRendersSquareSunAndMoonOrRainClouds(bool daytime, bool raining)
    {
        var material = new Material(Resources.Load<Shader>("DayNightSky"));
        var target = new RenderTexture(64, 64, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear);
        var pixels = new Texture2D(64, 64, TextureFormat.RGBA32, false, true);
        var quad = new Mesh();
        var commands = new CommandBuffer();
        RenderTexture previous = RenderTexture.active;
        try
        {
            material.SetVector("_SunDirection", daytime ? Vector3.up : Vector3.down);
            material.SetVector("_ZenithColor", Vector4.zero);
            material.SetVector("_HorizonColor", Vector4.zero);
            material.SetFloat("_Daylight", daytime ? 1f : 0f);
            material.SetFloat("_SunRadius", 0.02f);
            material.SetFloat("_MoonRadius", 0.02f);
            material.SetFloat("_RainIntensity", raining ? 1f : 0f);
            material.SetVector("_CloudColor", new Vector4(0.12f, 0.15f, 0.18f, 1f));
            quad.vertices = new[]
            {
                new Vector3(-0.1f, -0.1f, 1), new Vector3(-0.1f, 0.1f, 1),
                new Vector3(0.1f, -0.1f, 1), new Vector3(0.1f, 0.1f, 1)
            };
            quad.triangles = new[] { 0, 1, 2, 2, 1, 3 };
            var rotation = Matrix4x4.Rotate(Quaternion.FromToRotation(Vector3.forward, Vector3.up));
            var view = Matrix4x4.Scale(new Vector3(1, 1, -1)) * rotation.inverse;
            var projection = GL.GetGPUProjectionMatrix(Matrix4x4.Ortho(-0.1f, 0.1f, -0.1f, 0.1f, 0.1f, 2f), true);
            target.Create();
            commands.SetRenderTarget(target);
            commands.ClearRenderTarget(false, true, Color.black);
            commands.SetViewProjectionMatrices(view, projection);
            commands.DrawMesh(quad, rotation, material);
            Graphics.ExecuteCommandBuffer(commands);
            RenderTexture.active = target;
            pixels.ReadPixels(new Rect(0, 0, 64, 64), 0, 0);
            pixels.Apply();
            Assert.That(pixels.GetPixel(32, 32).b, raining ? Is.LessThan(0.5f) : Is.GreaterThan(0.5f));
            Assert.That(pixels.GetPixel(37, 37).b, raining ? Is.LessThan(0.5f) : Is.GreaterThan(0.5f));
            if (raining) Assert.That(pixels.GetPixel(0, 0).b, Is.GreaterThan(0.01f));
            Assert.That(pixels.GetPixel(40, 32).b, Is.LessThan(0.3f));
            Assert.That(pixels.GetPixel(0, 0).b, Is.LessThan(0.3f));
        }
        finally
        {
            RenderTexture.active = previous;
            commands.Release();
            target.Release();
            Object.DestroyImmediate(target);
            Object.DestroyImmediate(pixels);
            Object.DestroyImmediate(quad);
            Object.DestroyImmediate(material);
        }
    }

    [TestCase(9f, 0f)]
    [TestCase(10f, 0f)]
    [TestCase(10.25f, 0.104f)]
    [TestCase(10.625f, 0.5f)]
    [TestCase(11.25f, 1f)]
    [TestCase(13.375f, 0.5f)]
    [TestCase(14f, 0f)]
    [TestCase(24f + 18.25f, 1f)]
    [TestCase(24f + 22f, 0f)]
    public void RainOccupiesOnlyPartOfEachDayAndFades(float totalHours, float expected)
    {
        var type = typeof(VoxelWorld).Assembly.GetType("WorldWeather", true);
        var weather = System.Activator.CreateInstance(type, true);
        type.GetField("stormIntensityRange", BindingFlags.Instance | BindingFlags.NonPublic)
            .SetValue(weather, Vector2.one);
        var intensity = type.GetMethod("GetRainIntensity", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.That((float)intensity.Invoke(weather, new object[] { totalHours }),
            Is.EqualTo(expected).Within(0.001f));
        type.GetField("enabled", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(weather, false);
        Assert.That((float)intensity.Invoke(weather, new object[] { totalHours }), Is.Zero);
    }

    [Test]
    public void StormStrengthVariesWithinRangeWithoutChangingRandomState()
    {
        var type = typeof(VoxelWorld).Assembly.GetType("WorldWeather", true);
        var weather = System.Activator.CreateInstance(type, true);
        var strength = type.GetMethod("GetStormIntensity", BindingFlags.Instance | BindingFlags.NonPublic);
        var range = type.GetField("stormIntensityRange", BindingFlags.Instance | BindingFlags.NonPublic);
        range.SetValue(weather, new Vector2(0.4f, 0.9f));
        Random.State randomState = Random.state;
        float first = (float)strength.Invoke(weather, new object[] { 0f });
        bool varied = false;
        for (int day = 0; day < 20; day++)
        {
            float value = (float)strength.Invoke(weather, new object[] { (float)day });
            Assert.That(value, Is.InRange(0.4f, 0.9f));
            Assert.That((float)strength.Invoke(weather, new object[] { (float)day }), Is.EqualTo(value));
            varied |= Mathf.Abs(value - first) > 0.01f;
        }
        Assert.That(varied, Is.True);
        Assert.That(Random.state, Is.EqualTo(randomState));
        range.SetValue(weather, new Vector2(0.6f, 0.6f));
        Assert.That((float)strength.Invoke(weather, new object[] { 0f }), Is.EqualTo(0.6f));
        var brightness = type.GetMethod("GetSkyBrightnessMultiplier", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.That((float)brightness.Invoke(weather, new object[] { 0f }), Is.EqualTo(1f));
        Assert.That((float)brightness.Invoke(weather, new object[] { 0.5f }), Is.EqualTo(0.9f).Within(0.001f));
        Assert.That((float)brightness.Invoke(weather, new object[] { 1f }), Is.EqualTo(0.8f).Within(0.001f));
    }

    [Test]
    public void WeatherDimsOnlyVisualTerrainSkylight()
    {
        var root = new GameObject("Weather lighting test");
        root.SetActive(false);
        var world = root.AddComponent<VoxelWorld>();
        var material = new Material(Resources.Load<Shader>("TileLighting"));
        try
        {
            var cycle = typeof(VoxelWorld).GetField("dayNight", BindingFlags.Instance | BindingFlags.NonPublic)
                .GetValue(world);
            cycle.GetType().GetField("startHour", BindingFlags.Instance | BindingFlags.NonPublic)
                .SetValue(cycle, 12f);
            var weather = typeof(VoxelWorld).GetField("weather", BindingFlags.Instance | BindingFlags.NonPublic)
                .GetValue(world);
            var type = weather.GetType();
            type.GetField("rainHours", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(weather, 12f);
            type.GetField("stormIntensityRange", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(weather, Vector2.one);
            type.GetField("firstRainHour", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(weather, 6f);
            typeof(VoxelWorld).GetMethod("ApplyLightingSettings", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(world, new object[] { material });
            Assert.That(material.GetFloat("_TileSkyBrightness"), Is.EqualTo(0.8f).Within(0.001f));
            Assert.That(material.GetFloat("_TileBlockBrightness"), Is.EqualTo(world.blockLightBrightness));
            Assert.That(world.SkyLightLevel, Is.EqualTo(32));
        }
        finally
        {
            Object.DestroyImmediate(material);
            Object.DestroyImmediate(root);
        }
    }

    [Test]
    public void RainIsVisualCameraLocalPausesAndCleansUp()
    {
        Shader shader = Resources.Load<Shader>("Rain");
        Assert.That(shader, Is.Not.Null);
        Assert.That(ShaderUtil.ShaderHasError(shader), Is.False);
        var type = typeof(VoxelWorld).Assembly.GetType("WorldWeather", true);
        var weather = System.Activator.CreateInstance(type, true);
        var update = type.GetMethod("UpdateRain", BindingFlags.Instance | BindingFlags.NonPublic);
        var dispose = type.GetMethod("Dispose", BindingFlags.Instance | BindingFlags.NonPublic);
        var field = type.GetField("rain", BindingFlags.Instance | BindingFlags.NonPublic);
        var root = new GameObject("Rain camera test");
        var camera = root.AddComponent<Camera>();
        camera.transform.position = new Vector3(20f, 5f, 30f);
        try
        {
            update.Invoke(weather, new object[] { camera, 1f, 0f });
            var particles = (ParticleSystem)field.GetValue(weather);
            Assert.That(particles.transform.position, Is.EqualTo(camera.transform.position + Vector3.up * 16f));
            Assert.That(particles.main.simulationSpace, Is.EqualTo(ParticleSystemSimulationSpace.World));
            Assert.That(particles.main.simulationSpeed, Is.Zero);
            Assert.That(particles.collision.sendCollisionMessages, Is.False);
            Assert.That(particles.collision.lifetimeLoss.constant, Is.EqualTo(1f));
            update.Invoke(weather, new object[] { camera, 0.5f, 2f });
            Assert.That(particles.main.simulationSpeed, Is.EqualTo(2f));
            Assert.That(particles.emission.rateOverTime.constant, Is.EqualTo(350f));
            particles.Simulate(0.25f, false, false, true);
            Assert.That(particles.particleCount, Is.GreaterThan(0));
            var drops = new ParticleSystem.Particle[particles.main.maxParticles];
            int count = particles.GetParticles(drops);
            Assert.That(count, Is.GreaterThan(0));
            Assert.That(drops[0].position.y, Is.LessThan(particles.transform.position.y));
            update.Invoke(weather, new object[] { camera, 0f, 1f });
            Assert.That(particles.isEmitting, Is.False);
            Assert.That(particles.particleCount, Is.GreaterThan(0));
            particles.Simulate(2f, false, false, true);
            Assert.That(particles.particleCount, Is.Zero);
            dispose.Invoke(weather, null);
            Assert.That(particles == null, Is.True);
        }
        finally
        {
            dispose.Invoke(weather, null);
            Object.DestroyImmediate(root);
        }
    }
}