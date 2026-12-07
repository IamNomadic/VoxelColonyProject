using System.Reflection;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

public class TitleScreenTests
{
    [Test]
    public void BuildStartsAtTitleAndIncludesGameplay()
    {
        var scenes = EditorBuildSettings.scenes;
        Assert.That(scenes.Length, Is.GreaterThanOrEqualTo(2));
        Assert.That(scenes[0].enabled, Is.True);
        Assert.That(scenes[0].path, Is.EqualTo("Assets/Scenes/Title.unity"));
        Assert.That(System.Array.Exists(scenes, scene =>
            scene.enabled && scene.path == "Assets/Scenes/SampleScene.unity"), Is.True);
    }

    [Test]
    public void TitleSceneReferencesProjectHistoryAndGameplayScene()
    {
        Scene scene = EditorSceneManager.OpenScene("Assets/Scenes/Title.unity", OpenSceneMode.Additive);
        try
        {
            TitleScreen title = null;
            foreach (GameObject root in scene.GetRootGameObjects())
                if (root.TryGetComponent(out TitleScreen found)) title = found;

            Assert.That(title, Is.Not.Null);
            SerializedObject serialized = new SerializedObject(title);
            Assert.That(serialized.FindProperty("history").objectReferenceValue,
                Is.EqualTo(AssetDatabase.LoadAssetAtPath<PatchHistory>("Assets/Resources/PatchHistory.asset")));
            Assert.That(serialized.FindProperty("gameplayScene").stringValue, Is.EqualTo("SampleScene"));
        }
        finally
        {
            EditorSceneManager.CloseScene(scene, true);
        }
    }

    [Test]
    public void VersionUsesNewestPatchAndHandlesEmptyHistory()
    {
        var history = ScriptableObject.CreateInstance<PatchHistory>();
        var root = new GameObject("Title test");
        try
        {
            var title = root.AddComponent<TitleScreen>();
            typeof(TitleScreen).GetField("history", BindingFlags.Instance | BindingFlags.NonPublic)
                .SetValue(title, history);
            Assert.That(title.LatestVersion, Is.EqualTo("Alpha"));
            history.patches.Add(new PatchEntry("0.1"));
            history.patches.Add(new PatchEntry("0.2"));
            Assert.That(title.LatestVersion, Is.EqualTo("Alpha v0.2"));
        }
        finally
        {
            Object.DestroyImmediate(root);
            Object.DestroyImmediate(history);
        }
    }

    [Test]
    public void RosterUsesOnlySpaceForPawnCardsAndRemainsCentered()
    {
        var method = typeof(Mode_Commander).GetMethod("GetRosterRect", BindingFlags.Static | BindingFlags.NonPublic);
        Rect onePawn = (Rect)method.Invoke(null, new object[] { 1600f, 1 });
        Rect twoPawns = (Rect)method.Invoke(null, new object[] { 1600f, 2 });
        Assert.That(onePawn.center.x, Is.EqualTo(800f));
        Assert.That(onePawn.width, Is.EqualTo(146f));
        Assert.That(twoPawns.width - onePawn.width, Is.EqualTo(130f));
    }

    [Test]
    public void DoubleClickOpensOnlyTheSelectedWorld()
    {
        var method = typeof(TitleScreen).GetMethod("ShouldOpenWorldOnClick", BindingFlags.Static | BindingFlags.NonPublic);
        var first = new WorldSlot();
        var second = new WorldSlot();
        Assert.That(method.Invoke(null, new object[] { null, first, 1 }), Is.False);
        Assert.That(method.Invoke(null, new object[] { first, first, 1 }), Is.False);
        Assert.That(method.Invoke(null, new object[] { first, second, 2 }), Is.False);
        Assert.That(method.Invoke(null, new object[] { first, first, 2 }), Is.True);
    }

