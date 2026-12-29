using System;
using System.Collections.Generic;
using UnityEngine;

namespace NaturalStupidity
{
    [Serializable]
    public sealed class StoryCaption
    {
        public int atMs;
        public string text;
    }

    // Cards, approach shots and individual animation beats use the same timing fields.
    [Serializable]
    public class StoryShot
    {
        public string text, art, cue, voice;
        public int frameMs, durationMs, cueAtMs;
        public StoryCaption[] captions;
    }

    [Serializable] public sealed class StoryBeat : StoryShot { }

    [Serializable]
    public sealed class StoryCard : StoryShot
    {
        public string title;
        public StoryBeat[] beats;
    }

    [Serializable]
    public sealed class StoryChoice : StoryShot
    {
        public string id, label, hover, icon, hoverCue, selectCue, title, next, redirectTo, opens;
        public bool resume;
        public StoryBeat[] beats;
    }

    [Serializable]
    public sealed class StoryScene : StoryShot
    {
        public string id, title, prompt, sign, set, objective;
        public bool requiresClue;
        public StoryChoice[] choices;
    }

    [Serializable]
    public sealed class StoryBook
    {
        public string title;
        public StoryCard intro, ending;
        public StoryScene[] scenes;

        public static StoryBook Parse(string json)
        {
            var book = JsonUtility.FromJson<StoryBook>(json);
            if (book == null || book.intro == null || book.ending == null ||
                book.scenes == null || book.scenes.Length == 0)
                throw new FormatException("story.json needs an intro, at least one scene, and an ending.");

            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var scene in book.scenes)
            {
                if (scene == null || string.IsNullOrWhiteSpace(scene.id) ||
                    scene.id == "retry" || scene.id == "ending" || !ids.Add(scene.id))
                    throw new FormatException("Each scene needs a unique ID other than retry or ending.");
                if (scene.choices == null || scene.choices.Length < 1 || scene.choices.Length > 3)
                    throw new FormatException(scene.id + " needs one to three choices.");
                CheckShot(scene, scene.id);
            }
            CheckSequence(book.intro, book.intro.beats, "Intro");
            CheckSequence(book.ending, book.ending.beats, "Ending");
            foreach (var scene in book.scenes)
                foreach (var choice in scene.choices)
                {
                    if (choice == null || string.IsNullOrWhiteSpace(choice.label) ||
                        (choice.next != "retry" && choice.next != "ending" && choice.next != "inspect" && !ids.Contains(choice.next)))
                        throw new FormatException("Check the choice labels and destinations in " + scene.id + ".");
                    if (!string.IsNullOrEmpty(choice.opens) && !ids.Contains(choice.opens))
                        throw new FormatException("Unknown investigation in " + scene.id);
                    if (!string.IsNullOrEmpty(choice.redirectTo) && !Array.Exists(scene.choices, c => c != null && c.id == choice.redirectTo))
                        throw new FormatException("Unknown override target in " + scene.id);
                    CheckSequence(choice, choice.beats, scene.id + " / " + choice.label);
                }
            return book;
        }

        static void CheckSequence(StoryShot parent, StoryBeat[] beats, string screen)
        {
            CheckShot(parent, screen);
            if (beats == null) return;
            for (int i = 0; i < beats.Length; i++) CheckShot(beats[i], screen + ", beat " + (i + 1));
        }

