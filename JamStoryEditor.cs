using System;
using System.IO;
using System.Linq;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using NaturalStupidity;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

public class JamStoryEditor : EditorWindow
{
    const string AssetPath = "Assets/Resources/story.json";
    const string GameScenePath = "Assets/Scenes/Game.unity";
    const string FilmsPath = "Assets/Resources/films.json";
    static readonly FilmManifest LegacyGrid = new FilmManifest { columns = 6, rows = 6 };
    static string StoryFile => Path.Combine(Application.dataPath, "Resources", "story.json");
    XElement book;
    string lastRead, error;
    int screenIndex, choiceIndex;
    bool showSetup;
    XElement previewShot;
    int previewFrame = 1;
    FilmManifest films;
    string previewPagePath;
    Texture2D previewPage;
    double previewStarted;
    int playingFrameCount, playingFps;
    Vector2 scroll;

    [MenuItem("Game Jam/Edit Story")]
    static void Open() => GetWindow<JamStoryEditor>("Game story");

    [MenuItem("Game Jam/Open Game Scene")]
    static void OpenGameScene() => SelectGameScene();

    static bool SelectGameScene()
    {
        if (UnityEngine.SceneManagement.SceneManager.GetActiveScene().path == GameScenePath) return true;
        if (!EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo()) return false;
        EditorSceneManager.OpenScene(GameScenePath);
        return true;
    }

    [MenuItem("Game Jam/Play Game", false, 0)]
    static void PlayGame()
    {
        foreach (var editor in Resources.FindObjectsOfTypeAll<JamStoryEditor>())
        {
            if (!editor.hasUnsavedChanges) continue;
            if (!EditorUtility.DisplayDialog("Save story before playing?", "Play uses the story saved in the project.",
                    "Save and play", "Keep editing")) return;
            editor.SaveChanges();
            if (editor.hasUnsavedChanges) return;
        }
        if (!SelectGameScene()) return;
        EditorApplication.ExecuteMenuItem("Window/General/Game");
        EditorApplication.isPaused = false;
        EditorApplication.EnterPlaymode();
    }

    [MenuItem("Game Jam/Open Game Scene", true)]
    [MenuItem("Game Jam/Play Game", true)]
    static bool CanOpenGameScene() => !EditorApplication.isPlayingOrWillChangePlaymode;

    void OnEnable()
    {
        minSize = new Vector2(405, 340);
        saveChangesMessage = "Save your changes to the game story?";
        Reload();
    }

    void OnDisable() => StopPreview();

    void OnProjectChange()
    {
        var source = AssetDatabase.LoadAssetAtPath<TextAsset>(FilmsPath);
        films = source ? JsonUtility.FromJson<FilmManifest>(source.text) : null;
        previewPagePath = null;
        Repaint();
    }

    void Reload()
    {
        try
        {
            var source = File.ReadAllText(StoryFile);
            StoryBook.Parse(source);
            using (var reader = JsonReaderWriterFactory.CreateJsonReader(Encoding.UTF8.GetBytes(source), XmlDictionaryReaderQuotas.Max))
                book = XElement.Load(reader, LoadOptions.PreserveWhitespace);
            lastRead = source;
            StopPreview();
            previewShot = null;
            OnProjectChange();
            hasUnsavedChanges = false;
            error = null;
        }
        catch (Exception ex) { error = ex.Message; }
    }

