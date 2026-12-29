using System;
using System.Collections.Generic;
using UnityEngine;

namespace NaturalStupidity
{
    [Serializable]
    public sealed class FilmShotInfo
    {
        public string art;
        public int frameCount, durationMs, celCount;
        public int[] exposure;
        public int StoredCount => celCount > 0 ? celCount : frameCount;
        public int CelAt(int frame) => exposure != null && exposure.Length == frameCount ? exposure[frame] : frame;
    }

    [Serializable]
    public sealed class FilmManifest
    {
        public int fps = 24, columns = 6, rows = 6;
        public FilmShotInfo[] shots;

        public int FramesPerPage => columns * rows;
        public FilmShotInfo Find(string art)
        {
            if (shots == null) return null;
            foreach (var shot in shots)
                if (shot != null && shot.art == art && shot.frameCount > 0) return shot;
            return null;
        }

        public int FrameAt(double seconds, int count)
        {
            return Mathf.Clamp((int)Math.Floor(seconds * fps), 0, Math.Max(0, count - 1));
        }

        public static string PageName(string art, int zeroBasedPage)
        {
            return zeroBasedPage == 0 ? art + "_film" : art + "_film_" + (zeroBasedPage + 1).ToString("D2");
        }

        public Rect UV(int gridFrameIndex, Texture2D atlas)
        {
            int cell = gridFrameIndex % FramesPerPage;
            int col = cell % columns, row = cell / columns;
            float halfPixelX = 0.5f / atlas.width, halfPixelY = 0.5f / atlas.height;
            return new Rect((float)col / columns + halfPixelX,
                1f - (float)(row + 1) / rows + halfPixelY,
                1f / columns - 2 * halfPixelX, 1f / rows - 2 * halfPixelY);
        }
    }

    public sealed class JamGame : MonoBehaviour
    {
        const float Width = 1280, Height = 720;
        const string CollectionKey = "NaturalStupidity.jamcut.collection.v1";
        const string CaptionsKey = "NaturalStupidity.captions";
        const string MuteKey = "NaturalStupidity.muted";
        static readonly Rect Stage = new Rect(0, 64, Width, Width * 520f / 1200f);
        static readonly Color Night = new Color32(20, 24, 27, 255);
        static readonly Color Ink = new Color32(31, 40, 39, 255);
        static readonly Color Paper = new Color32(249, 246, 229, 255);
        static readonly Color Amber = new Color32(255, 181, 78, 255);
        static readonly Color Dim = new Color32(183, 190, 181, 255);
        static readonly Color Red = new Color32(250, 107, 85, 255);

        readonly Dictionary<string, Texture2D> pictures = new Dictionary<string, Texture2D>();
        readonly List<Texture2D> frames = new List<Texture2D>();
        StoryBook book;
        StoryRun run;
        AudioSource effects, voice;
        JamSound sound;
        GUIStyle type;
        Font font;
        string error, artId, fallbackText, pendingCue;
        StoryShot shot;
        Texture2D film, hold;
        FilmManifest films = new FilmManifest();
        FilmShotInfo filmInfo;
        ResourceRequest nextPage;
        int filmPage = -1, gridFrame;
        double started, cueTime, hoveredAt;
        float duration, frameSeconds;
        enum StartupPhase { Running, AwaitingPaint, Painted }
        StartupPhase startup;
        int cueDelayMs;
        bool cinematic, captionsEnabled, showMap, pointerMoved;
        int hover = -1, keyboardChoice = -1, mapFocus;
        Vector2 pointer, mapScroll;

        double failStarted;
        static double Clock => Time.unscaledTimeAsDouble;
        double ShotElapsed => startup == StartupPhase.Running ? Clock - started : 0d;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void StartGame()
        {
            if (FindFirstObjectByType<JamGame>() == null)
                new GameObject("Natural Stupidity").AddComponent<JamGame>();
        }

