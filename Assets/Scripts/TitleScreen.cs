using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;
using UnityEngine.SceneManagement;

public class TitleScreen : MonoBehaviour
{
    [SerializeField] private PatchHistory history;
    [SerializeField] private string gameplayScene = "SampleScene";

    private enum Page { Main, Worlds, CreateWorld, Patch }
    private Page page;
    private Page pageBeforePatch;
    private WorldLibrary library;
    private WorldNameGenerator nameGenerator;
    private List<WorldSlot> worlds = new List<WorldSlot>();
    private readonly Dictionary<string, Texture2D> worldThumbnails = new Dictionary<string, Texture2D>();
    private WorldSlot worldToDelete;
    private WorldSlot selectedWorld;
    private WorldSeed? creationSeed;
    private PatchEntry selectedPatch;
    private Vector2 notesScroll;
    private Vector2 patchScroll;
    private Vector2 worldsScroll;
    private string newWorldName = "";
    private string message;
    private GUIStyle titleStyle;
    private GUIStyle headingStyle;
    private GUIStyle bodyStyle;
    private GUIStyle buttonStyle;
    private GUIStyle versionStyle;
    private GUIStyle patchButtonStyle;
    private GUIStyle worldNameStyle;

    private void Awake()
    {
        Time.timeScale = 1f;
        Cursor.lockState = CursorLockMode.None;
        Cursor.visible = true;
        WorldSession.CapturingThumbnail = false;
        WorldSession.Clear();
        message = WorldSession.TitleError;
        WorldSession.TitleError = null;
        library = new WorldLibrary(Application.persistentDataPath);
        if (history == null) Debug.LogError("Title screen has no patch history assigned.", this);
    }

    private void OnGUI()
    {
        GUISkin previousSkin = GUI.skin;
        Matrix4x4 previousMatrix = GUI.matrix;
        bool previousEnabled = GUI.enabled;
        try
        {
            GUI.skin = PixelUITheme.Skin;
            if (titleStyle == null) CreateStyles();
            float scale = Mathf.Min(Screen.width / 1280f, Screen.height / 720f);
            GUI.matrix = Matrix4x4.TRS(
                new Vector3((Screen.width - 1280f * scale) / 2f, (Screen.height - 720f * scale) / 2f, 0f),
                Quaternion.identity, Vector3.one * scale);

            if (page == Page.Main) DrawMain();
            else if (page == Page.Worlds) DrawWorlds();
            else if (page == Page.CreateWorld) DrawCreateWorld();
            else DrawPatch();
            DrawPatchSidebar();
        }
        finally
        {
            GUI.enabled = previousEnabled;
            GUI.matrix = previousMatrix;
            GUI.skin = previousSkin;
        }
    }

    private void DrawMain()
    {
        GUI.Label(new Rect(0, 100, 1280, 75), "CHUNKLANDS", titleStyle);
        GUI.Label(new Rect(0, 180, 1280, 30), LatestVersion, versionStyle);
        if (GUI.Button(new Rect(490, 300, 300, 58), "PLAY", buttonStyle)) Play();
        bool enabled = GUI.enabled;
        GUI.enabled = false;
        GUI.Button(new Rect(490, 370, 300, 58), "OPTIONS", buttonStyle);
        GUI.enabled = enabled;
        if (GUI.Button(new Rect(490, 440, 300, 58), "QUIT", buttonStyle)) Quit();
        if (!string.IsNullOrEmpty(message))
            GUI.Label(new Rect(160, 530, 660, 120), message, bodyStyle);
    }

    private void DrawPatchSidebar()
    {
        GUI.Box(new Rect(995, 35, 250, 650), GUIContent.none);
        GUI.Label(new Rect(1010, 50, 220, 32), "PATCH NOTES", headingStyle);
        GUILayout.BeginArea(new Rect(1010, 90, 220, 575));
        notesScroll = GUILayout.BeginScrollView(notesScroll);
        if (history == null) GUILayout.Label("Patch history is not configured.", bodyStyle);
        else if (history.patches.Count == 0) GUILayout.Label("No patch notes yet.", bodyStyle);
        else
        {
            for (int i = history.patches.Count - 1; i >= 0; i--)
            {
                PatchEntry patch = history.patches[i];
                if (GUILayout.Button("v" + patch.patchNumber + "\n" + patch.date, patchButtonStyle, GUILayout.Height(48)))
                {
                    selectedPatch = patch;
                    patchScroll = Vector2.zero;
                    if (page != Page.Patch) pageBeforePatch = page;
                    page = Page.Patch;
                }
            }
        }
        GUILayout.EndScrollView();
        GUILayout.EndArea();
    }

