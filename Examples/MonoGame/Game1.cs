using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Audio;
using Microsoft.Xna.Framework.Graphics;
using Microsoft.Xna.Framework.Input;
using MeltySynth;
using System.IO;
using System.Collections.Generic;
using System;
using System.Linq;

/// <summary>
/// Music states matching TIE Fighter's iMUSE combat intensity ladder.
/// Ordered by intensity — transitions follow the ladder up or down.
/// </summary>
enum GameMusicState
{
    Patrol,        // INTR — no combat, exploring
    Political,     // POL — calm Imperial atmosphere
    Confrontation, // CONF — active dogfight
    Rebel,         // REB — fighting Rebel ships (variant of Confrontation)
    Panic,         // PANIC — overwhelmed, shields critical
    Climax,        // CLIM — peak battle intensity
    Trooper,       // TRO — Imperial March (special, uses IN/OUT bridges)
    Failing,       // FAIL — mission in danger (special, uses IN/OUT bridges)
    Success,       // SUCC — victory sting (terminal)
}

/// <summary>
/// A group of MIDI segments that play randomly within a music state,
/// with optional IN/OUT bridge tracks for entering/leaving the state.
/// </summary>
class MusicStateGroup
{
    public GameMusicState State { get; }
    public string Label { get; }
    public Color Color { get; }
    public List<MusicTrack> Segments { get; } = new();
    public MusicTrack BridgeIn { get; set; }
    public MusicTrack BridgeOut { get; set; }

    public MusicStateGroup(GameMusicState state, string label, Color color)
    {
        State = state;
        Label = label;
        Color = color;
    }
}

public class Game1 : Game
{
    private GraphicsDeviceManager graphics;
    private SpriteBatch spriteBatch;
    private SpriteFont debugFont;
    private Texture2D tieFighterTexture;

    private MidiDynamicPlayer dynamicPlayer;
    private SoundFont soundFont;

    private Dictionary<GameMusicState, MusicStateGroup> musicGroups = new();
    private GameMusicState currentState = GameMusicState.Patrol;
    private GameMusicState previousState = GameMusicState.Patrol;
    private bool inSpecialState = false; // TRO or FAIL (have bridges)

    // Auto mode
    private bool autoMode = false;
    private double nextAutoTransitionTime = 0;
    private Random random = new();

    private KeyboardState previousKeyState;

    // Valid transitions for the intensity ladder
    static readonly Dictionary<GameMusicState, GameMusicState[]> ValidEscalations = new()
    {
        { GameMusicState.Patrol,        new[] { GameMusicState.Confrontation, GameMusicState.Rebel, GameMusicState.Political } },
        { GameMusicState.Political,     new[] { GameMusicState.Confrontation, GameMusicState.Rebel } },
        { GameMusicState.Confrontation, new[] { GameMusicState.Panic } },
        { GameMusicState.Rebel,         new[] { GameMusicState.Panic } },
        { GameMusicState.Panic,         new[] { GameMusicState.Climax } },
        { GameMusicState.Climax,        new[] { GameMusicState.Panic, GameMusicState.Confrontation } },
    };

    static readonly Dictionary<GameMusicState, GameMusicState[]> ValidDeescalations = new()
    {
        { GameMusicState.Climax,        new[] { GameMusicState.Panic, GameMusicState.Confrontation } },
        { GameMusicState.Panic,         new[] { GameMusicState.Confrontation, GameMusicState.Rebel } },
        { GameMusicState.Confrontation, new[] { GameMusicState.Patrol } },
        { GameMusicState.Rebel,         new[] { GameMusicState.Patrol } },
        { GameMusicState.Political,     new[] { GameMusicState.Patrol } },
    };

    public Game1()
    {
        graphics = new GraphicsDeviceManager(this);
        Content.RootDirectory = "Content";
        Window.AllowAltF4 = true;
#if !DEBUG
        IsMouseVisible = false;
        graphics.IsFullScreen = true;
#endif
    }