        static void CheckShot(StoryShot shot, string name)
        {
            if (shot == null || shot.frameMs < 0 || shot.durationMs < 0 || shot.cueAtMs < 0)
                throw new FormatException(name + " needs valid nonnegative timings.");
            if (shot.captions == null) return;
            int last = 0;
            foreach (var caption in shot.captions)
            {
                if (caption == null || caption.atMs < last)
                    throw new FormatException(name + " needs captions in time order.");
                last = caption.atMs;
            }
        }
    }

    public enum StoryMode { Intro, Approach, Choice, Result, Fail, Ending, Complete }

    public sealed class StoryRun
    {
        readonly StoryBook book;
        readonly Dictionary<string, int> sceneIndices = new Dictionary<string, int>(StringComparer.Ordinal);
        readonly HashSet<string> visited = new HashSet<string>(StringComparer.Ordinal);
        readonly HashSet<string> viewed = new HashSet<string>(StringComparer.Ordinal);

        [Serializable]
        class Collection
        {
            public string[] scenes, options;
        }

        public StoryMode Mode { get; private set; } = StoryMode.Intro;
        public int SceneNumber { get; private set; }
        public StoryScene CurrentScene => book.scenes[SceneNumber];
        public StoryChoice Selected { get; private set; }
        public int BeatIndex { get; private set; }

        StoryBeat[] Beats => Mode == StoryMode.Intro ? book.intro.beats :
            Mode == StoryMode.Ending ? book.ending.beats : Mode == StoryMode.Result ? Selected.beats : null;
        public StoryShot Sequence
        {
            get
            {
                switch (Mode)
                {
                    case StoryMode.Intro: return book.intro;
                    case StoryMode.Ending:
                    case StoryMode.Complete: return book.ending;
                    case StoryMode.Result:
                    case StoryMode.Fail: return Selected;
                    default: return CurrentScene;
                }
            }
        }
        public StoryShot Shot => Beats != null && Beats.Length > 0 ? Beats[BeatIndex] : Sequence;

        public StoryRun(StoryBook book, string saved = null)
        {
            this.book = book;
            for (int i = 0; i < book.scenes.Length; i++) sceneIndices.Add(book.scenes[i].id, i);
            if (string.IsNullOrEmpty(saved)) return;
            try
            {
                var collection = JsonUtility.FromJson<Collection>(saved);
                if (collection?.scenes != null)
                    foreach (string id in collection.scenes)
                        if (id != null && sceneIndices.ContainsKey(id)) visited.Add(id);
                if (collection?.options != null) viewed.UnionWith(collection.options);
            }
            catch (ArgumentException) { /* A damaged local collection never blocks a new run. */ }
        }

        public bool IsVisited(int level) => visited.Contains(book.scenes[level].id);
        public bool IsViewed(int level, int index) => viewed.Contains(OptionKey(level, index));

        string OptionKey(int level, int index)
        {
            var scene = book.scenes[level];
            var choice = scene.choices[index];
            string key = !string.IsNullOrWhiteSpace(choice.id) ? choice.id :
                !string.IsNullOrWhiteSpace(choice.art) ? choice.art : choice.label;
            return scene.id + "/" + key;
        }

        public string SaveCollection() => JsonUtility.ToJson(new Collection {
            scenes = new List<string>(visited).ToArray(), options = new List<string>(viewed).ToArray()
        });

        readonly HashSet<string> intercepted = new HashSet<string>();
        public string OverrideNotice { get; private set; }

        public bool Available(int index)
        {
            var scene = CurrentScene;
            if (!scene.requiresClue || scene.choices[index].next == "inspect") return true;
            for (int i = 0; i < scene.choices.Length; i++)
                if (scene.choices[i].next == "inspect" && IsViewed(SceneNumber, i)) return true;
            return false;
        }

        public void Choose(int index)
        {
            if (Mode != StoryMode.Choice || index < 0 || index >= CurrentScene.choices.Length) return;
            if (!Available(index)) return;
            var requested = CurrentScene.choices[index];
            OverrideNotice = null;
            if (!string.IsNullOrEmpty(requested.redirectTo) && intercepted.Add(OptionKey(SceneNumber, index)))
            {
                int target = Array.FindIndex(CurrentScene.choices, c => c.id == requested.redirectTo);
                if (target >= 0)
                {
                    index = target;
                    OverrideNotice = requested.label + "  >  " + CurrentScene.choices[index].label;
                }
            }
            viewed.Add(OptionKey(SceneNumber, index));
            Selected = CurrentScene.choices[index];
            Mode = StoryMode.Result;
            BeatIndex = 0;
        }

        public void SkipIntro()
        {
            if (Mode == StoryMode.Intro) EnterScene(0, true);
        }

        public void AdvanceShot()
        {
            if (Beats != null && BeatIndex + 1 < Beats.Length) { BeatIndex++; return; }
            BeatIndex = 0;
            switch (Mode)
            {
                case StoryMode.Intro: EnterScene(0, true); break;
                case StoryMode.Approach: Mode = StoryMode.Choice; break;
                case StoryMode.Result:
                    if (Selected.next == "retry") Mode = StoryMode.Fail;
                    else if (!string.IsNullOrEmpty(Selected.opens)) EnterScene(sceneIndices[Selected.opens], true);
                    else if (Selected.next == "inspect") EnterScene(SceneNumber, false);
                    else if (Selected.next == "ending") Mode = StoryMode.Ending;
                    else EnterScene(sceneIndices[Selected.next], !Selected.resume);
                    break;
                case StoryMode.Ending: Mode = StoryMode.Complete; break;
            }
        }

        public void Revisit(int scene)
        {
            if (scene >= 0 && scene < book.scenes.Length && IsVisited(scene)) EnterScene(scene, false);
        }

        void EnterScene(int scene, bool playApproach)
        {
            SceneNumber = scene;
            visited.Add(CurrentScene.id);
            Selected = null;
            BeatIndex = 0;
            Mode = playApproach ? StoryMode.Approach : StoryMode.Choice;
        }

        public void Replay()
        {
            intercepted.Clear();
            OverrideNotice = null;
            Mode = StoryMode.Intro;
            SceneNumber = 0;
            BeatIndex = 0;
            Selected = null;
        }
    }
}