    public override void SaveChanges()
    {
        var temporary = Path.Combine(Path.GetDirectoryName(StoryFile), ".story-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            // Edit the original JSON tree so fields added outside this window survive a save.
            foreach (var track in book.Descendants("captions").Where(element => (string)element.Attribute("type") == "array"))
            {
                var lines = track.Elements("item").ToArray();
                var ordered = lines.OrderBy(line => (int?)line.Element("atMs") ?? 0).ToArray();
                if (!lines.SequenceEqual(ordered)) track.ReplaceNodes(ordered);
            }
            string updated;
            using (var buffer = new MemoryStream())
            {
                using (var writer = JsonReaderWriterFactory.CreateJsonWriter(buffer, new UTF8Encoding(false), false, true, "  "))
                    book.WriteTo(writer);
                updated = Encoding.UTF8.GetString(buffer.ToArray()) + Environment.NewLine;
            }
            StoryBook.Parse(updated);
            File.WriteAllText(temporary, updated, new UTF8Encoding(false));
            if (File.ReadAllText(StoryFile) != lastRead)
                throw new IOException("Someone changed story.json. Copy your unsaved lines, then choose Reload.");
            File.Replace(temporary, StoryFile, null);
            lastRead = updated;
            AssetDatabase.ImportAsset(AssetPath);
            base.SaveChanges();
            error = null;
            ShowNotification(new GUIContent("Story saved"));
        }
        catch (Exception ex) { error = ex.Message; }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    public override void DiscardChanges()
    {
        Reload();
        base.DiscardChanges();
    }

    static string Value(XElement node, string field) => (string)node.Element(field) ?? "";

    void SetValue(XElement node, string field, string value, string type)
    {
        var element = node.Element(field);
        if (element == null)
        {
            element = new XElement(field);
            node.Add(element);
        }
        element.SetAttributeValue("type", type);
        element.Value = value;
        hasUnsavedChanges = true;
    }

    void EditText(XElement node, string field, string label, bool multiline = false)
    {
        string original = Value(node, field);
        string value;
        if (multiline)
        {
            EditorGUILayout.LabelField(label);
            var style = new GUIStyle(EditorStyles.textArea) { wordWrap = true };
            value = EditorGUILayout.TextArea(original, style, GUILayout.MinHeight(52));
        }
        else value = EditorGUILayout.TextField(label, original);
        if (value != original) SetValue(node, field, value, "string");
    }

    void EditMedia(XElement node)
    {
        EditResource(node, "art", "Shot artwork", "Art", "*.png");
        EditTime(node, "durationMs", "Shot duration (ms)", "Time before the next cut. The 24 FPS animation holds its last drawing if the shot is longer.");
        EditTime(node, "frameMs", "Numbered frame (ms)", "Time per legacy numbered PNG when the artwork has no filmstrip.");
        ShowFilmstrip(node);
    }

    void ShowFilmstrip(XElement shot)
    {
        var open = previewShot == shot;
        bool expanded = EditorGUILayout.Foldout(open, "Scrub filmstrip", true);
        if (!expanded)
        {
            if (open) { StopPreview(); previewShot = null; }
            return;
        }
        if (!open)
        {
            StopPreview();
            previewShot = shot;
            previewFrame = 1;
        }

        string key = Value(shot, "art");
        if (key.Length == 0 && shot.Parent?.Name.LocalName == "beats") key = Value(shot.Parent.Parent, "art");
        var info = films?.Find(key);
        var grid = info == null ? LegacyGrid : films;
        int count = info?.frameCount ?? grid.FramesPerPage;
        EditorGUI.BeginChangeCheck();
        previewFrame = EditorGUILayout.IntSlider("Frame", Mathf.Clamp(previewFrame, 1, count), 1, count);
        if (EditorGUI.EndChangeCheck()) StopPreview();

        int index = info == null ? previewFrame - 1 : info.CelAt(previewFrame - 1);
        string path = "Assets/Resources/Art/" + FilmManifest.PageName(key, index / grid.FramesPerPage) + ".png";
        if (path != previewPagePath)
        {
            previewPagePath = path;
            previewPage = AssetDatabase.LoadAssetAtPath<Texture2D>(path);
        }
        if (!previewPage)
        {
            StopPreview();
            EditorGUILayout.HelpBox(info == null ? "Choose artwork with a filmstrip to preview its animation." :
                "Waiting for the film page to import: " + Path.GetFileName(path), MessageType.None);
            return;
        }
        if (info != null)
        {
            using (new EditorGUILayout.HorizontalScope())
            {
                if (GUILayout.Button(playingFps > 0 ? "Pause shot" : "Play shot", GUILayout.Width(92)))
                {
                    if (playingFps > 0) StopPreview();
                    else
                    {
                        if (previewFrame >= count) previewFrame = 1;
                        playingFps = grid.fps;
                        playingFrameCount = count;
                        previewStarted = EditorApplication.timeSinceStartup - (previewFrame - 1) / (double)playingFps;
                        EditorApplication.update += AdvancePreview;
                    }
                }
                EditorGUILayout.LabelField($"{(previewFrame - 1) / (double)grid.fps:0.000} s   ·   {count} frames at {grid.fps} FPS");
            }
        }
        var area = GUILayoutUtility.GetAspectRect((float)previewPage.width * grid.rows / (previewPage.height * grid.columns));
        GUI.DrawTextureWithTexCoords(area, previewPage, grid.UV(index % grid.FramesPerPage, previewPage));
    }

    void AdvancePreview()
    {
        if (EditorApplication.isPlayingOrWillChangePlaymode) { StopPreview(); return; }
        int frame = 1 + (int)((EditorApplication.timeSinceStartup - previewStarted) * playingFps);
        if (frame == previewFrame) return;
        previewFrame = Mathf.Clamp(frame, 1, playingFrameCount);
        if (previewFrame == playingFrameCount) StopPreview();
        Repaint();
    }

    void StopPreview()
    {
        EditorApplication.update -= AdvancePreview;
        playingFps = 0;
    }

    void EditTime(XElement node, string field, string label, string tip)
    {
        int.TryParse(Value(node, field), out int original);
        var value = Mathf.Max(0, EditorGUILayout.IntField(new GUIContent(label, tip), original));
        if (value != original) SetValue(node, field, value.ToString(System.Globalization.CultureInfo.InvariantCulture), "number");
    }

    void EditResource(XElement node, string field, string label, string folder, string pattern)
    {
        using (new EditorGUILayout.HorizontalScope())
        {
            EditText(node, field, label);
            if (!GUILayout.Button(new GUIContent("Pick", "Choose a file from Assets/Resources/" + folder), GUILayout.Width(48))) return;
            var menu = new GenericMenu();
            string current = Value(node, field);
            menu.AddItem(new GUIContent("None"), current.Length == 0, () => SetValue(node, field, "", "string"));
            menu.AddSeparator("");
            var files = Directory.GetFiles(Path.Combine(Application.dataPath, "Resources", folder), pattern);
            foreach (string asset in files.Select(Path.GetFileNameWithoutExtension).OrderBy(name => name, StringComparer.Ordinal))
            {
                if (folder == "Art" && (asset.EndsWith("_film", StringComparison.Ordinal) || Regex.IsMatch(asset, @"_\d+$") ||
                    (field == "icon") != asset.StartsWith("option_", StringComparison.Ordinal))) continue;
                menu.AddItem(new GUIContent(asset), current == asset, () => SetValue(node, field, asset, "string"));
            }
            menu.ShowAsContext();
        }
    }

    static XElement AddToArray(XElement node, string field)
    {
        var array = node.Element(field);
        if (array == null)
        {
            array = new XElement(field);
            node.Add(array);
        }
        array.SetAttributeValue("type", "array");
        var entry = new XElement("item", new XAttribute("type", "object"));
        array.Add(entry);
        return entry;
    }

    void EditCaptions(XElement shot)
    {
        var list = shot.Element("captions");
        var entries = list?.Elements("item").ToArray() ?? Array.Empty<XElement>();
        EditorGUILayout.LabelField("Timed subtitles", EditorStyles.boldLabel);
        if (entries.Length > 0)
            EditorGUILayout.HelpBox("Times start at the beginning of this shot. A blank subtitle clears the line.", MessageType.None);
        for (int i = 0; i < entries.Length; i++)
        {
            var caption = entries[i];
            using (new EditorGUILayout.VerticalScope(EditorStyles.helpBox))
            {
                using (new EditorGUILayout.HorizontalScope())
                {
                    EditTime(caption, "atMs", "Start (ms)", "Milliseconds from the start of this shot.");
                    if (GUILayout.Button("Remove", GUILayout.Width(64)))
                    {
                        caption.Remove();
                        if (!list.HasElements) list.Remove();
                        hasUnsavedChanges = true;
                        GUIUtility.ExitGUI();
                    }
                }
                EditText(caption, "text", "Subtitle", true);
            }
        }
        if (GUILayout.Button("Add timed subtitle"))
        {
            int start = 0;
            if (entries.Length > 0)
                start = entries.Select(e => int.TryParse(Value(e, "atMs"), out int t) ? t : 0).Max() + 1000;
            var item = AddToArray(shot, "captions");
            SetValue(item, "atMs", start.ToString(System.Globalization.CultureInfo.InvariantCulture), "number");
            var fallback = shot.Element("prompt") ?? shot.Element("text");
            SetValue(item, "text", entries.Length == 0 ? (string)fallback ?? "" : "", "string");
        }
    }

    void EditSound(XElement node)
    {
        EditResource(node, "cue", "Shot sound", "Audio", "*.wav");
        EditTime(node, "cueAtMs", "Sound starts (ms)", "Delay before the shot sound. 0 plays it at the cut.");
        EditResource(node, "voice", "Voice clip", "Audio", "*.wav");
    }

    void EditShot(XElement node)
    {
        EditMedia(node);
        EditSound(node);
        EditText(node, "text", "Single subtitle", true);
        EditCaptions(node);
    }

    void EditBeats(XElement page)
    {
        var list = page.Element("beats");
        var beats = list?.Elements("item").ToArray() ?? Array.Empty<XElement>();
        if (beats.Length == 0)
            EditShot(page);
        else
        {
            EditorGUILayout.Space();
            EditorGUILayout.LabelField("Story beats", EditorStyles.boldLabel);
            EditorGUILayout.HelpBox("Shots play automatically in order. Use timed subtitles for lines that change within a shot.", MessageType.Info);
            for (int i = 0; i < beats.Length; i++)
            {
                var beat = beats[i];
                using (new EditorGUILayout.VerticalScope(EditorStyles.helpBox))
                {
                    using (new EditorGUILayout.HorizontalScope())
                    {
                        EditorGUILayout.LabelField("Beat " + (i + 1), EditorStyles.boldLabel);
                        if (GUILayout.Button("Remove", GUILayout.Width(72)) &&
                            EditorUtility.DisplayDialog("Remove beat?", "Remove beat " + (i + 1) + " from this page?", "Remove", "Keep"))
                        {
                            beat.Remove();
                            hasUnsavedChanges = true;
                            GUIUtility.ExitGUI();
                        }
                    }
                    EditShot(beat);
                }
            }
            EditorGUILayout.LabelField("Defaults for this sequence", EditorStyles.boldLabel);
            EditMedia(page);
            EditSound(page);
            EditText(page, "text", Value(page, "next") == "retry" ? "Fail card punchline" : "Single-shot fallback", true);
        }

        if (GUILayout.Button("Add beat"))
        {
            var item = AddToArray(page, "beats");
            if (beats.Length == 0)
                foreach (var key in new[] { "text", "art", "cue", "voice", "frameMs", "durationMs", "cueAtMs", "captions" })
                    if (page.Element(key) is XElement value) item.Add(new XElement(value));
            if (item.Element("text") == null) SetValue(item, "text", "", "string");
            hasUnsavedChanges = true;
        }
    }

    void OnGUI()
    {
        using (new EditorGUILayout.HorizontalScope(EditorStyles.toolbar))
        {
            using (new EditorGUI.DisabledScope(!hasUnsavedChanges || book == null))
                if (GUILayout.Button("Save story", EditorStyles.toolbarButton)) SaveChanges();
            if (GUILayout.Button("Reload", EditorStyles.toolbarButton) &&
                (!hasUnsavedChanges || EditorUtility.DisplayDialog("Reload story?", "Discard the unsaved edits in this window?", "Reload", "Keep editing"))) Reload();
            GUILayout.FlexibleSpace();
        }
        if (!string.IsNullOrEmpty(error)) EditorGUILayout.HelpBox(error, MessageType.Error);
        if (book == null) return;
        var scenes = book.Element("scenes").Elements("item").ToArray();
        var pages = new[] { "Intro" }.Concat(scenes.Select(s => Value(s, "title"))).Concat(new[] { "Ending" }).ToArray();
        int selected = EditorGUILayout.Popup("Screen", Mathf.Clamp(screenIndex, 0, pages.Length - 1), pages);
        if (selected != screenIndex)
        {
            StopPreview();
            previewShot = null;
            screenIndex = selected;
            choiceIndex = 0;
            scroll = Vector2.zero;
            GUI.FocusControl(null);
        }

        using (var view = new EditorGUILayout.ScrollViewScope(scroll))
        {
            scroll = view.scrollPosition;
            if (selected == 0 || selected == pages.Length - 1)
            {
                var card = book.Element(selected == 0 ? "intro" : "ending");
                EditText(card, "title", "Title");
                EditBeats(card);
            }
            else
            {
                var scene = scenes[selected - 1];
                bool setupExpanded = EditorGUILayout.Foldout(showSetup, "Scene setup before choices", true);
                if (showSetup && !setupExpanded && previewShot == scene) { StopPreview(); previewShot = null; }
                showSetup = setupExpanded;
                if (showSetup)
                {
                    EditText(scene, "title", "Scene title");
                    EditText(scene, "prompt", "Setup subtitle", true);
                    EditMedia(scene);
                    EditSound(scene);
                    EditCaptions(scene);
                }
                EditorGUILayout.Space();
                var choices = scene.Element("choices").Elements("item").ToArray();
                var labels = choices.Select(c => Value(c, "label")).ToArray();
                int selectedChoice = EditorGUILayout.Popup("Choice", Mathf.Clamp(choiceIndex, 0, choices.Length - 1), labels);
                if (choiceIndex != selectedChoice) { StopPreview(); previewShot = null; }
                choiceIndex = selectedChoice;
                var choice = choices[choiceIndex];
                EditText(choice, "label", "Button");
                EditText(choice, "hover", "Hover line");
                EditResource(choice, "icon", "Choice icon", "Art", "*.png");
                EditResource(choice, "hoverCue", "Hover sound", "Audio", "*.wav");
                EditResource(choice, "selectCue", "Choice sound", "Audio", "*.wav");
                EditText(choice, "title", "Result title");
                var targets = new[] { "retry", "ending", "inspect" }.Concat(scenes.Select(s => Value(s, "id"))).ToArray();
                int oldTarget = Array.IndexOf(targets, Value(choice, "next"));
                int target = EditorGUILayout.Popup("After the result", oldTarget, targets);
                if (target >= 0 && target != oldTarget) SetValue(choice, "next", targets[target], "string");
                EditBeats(choice);
            }
        }
    }
}