        // Unity calls OnEnable after a script/domain reload in Play mode. The scene objects
        // survive that reload while the plain C# story runner, sound helper and caches do not.
        void OnEnable()
        {
            if (!Application.isPlaying || (run != null && sound != null)) return;
            error = null;
            cinematic = false;
            artId = null;
            pendingCue = null;
            ReleasePages();
            var camera = Camera.main;
            if (!camera)
            {
                var cameraObject = new GameObject("Game camera");
                camera = cameraObject.AddComponent<Camera>();
                cameraObject.tag = "MainCamera";
            }
            camera.clearFlags = CameraClearFlags.SolidColor;
            camera.backgroundColor = Night;
            if (!FindFirstObjectByType<AudioListener>()) camera.gameObject.AddComponent<AudioListener>();
            var sources = GetComponents<AudioSource>();
            effects = sources.Length > 0 ? sources[0] : gameObject.AddComponent<AudioSource>();
            effects.Stop();
            sound = new JamSound(effects);
            voice = sources.Length > 1 ? sources[1] : gameObject.AddComponent<AudioSource>();
            voice.Stop();
            voice.playOnAwake = false;
            voice.spatialBlend = 0;
            voice.volume = 0.85f;
            effects.mute = voice.mute = PlayerPrefs.GetInt(MuteKey, 0) != 0;
            captionsEnabled = PlayerPrefs.GetInt(CaptionsKey, 1) != 0;
            font = Font.CreateDynamicFontFromOSFont(new[] { "Arial", "Malgun Gothic", "Microsoft YaHei", "PingFang SC", "Apple SD Gothic Neo", "Noto Sans CJK KR" }, 28);
            if (!font) font = Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf");
            Application.targetFrameRate = 60;
            try
            {
                var data = Resources.Load<TextAsset>("story");
                if (!data) throw new FormatException("Add Assets/Resources/story.json to the project.");
                book = StoryBook.Parse(data.text);
                var manifest = Resources.Load<TextAsset>("films");
                if (manifest)
                {
                    films = JsonUtility.FromJson<FilmManifest>(manifest.text);
                    if (films == null || films.fps < 1 || films.columns < 1 || films.rows < 1)
                        throw new FormatException("Check the frame rate and grid dimensions in Resources/films.json.");
                }
                run = new StoryRun(book, PlayerPrefs.GetString(CollectionKey, ""));
                StartShot(waitForGameView: true);
            }
            catch (Exception ex)
            {
                error = ex.Message;
                Debug.LogException(ex);
            }
        }

        void Update()
        {
            if (!cinematic || run == null) return;
            if (startup == StartupPhase.AwaitingPaint) return;
            if (startup == StartupPhase.Painted) BeginPlayback();
            if (pendingCue != null && Clock >= cueTime)
            {
                sound.Play(pendingCue, voice.clip ? .6f : 1f);
                pendingCue = null;
            }
            double elapsed = ShotElapsed;
            if (elapsed >= duration)
            {
                FinishShot();
                if (!cinematic) UpdateFilmFrame(duration, true);
            }
            else UpdateFilmFrame(elapsed, false);
        }

        void FinishShot()
        {
            bool returning = run.Mode == StoryMode.Result && (run.Selected.resume || run.Selected.next == "inspect");
            run.AdvanceShot();
            if (returning && run.Mode == StoryMode.Choice) ReadArt(run.CurrentScene.art, run.CurrentScene.frameMs);
            switch (run.Mode)
            {
                case StoryMode.Choice:
                case StoryMode.Fail:
                case StoryMode.Complete:
                    if (run.Mode == StoryMode.Complete)
                    {
                        voice.clip = Resources.Load<AudioClip>("Audio/ending_music");
                        voice.loop = true;
                        voice.Play();
                    }
                    if (run.Mode == StoryMode.Fail)
                    {
                        failStarted = Clock;

                    }
                    cinematic = false;
                    pendingCue = null;
                    ResetFocus();
                    break;
                default: StartShot(); break;
            }
        }