    protected override void LoadContent()
    {
        spriteBatch = new SpriteBatch(GraphicsDevice);
        debugFont = Content.Load<SpriteFont>("Font/Debug");
        tieFighterTexture = Content.Load<Texture2D>("Textures/tiefighter");

        soundFont = new SoundFont(TitleContainer.OpenStream("Roland SC-55.sf2"));// TimGM6mb.sf2 is a General MIDI SoundFont available under the Creative Commons Attribution 4.0 license: https://www.meltytech.com/downloads/SoundFonts/
        dynamicPlayer = new MidiDynamicPlayer(soundFont);

        // Load all music groups
        LoadMusicGroup(GameMusicState.Patrol,        "INTR",  "Patrol",        Color.CornflowerBlue, 1, 10);
        LoadMusicGroup(GameMusicState.Political,     "POL",   "Political",     Color.MediumPurple,   1, 9);
        LoadMusicGroup(GameMusicState.Confrontation, "CONF",  "Confrontation", Color.Orange,         1, 14);
        LoadMusicGroup(GameMusicState.Rebel,         "REB",   "Rebel",         Color.Salmon,         1, 14);
        LoadMusicGroup(GameMusicState.Panic,         "PANIC", "Panic",         Color.OrangeRed,      1, 12);
        LoadMusicGroup(GameMusicState.Climax,        "CLIM",  "Climax",        Color.Red,            1, 7);
        LoadMusicGroupWithBridges(GameMusicState.Trooper, "TRO", "Trooper",    Color.Gold,           1, 8);
        LoadMusicGroupWithBridges(GameMusicState.Failing, "FAIL", "Failing",   Color.DarkRed,        1, 7);
        LoadMusicGroup(GameMusicState.Success,       "SUCC",  "Success",       Color.LimeGreen,      1, 1);

        // Wire up the queue refill — pick a random segment from the current state's group
        dynamicPlayer.OnQueueLow = (player, playing) =>
        {
            if (player.QueueCount > player.QueueLowThreshold)
                return;

            var group = musicGroups[currentState];

            // Don't queue more for one-shot states (Success) or if we're in a bridge-out
            if (currentState == GameMusicState.Success)
                return;
            if (inSpecialState && playing == group.BridgeOut)
                return;

            if (group.Segments.Count > 0)
            {
                var next = group.Segments[random.Next(group.Segments.Count)];
                player.QueueNext(next);
            }
        };

        dynamicPlayer.OnTrackEnded = (player, endedTrack) =>
        {
            // After bridge-out finishes, return to the previous non-special state
            if (inSpecialState)
            {
                var group = musicGroups[currentState];
                if (endedTrack == group.BridgeOut)
                {
                    inSpecialState = false;
                    TransitionToState(previousState);
                }
            }
        };

        // Start in Patrol state
        TransitionToState(GameMusicState.Patrol, force: true);
    }

    void LoadMusicGroup(GameMusicState state, string prefix, string label, Color color, int from, int to)
    {
        var group = new MusicStateGroup(state, label, color);
        for (int i = from; i <= to; i++)
        {
            var path = Path.Combine(AppContext.BaseDirectory, "Content", "Music", $"{prefix}-{i:D2}.mid");
            if (File.Exists(path))
            {
                var track = dynamicPlayer.AddTrack($"{prefix}-{i:D2}", new MidiFile(path), loop: false);
                group.Segments.Add(track);
            }
            else
            {
                Console.Error.WriteLine($"[LoadMusic] MISSING: {path} (cwd={Directory.GetCurrentDirectory()})");
            }
        }
        Console.Error.WriteLine($"[LoadMusic] {prefix}: loaded {group.Segments.Count} segments");
        musicGroups[state] = group;
    }