    private void DrawPatch()
    {
        GUI.Box(new Rect(150, 70, 680, 580), GUIContent.none);
        GUI.Label(new Rect(180, 92, 610, 40),
            "v" + selectedPatch.patchNumber + "  |  " + selectedPatch.date, headingStyle);
        GUILayout.BeginArea(new Rect(180, 145, 610, 420));
        patchScroll = GUILayout.BeginScrollView(patchScroll);
        foreach (string change in selectedPatch.changes) GUILayout.Label("- " + change, bodyStyle);
        GUILayout.EndScrollView();
        GUILayout.EndArea();
        if (GUI.Button(new Rect(180, 585, 180, 40), "BACK"))
            page = pageBeforePatch;
    }

    private void DrawWorlds()
    {
        GUI.Box(new Rect(150, 55, 680, 610), GUIContent.none);
        GUI.Label(new Rect(180, 75, 620, 35), "SELECT A WORLD", headingStyle);
        bool previousEnabled = GUI.enabled;
        GUI.enabled = previousEnabled && worldToDelete == null;
        GUILayout.BeginArea(new Rect(180, 120, 620, 400));
        worldsScroll = GUILayout.BeginScrollView(worldsScroll);
        if (worlds.Count == 0) GUILayout.Label("No worlds yet. Create one below.", bodyStyle);
        foreach (WorldSlot world in worlds)
        {
            Rect row = GUILayoutUtility.GetRect(580, 68, GUILayout.ExpandWidth(true), GUILayout.Height(68));
            Rect imageRect = new Rect(row.x + 5, row.y + 7, 96, 54);
            if (world == selectedWorld)
            {
                Color previous = GUI.color;
                GUI.color = new Color(0.75f, 0.9f, 0.7f);
                GUI.DrawTexture(new Rect(imageRect.x - 3, imageRect.y - 3, imageRect.width + 6, imageRect.height + 6), Texture2D.whiteTexture);
                GUI.color = previous;
            }
            if (worldThumbnails.TryGetValue(world.savePath, out Texture2D thumbnail))
                GUI.DrawTexture(imageRect, thumbnail, ScaleMode.ScaleAndCrop);
            else GUI.Box(imageRect, "NO IMAGE");
            GUI.Label(new Rect(row.x + 115, row.y, row.width - 120, row.height), world.name, worldNameStyle);
            int clickCount = Event.current.clickCount;
            if (GUI.Button(row, GUIContent.none, GUIStyle.none))
            {
                bool open = ShouldOpenWorldOnClick(selectedWorld, world, clickCount);
                selectedWorld = world;
                message = null;
                if (open) OpenWorld(world);
            }
        }
        GUILayout.EndScrollView();
        GUILayout.EndArea();
        GUI.enabled = previousEnabled;
        if (worldToDelete != null)
        {
            GUI.Label(new Rect(180, 530, 620, 60), "Permanently delete \"" + worldToDelete.name + "\" and its save?", bodyStyle);
            if (GUI.Button(new Rect(180, 610, 180, 35), "CANCEL")) { worldToDelete = null; message = null; }
            if (GUI.Button(new Rect(380, 610, 220, 35), "CONFIRM DELETE")) DeleteSelectedWorld();
        }
        else
        {
            if (GUI.Button(new Rect(165, 610, 90, 35), "BACK")) { page = Page.Main; message = null; }
            if (GUI.Button(new Rect(265, 610, 145, 35), "CREATE WORLD")) BeginCreation(null);
            GUI.enabled = previousEnabled && selectedWorld != null;
            if (GUI.Button(new Rect(420, 610, 90, 35), "PLAY")) OpenWorld(selectedWorld);
            if (GUI.Button(new Rect(520, 610, 165, 35), "RE-CREATE SEED")) BeginRecreation();
            if (GUI.Button(new Rect(695, 610, 115, 35), "DELETE")) { worldToDelete = selectedWorld; message = null; }
            GUI.enabled = previousEnabled;
        }
        if (!string.IsNullOrEmpty(message)) GUI.Label(new Rect(180, 568, 620, 42), message, bodyStyle);
    }