        // The timeline includes actual audio length, including when muted, so subtitles stay in sync.
        void StartShot(bool waitForGameView = false)
        {
            voice.loop = false;
            cinematic = true;
            showMap = false;
            var sequence = run.Sequence;
            shot = run.Shot;
            fallbackText = run.Mode == StoryMode.Approach ? run.CurrentScene.prompt : shot.text;
            string art = First(shot.art, sequence.art, run.CurrentScene.art);
            int frameMs = shot.frameMs > 0 ? shot.frameMs : sequence.frameMs;
            ReadArt(art, frameMs);
            bool opening = run.BeatIndex == 0;
            string voiceName = First(shot.voice, opening ? sequence.voice : null);
            string cue = First(shot.cue, opening ? sequence.cue : null);
            voice.Stop();
            voice.clip = string.IsNullOrEmpty(voiceName) ? null : Resources.Load<AudioClip>("Audio/" + voiceName);
            float voiceSeconds = voice.clip ? voice.clip.length : 0f;
            float autoSeconds = Mathf.Max(2f, 0.65f + CountWords(fallbackText) / 3.3f, frames.Count * frameSeconds);
            if (filmInfo != null) autoSeconds = Mathf.Max(autoSeconds, filmInfo.durationMs / 1000f);
            if (shot.captions != null && shot.captions.Length > 0)
            {
                var last = shot.captions[shot.captions.Length - 1];
                autoSeconds = Mathf.Max(autoSeconds, last.atMs / 1000f + 0.4f + CountWords(last.text) / 3.3f);
            }
            duration = Mathf.Max(shot.durationMs > 0 ? shot.durationMs / 1000f : autoSeconds, voiceSeconds);
            if (run.Mode == StoryMode.Result && run.Selected.next == "retry" &&
                run.BeatIndex == Mathf.Max(0, (run.Selected.beats?.Length ?? 0) - 1))
                duration += 1f;
            cueDelayMs = string.IsNullOrEmpty(shot.cue) && opening && shot != sequence ? sequence.cueAtMs : shot.cueAtMs;
            UpdateFilmFrame(0, false);
            pendingCue = cue;
            if (waitForGameView) startup = StartupPhase.AwaitingPaint;
            else BeginPlayback();
            if (run.Mode == StoryMode.Approach) StoreProgress();
            ResetFocus();
        }

        void BeginPlayback()
        {
            startup = StartupPhase.Running;
            started = Clock;
            cueTime = started + cueDelayMs / 1000.0;
            if (voice.clip) voice.Play();
            if (cueDelayMs == 0) { sound.Play(pendingCue, voice.clip ? .6f : 1f); pendingCue = null; }
        }

        static int CountWords(string line) => string.IsNullOrWhiteSpace(line)
            ? 0 : line.Split((char[])null, StringSplitOptions.RemoveEmptyEntries).Length;

        static string First(string first, string second, string third = null)
        {
            if (!string.IsNullOrWhiteSpace(first)) return first;
            return !string.IsNullOrWhiteSpace(second) ? second : third;
        }

        void ReadArt(string key, int interval)
        {
            frameSeconds = interval > 0 ? interval / 1000f : 0.3f;
            if (artId == key) return;
            artId = key;
            ReleasePages();
            filmInfo = films.Find(key);
            frames.Clear();
            hold = null;
            if (string.IsNullOrEmpty(key)) return;
            film = Resources.Load<Texture2D>("Art/" + FilmManifest.PageName(key, 0));
            filmPage = film ? 0 : -1;
            if (film) return;
            LoadFallbackArt();
        }

        void LoadFallbackArt()
        {
            hold = Picture(artId);
            for (int i = 1; ; i++)
            {
                var frame = Picture(artId + "_" + i.ToString("D2"));
                if (!frame) break;
                frames.Add(frame);
            }
            if (!hold && frames.Count == 0)
                Debug.LogWarning("No 2D illustration for Art/" + artId +
                    ". Check the file's Texture Shape and its Resources path.");
        }

        void ReleasePages()
        {
            if (nextPage != null)
            {
                // A skip/revisit may abandon the sole look-ahead request before it finishes.
                // Collect it now so repeated navigation cannot leave pending sheets in memory.
                var unused = nextPage.asset as Texture2D;
                if (unused && unused != film) Resources.UnloadAsset(unused);
                nextPage = null;
            }
            if (film) Resources.UnloadAsset(film);
            film = null;
            filmPage = -1;
        }

        void OnDestroy() => ReleasePages();