    void LoadMusicGroupWithBridges(GameMusicState state, string prefix, string label, Color color, int from, int to)
    {
        LoadMusicGroup(state, prefix, label, color, from, to);
        var group = musicGroups[state];

        var inPath = Path.Combine(AppContext.BaseDirectory, "Content", "Music", $"{prefix}-IN.mid");
        if (File.Exists(inPath))
            group.BridgeIn = dynamicPlayer.AddTrack($"{prefix}-IN", new MidiFile(inPath), loop: false);

        var outPath = Path.Combine(AppContext.BaseDirectory, "Content", "Music", $"{prefix}-OUT.mid");
        if (File.Exists(outPath))
            group.BridgeOut = dynamicPlayer.AddTrack($"{prefix}-OUT", new MidiFile(outPath), loop: false);
    }

    void TransitionToState(GameMusicState newState, bool force = false)
    {
        Console.Error.WriteLine($"[Transition] {currentState} → {newState}, force={force}, inSpecial={inSpecialState}, isPlaying={dynamicPlayer.IsPlaying}");

        if (newState == currentState && !inSpecialState && !force)
        {
            Console.Error.WriteLine($"[Transition] SKIPPED (same state)");
            return;
        }

        var group = musicGroups[newState];
        if (group.Segments.Count == 0)
        {
            Console.Error.WriteLine($"[Transition] SKIPPED (no segments for {newState})");
            return;
        }

        // Remember previous state for returning from special states
        if (newState == GameMusicState.Trooper || newState == GameMusicState.Failing)
        {
            if (!inSpecialState)
                previousState = currentState;
            inSpecialState = true;
        }
        else
        {
            inSpecialState = false;
        }

        currentState = newState;

        // Clear any previously queued tracks
        dynamicPlayer.ClearQueue();

        if (!dynamicPlayer.IsPlaying)
        {
            // Nothing playing — cold start, play immediately
            if (group.BridgeIn != null && inSpecialState)
            {
                Console.Error.WriteLine($"[Transition] COLD START with bridge-in: {group.BridgeIn.Name}");
                dynamicPlayer.Play(group.BridgeIn);
            }
            else
            {
                var first = group.Segments[random.Next(group.Segments.Count)];
                Console.Error.WriteLine($"[Transition] COLD START: Play({first.Name})");
                dynamicPlayer.Play(first);
            }
        }
        else
        {
            // Something is playing — queue the new state so it chains after the current segment finishes
            if (group.BridgeIn != null && inSpecialState)
            {
                Console.Error.WriteLine($"[Transition] QUEUE bridge-in: {group.BridgeIn.Name}");
                dynamicPlayer.QueueNext(group.BridgeIn);
            }
            else
            {
                var next = group.Segments[random.Next(group.Segments.Count)];
                Console.Error.WriteLine($"[Transition] QUEUE: {next.Name}");
                dynamicPlayer.QueueNext(next);
            }
        }
    }

    void ExitSpecialState()
    {
        if (!inSpecialState) return;
        var group = musicGroups[currentState];
        if (group.BridgeOut != null)
        {
            // Queue the bridge-out, then OnTrackEnded will return to previousState
            dynamicPlayer.ClearQueue();
            dynamicPlayer.QueueNext(group.BridgeOut);
        }
        else
        {
            inSpecialState = false;
            TransitionToState(previousState);
        }
    }

    protected override void UnloadContent()
    {
        dynamicPlayer?.Dispose();
    }