    [Test]
    public void TitleBackgroundUsesIsolatedTerrainAndHalfSecondColumns()
    {
        Scene scene = EditorSceneManager.OpenScene("Assets/Scenes/Title.unity", OpenSceneMode.Additive);
        try
        {
            TitleWorldBackground background = null;
            foreach (GameObject root in scene.GetRootGameObjects())
                if (root.TryGetComponent(out TitleWorldBackground found)) background = found;
            Assert.That(background, Is.Not.Null);
            var settings = new SerializedObject(background);
            var world = (VoxelWorld)settings.FindProperty("previewWorld").objectReferenceValue;
            Assert.That(world, Is.Not.Null);
            Assert.That(world.enabled, Is.False);
            Assert.That(world.bedrockBlock, Is.Not.Null);
            Assert.That(world.biomes, Is.Not.Empty);
            Assert.That(world.GetComponent<BlockManager>().worldMaterial, Is.Not.Null);
            Assert.That(settings.FindProperty("initialChunkCount").intValue, Is.EqualTo(30));
            Assert.That(settings.FindProperty("chunkInterval").floatValue, Is.EqualTo(0.5f));
            Assert.That(settings.FindProperty("rowLength").intValue, Is.EqualTo(20));
            Assert.That(settings.FindProperty("cameraOffset").vector3Value.magnitude, Is.LessThan(60f));
            Assert.That(settings.FindProperty("fitEntireArea").boolValue, Is.False);
            Assert.That(settings.FindProperty("cameraFollowSpeed").floatValue, Is.GreaterThan(0f));
            Assert.That(settings.FindProperty("chunkFadeDuration").floatValue, Is.EqualTo(1f));
        }
        finally { EditorSceneManager.CloseScene(scene, true); }
    }