        void UpdateFilmFrame(double elapsed, bool frozen)
        {
            if (!film) return;
            int cells = films.FramesPerPage;
            int count = filmInfo == null ? cells : filmInfo.frameCount;
            // Original one-sheet projects retain their authored shot timing.
            int frame = frozen ? count - 1 : filmInfo != null ? films.FrameAt(elapsed, count) :
                Mathf.Clamp((int)Math.Floor(elapsed * cells / duration), 0, cells - 1);
            if (filmInfo != null)
            {
                frame = filmInfo.CelAt(frame);
                count = filmInfo.StoredCount;
            }
            int page = frame / cells;
            if (filmPage != page)
            {
                Texture2D incoming = null;
                if (nextPage != null)
                {
                    var prefetched = nextPage.asset as Texture2D;
                    if (page == filmPage + 1) incoming = prefetched;
                    else if (prefetched && prefetched != film) Resources.UnloadAsset(prefetched);
                    nextPage = null;
                }
                if (!incoming) incoming = Resources.Load<Texture2D>("Art/" + FilmManifest.PageName(artId, page));
                if (!incoming)
                {
                    Debug.LogWarning("Missing Art/" + FilmManifest.PageName(artId, page) +
                        ". Using the original shot art for " + artId + ".");
                    ReleasePages();
                    LoadFallbackArt();
                    return;
                }
                Resources.UnloadAsset(film);
                film = incoming;
                filmPage = page;
            }
            gridFrame = frame % cells;
            if (!frozen && nextPage == null && (page + 1) * cells < count)
                nextPage = Resources.LoadAsync<Texture2D>("Art/" + FilmManifest.PageName(artId, page + 1));
        }

        Texture2D Picture(string key)
        {
            if (string.IsNullOrWhiteSpace(key)) return null;
            if (!pictures.TryGetValue(key, out var picture))
            {
                picture = Resources.Load<Texture2D>("Art/" + key);
                pictures[key] = picture;
            }
            return picture;
        }

        void StoreProgress()
        {
            PlayerPrefs.SetString(CollectionKey, run.SaveCollection());
            PlayerPrefs.Save();
        }

        void Choose(int index)
        {
            if (!run.Available(index)) return;
            run.Choose(index);
            var choice = run.Selected;
            sound.Play(First(choice.selectCue, "option_" + choice.art));
            StoreProgress();
            StartShot();
        }

        void SkipIntro()
        {
            if (run.Mode != StoryMode.Intro) return;
            effects.Stop();
            run.SkipIntro();
            StartShot();
        }

        void Revisit(int scene)
        {
            if (!run.IsVisited(scene)) return;
            run.Revisit(scene);
            showMap = false;
            cinematic = false;
            pendingCue = null;
            voice.Stop();
            voice.loop = false;
            ReadArt(run.CurrentScene.art, run.CurrentScene.frameMs);
            UpdateFilmFrame(0, true);
            ResetFocus();
        }

        void ReplayOrRetry()
        {
            if (run.Mode == StoryMode.Fail) Revisit(run.SceneNumber);
            else if (run.Mode == StoryMode.Complete)
            {
                run.Replay();
                StartShot();
            }
        }

        void ToggleMap()
        {
            if (run.Mode != StoryMode.Fail && run.Mode != StoryMode.Complete) return;
            showMap = !showMap;
            mapFocus = run.SceneNumber;
            mapScroll = new Vector2(0, Mathf.Max(0, mapFocus * 88f - 180f));
            ResetFocus();
        }

        void ResetFocus()
        {
            keyboardChoice = hover = -1;
            pointerMoved = false;
        }

        void ToggleCaptions()
        {
            captionsEnabled = !captionsEnabled;
            PlayerPrefs.SetInt(CaptionsKey, captionsEnabled ? 1 : 0);
            PlayerPrefs.Save();
        }

        void ToggleSound()
        {
            effects.mute = voice.mute = !effects.mute;
            PlayerPrefs.SetInt(MuteKey, effects.mute ? 1 : 0);
            PlayerPrefs.Save();
        }