    private static bool ShouldOpenWorldOnClick(WorldSlot selected, WorldSlot clicked, int clickCount) =>
        selected != null && selected == clicked && clickCount == 2;

    private void DrawCreateWorld()
    {
        GUI.Box(new Rect(150, 145, 680, 420), GUIContent.none);
        GUI.Label(new Rect(180, 175, 620, 35),
            creationSeed.HasValue ? "RE-CREATE WORLD" : "CREATE WORLD", headingStyle);
        GUI.Label(new Rect(180, 245, 160, 30), "World name", bodyStyle);
        newWorldName = GUI.TextField(new Rect(340, 240, 275, 36), newWorldName, WorldLibrary.MaxWorldNameLength);
        if (GUI.Button(new Rect(625, 240, 145, 36), "RANDOMIZE")) RandomizeWorldName();
        if (creationSeed.HasValue)
            GUI.Label(new Rect(180, 300, 620, 55), "Creates a separate world using the selected world's seed.", bodyStyle);
        if (!string.IsNullOrEmpty(message)) GUI.Label(new Rect(180, 365, 620, 90), message, bodyStyle);
        if (GUI.Button(new Rect(180, 500, 180, 35), "CANCEL")) { page = Page.Worlds; message = null; }
        if (GUI.Button(new Rect(550, 500, 220, 35), "CREATE WORLD")) CreateWorld();
    }

    private void BeginCreation(WorldSeed? seed)
    {
        creationSeed = seed;
        newWorldName = "";
        message = null;
        page = Page.CreateWorld;
        RandomizeWorldName();
    }

    private void RandomizeWorldName()
    {
        try
        {
            if (nameGenerator == null) nameGenerator = WorldNameGenerator.Load();
            List<WorldSlot> currentWorlds = library.ListWorlds();
            if (!string.IsNullOrEmpty(library.LastWarning))
                throw new InvalidOperationException(library.LastWarning);
            newWorldName = nameGenerator.Generate(currentWorlds, newWorldName);
            message = null;
        }
        catch (InvalidOperationException error) { ShowError(error.Message); }
        catch (IOException error) { ShowError("Could not check existing worlds: " + error.Message); }
        catch (UnauthorizedAccessException error) { ShowError("Could not check existing worlds: " + error.Message); }
        catch (ArgumentException error) { ShowError("Could not generate world name: " + error.Message); }
    }

    private void BeginRecreation()
    {
        try { BeginCreation(WorldLibrary.ReadWorldSeed(selectedWorld)); }
        catch (IOException error) { ShowError("Could not read world seed: " + error.Message); }
        catch (UnauthorizedAccessException error) { ShowError("Could not read world seed: " + error.Message); }
        catch (ArgumentException error) { ShowError("Could not read world seed: " + error.Message); }
    }

    public string LatestVersion => history != null && history.patches.Count > 0
        ? "Alpha v" + history.patches[history.patches.Count - 1].patchNumber
        : "Alpha";

    public void Play()
    {
        page = Page.Worlds;
        message = null;
        worldToDelete = null;
        selectedWorld = null;
        RefreshWorlds();
    }

