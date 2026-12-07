using System;
using System.Collections.Generic;
using System.Text;
using UnityEditor;
using UnityEngine;

public class PatchEditorWindow : EditorWindow
{
    private const string HistoryPath = "Assets/Resources/PatchHistory.asset";
    private PatchHistory history;
    private int tab;
    private Vector2 scroll;
    private string newVersion = "";
    private string changeInput = "";
    private readonly List<string> newChanges = new List<string>();
    private bool forceNewEntry;

    [MenuItem("Tools/Patch Note Manager")]
    public static void ShowWindow() => GetWindow<PatchEditorWindow>("Patch Manager");

    private void OnEnable()
    {
        history = AssetDatabase.LoadAssetAtPath<PatchHistory>(HistoryPath);
        SuggestNextVersion();
    }

    private void OnGUI()
    {
        if (history == null)
        {
            EditorGUILayout.HelpBox("Patch history not found at " + HistoryPath, MessageType.Error);
            if (GUILayout.Button("Try Again")) OnEnable();
            return;
        }

        tab = GUILayout.Toolbar(tab, new[] { "Create New Patch", "Manage History" });
        if (tab == 0) DrawCreate();
        else DrawHistory();
    }

    private void DrawCreate()
    {
        EditorGUILayout.Space();
        newVersion = EditorGUILayout.TextField("Patch Number", newVersion);
        EditorGUILayout.LabelField("Date", DateTime.Now.ToString("MMMM dd, yyyy"));
        forceNewEntry = EditorGUILayout.ToggleLeft("Force new entry (don't merge if same date)", forceNewEntry);
        EditorGUILayout.LabelField("Add Changes", EditorStyles.boldLabel);
        EditorGUILayout.BeginHorizontal();
        changeInput = EditorGUILayout.TextField(changeInput);
        if (GUILayout.Button("Add", GUILayout.Width(50))) AddInput();
        EditorGUILayout.EndHorizontal();

        scroll = EditorGUILayout.BeginScrollView(scroll, GUILayout.Height(250));
        for (int i = 0; i < newChanges.Count; i++)
        {
            EditorGUILayout.BeginHorizontal("box");
            EditorGUILayout.LabelField(newChanges[i], EditorStyles.wordWrappedLabel);
            if (GUILayout.Button("X", GUILayout.Width(25))) newChanges.RemoveAt(i--);
            EditorGUILayout.EndHorizontal();
        }
        EditorGUILayout.EndScrollView();
        GUILayout.FlexibleSpace();

        if (GUILayout.Button("FINALISE AND SAVE PATCH", GUILayout.Height(40)))
        {
            AddInput();
            if (string.IsNullOrWhiteSpace(newVersion) || newChanges.Count == 0)
            {
                EditorUtility.DisplayDialog("Cannot save patch", "Enter a patch number and at least one change.", "OK");
                return;
            }

            Undo.RecordObject(history, "Save patch notes");
            string today = DateTime.Now.ToString("MMMM dd, yyyy");
            bool merge = !forceNewEntry && history.patches.Count > 0 &&
                         history.patches[history.patches.Count - 1].date == today;
            if (merge)
                history.patches[history.patches.Count - 1].changes.AddRange(newChanges);
            else
            {
                PatchEntry entry = new PatchEntry(newVersion.Trim());
                entry.changes.AddRange(newChanges);
                history.patches.Add(entry);
            }
            newChanges.Clear();
            SaveData();
            SuggestNextVersion();
            tab = 1;
            EditorUtility.DisplayDialog("Patch saved", merge ? "Changes merged into today's patch." : "New patch created.", "OK");
        }
    }

    private void DrawHistory()
    {
        if (GUILayout.Button("Copy All Patches to Clipboard"))
        {
            StringBuilder result = new StringBuilder();
            for (int i = history.patches.Count - 1; i >= 0; i--)
            {
                PatchEntry patch = history.patches[i];
                result.AppendLine("Version " + patch.patchNumber + " - " + patch.date);
                foreach (string change in patch.changes) result.AppendLine("- " + change);
                result.AppendLine();
            }
            GUIUtility.systemCopyBuffer = result.ToString().TrimEnd();
        }

        scroll = EditorGUILayout.BeginScrollView(scroll);
        for (int i = history.patches.Count - 1; i >= 0; i--)
        {
            PatchEntry patch = history.patches[i];
            EditorGUILayout.BeginVertical("box");
            EditorGUILayout.BeginHorizontal();
            EditorGUILayout.LabelField(patch.date, EditorStyles.boldLabel);
            bool delete = GUILayout.Button("Delete", GUILayout.Width(60)) &&
                          EditorUtility.DisplayDialog("Delete Patch", "Delete " + patch.patchNumber + "?", "Yes", "No");
            EditorGUILayout.EndHorizontal();
            if (delete)
            {
                Undo.RecordObject(history, "Delete patch");
                history.patches.RemoveAt(i);
                SaveData();
                SuggestNextVersion();
                EditorGUILayout.EndVertical();
                continue;
            }

            EditorGUI.BeginChangeCheck();
            string version = EditorGUILayout.TextField("Version", patch.patchNumber);
            string date = EditorGUILayout.TextField("Date", patch.date);
            if (EditorGUI.EndChangeCheck())
            {
                Undo.RecordObject(history, "Edit patch");
                patch.patchNumber = version;
                patch.date = date;
                SaveData();
                SuggestNextVersion();
            }
            for (int j = 0; j < patch.changes.Count; j++)
            {
                EditorGUILayout.BeginHorizontal();
                EditorGUI.BeginChangeCheck();
                string change = EditorGUILayout.TextField(patch.changes[j]);
                if (EditorGUI.EndChangeCheck())
                {
                    Undo.RecordObject(history, "Edit patch change");
                    patch.changes[j] = change;
                    SaveData();
                }
                if (GUILayout.Button("-", GUILayout.Width(25)))
                {
                    Undo.RecordObject(history, "Remove patch change");
                    patch.changes.RemoveAt(j--);
                    SaveData();
                }
                EditorGUILayout.EndHorizontal();
            }
            if (GUILayout.Button("+ Add Item", GUILayout.Width(100)))
            {
                Undo.RecordObject(history, "Add patch change");
                patch.changes.Add("");
                SaveData();
            }
            EditorGUILayout.EndVertical();
        }
        EditorGUILayout.EndScrollView();
    }

    private void AddInput()
    {
        if (string.IsNullOrWhiteSpace(changeInput)) return;
        newChanges.Add(changeInput.Trim());
        changeInput = "";
        GUI.FocusControl(null);
    }

    private void SuggestNextVersion()
    {
        if (history == null || history.patches.Count == 0)
        {
            newVersion = "0.1";
            return;
        }
        string previous = history.patches[history.patches.Count - 1].patchNumber;
        string[] parts = previous.Split('.');
        int last = parts.Length - 1;
        if (int.TryParse(parts[last], out int number))
        {
            parts[last] = (number + 1).ToString();
            newVersion = string.Join(".", parts);
        }
        else newVersion = previous + ".1";
    }

    private void SaveData()
    {
        EditorUtility.SetDirty(history);
        AssetDatabase.SaveAssets();
    }
}