        void OnGUI()
        {
            if (type == null)
                type = new GUIStyle(GUI.skin.label) { font = font, wordWrap = true, richText = false,
                    clipping = TextClipping.Clip, padding = new RectOffset(), margin = new RectOffset() };
            var original = GUI.matrix;
            float scale = Mathf.Min(Screen.width / Width, Screen.height / Height);
            if (scale <= 0) return;
            GUI.matrix = Matrix4x4.TRS(new Vector3((Screen.width - Width * scale) / 2,
                (Screen.height - Height * scale) / 2, 0), Quaternion.identity, new Vector3(scale, scale, 1));
            try
            {
                Box(new Rect(0, 0, Width, Height), Night);
                if (error != null) { Label(new Rect(80, 110, 1100, 420), error, 30, Paper); return; }
                if (run == null) return;
                Keys();
                var mouse = Event.current.mousePosition;
                if ((mouse - pointer).sqrMagnitude > 2f)
                {
                    pointer = mouse;
                    pointerMoved = true;
                    keyboardChoice = -1;
                }
                if (showMap) { DrawMap(); return; }
                DrawStage();
                // Editor initialization can take seconds before it presents the first frame.
                // Only arm the opening clock after a real draw; Update remains paused with the editor.
                if (startup == StartupPhase.AwaitingPaint && Event.current.type == EventType.Repaint)
                    startup = StartupPhase.Painted;
                DrawHeader();
                if (run.Mode == StoryMode.Result && run.BeatIndex == 0 && run.OverrideNotice != null && ShotElapsed < 2.4)
                {
                    Box(new Rect(236, 78, 808, 54), Ink);
                    Label(new Rect(242, 80, 796, 48), "VISION OVERRIDE   " + run.OverrideNotice, 22, Amber, true, TextAnchor.MiddleCenter, 16);
                }
                if (run.Mode == StoryMode.Choice) DrawChoices();
                else if (run.Mode == StoryMode.Fail || run.Mode == StoryMode.Complete) DrawOutcome();
                else if (captionsEnabled) DrawSubtitles();
            }
            finally { GUI.matrix = original; }
        }

        void DrawStage()
        {
            if (film)
            {
                GUI.DrawTextureWithTexCoords(Stage, film, films.UV(gridFrame, film), true);
                return;
            }
            int pose = cinematic ? Mathf.Max(0, (int)(ShotElapsed / frameSeconds)) : frames.Count;
            var image = pose < frames.Count ? frames[pose] : hold;
            if (!image && frames.Count > 0) image = frames[frames.Count - 1];
            if (image) GUI.DrawTexture(Stage, image, ScaleMode.ScaleToFit, true);
            else Label(Stage, "Missing 2D artwork: " + artId, 25, Dim, false, TextAnchor.MiddleCenter);
        }

        void DrawHeader()
        {
            bool intro = run.Mode == StoryMode.Intro;
            Label(new Rect(34, 0, 560, 64), book.title, 28, Paper, true);
            int x = intro ? 732 : 947;
            if (Button(new Rect(x, 13, 148, 38), captionsEnabled ? "CC  On  [C]" : "CC  Off  [C]")) ToggleCaptions();
            if (Button(new Rect(x + 157, 13, 159, 38), effects.mute ? "Sound off  [M]" : "Sound on  [M]")) ToggleSound();
            if (intro && Button(new Rect(1064, 13, 182, 38), "Skip intro", true)) SkipIntro();
        }

        void DrawSubtitles()
        {
            string line = fallbackText;
            var track = shot.captions;
            if (track != null && track.Length > 0)
            {
                line = "";
                double ms = ShotElapsed * 1000;
                foreach (var caption in track)
                {
                    if (caption.atMs > ms) break;
                    line = caption.text;
                }
            }
            Label(new Rect(58, Stage.yMax + 2, Width - 116, Height - Stage.yMax - 6),
                line, 29, Paper, false, TextAnchor.MiddleCenter, 19);
        }