    protected override void Update(GameTime gameTime)
    {
        var keyState = Keyboard.GetState();
        double totalTime = gameTime.TotalGameTime.TotalSeconds;

        if (IsKeyPressed(keyState, Keys.Escape))
        {
            Exit();
        }

        // --- Manual state controls ---
        // Intensity ladder keys: 1-6
        if (IsKeyPressed(keyState, Keys.D1)) TransitionToState(GameMusicState.Patrol);
        if (IsKeyPressed(keyState, Keys.D2)) TransitionToState(GameMusicState.Political);
        if (IsKeyPressed(keyState, Keys.D3)) TransitionToState(GameMusicState.Confrontation);
        if (IsKeyPressed(keyState, Keys.D4)) TransitionToState(GameMusicState.Rebel);
        if (IsKeyPressed(keyState, Keys.D5)) TransitionToState(GameMusicState.Panic);
        if (IsKeyPressed(keyState, Keys.D6)) TransitionToState(GameMusicState.Climax);

        // Special state triggers
        if (IsKeyPressed(keyState, Keys.T)) TransitionToState(GameMusicState.Trooper);
        if (IsKeyPressed(keyState, Keys.F)) TransitionToState(GameMusicState.Failing);
        if (IsKeyPressed(keyState, Keys.V)) TransitionToState(GameMusicState.Success);

        // Exit special state (bridge-out)
        if (IsKeyPressed(keyState, Keys.Escape) && inSpecialState)
            ExitSpecialState();

        // Toggle auto mode
        if (IsKeyPressed(keyState, Keys.A))
        {
            autoMode = !autoMode;
            if (autoMode)
                nextAutoTransitionTime = totalTime + random.Next(8, 20);
        }

        // --- Auto mode ---
        if (autoMode && totalTime >= nextAutoTransitionTime)
        {
            PerformAutoTransition();
            nextAutoTransitionTime = totalTime + random.Next(8, 20);
        }

        previousKeyState = keyState;
        dynamicPlayer.Update(gameTime);
        base.Update(gameTime);
    }

    void PerformAutoTransition()
    {
        // If in a special state, exit it first
        if (inSpecialState)
        {
            ExitSpecialState();
            return;
        }

        // Small chance of triggering a special state
        int roll = random.Next(100);
        if (roll < 8) // 8% chance of Trooper
        {
            TransitionToState(GameMusicState.Trooper);
            return;
        }
        if (roll < 12) // 4% chance of Failing
        {
            TransitionToState(GameMusicState.Failing);
            return;
        }
        if (roll < 15) // 3% chance of Success
        {
            TransitionToState(GameMusicState.Success);
            return;
        }

        // Follow the intensity ladder — escalate or de-escalate
        bool escalate = random.Next(100) < 60; // 60% chance to escalate

        GameMusicState[] options;
        if (escalate && ValidEscalations.TryGetValue(currentState, out options) && options.Length > 0)
        {
            TransitionToState(options[random.Next(options.Length)]);
        }
        else if (ValidDeescalations.TryGetValue(currentState, out options) && options.Length > 0)
        {
            TransitionToState(options[random.Next(options.Length)]);
        }
        else
        {
            // At top or bottom of ladder with no valid move — go to Patrol
            TransitionToState(GameMusicState.Patrol);
        }
    }

    bool IsKeyPressed(KeyboardState current, Keys key)
    {
        return current.IsKeyDown(key) && previousKeyState.IsKeyUp(key);
    }

