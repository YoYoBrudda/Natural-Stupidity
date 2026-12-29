# Natural Stupidity

**[Play on itch.io](https://yoyobrudda.itch.io/natural-stupidity)** · Complete · Unity and C# · Third place, Duke DPAD Fall Game Jam

I led a team through a 48-hour game jam to make a comedy about art theft. My favorite question after a playthrough is, "Wait, what if I'd picked the other one?" We gave players eight endings to find.

## How a choice turns into an ending

Start in [StoryRun.cs](StoryRun.cs). `Choose` records the selected option. `AdvanceShot` plays out the result, then decides whether to retry, inspect the scene again, move on or end the story. `Revisit` checks whether the player has already reached a scene before sending them back.

[JamGame.cs](JamGame.cs) connects the story to the Unity interface. [JamStoryEditor.cs](JamStoryEditor.cs) contains the editor tooling.

These are selected source files. The playable build is on itch.io. Team artwork, audio and the Unity project assets are excluded.