        void DrawChoices()
        {
            Box(Stage, new Color(0.06f, 0.08f, 0.09f, 0.70f));
            var scene = run.CurrentScene;
            Label(new Rect(42, 97, Width - 84, 47), scene.title, 33, Paper, true, TextAnchor.MiddleCenter);
            int active = keyboardChoice;
            for (int i = 0; i < scene.choices.Length; i++)
                if (pointerMoved && ChoiceRect(scene.choices.Length, i).Contains(Event.current.mousePosition)) active = i;
            if (active != hover)
            {
                hover = active;
                hoveredAt = Clock;
                if (hover >= 0)
                {
                    var choice = scene.choices[hover];
                    sound.Play(First(choice.hoverCue, "hint_" + choice.art), 0.5f);
                }
            }
            for (int i = 0; i < scene.choices.Length; i++)
            {
                var choice = scene.choices[i];
                Rect target = ChoiceRect(scene.choices.Length, i);
                bool hot = i == hover;
                string icon = First(choice.icon, "option_" + choice.art);
                var image = Picture(icon);
                if (hot)
                {
                    int pose = 1 + (int)((Clock - hoveredAt) / 0.095);
                    if (pose >= 1 && pose <= 4) image = Picture(icon + "_" + pose.ToString("D2")) ?? image;
                }
                var img = new Rect(target.center.x - 86, target.y + 3, 172, 129);
                if (!image) image = Picture(choice.art);
                if (image) GUI.DrawTexture(img, image, ScaleMode.ScaleToFit);
                Color accent = hot ? Amber : Paper;
                var tag = new Rect(target.x, target.y + 133, target.width, 54);
                Box(tag, accent);
                Box(new Rect(tag.x + 2, tag.y + 2, tag.width - 4, tag.height - 4), hot ? Amber : Ink);
                Label(tag, choice.label, 25, hot ? Ink : Paper, true, TextAnchor.MiddleCenter, 16);
                Label(new Rect(target.x, target.y + 188, target.width, 28), !run.Available(i) ? "Investigate first" : run.IsViewed(run.SceneNumber, i) ? "Seen  [" + (i + 1) + "]" : "[" + (i + 1) + "]",
                    16, accent, false, TextAnchor.MiddleCenter);
                if (GUI.Button(target, GUIContent.none, GUIStyle.none)) { Choose(i); return; }
            }
            string hint = !string.IsNullOrEmpty(scene.objective) ? scene.objective : active >= 0 ? scene.choices[active].hover : "Choose an action  /  Click or press a number";
            Label(new Rect(40, 629, 1200, 63), hint, 23, Paper, false, TextAnchor.MiddleCenter);
        }

        static Rect ChoiceRect(int count, int index)
        {
            float x = count == 1 ? 640 : count == 2 ? 408 + index * 464 : 237 + index * 403;
            // A shallow arc keeps the frozen action visible between choices.
            float y = count == 3 && index == 1 ? 221 : 283;
            return new Rect(x - 150, y, 300, 218);
        }

        void DrawOutcome()
        {
            Color previous = GUI.color;
            try { DrawOutcomeContents(); }
            finally { GUI.color = previous; }
        }

        void DrawResultPlate(float opacity)
        {
            var plate = Picture(artId + "_result");
            if (!plate) { Box(Stage, new Color(.06f, .09f, .13f, .76f * opacity)); return; }
            var previous = GUI.color;
            GUI.color = new Color(1, 1, 1, opacity);
            GUI.DrawTexture(Stage, plate, ScaleMode.StretchToFill, true);
            GUI.color = previous;
        }

        void DrawOutcomeContents()
        {
            bool fail = run.Mode == StoryMode.Fail;
            if (fail)
            {
                float age = (float)(Clock - failStarted);
                float wash = Mathf.SmoothStep(0, 1, age / .13f);
                DrawResultPlate(wash);
                float reveal = Mathf.SmoothStep(0, 1, (age - .035f) / .14f);
                GUI.color = new Color(1, 1, 1, reveal);
                var stamp = new Rect(160, 80, 960, 165);
                var saved = GUI.matrix;
                GUIUtility.RotateAroundPivot(-5f + reveal, stamp.center);
                GUIUtility.ScaleAroundPivot(Vector2.one * Mathf.Lerp(1.045f, 1, reveal), stamp.center);
                Box(new Rect(482, 99, 316, 3), Red);
                Box(new Rect(482, 229, 316, 3), Red);
                Box(new Rect(482, 99, 3, 133), Red);
                Box(new Rect(795, 99, 3, 133), Red);
                for (int i = 0; i < 8; i++)
                {
                    float angle = i * Mathf.PI / 4f;
                    var edge = stamp;
                    edge.position += new Vector2(4f * Mathf.Cos(angle), 2f + 4f * Mathf.Sin(angle));
                    Label(edge, "FAIL", 129, Ink, true, TextAnchor.MiddleCenter);
                }
                Label(stamp, "FAIL", 129, new Color32(255, 72, 67, 255), true, TextAnchor.MiddleCenter);
                GUI.matrix = saved;
                if (age < .12f) return;
                GUI.color = new Color(1, 1, 1, Mathf.SmoothStep(0, 1, (age - .12f) / .11f));
                Box(new Rect(103, 245, Width - 206, 137), new Color(.07f, .08f, .09f, .69f));
            }
            else
            {
                DrawResultPlate(1f);
                Label(new Rect(70, 110, 1140, 130), "THE END", 84, Amber, true, TextAnchor.MiddleCenter);
            }
            Label(new Rect(70, 235, 1140, 65), fail ? run.Selected.title.ToUpperInvariant() : book.ending.title,
                37, Paper, true, TextAnchor.MiddleCenter);
            if (fail)
                Label(new Rect(136, 300, Width - 272, 80), run.Selected.text, 25, Paper,
                    false, TextAnchor.MiddleCenter, 18);
            if (Button(new Rect(337, 401, 291, 64), fail ? "Retry this choice  [R]" : "Play again  [R]", true))
            { ReplayOrRetry(); return; }
            if (Button(new Rect(650, 401, 291, 64), "Map  [Tab]")) ToggleMap();
        }