    private void RefreshWorlds()
    {
        ClearThumbnails();
        try
        {
            worlds = library.ListWorlds();
            message = library.LastWarning;
            foreach (WorldSlot world in worlds)
            {
                string path = WorldLibrary.ThumbnailPath(world);
                if (!File.Exists(path)) continue;
                Texture2D image = new Texture2D(2, 2);
                try
                {
                    if (!image.LoadImage(File.ReadAllBytes(path)))
                        throw new InvalidDataException("Invalid screenshot: " + path);
                    worldThumbnails.Add(world.savePath, image);
                }
                catch (IOException error) { Destroy(image); ShowError("Could not load world screenshot: " + error.Message); }
                catch (UnauthorizedAccessException error) { Destroy(image); ShowError("Could not load world screenshot: " + error.Message); }
                catch (UnityException error) { Destroy(image); ShowError("Could not load world screenshot: " + error.Message); }
            }
        }
        catch (IOException error) { ShowError("Could not list worlds: " + error.Message); }
        catch (UnauthorizedAccessException error) { ShowError("Could not list worlds: " + error.Message); }
        catch (ArgumentException error) { ShowError("Could not list worlds: " + error.Message); }
    }

    private void DeleteSelectedWorld()
    {
        try
        {
            library.DeleteWorld(worldToDelete);
            worldToDelete = null;
            selectedWorld = null;
            RefreshWorlds();
        }
        catch (IOException error) { ShowError("Could not delete world: " + error.Message); }
        catch (UnauthorizedAccessException error) { ShowError("Could not delete world: " + error.Message); }
        catch (ArgumentException error) { ShowError("Could not delete world: " + error.Message); }
        catch (InvalidOperationException error) { ShowError("Could not delete world: " + error.Message); }
    }

    private void ClearThumbnails()
    {
        foreach (Texture2D texture in worldThumbnails.Values) Destroy(texture);
        worldThumbnails.Clear();
    }

    private void OnDestroy() => ClearThumbnails();

    private void CreateWorld()
    {
        if (!CanOpenGameplay()) return;
        try
        {
            WorldSlot world = library.CreateWorld(newWorldName, creationSeed);
            newWorldName = "";
            OpenWorld(world);
        }
        catch (IOException error) { ShowError("Could not create world: " + error.Message); }
        catch (UnauthorizedAccessException error) { ShowError("Could not create world: " + error.Message); }
        catch (ArgumentException error) { ShowError(error.Message); }
    }

    private void OpenWorld(WorldSlot world)
    {
        if (!CanOpenGameplay()) return;
        if (world.hasBeenSaved && !File.Exists(world.savePath))
        {
            ShowError("This world's save file is missing: " + world.savePath);
            return;
        }
        WorldSession.Select(world);
        SceneManager.LoadScene(gameplayScene);
    }

    private bool CanOpenGameplay()
    {
        if (Application.CanStreamedLevelBeLoaded(gameplayScene)) return true;
        ShowError("Gameplay scene is not in the build settings: " + gameplayScene);
        return false;
    }

    private void ShowError(string error)
    {
        message = error;
        Debug.LogError(error, this);
    }

    public void Quit()
    {
#if UNITY_EDITOR
        UnityEditor.EditorApplication.isPlaying = false;
#else
        Application.Quit();
#endif
    }

    private void CreateStyles()
    {
        titleStyle = new GUIStyle(GUI.skin.label) { fontSize = 52, fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleCenter };
        titleStyle.normal.textColor = new Color(0.9f, 0.95f, 0.9f);
        headingStyle = new GUIStyle(GUI.skin.label) { fontSize = 21, fontStyle = FontStyle.Bold, wordWrap = true };
        headingStyle.normal.textColor = new Color(0.78f, 0.89f, 0.79f);
        bodyStyle = new GUIStyle(GUI.skin.label) { fontSize = 17, wordWrap = true };
        bodyStyle.normal.textColor = new Color(0.87f, 0.9f, 0.87f);
        buttonStyle = new GUIStyle(GUI.skin.button) { fontSize = 20, fontStyle = FontStyle.Bold };
        versionStyle = new GUIStyle(GUI.skin.label) { fontSize = 16, alignment = TextAnchor.MiddleCenter };
        versionStyle.normal.textColor = new Color(0.7f, 0.75f, 0.7f);
        patchButtonStyle = new GUIStyle(GUI.skin.button) { fontSize = 14, alignment = TextAnchor.MiddleLeft, wordWrap = true };
        worldNameStyle = new GUIStyle(GUI.skin.label) { fontSize = 20, alignment = TextAnchor.MiddleLeft, wordWrap = true };
    }
}