    [Test]
    public void TitleBackgroundStartsWithThirtyVisibleColumnsThenContinuesFading()
    {
        var root = new GameObject("Title background startup test");
        root.SetActive(false);
        BlockManager previousManager = BlockManager.Instance;
        var biome = ScriptableObject.CreateInstance<VoxelBiomeSO>();
        try
        {
            var manager = root.AddComponent<BlockManager>();
            BlockManager.Instance = manager;
            typeof(BlockManager).GetMethod("InitializeRegistry", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(manager, null);
            var world = root.AddComponent<VoxelWorld>();
            world.bedrockBlock = Resources.Load<BlockData>("Blocks/BedRock");
            biome.surfaceBlock = world.bedrockBlock;
            biome.subSurfaceBlock = world.bedrockBlock;
            biome.baseHeight = 8;
            biome.baseHeightVariance = biome.terrainAmplitude = biome.terrainAmplitudeVariance = 0;
            world.biomes = new[] { biome };
            world.globalHeightOffset = world.globalAmplitude = 0;
            world.generateCaves = false;
            root.AddComponent<Camera>();
            var background = root.AddComponent<TitleWorldBackground>();
            const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic;
            typeof(TitleWorldBackground).GetField("previewWorld", fields).SetValue(background, world);
            typeof(TitleWorldBackground).GetMethod("Start", fields).Invoke(background, null);

            var columns = new System.Collections.Generic.HashSet<Vector2Int>();
            foreach (Chunk chunk in root.GetComponentsInChildren<Chunk>(true))
                columns.Add(new Vector2Int(
                    Mathf.FloorToInt(chunk.transform.position.x / world.ChunkSize),
                    Mathf.FloorToInt(chunk.transform.position.z / world.ChunkSize)));
            Assert.That(columns.Count, Is.EqualTo(30));
            var fades = (System.Collections.ICollection)typeof(TitleWorldBackground)
                .GetField("fadingColumns", fields).GetValue(background);
            Assert.That(fades.Count, Is.Zero);
            Assert.That(typeof(TitleWorldBackground).GetField("step", fields).GetValue(background), Is.EqualTo(29));

            typeof(TitleWorldBackground).GetField("nextChunkTime", fields).SetValue(background, 0f);
            typeof(TitleWorldBackground).GetMethod("Update", fields).Invoke(background, null);
            Assert.That(typeof(TitleWorldBackground).GetField("step", fields).GetValue(background), Is.EqualTo(30));
            Assert.That(fades.Count, Is.EqualTo(1));
            var next = (Vector2Int)typeof(TitleWorldBackground).GetField("column", fields).GetValue(background);
            Assert.That(columns.Contains(next), Is.False);
            Assert.That(world.GetChunkByCoord(next.x, 1, next.y), Is.Not.Null);
        }
        finally
        {
            Object.DestroyImmediate(root);
            Object.DestroyImmediate(biome);
            BlockManager.Instance = previousManager;
        }
    }

    [Test]
    public void TitleSnakeMovesToUniqueAdjacentColumns()
    {
        var next = typeof(TitleWorldBackground).GetMethod("NextColumn", BindingFlags.Static | BindingFlags.NonPublic);
        var visited = new System.Collections.Generic.HashSet<Vector2Int> { Vector2Int.zero };
        Vector2Int position = Vector2Int.zero;
        for (int i = 0; i < 1000; i++)
        {
            Vector2Int previous = position;
            position = (Vector2Int)next.Invoke(null, new object[] { position, i, 20 });
            Assert.That(Mathf.Abs(position.x - previous.x) + Mathf.Abs(position.y - previous.y), Is.EqualTo(1));
            Assert.That(visited.Add(position), Is.True);
            Assert.That(position.y, Is.InRange(0, 19));
            if (i % 20 == 19)
                Assert.That(position, Is.EqualTo(previous + Vector2Int.right));
            else
                Assert.That(position, Is.EqualTo(previous + (i / 20 % 2 == 0 ? Vector2Int.up : Vector2Int.down)));
        }
    }

    [Test]
    public void TitleCameraTargetsCenterOfGeneratedBounds()
    {
        var center = typeof(TitleWorldBackground).GetMethod("AreaCenter", BindingFlags.Static | BindingFlags.NonPublic);
        Assert.That(center.Invoke(null, new object[] { Vector2Int.zero, Vector2Int.zero, 8f, 20f }),
            Is.EqualTo(new Vector3(4, 20, 4)));
        Assert.That(center.Invoke(null, new object[] { Vector2Int.zero, new Vector2Int(2, 19), 8f, 30f }),
            Is.EqualTo(new Vector3(12, 30, 80)));
    }

    [Test]
    public void TitleCameraCatchUpSpeedRespondsToDistanceBehindLatestTerrain()
    {
        var speed = typeof(TitleWorldBackground).GetMethod("CatchUpSpeed", BindingFlags.Static | BindingFlags.NonPublic);
        Vector3 latest = new Vector3(100, 0, 0);
        Vector3 desired = new Vector3(50, 0, 0);
        Assert.That(speed.Invoke(null, new object[] { desired, desired, latest, 8f, 0.75f }),
            Is.EqualTo(0.75f));
        Assert.That(speed.Invoke(null, new object[] { desired - Vector3.right * 8, desired, latest, 8f, 0.75f }),
            Is.EqualTo(1.5f));
        Assert.That(speed.Invoke(null, new object[] { desired - Vector3.right * 16, desired, latest, 8f, 0.75f }),
            Is.EqualTo(2.25f));
        Assert.That(speed.Invoke(null, new object[] { desired + Vector3.right * 8, desired, latest, 8f, 0.75f }),
            Is.EqualTo(0.75f));
        Assert.That(speed.Invoke(null, new object[] { desired, desired, latest * 100, 8f, 0.75f }),
            Is.EqualTo(0.75f));
    }

    [Test]
    public void TitleChunkFadeIsClampedAndCanBeDisabled()
    {
        var fade = typeof(TitleWorldBackground).GetMethod("FadeProgress", BindingFlags.Static | BindingFlags.NonPublic);
        Assert.That(fade.Invoke(null, new object[] { -1f, 1f }), Is.EqualTo(0f));
        Assert.That(fade.Invoke(null, new object[] { 0.5f, 1f }), Is.EqualTo(0.5f));
        Assert.That(fade.Invoke(null, new object[] { 2f, 1f }), Is.EqualTo(1f));
        Assert.That(fade.Invoke(null, new object[] { 0f, 0f }), Is.EqualTo(1f));
    }
}