        void DrawMap()
        {
            Label(new Rect(61, 35, 800, 62), "Scene map", 47, Paper, true);
            Label(new Rect(64, 100, 1150, 37), "Revisit a scene to discover another choice.", 23, Dim);
            if (Button(new Rect(1025, 51, 183, 42), "Back  [Esc]")) { ToggleMap(); return; }
            float contentHeight = book.scenes.Length * 88f;
            bool scrolls = contentHeight > 420;
            mapScroll = GUI.BeginScrollView(new Rect(64, 168, 1154, 420), mapScroll,
                new Rect(0, 0, scrolls ? 1122 : 1140, contentHeight), false, scrolls);
            int chosenLevel = -1;
            for (int i = 0; i < book.scenes.Length; i++)
            {
                var scene = book.scenes[i];
                var row = new Rect(68, i * 88 + 1, scrolls ? 1043 : 1068, 78);
                bool known = run.IsVisited(i);
                bool hot = known && (row.Contains(Event.current.mousePosition) || mapFocus == i);
                bool here = i == run.SceneNumber;
                const float railX = 26;
                if (i > 0)
                    Box(new Rect(railX, row.y - 10, 3, 48), known ? Amber : Dim);
                if (i < book.scenes.Length - 1)
                    Box(new Rect(railX, row.y + 38, 3, 40), run.IsVisited(i + 1) ? Amber : Dim);
                Box(new Rect(railX, row.y + 38, row.x - railX, 3), known ? Amber : Dim);
                var marker = new Rect(railX - 21, row.center.y - 19, 45, 38);
                Box(marker, known ? Amber : Dim);
                Label(marker, (i + 1).ToString("D2"), 20, Ink, true, TextAnchor.MiddleCenter);
                Box(row, hot ? Amber : new Color32(52, 62, 64, 255));
                Box(new Rect(row.x + 2, row.y + 2, row.width - 4, row.height - 4), Ink);
                if (here)
                    Label(new Rect(90, row.y + 5, 360, 24), "CURRENT SCENE", 14, Amber, true);
                Label(new Rect(90, row.y + (here ? 22 : 4), 383, here ? 50 : 70),
                    known ? scene.title : "Undiscovered", 26, known ? Paper : Dim, true);
                int found = 0;
                float slotWidth = 389f / scene.choices.Length;
                for (int j = 0; j < scene.choices.Length; j++)
                {
                    bool seen = run.IsViewed(i, j);
                    if (seen) found++;
                    string icon = First(scene.choices[j].icon, "option_" + scene.choices[j].art);
                    var slot = new Rect(490 + j * slotWidth, row.y + 3, slotWidth, seen ? 47 : 67);
                    var tex = seen ? Picture(icon) : null;
                    if (tex) GUI.DrawTexture(slot, tex, ScaleMode.ScaleToFit);
                    else Label(slot, seen ? scene.choices[j].label : "?", seen ? 14 : 25, seen ? Paper : Dim,
                        false, TextAnchor.MiddleCenter);
                    if (seen)
                    {
                        bool lost = scene.choices[j].next == "retry";
                        Label(new Rect(slot.x, row.y + 50, slot.width, 23),
                            lost ? "FAIL" : "ONWARD", 13, lost ? Red : Amber, true, TextAnchor.MiddleCenter);
                    }
                }
                Label(new Rect(898, row.y + 4, 213, 70), found + " / " + scene.choices.Length + " found",
                    23, known ? Paper : Dim, false, TextAnchor.MiddleRight);
                if (known && GUI.Button(row, GUIContent.none, GUIStyle.none)) chosenLevel = i;
            }
            GUI.EndScrollView();
            if (chosenLevel >= 0) { Revisit(chosenLevel); return; }
            Label(new Rect(64, 605, 1136, 49), "Click a discovered scene, or use the arrow keys and Enter.",
                19, Dim, false, TextAnchor.MiddleLeft);
        }