    protected override void Draw(GameTime gameTime)
    {
        GraphicsDevice.Clear(Color.Black);

        spriteBatch.Begin();

        float y = 10;
        float lineHeight = debugFont.LineSpacing + 4;
        var group = musicGroups[currentState];

        // State display
        string stateLabel = $"State: {group.Label}";
        if (inSpecialState) stateLabel += " [SPECIAL]";
        spriteBatch.DrawString(debugFont, stateLabel, new Vector2(10, y), group.Color);
        y += lineHeight;

        // Current track
        string trackName = dynamicPlayer.CurrentTrack?.Name ?? "none";
        string status = dynamicPlayer.IsPlaying ? "Playing" : "Stopped";
        spriteBatch.DrawString(debugFont, $"Track: {trackName}  [{status}]", new Vector2(10, y), Color.White);
        y += lineHeight;

        // Progress bar
        var pos = dynamicPlayer.Position;
        var len = dynamicPlayer.TrackLength;
        double progress = len.TotalSeconds > 0 ? pos.TotalSeconds / len.TotalSeconds : 0;
        progress = Math.Clamp(progress, 0, 1);

        spriteBatch.DrawString(debugFont, $"Position: {pos.TotalSeconds:F1}s / {len.TotalSeconds:F1}s", new Vector2(10, y), Color.LightGray);
        y += lineHeight;

        int barX = 10, barWidth = 400, barHeight = 16;
        spriteBatch.Draw(CreatePixel(), new Rectangle(barX, (int)y, barWidth, barHeight), Color.DarkSlateGray);
        int fillWidth = (int)(barWidth * progress);
        if (fillWidth > 0)
            spriteBatch.Draw(CreatePixel(), new Rectangle(barX, (int)y, fillWidth, barHeight), group.Color);
        y += barHeight + 8;

        // Queue
        var queuedNames = dynamicPlayer.QueuedTrackNames;
        spriteBatch.DrawString(debugFont, $"Queue ({queuedNames.Count}):", new Vector2(10, y), Color.Yellow);
        y += lineHeight;
        if (queuedNames.Count == 0)
        {
            spriteBatch.DrawString(debugFont, "  (empty)", new Vector2(10, y), Color.Gray);
            y += lineHeight;
        }
        else
        {
            foreach (var name in queuedNames)
            {
                spriteBatch.DrawString(debugFont, $"  > {name}", new Vector2(10, y), Color.LightYellow);
                y += lineHeight;
            }
        }

        // Auto mode indicator
        y += 8;
        string autoLabel = autoMode ? "AUTO MODE ON" : "Auto mode off";
        Color autoColor = autoMode ? Color.LimeGreen : Color.Gray;
        spriteBatch.DrawString(debugFont, autoLabel, new Vector2(10, y), autoColor);
        y += lineHeight;

        // Intensity ladder visualization
        y += 8;
        spriteBatch.DrawString(debugFont, "Intensity Ladder:", new Vector2(10, y), Color.Gray);
        y += lineHeight;
        var ladderStates = new[] {
            GameMusicState.Patrol, GameMusicState.Political,
            GameMusicState.Confrontation, GameMusicState.Rebel,
            GameMusicState.Panic, GameMusicState.Climax
        };
        foreach (var s in ladderStates)
        {
            var g = musicGroups[s];
            bool active = s == currentState && !inSpecialState;
            string marker = active ? " <<" : "";
            Color c = active ? g.Color : Color.DimGray;
            spriteBatch.DrawString(debugFont, $"  {g.Label}{marker}", new Vector2(10, y), c);
            y += lineHeight;
        }

        // Special states
        y += 4;
        var specials = new[] { GameMusicState.Trooper, GameMusicState.Failing, GameMusicState.Success };
        foreach (var s in specials)
        {
            var g = musicGroups[s];
            bool active = s == currentState;
            string marker = active ? " <<" : "";
            Color c = active ? g.Color : Color.DimGray;
            spriteBatch.DrawString(debugFont, $"  {g.Label}{marker}", new Vector2(10, y), c);
            y += lineHeight;
        }

        // Controls
        y += 8;
        spriteBatch.DrawString(debugFont, "1=Patrol 2=Political 3=Conf 4=Rebel 5=Panic 6=Climax", new Vector2(10, y), Color.Gray);
        y += lineHeight;
        spriteBatch.DrawString(debugFont, "T=Trooper F=Failing V=Victory  Esc=Exit Special", new Vector2(10, y), Color.Gray);
        y += lineHeight;
        spriteBatch.DrawString(debugFont, "A=Toggle Auto Mode", new Vector2(10, y), Color.Gray);

        // TIE Fighter texture
        int padding = 20;
        int screenW = GraphicsDevice.Viewport.Width;
        int screenH = GraphicsDevice.Viewport.Height;
        int availableHeight = screenH - padding * 2;
        float scale = (float)availableHeight / tieFighterTexture.Height;
        int drawW = (int)(tieFighterTexture.Width * scale);
        int drawH = (int)(tieFighterTexture.Height * scale);
        int drawX = screenW - drawW - padding;
        int drawY = padding;
        spriteBatch.Draw(tieFighterTexture, new Rectangle(drawX, drawY, drawW, drawH), Color.White);

        spriteBatch.End();

        base.Draw(gameTime);
    }

    private Texture2D _pixel;
    private Texture2D CreatePixel()
    {
        if (_pixel == null)
        {
            _pixel = new Texture2D(GraphicsDevice, 1, 1);
            _pixel.SetData(new[] { Color.White });
        }
        return _pixel;
    }
}