        static void Box(Rect area, Color color)
        {
            var previous = GUI.color;
            GUI.color = previous * color;
            GUI.DrawTexture(area, Texture2D.whiteTexture);
            GUI.color = previous;
        }

        void Label(Rect rect, string words, int size, Color color, bool bold = false,
            TextAnchor anchor = TextAnchor.MiddleLeft, int minimum = 0)
        {
            if (string.IsNullOrEmpty(words)) return;
            type.fontSize = size;
            type.fontStyle = bold ? FontStyle.Bold : FontStyle.Normal;
            type.normal.textColor = color;
            type.alignment = anchor;
            var content = new GUIContent(words);
            while (minimum > 0 && type.fontSize > minimum && type.CalcHeight(content, rect.width) > rect.height)
                type.fontSize--;
            GUI.Label(rect, content, type);
        }

        bool Button(Rect rect, string text, bool primary = false)
        {
            bool hot = rect.Contains(Event.current.mousePosition);
            Box(rect, hot || primary ? Amber : new Color32(68, 78, 79, 255));
            if (!hot && !primary) Box(new Rect(rect.x + 1, rect.y + 1, rect.width - 2, rect.height - 2), Ink);
            Label(rect, text, rect.height >= 60 ? 23 : 17, hot || primary ? Ink : Paper, true, TextAnchor.MiddleCenter);
            return GUI.Button(rect, GUIContent.none, GUIStyle.none);
        }

        void Keys()
        {
            var e = Event.current;
            if (e.type != EventType.KeyDown) return;
            var key = e.keyCode;
            bool enter = key == KeyCode.Return || key == KeyCode.KeypadEnter || key == KeyCode.Space;
            if (key == KeyCode.M) ToggleSound();
            else if (key == KeyCode.C) ToggleCaptions();
            else if (showMap)
            {
                if (key == KeyCode.Escape || key == KeyCode.Tab) ToggleMap();
                else if (enter) Revisit(mapFocus);
                else if (key == KeyCode.UpArrow || key == KeyCode.DownArrow)
                    MoveMapFocus(key == KeyCode.DownArrow ? 1 : -1);
                else return;
            }
            else if (run.Mode == StoryMode.Intro && key == KeyCode.Escape) SkipIntro();
            else if (run.Mode == StoryMode.Choice)
            {
                int count = run.CurrentScene.choices.Length;
                int digit = key >= KeyCode.Keypad1 && key <= KeyCode.Keypad3
                    ? (int)key - (int)KeyCode.Keypad1 : (int)key - (int)KeyCode.Alpha1;
                if (digit >= 0 && digit < count) Choose(digit);
                else if (key == KeyCode.LeftArrow || key == KeyCode.RightArrow || key == KeyCode.Tab)
                {
                    int step = key == KeyCode.LeftArrow || (key == KeyCode.Tab && e.shift) ? -1 : 1;
                    keyboardChoice = keyboardChoice < 0 ? (step > 0 ? 0 : count - 1) : (keyboardChoice + step + count) % count;
                    pointerMoved = false;
                }
                else if (enter && keyboardChoice >= 0) Choose(keyboardChoice);
                else return;
            }
            else if (run.Mode == StoryMode.Fail || run.Mode == StoryMode.Complete)
            {
                if (key == KeyCode.R || enter) ReplayOrRetry();
                else if (key == KeyCode.Tab) ToggleMap();
                else return;
            }
            else return;
            e.Use();
        }

        void MoveMapFocus(int delta)
        {
            int count = book.scenes.Length;
            for (int i = 0; i < count; i++)
            {
                mapFocus = (mapFocus + delta + count) % count;
                if (run.IsVisited(mapFocus)) break;
            }
            mapScroll.y = Mathf.Clamp(mapScroll.y, Mathf.Max(0, (mapFocus + 1) * 88 - 420), mapFocus * 88);
        }
    }
}
