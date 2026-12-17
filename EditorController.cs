using System;
using System.Collections.Generic;
using EHS;
using Steamworks;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace FIHMapEditor
{
    public enum EditorMode { Off, Editor, Play }

    // Central orchestrator: mode state machine, scene tracking, hotkeys, input context
    // switching, map lifecycle (working map, autosave, re-apply after scene reload) and
    // every edit operation the GUI exposes.
    public class EditorController : IMultiplayerEditorContext
    {
        public EditorMode Mode { get; private set; } = EditorMode.Off;
        public bool CursorFree { get; private set; }
        public bool InGameScene { get; private set; }

        // Compatibility facade over the extracted, Unity-independent working session.
        public MapSession Session { get; } = new MapSession();
        public string MapName { get => Session.Name; set => Session.Name = value; }
        public string MapId { get => Session.MapId; set => Session.MapId = value; }
        public bool Editable { get => Session.Editable; set => Session.Editable = value; }
        public string AuthorName { get => Session.AuthorName; set => Session.AuthorName = value; }
        public long AuthorSteamId { get => Session.AuthorSteamId; set => Session.AuthorSteamId = value; }
        public long OwnerSteamId { get => Session.OwnerSteamId; set => Session.OwnerSteamId = value; }
        public string CurrentFileName { get => Session.CurrentFileName; set => Session.CurrentFileName = value; }
        public MapBaseMode BaseMode { get => Session.BaseMode; private set => Session.BaseMode = value; }
        public SpawnPointData Spawn { get => Session.Spawn; set => Session.Spawn = value; }
        public GoalZoneData Goal { get => Session.Goal; set => Session.Goal = value; }
        public List<CheckpointData> Checkpoints { get => Session.Checkpoints; set => Session.Checkpoints = value; }
        public List<ResetZoneData> ResetZones { get => Session.ResetZones; set => Session.ResetZones = value; }
        public BallData Ball { get => Session.Ball; set => Session.Ball = value; }
        public List<SoccerGoalData> SoccerGoals { get => Session.SoccerGoals; set => Session.SoccerGoals = value; }
        public ScoreboardData Scoreboard { get => Session.Scoreboard; set => Session.Scoreboard = value; }
        public List<VoiceTriggerData> VoiceTriggers { get => Session.VoiceTriggers; set => Session.VoiceTriggers = value; }
        public bool Dirty { get => Session.Dirty; private set => Session.Dirty = value; }
        public float LastAutosaveTime { get; private set; } = -1f;
        public string LoadReport { get => Session.LoadReport; set => Session.LoadReport = value; }

        // Edit options driven by the menu
        public int MoveSpeedMultiplier = 1;         // 1 / 4 / 10
        public float RotateStepDegrees = 45f;       // used by menu buttons and [ ] hotkeys
        public float ScaleStep = 0.5f;              // used by menu buttons and +/- hotkeys
        public bool UnlockOriginals = false;
        public bool PickInvisible = false;          // clicks also hit triggers / invisible colliders
        public CatalogEntry StampEntry;             // active stamp-mode catalog entry
        public bool MousePlaceEnabled = false;      // master switch: world clicks place stamps

        // Systems
        public GameObjectFinder Finder { get; private set; }
        public InputHandler Input { get; private set; }
        public FlyController Fly { get; private set; }
        public ObjectCatalog Catalog { get; private set; }
        public PlacedObjectManager PlacedManager { get; private set; }
        public SelectionSystem SelectionSys { get; private set; }
        public HighlightRenderer Highlight { get; private set; }
        public GizmoController Gizmo { get; private set; }
        public InvisibleVisualizer Xray { get; private set; }
        public PlayModeController PlayMode { get; private set; }
        public BlankCanvasController BlankCanvas { get; private set; }
        public LevelEditManager LevelEdits { get; private set; }
        public UndoSystem Undo { get; private set; }
        public MultiplayerSync Multiplayer { get; private set; }
        public LeaderboardService Leaderboard { get; private set; }
        public OnlineMapService OnlineMaps { get; private set; }
        public CatalogSyncService CatalogSync { get; private set; }
        public VoiceClipService VoiceClips { get; private set; }
        public PackageGeometryRuntime PackageGeometry { get; private set; }
        public PackageBehaviorHost PackageBehaviors { get; private set; }
        public IMapRepository Maps { get; }
        public EditorFeatureRegistry Features { get; }
        public MarkerEditingService Markers { get; }

        // Play-only map: the editor is locked when a non-editable online map is loaded.
        public bool ReadOnly { get; private set; }
        private bool _hasDownloadedMapReturn;
        private Vector3 _downloadedMapReturnPos;
        private float _downloadedMapReturnYaw;

        // Actions posted from network callback threads to run on the Unity main thread.
        private readonly System.Collections.Concurrent.ConcurrentQueue<Action> _mainThread
            = new System.Collections.Concurrent.ConcurrentQueue<Action>();
        private volatile bool _disposed;
        public void RunOnMainThread(Action a) { if (!_disposed && a != null) _mainThread.Enqueue(a); }

        // In-flight undo capture: filled when a transform edit / marker drag begins,
        // pushed onto the stack when it ends (only if something actually changed).
        private GameObject _pendingUndoGo;
        private bool _pendingUndoRaw;
        private Vector3 _pendingUndoPos;
        private Quaternion _pendingUndoRot;
        private Vector3 _pendingUndoScale;
        private Action _pendingMarkerUndo;

        // GUI
        private EditorMenuRenderer _menu;
        private MapsHubRenderer _mapsHub;
        private HudRenderer _hud;
        private TimesViewerRenderer _timesViewer;   // play-only maps: leaderboard + discard

        private readonly LineBox _goalBox = new LineBox("FIH_Line_Goal");
        private readonly LineBox _spawnBox = new LineBox("FIH_Line_Spawn");

        // Empty proxy transforms the gizmo grabs when a marker (goal/spawn/checkpoint/
        // reset) is selected; data flows proxy→marker while dragging, marker→proxy otherwise.
        private GameObject _goalProxy;
        private GameObject _spawnProxy;
        private GameObject _checkpointProxy;
        private GameObject _resetProxy;
        private GameObject _ballProxy;
        private GameObject _soccerGoalProxy;
        private GameObject _scoreboardProxy;
        private GameObject _voiceProxy;
        private readonly ScoreboardRenderer _scoreboardRenderer = new ScoreboardRenderer();
        private GameObject _multiProxy;   // group gizmo handle at the selection centroid

        // Multi-drag state: each member's transform at drag start, relative to the centroid.
        private class MultiDragStart
        {
            public GameObject Go;
            public bool Raw;
            public Vector3 Pos;
            public Quaternion Rot;
            public Vector3 Scale;
        }
        private readonly List<MultiDragStart> _multiDragStarts = new List<MultiDragStart>();
        private Vector3 _multiDragCentroid;

        // Editor-mode visuals for the marker lists (rings + red boxes), pooled.
        private readonly List<LineBox> _checkpointBoxes = new List<LineBox>();
        private readonly List<LineBox> _resetBoxes = new List<LineBox>();
        private readonly List<LineBox> _networkArcLines = new List<LineBox>();
        private readonly LineBox _autoLaunchStartMarker = new LineBox("FIH_AutoLaunchStart");
        private readonly LineBox _autoLaunchEndMarker = new LineBox("FIH_AutoLaunchEnd");
        private readonly LineBox _autoLaunchGuide = new LineBox("FIH_AutoLaunchGuide");
        public Vector3? AutoLaunchStart { get; private set; }
        public Vector3? AutoLaunchEnd { get; private set; }
        private readonly LineBox _ballRing = new LineBox("FIH_Line_Ball");
        private readonly List<LineBox> _soccerGoalBoxes = new List<LineBox>();
        private readonly List<LineBox> _voiceBoxes = new List<LineBox>();
        private readonly List<LineBox> _multiBoxes = new List<LineBox>();
        private readonly List<VisualBoundsCache> _multiBounds = new List<VisualBoundsCache>();

        // Objects whose source couldn't be resolved (asset not loaded yet, level object
        // despawned, remote object we can't find locally). NEVER dropped: they stay in
        // every snapshot/save and in the sync state, and are retried periodically —
        // otherwise a transient resolve failure at load/scene-reload would silently
        // bake the loss into the next save, and in co-edit our diff would broadcast a
        // phantom DELETE for an object a peer still has.
        private readonly List<MapObjectData> _unresolvedObjects = new List<MapObjectData>();
        private float _unresolvedRetryAt;

        // The game loads assets/objects lazily, so one scan at editor-open misses
        // things — but a periodic rescan forever stutters the editor for nothing (logs
        // show the catalog stabilizes within the first minute). So: a short WARM-UP of
        // extra scans after the first editor open, then never again automatically.
        // The CATALOG tab re-checks cheaply on open (collider-count change) and the
        // manual Rescan button always works.
        private static readonly float[] WARMUP_SCAN_DELAYS = { 10f, 25f, 60f };
        private int _warmupScansDone;
        private float _warmupBaseTime = -1f;   // Time.time of the first editor open this scene

        // Scene / lifecycle tracking
        private string _lastSceneName = "";
        private MapFile _workingSnapshot;           // refreshed on every mutation; survives scene reloads
        private List<MapPackageAsset> _packageAssets = new List<MapPackageAsset>();
        private string _packageCodeHash;
        private bool _pendingReapply = false;
        private float _reapplyRetryAt = 0f;

        // Focus gating (Steam overlay etc.)
        private bool _wasFocused = true;
        private float _inputGraceUntil = 0f;
        private const float FOCUS_INPUT_GRACE = 0.3f;

        private float _autosaveDirtySince = -1f;

        // Toasts
        private string _toastMessage = "";
        private float _toastUntil = 0f;
        public string ToastMessage => Time.unscaledTime < _toastUntil ? _toastMessage : "";

        private bool _devicesDisabled = false;
        private bool _rightMouseLook = false;
        private float _normalMouseSensitivity;
        private bool _mouseSensitivityOverridden;

        public EditorController() : this(new FileMapRepository()) { }

        internal EditorController(IMapRepository maps)
        {
            Maps = maps ?? throw new ArgumentNullException(nameof(maps));
            Features = new EditorFeatureRegistry();
            Markers = new MarkerEditingService(Session);
            MapEditorApi.Attach(Features);
        }

        public void Initialize()
        {
            EditorConfig.Load();

            Finder = new GameObjectFinder();
            Input = new InputHandler();
            Fly = new FlyController(Finder, Input);
            Catalog = new ObjectCatalog(Finder);
            PlacedManager = new PlacedObjectManager(Finder);
            PackageGeometry = new PackageGeometryRuntime();
            PackageBehaviors = new PackageBehaviorHost(Finder);
            // Keep packaged sources in the normal catalog and placement lifecycle;
            // only source resolution and behavior callbacks differ from game props.
            Catalog.PackageSourceResolver = PackageGeometry.Resolve;
            PlacedManager.OnPlaced = PackageBehaviors.OnPlaced;
            PlacedManager.OnRemoved = PackageBehaviors.OnRemoved;
            SelectionSys = new SelectionSystem(Finder, PlacedManager, Catalog);
            Highlight = new HighlightRenderer();
            Gizmo = new GizmoController();
            Xray = new InvisibleVisualizer();
            PlayMode = new PlayModeController(Finder);
            RespawnZoneGuard.OnRespawnFinished = () =>
            {
                if (Mode == EditorMode.Play) PlayMode.RespawnAtCustomPoint();
            };
            BlankCanvas = new BlankCanvasController(Finder);
            LevelEdits = new LevelEditManager();
            Undo = new UndoSystem();
            Multiplayer = new MultiplayerSync(this);
            PackageBehaviors.ImpactSync = Multiplayer;
            Leaderboard = new LeaderboardService();
            OnlineMaps = new OnlineMapService();
            CatalogSync = new CatalogSyncService();
            VoiceClips = new VoiceClipService { Dispatch = RunOnMainThread };
            // Hook the sync service into the catalog so every Scan can push
            // newly discovered entries and pull the community catalog the
            // first time the scene is scanned this session. Pull results merge
            // into catalog state the main thread iterates → dispatch required.
            CatalogSync.Dispatch = RunOnMainThread;
            if (Catalog != null) Catalog.Sync = CatalogSync;

            // Every finished run offers to upload (HudRenderer draws the prompt); veto
            // immediately if there's nothing sensible to upload to.
            PlayMode.OnRunFinished = () =>
            {
                if (!CanUploadTimes) PlayMode.DismissUploadPrompt();
            };
            PlayMode.OnUploadConfirmed = seconds =>
            {
                var (sid, name) = SteamIdentity();
                Leaderboard.SubmitTime(MapId, name, sid, seconds);
                Leaderboard.FetchBoard(MapId, force: true);
            };

            // Soccer ball online: lowest modded SteamID among the players actually in
            // Play on this map simulates; the rest follow. LocalSteamId feeds the
            // instant yield-to-lower-id conflict resolution.
            PlayMode.BallAuthority = () => Multiplayer.IsBallAuthority;
            PlayMode.LocalSteamId = () => Multiplayer.SelfId;
            PlayMode.BallSend = (pos, vel, a, b, kick) => Multiplayer.SendBall(pos, vel, a, b, kick);

            // Clicking level geometry with Unlock OFF explains itself instead of
            // silently doing nothing ("I can't select the grass").
            SelectionSys.OnPickHint = msg => ShowToast(msg);

            _menu = new EditorMenuRenderer(this);
            _mapsHub = new MapsHubRenderer(this);
            _hud = new HudRenderer(this);
            _timesViewer = new TimesViewerRenderer(this);

            Features.Initialize(new EditorFeatureContext(this));

            MapEditorPlugin.Logger.LogInfo("EditorController initialized");
        }

        // Whether a finished run is even worth offering to upload.
        public bool CanUploadTimes
            => Leaderboard.Configured && EditorConfig.Settings.SubmitTimesOnline && SteamIdentity().steamId != 0;

        // Local Steam identity for leaderboard uploads/highlighting. Falls back to
        // (0, "player") when Steam is unavailable — a 0 id is never uploaded.
        // The local Steam account, cached: ownership is checked every frame the menu draws,
        // and without Steam (offline builds) each lookup throws. Retried every few seconds
        // in case Steam comes up after the mod.
        private long _localSteamId;
        private float _localSteamIdRetryAt;
        public long LocalSteamId
        {
            get
            {
                if (_localSteamId == 0 && Time.unscaledTime >= _localSteamIdRetryAt)
                {
                    _localSteamIdRetryAt = Time.unscaledTime + 5f;
                    _localSteamId = SteamIdentity().steamId;
                }
                return _localSteamId;
            }
        }

        // Voice lines may only be authored by the map's owner — in co-edit too, where the
        // owner arrives with the map (ApplyRemoteOwner).
        public bool OwnsCurrentMap => MapOwnership.IsOwner(OwnerSteamId, AuthorSteamId, LocalSteamId,
            EditorConfig.Settings.OwnerTokens.ContainsKey(MapId ?? ""));

        public bool VoiceEditBlock()
        {
            if (ReadOnlyBlock()) return true;
            if (OwnsCurrentMap) return false;
            ShowToast("Only the map's owner can add or edit voice lines");
            return true;
        }

        public (long steamId, string name) SteamIdentity()
        {
            try
            {
                long sid = (long)SteamUser.GetSteamID().m_SteamID;
                string name = SteamFriends.GetPersonaName();
                return (sid, string.IsNullOrEmpty(name) ? "player" : name);
            }
            catch
            {
                return (0, "player");
            }
        }

        public void ShowToast(string message, float seconds = 3f)
        {
            _toastMessage = message;
            _toastUntil = Time.unscaledTime + seconds;
        }

        public bool MapsHubOpen => _mapsHub.Visible;

        public void ToggleMapsHub()
        {
            _mapsHub.Toggle();
            // In the editor the hub rides the normal free-cursor mechanism; outside it
            // (play-only browsing from Off mode) UpdatePlayPromptCursor frees the
            // cursor while the hub is visible.
            if (Mode == EditorMode.Editor && _mapsHub.Visible && !CursorFree) SetCursorFree(true);
        }

        // ────────────────────────────────────────────────────────── update loop ──

        public void Update()
        {
            try
            {
                Catalog?.UpdateAddressableDiscovery();
                Catalog?.UpdateScan();
                // Preview work is deliberately paused outside the visible Catalog tab.
                // Generating a thumbnail involves asset loading and a GPU readback.
                Catalog?.Previews?.Update(_menu?.WantsCatalogPreviews == true,
                    Catalog?.Entries, Catalog?.ScanVersion ?? -1);
                // Run any work network callbacks handed back to the main thread.
                while (_mainThread.TryDequeue(out var action))
                {
                    try { action(); }
                    catch (Exception ex) { MapEditorPlugin.Logger.LogError($"[MAIN] posted action error: {ex}"); }
                }

                TrackScene();
                if (!InGameScene) return;

                RespawnZoneGuard.Watch();
                GroundContactFix.Tick(Finder.FindPlayer());
                HandlePendingReapply();
                UpdatePendingLevelEdits();
                Multiplayer.Update();
                PlacedManager.UpdateNetworkReplicas();
                // Placed mechanics hold still while editing and run everywhere else.
                PlacedManager.SetMechanicsRunning(Mode != EditorMode.Editor, Finder.FindPlayer());

                // Focus gate: no hotkeys while the window is unfocused + short grace after.
                bool focused = Application.isFocused;
                if (focused && !_wasFocused)
                {
                    _inputGraceUntil = Time.unscaledTime + FOCUS_INPUT_GRACE;
                    Input.ResetEdges();
                }
                _wasFocused = focused;
                bool acceptInput = focused && Time.unscaledTime >= _inputGraceUntil;

                    // While the KEYS tab is capturing a bind, every key belongs to the capture.
                if (acceptInput && !_menu.IsCapturingBind)
                    HandleGlobalHotkeys();

                switch (Mode)
                {
                    case EditorMode.Editor:
                        UpdateEditorMode(acceptInput);
                        break;
                    case EditorMode.Play:
                        PlayMode.Update();
                        // The placed 3D scoreboard shows the live match score in play.
                        if (Scoreboard?.Pos != null)
                            _scoreboardRenderer.Draw(Scoreboard, PlayMode.ScoreA, PlayMode.ScoreB);
                        else
                            _scoreboardRenderer.Hide();
                        if (acceptInput && Input.WasKeyPressed("restart", EditorConfig.Settings.RestartRunKey))
                        {
                            // Keyboard Shift ONLY: a held gamepad face button (used by
                            // game actions) must never turn a checkpoint retry into an
                            // accidental full restart ("it sent me back to the start").
                            MapEditorPlugin.Logger.LogInfo("[PLAY] Retry via keyboard");
                            if (Input.IsShiftKeyHeld()) PlayMode.RestartRun();   // full restart
                            else PlayMode.QuickRestart();                        // last coin
                        }
                        // Gamepad: X/Square = retry from last coin, LB+X / L1+Square = full
                        // restart (the trainer's combo pattern).
                        if (acceptInput)
                        {
                            var gp = UnityEngine.InputSystem.Gamepad.current;
                            if (gp != null && gp[UnityEngine.InputSystem.LowLevel.GamepadButton.West].wasPressedThisFrame)
                            {
                                MapEditorPlugin.Logger.LogInfo("[PLAY] Retry via gamepad");
                                if (gp[UnityEngine.InputSystem.LowLevel.GamepadButton.LeftShoulder].isPressed)
                                    PlayMode.RestartRun();
                                else
                                    PlayMode.QuickRestart();
                            }
                        }
                        break;
                }

                UpdatePlayPromptCursor();

                // Keep level edits pinned against game systems that keep resetting them
                // (network sync, pooled visibility). Never fight the user's own drag.
                if (Mode != EditorMode.Off)
                {
                    Transform dragging = Gizmo.IsDragging && SelectionSys.Current.IsRaw
                        ? SelectionSys.Current.Raw.transform
                        : null;
                    LevelEdits.EnforceEdits(dragging);
                }

                Features.Update();
                // Loaded map behaviors also run in Play and outside the editor UI.
                if (Mode != EditorMode.Editor) PackageBehaviors.Update(Time.deltaTime);
                UpdateAutosave();
            }
            catch (Exception ex)
            {
                MapEditorPlugin.Logger.LogError($"Error in EditorController.Update: {ex}");
            }
        }

        public void FixedUpdate()
        {
            if (InGameScene && Mode != EditorMode.Editor)
                PackageBehaviors?.FixedUpdate(Time.fixedDeltaTime);
        }

        public void OnGUI()
        {
            try
            {
                if (!InGameScene) return;

                if (Mode == EditorMode.Editor && CursorFree && _rightMouseLook)
                {
                    // OnGUI runs after Update (often several times per frame). Keep its
                    // cursor policy consistent with RMB camera-look or this callback
                    // immediately redraws the pointer hidden by UpdateRightMouseLook.
                    Cursor.lockState = CursorLockMode.Locked;
                    Cursor.visible = false;
                }
                else if (Mode == EditorMode.Editor && CursorFree)
                {
                    // The game re-locks the cursor aggressively; force it free every pass.
                    Cursor.lockState = CursorLockMode.None;
                    Cursor.visible = true;
                }
                else if (Mode == EditorMode.Play && PlayMode.UploadPrompt == UploadPromptState.Offered)
                {
                    // The post-run upload prompt needs a visible, clickable cursor too.
                    Cursor.lockState = CursorLockMode.None;
                    Cursor.visible = true;
                }
                else if (Mode == EditorMode.Off && (_timesViewer.Visible || _mapsHub.Visible))
                {
                    // Same for the play-only leaderboard window and the maps hub.
                    Cursor.lockState = CursorLockMode.None;
                    Cursor.visible = true;
                }

                // Outside the editor with no window open only the HUD draws, and it only
                // paints (its buttons hit-test on Repaint): skip the Layout and input
                // passes, which are most of the OnGUI calls of a frame.
                bool hudOnly = Mode == EditorMode.Play
                    || (Mode == EditorMode.Off && !_timesViewer.Visible && !_mapsHub.Visible);
                if (hudOnly && Event.current.type != EventType.Repaint) return;

                _hud.Draw();
                if (Mode == EditorMode.Editor)
                {
                    _menu.Draw();
                    _mapsHub.Draw();
                }
                else if (Mode == EditorMode.Off)
                {
                    _timesViewer.Draw();
                    _mapsHub.Draw();
                }
            }
            catch (Exception ex)
            {
                MapEditorPlugin.Logger.LogError($"Error in EditorController.OnGUI: {ex}");
            }
        }

        private void TrackScene()
        {
            string sceneName = SceneManager.GetActiveScene().name ?? "";
            if (sceneName != _lastSceneName)
            {
                bool wasInGame = InGameScene;
                _lastSceneName = sceneName;
                InGameScene = sceneName.StartsWith("Scene_Game");

                if (wasInGame)
                {
                    // Level unloaded (restart or back to menu): clones and disabled-component
                    // lists are gone. Snapshot already holds the map; re-apply when back.
                    OnLeftGameScene();
                }
                if (InGameScene && HasWorkingContent())
                {
                    _pendingReapply = true;
                    _reapplyRetryAt = Time.time + 2f;
                }
                MapEditorPlugin.Logger.LogInfo($"[SCENE] Active scene: {sceneName} (game={InGameScene})");
            }
        }

        internal void Shutdown()
        {
            _disposed = true;
            CatalogSync?.Shutdown();
            _mainThread.Clear();
            _mapsHub?.Close();
            VoiceLinePlayer.Stop();
            Xray.HideAll();
            BlankCanvas.Restore();
            LevelEdits.RestoreAll();
            OnLeftGameScene();
        }

        private void OnLeftGameScene()
        {
            if (CursorFree) SetCursorFree(false);
            PlacedManager.WipeAll();
            Mode = EditorMode.Off;
            // Leaving with the editor open used to keep fly "active": a player body that
            // survives the scene change stayed kinematic without collisions, and the next
            // F6 skipped Fly.Enter. Before Finder.ClearCache: Exit uses the cached body.
            Fly.Exit();
            Multiplayer.OnSceneLeft();
            PlayMode.Exit();
            _timesViewer?.Close();
            UpdatePlayPromptCursor(); // release devices if the upload prompt / viewer had them
            Finder.ClearCache();
            PlayerRepair.Reset();
            GroundRegistrar.Reset();
            CatalogSync?.Reset();
            RespawnZoneGuard.OnSceneChanged();
            CatalogSync?.Reset();
            _warmupBaseTime = -1f;
            _warmupScansDone = 0;
            PlacedManager.OnSceneChanged();
            BlankCanvas.OnSceneChanged();
            LevelEdits.OnSceneChanged();
            Xray.OnSceneChanged();
            Undo.Clear();
            ClearPendingUndo();
            Catalog.Clear();
            SelectionSys.Deselect();
            Highlight.Hide();
            HideMarkerVisuals();
        }

        private bool HasWorkingContent()
        {
            return _workingSnapshot != null &&
                   (_workingSnapshot.Objects.Count > 0 || _workingSnapshot.Spawn != null
                    || _workingSnapshot.Goal != null || _workingSnapshot.BaseMode == MapBaseMode.Blank
                    || (_workingSnapshot.LevelEdits?.Count ?? 0) > 0
                    || (_workingSnapshot.Checkpoints?.Count ?? 0) > 0
                    || (_workingSnapshot.ResetZones?.Count ?? 0) > 0
                    || _workingSnapshot.Ball != null
                    || (_workingSnapshot.SoccerGoals?.Count ?? 0) > 0
                    || _workingSnapshot.Scoreboard != null
                    || (_workingSnapshot.VoiceTriggers?.Count ?? 0) > 0);
        }

        private void HandlePendingReapply()
        {
            if (!_pendingReapply || Time.time < _reapplyRetryAt) return;

            if (Finder.FindPlayer() == null || Finder.FindCamera() == null)
            {
                _reapplyRetryAt = Time.time + 1f;
                return;
            }

            _pendingReapply = false;
            if (_workingSnapshot != null)
            {
                ApplyMapFile(_workingSnapshot, resetDirty: false);
                ShowToast($"Map \"{MapName}\" re-applied after scene reload");
            }
        }

        // Level edits whose object wasn't there at load (or that the game destroyed and
        // respawned) are retried in every mode: players run the map outside the editor.
        private float _levelEditRetryAt;
        private const float LEVEL_EDIT_RETRY_SECONDS = 3f;

        private void UpdatePendingLevelEdits()
        {
            if (_pendingReapply || Time.unscaledTime < _levelEditRetryAt) return;
            _levelEditRetryAt = Time.unscaledTime + LEVEL_EDIT_RETRY_SECONDS;
            if (!LevelEdits.NeedsRetry()) return;
            int restored = LevelEdits.RetryPending(Catalog);
            if (restored > 0)
                ShowToast($"Re-applied {restored} level edit(s) — the objects finished loading");
        }

        private void HandleGlobalHotkeys()
        {
            var s = EditorConfig.Settings;

            if (Input.WasKeyPressed("toggleEditor", s.ToggleEditorKey))
            {
                if (Mode == EditorMode.Editor) SetMode(EditorMode.Off);
                else if (Mode == EditorMode.Play && ReadOnly) ExitDownloadedPlayOnlyMap();
                else if (Mode == EditorMode.Play) SetMode(EditorMode.Editor);
                else if (Mode == EditorMode.Off)
                {
                    // Play-only: the editor key opens the leaderboard window instead —
                    // players can see the times without editor powers, and the window
                    // hosts the "discard map" action (confirmed button).
                    if (ReadOnly) _timesViewer.Toggle();
                    else SetMode(EditorMode.Editor);
                }
                // Editable maps may return directly from Play to the editor menu.
            }

            if (Input.WasKeyPressed("togglePlay", s.TogglePlayKey))
            {
                if (Mode == EditorMode.Editor && !AnyTextFieldFocused()) SetMode(EditorMode.Play);
                else if (Mode == EditorMode.Play)
                {
                    // Play-only: P exits to the plain game (Off), never to the editor.
                    if (ReadOnly) { SetMode(EditorMode.Off); ShowToast($"Left play mode — {s.TogglePlayKey}: play again"); }
                    else SetMode(EditorMode.Editor);
                }
                else if (Mode == EditorMode.Off && ReadOnly) SetMode(EditorMode.Play);
            }

            // The Maps hub also works from the plain game (Off): on play-only maps it's
            // the only way to switch to another map without editor powers.
            if ((Mode == EditorMode.Editor || Mode == EditorMode.Off)
                && Input.WasKeyPressed("mapsHub", s.MapsHubKey))
                ToggleMapsHub();

            // F9: one-shot dump of the jump/ground state (see GroundContactFix.Dump) —
            // press it while a jump bug is live and the log tells us which flag stuck.
            if (Input.WasKeyPressed("jumpDump", KeyCode.F9))
                GroundContactFix.Dump(Finder.FindPlayer());
            // Ctrl-combos: work in editor mode whether the cursor is free or locked.
            if (Mode == EditorMode.Editor && !AnyTextFieldFocused() && Input.IsCtrlHeld())
            {
                if (Input.WasKeyPressed("undo", s.UndoKey)) UndoLast();
                if (Input.WasKeyPressed("save", s.SaveKey)) QuickSave();
            }
        }

        private void UpdateEditorMode(bool acceptInput)
        {
            var flyCheatFinderGuard = Finder.GetFlyCheat();
            if (flyCheatFinderGuard != null && flyCheatFinderGuard.enabled)
                flyCheatFinderGuard.enabled = false; // editor owns the player body

            if (acceptInput && Input.WasKeyPressed("toggleCursor", EditorConfig.Settings.ToggleCursorKey)
                && !AnyTextFieldFocused())
            {
                SetCursorFree(!CursorFree);
            }

            UpdateRightMouseLook(acceptInput);

            if (acceptInput && (!CursorFree || !AnyTextFieldFocused()))
                Fly.Move();

            if (acceptInput && CursorFree)
            {
                HandleWorldClick();
                if (!AnyTextFieldFocused() && !_menu.IsCapturingBind)
                    HandleEditKeys();
            }
            else if (Gizmo.IsDragging)
            {
                Gizmo.CancelDrag();
                ClearPendingUndo();
            }

            SelectionSys.PruneMulti();
            if (SelectionSys.IsMulti && !Gizmo.IsDragging)
            {
                // Park the group handle on the centroid between drags.
                var p = MultiProxy().transform;
                p.position = MultiCentroid();
                p.rotation = Quaternion.identity;
                p.localScale = Vector3.one;
            }

            Highlight.UpdateHighlight(SelectionSys.Current);
            UpdateMultiHighlights();
            UpdateMarkerProxies();
            Gizmo.UpdateVisual(GizmoTarget(), Camera.main);
            Xray.Update(Camera.main);
            UpdateEditorMarkers();

            if (_unresolvedObjects.Count > 0 && Catalog.HasScanned && Time.time >= _unresolvedRetryAt)
            {
                _unresolvedRetryAt = Time.time + 5f;
                RetryUnresolvedObjects();
            }

            if (Catalog.HasScanned && _warmupBaseTime > 0
                && !EditorConfig.Settings.LowPerformanceMode && !Catalog.IsScanning
                && _warmupScansDone < WARMUP_SCAN_DELAYS.Length
                && Time.time >= _warmupBaseTime + WARMUP_SCAN_DELAYS[_warmupScansDone])
            {
                _warmupScansDone++;
                // Cheap pre-check (same pattern as MaybeRefreshCatalog on the CATALOG
                // tab): if the collider count hasn't moved meaningfully since the last
                // scan, the warm-up rescan would be a no-op. Skipping it removes the
                // 8/25/60s stutter the user reported.
                int collidersNow = UnityEngine.Object.FindObjectsOfType<Collider>().Length;
                if (Mathf.Abs(collidersNow - Catalog.LastScanColliderCount) >= 15)
                {
                    Catalog.BeginScan(added =>
                    {
                        if (added > 0)
                            ShowToast($"Catalog: {added} new object(s) discovered ({Catalog.Entries.Count} total)");
                    });
                }
            }
        }

        // Try to spawn pending objects whose source may have appeared since (assets load
        // lazily; level objects respawn). Successes leave the pending list; the rest
        // stay for the next pass — and stay in every save either way.
        private void RetryUnresolvedObjects()
        {
            int restored = 0;
            for (int i = _unresolvedObjects.Count - 1; i >= 0; i--)
            {
                var data = _unresolvedObjects[i];
                // A remote upsert may have materialized it meanwhile — just drop the dupe.
                if (!string.IsNullOrEmpty(data.Uid) && PlacedManager.FindByUid(data.Uid) != null)
                {
                    _unresolvedObjects.RemoveAt(i);
                    continue;
                }
                var src = Catalog.ResolveSource(data.Source, data.SourceName);
                if (src == null) continue;
                var placed = PlacedManager.Spawn(src, data.Source, data.SourceName,
                    VecUtil.ToVector3(data.Pos),
                    Quaternion.Euler(VecUtil.ToVector3(data.Rot)),
                    VecUtil.ToVector3(data.Scale, Vector3.one),
                    data.Tint, restore: data);
                if (placed != null)
                {
                    _unresolvedObjects.RemoveAt(i);
                    restored++;
                }
            }
            if (restored > 0)
            {
                SetDirty();
                ShowToast($"Recovered {restored} pending object(s) — source finished loading");
                MapEditorPlugin.Logger.LogInfo($"[MAP] Recovered {restored} pending object(s); {_unresolvedObjects.Count} still pending.");
            }
        }

        // Dim cyan boxes on every group member except the primary (which has the
        // pulsing highlight already).
        private void UpdateMultiHighlights()
        {
            var members = SelectionSys.Multi;
            while (_multiBoxes.Count < members.Count)
            {
                _multiBoxes.Add(new LineBox($"FIH_Line_Multi{_multiBoxes.Count}"));
                _multiBounds.Add(new VisualBoundsCache());
            }
            for (int i = 0; i < _multiBoxes.Count; i++)
            {
                if (i >= members.Count || members[i].Target == null
                    || members[i].Target == SelectionSys.Current.Target)
                {
                    _multiBoxes[i].Hide();
                    continue;
                }
                var bounds = _multiBounds[i].Get(members[i].Target);
                if (bounds.size == Vector3.zero) { _multiBoxes[i].Hide(); continue; }
                _multiBoxes[i].ShowBox(bounds, new Color(0.2f, 0.8f, 0.8f, 0.5f));
            }
        }

        // Transform the gizmo should attach to for the current selection.
        private Transform GizmoTarget()
        {
            if (SelectionSys.IsMulti) return MultiProxy().transform;

            var sel = SelectionSys.Current;
            if (sel.IsMarker)
            {
                switch (sel.Marker)
                {
                    case "goal": return Goal != null ? GoalProxy().transform : null;
                    case "spawn": return Spawn != null ? SpawnProxy().transform : null;
                    case "checkpoint":
                        return sel.MarkerIndex < Checkpoints.Count ? CheckpointProxy().transform : null;
                    case "reset":
                        return sel.MarkerIndex < ResetZones.Count ? ResetProxy().transform : null;
                    case "ball":
                        return Ball != null ? BallProxy().transform : null;
                    case "soccergoal":
                        return sel.MarkerIndex < SoccerGoals.Count ? SoccerGoalProxy().transform : null;
                    case "scoreboard":
                        return Scoreboard != null ? ScoreboardProxy().transform : null;
                    case "voice":
                        // No gizmo for non-owners: moving it is editing it.
                        return sel.MarkerIndex < VoiceTriggers.Count && OwnsCurrentMap ? VoiceProxy().transform : null;
                    default: return null;
                }
            }
            return sel.Target?.transform;
        }

        private GameObject GoalProxy()
        {
            if (_goalProxy == null)
            {
                _goalProxy = new GameObject("FIH_GoalProxy");
                UnityEngine.Object.DontDestroyOnLoad(MapEditorPlugin.Track(_goalProxy));
            }
            return _goalProxy;
        }

        private GameObject SpawnProxy()
        {
            if (_spawnProxy == null)
            {
                _spawnProxy = new GameObject("FIH_SpawnProxy");
                UnityEngine.Object.DontDestroyOnLoad(MapEditorPlugin.Track(_spawnProxy));
            }
            return _spawnProxy;
        }

        private GameObject CheckpointProxy()
        {
            if (_checkpointProxy == null)
            {
                _checkpointProxy = new GameObject("FIH_CheckpointProxy");
                UnityEngine.Object.DontDestroyOnLoad(MapEditorPlugin.Track(_checkpointProxy));
            }
            return _checkpointProxy;
        }

        private GameObject ResetProxy()
        {
            if (_resetProxy == null)
            {
                _resetProxy = new GameObject("FIH_ResetProxy");
                UnityEngine.Object.DontDestroyOnLoad(MapEditorPlugin.Track(_resetProxy));
            }
            return _resetProxy;
        }

        private GameObject BallProxy()
        {
            if (_ballProxy == null)
            {
                _ballProxy = new GameObject("FIH_BallProxy");
                UnityEngine.Object.DontDestroyOnLoad(MapEditorPlugin.Track(_ballProxy));
            }
            return _ballProxy;
        }

        private GameObject SoccerGoalProxy()
        {
            if (_soccerGoalProxy == null)
            {
                _soccerGoalProxy = new GameObject("FIH_SoccerGoalProxy");
                UnityEngine.Object.DontDestroyOnLoad(MapEditorPlugin.Track(_soccerGoalProxy));
            }
            return _soccerGoalProxy;
        }

        private GameObject ScoreboardProxy()
        {
            if (_scoreboardProxy == null)
            {
                _scoreboardProxy = new GameObject("FIH_ScoreboardProxy");
                UnityEngine.Object.DontDestroyOnLoad(MapEditorPlugin.Track(_scoreboardProxy));
            }
            return _scoreboardProxy;
        }

        private GameObject VoiceProxy()
        {
            if (_voiceProxy == null)
            {
                _voiceProxy = new GameObject("FIH_VoiceProxy");
                UnityEngine.Object.DontDestroyOnLoad(MapEditorPlugin.Track(_voiceProxy));
            }
            return _voiceProxy;
        }

        private GameObject MultiProxy()
        {
            if (_multiProxy == null)
            {
                _multiProxy = new GameObject("FIH_MultiProxy");
                UnityEngine.Object.DontDestroyOnLoad(MapEditorPlugin.Track(_multiProxy));
            }
            return _multiProxy;
        }

        private Vector3 MultiCentroid()
        {
            Vector3 sum = Vector3.zero;
            int n = 0;
            foreach (var m in SelectionSys.Multi)
            {
                if (m.Target == null) continue;
                sum += m.Target.transform.position;
                n++;
            }
            return n > 0 ? sum / n : Vector3.zero;
        }

        private void UpdateMarkerProxies()
        {
            var sel = SelectionSys.Current;

            if (Goal?.Center != null)
            {
                var p = GoalProxy().transform;
                if (Gizmo.IsDragging && sel.Marker == "goal")
                {
                    // Live sync while dragging so the box visual follows the gizmo.
                    Goal.Center = VecUtil.ToArray(p.position);
                    Goal.Rot = VecUtil.ToArray(p.eulerAngles);
                    var s = p.localScale;
                    Goal.Size = VecUtil.ToArray(new Vector3(
                        Mathf.Max(1f, s.x), Mathf.Max(1f, s.y), Mathf.Max(1f, s.z)));
                }
                else
                {
                    p.position = VecUtil.ToVector3(Goal.Center);
                    p.localScale = VecUtil.ToVector3(Goal.Size, Vector3.one * 4f);
                    p.rotation = VecUtil.ToRotation(Goal.Rot);
                }
            }

            if (Spawn?.Pos != null)
            {
                var p = SpawnProxy().transform;
                if (Gizmo.IsDragging && sel.Marker == "spawn")
                {
                    Spawn.Pos = VecUtil.ToArray(p.position);
                    Spawn.Yaw = p.eulerAngles.y;
                }
                else
                {
                    p.position = VecUtil.ToVector3(Spawn.Pos);
                    p.rotation = Quaternion.Euler(0f, Spawn.Yaw, 0f);
                    p.localScale = Vector3.one;
                }
            }

            if (sel.Marker == "checkpoint" && sel.MarkerIndex < Checkpoints.Count)
            {
                var cp = Checkpoints[sel.MarkerIndex];
                var p = CheckpointProxy().transform;
                if (cp.Size != null)
                {
                    // Box checkpoint: full goal-style transform (move/rotate/scale).
                    if (Gizmo.IsDragging)
                    {
                        cp.Pos = VecUtil.ToArray(p.position);
                        cp.Rot = VecUtil.ToArray(p.eulerAngles);
                        cp.Yaw = p.eulerAngles.y;   // respawn facing follows the box
                        var s = p.localScale;
                        cp.Size = VecUtil.ToArray(new Vector3(
                            Mathf.Max(1f, s.x), Mathf.Max(1f, s.y), Mathf.Max(1f, s.z)));
                    }
                    else
                    {
                        p.position = VecUtil.ToVector3(cp.Pos);
                        p.rotation = VecUtil.ToRotation(cp.Rot);
                        p.localScale = VecUtil.ToVector3(cp.Size, Vector3.one * 4f);
                    }
                }
                else if (Gizmo.IsDragging)
                {
                    cp.Pos = VecUtil.ToArray(p.position);
                    cp.Yaw = p.eulerAngles.y;
                    // Uniform radius from whatever axis got stretched furthest.
                    var s = p.localScale;
                    cp.Radius = Mathf.Clamp(Mathf.Max(s.x, s.y, s.z), 0.5f, 20f);
                }
                else
                {
                    p.position = VecUtil.ToVector3(cp.Pos);
                    p.rotation = Quaternion.Euler(0f, cp.Yaw, 0f);
                    p.localScale = Vector3.one * Mathf.Max(0.5f, cp.Radius);
                }
            }

            if (sel.Marker == "reset" && sel.MarkerIndex < ResetZones.Count)
            {
                var zone = ResetZones[sel.MarkerIndex];
                var p = ResetProxy().transform;
                if (Gizmo.IsDragging)
                {
                    zone.Center = VecUtil.ToArray(p.position);
                    zone.Rot = VecUtil.ToArray(p.eulerAngles);
                    var s = p.localScale;
                    zone.Size = VecUtil.ToArray(new Vector3(
                        Mathf.Max(1f, s.x), Mathf.Max(1f, s.y), Mathf.Max(1f, s.z)));
                }
                else
                {
                    p.position = VecUtil.ToVector3(zone.Center);
                    p.localScale = VecUtil.ToVector3(zone.Size, Vector3.one * 4f);
                    p.rotation = VecUtil.ToRotation(zone.Rot);
                }
            }

            if (sel.Marker == "voice" && sel.MarkerIndex < VoiceTriggers.Count)
            {
                var trigger = VoiceTriggers[sel.MarkerIndex];
                var p = VoiceProxy().transform;
                if (Gizmo.IsDragging)
                {
                    trigger.Center = VecUtil.ToArray(p.position);
                    trigger.Rot = VecUtil.ToArray(p.eulerAngles);
                    var s = p.localScale;
                    trigger.Size = VecUtil.ToArray(new Vector3(
                        Mathf.Max(1f, s.x), Mathf.Max(1f, s.y), Mathf.Max(1f, s.z)));
                }
                else
                {
                    p.position = VecUtil.ToVector3(trigger.Center);
                    p.localScale = VecUtil.ToVector3(trigger.Size, Vector3.one * 4f);
                    p.rotation = VecUtil.ToRotation(trigger.Rot);
                }
            }

            if (sel.Marker == "ball" && Ball != null)
            {
                var p = BallProxy().transform;
                if (Gizmo.IsDragging)
                {
                    Ball.Center = VecUtil.ToArray(p.position);
                    // Uniform scale → radius (half the sphere diameter).
                    Ball.Radius = Mathf.Clamp(Mathf.Max(p.localScale.x, p.localScale.y, p.localScale.z) * 0.5f, 0.1f, 5f);
                }
                else
                {
                    p.position = VecUtil.ToVector3(Ball.Center);
                    p.rotation = Quaternion.identity;
                    p.localScale = Vector3.one * Mathf.Max(0.2f, Ball.Radius * 2f);
                }
            }

            if (sel.Marker == "soccergoal" && sel.MarkerIndex < SoccerGoals.Count)
            {
                var goal = SoccerGoals[sel.MarkerIndex];
                var p = SoccerGoalProxy().transform;
                if (Gizmo.IsDragging)
                {
                    goal.Center = VecUtil.ToArray(p.position);
                    goal.Rot = VecUtil.ToArray(p.eulerAngles);
                    var s = p.localScale;
                    goal.Size = VecUtil.ToArray(new Vector3(
                        Mathf.Max(1f, s.x), Mathf.Max(1f, s.y), Mathf.Max(1f, s.z)));
                }
                else
                {
                    p.position = VecUtil.ToVector3(goal.Center);
                    p.localScale = VecUtil.ToVector3(goal.Size, Vector3.one * 4f);
                    p.rotation = VecUtil.ToRotation(goal.Rot);
                }
            }

            if (sel.Marker == "scoreboard" && Scoreboard != null)
            {
                var p = ScoreboardProxy().transform;
                if (Gizmo.IsDragging)
                {
                    Scoreboard.Pos = VecUtil.ToArray(p.position);
                    Scoreboard.Rot = VecUtil.ToArray(p.eulerAngles);
                    // Uniform scale from whichever axis got stretched furthest.
                    Scoreboard.Scale = Mathf.Clamp(
                        Mathf.Max(p.localScale.x, p.localScale.y, p.localScale.z), 0.2f, 40f);
                }
                else
                {
                    p.position = VecUtil.ToVector3(Scoreboard.Pos);
                    p.rotation = VecUtil.ToRotation(Scoreboard.Rot);
                    p.localScale = Vector3.one * Mathf.Max(0.2f, Scoreboard.Scale);
                }
            }
        }

        private void UpdateEditorMarkers()
        {
            if (Goal?.Center != null)
                _goalBox.ShowBox(VecUtil.ToVector3(Goal.Center),
                                 VecUtil.ToVector3(Goal.Size, Vector3.one * 3f),
                                 VecUtil.ToRotation(Goal.Rot),
                                 new Color(0.3f, 1f, 0.5f, 0.9f));
            else
                _goalBox.Hide();

            if (Spawn?.Pos != null)
                _spawnBox.ShowBox(new Bounds(VecUtil.ToVector3(Spawn.Pos) + Vector3.up * 1f,
                                             new Vector3(1f, 2f, 1f)),
                                  new Color(0.4f, 0.6f, 1f, 0.9f));
            else
                _spawnBox.Hide();

            // Checkpoints (orange): coin rings, or wireframe boxes for the box variant.
            while (_checkpointBoxes.Count < Checkpoints.Count)
                _checkpointBoxes.Add(new LineBox($"FIH_Line_EdCheckpoint{_checkpointBoxes.Count}"));
            for (int i = 0; i < _checkpointBoxes.Count; i++)
            {
                if (i >= Checkpoints.Count || Checkpoints[i]?.Pos == null)
                {
                    _checkpointBoxes[i].Hide();
                    continue;
                }
                var cp = Checkpoints[i];
                var cpColor = new Color(1f, 0.62f, 0.15f, 0.95f);
                if (cp.Size != null)
                    _checkpointBoxes[i].ShowBox(VecUtil.ToVector3(cp.Pos),
                        VecUtil.ToVector3(cp.Size, Vector3.one * 4f),
                        VecUtil.ToRotation(cp.Rot), cpColor);
                else
                    _checkpointBoxes[i].ShowRing(VecUtil.ToVector3(cp.Pos) + Vector3.up * 1f,
                        Mathf.Max(0.5f, cp.Radius), cpColor);
            }

            // Reset triggers (red boxes) — editor-only, invisible while playing.
            while (_resetBoxes.Count < ResetZones.Count)
                _resetBoxes.Add(new LineBox($"FIH_Line_EdReset{_resetBoxes.Count}"));
            for (int i = 0; i < _resetBoxes.Count; i++)
            {
                if (i >= ResetZones.Count || ResetZones[i]?.Center == null)
                {
                    _resetBoxes[i].Hide();
                    continue;
                }
                var zone = ResetZones[i];
                _resetBoxes[i].ShowBox(VecUtil.ToVector3(zone.Center),
                                       VecUtil.ToVector3(zone.Size, Vector3.one * 4f),
                                       VecUtil.ToRotation(zone.Rot),
                                       new Color(1f, 0.25f, 0.25f, 0.9f));
            }

            // Voice triggers (violet boxes) — editor-only, invisible while playing.
            while (_voiceBoxes.Count < VoiceTriggers.Count)
                _voiceBoxes.Add(new LineBox($"FIH_Line_EdVoice{_voiceBoxes.Count}"));
            for (int i = 0; i < _voiceBoxes.Count; i++)
            {
                if (i >= VoiceTriggers.Count || VoiceTriggers[i]?.Center == null)
                {
                    _voiceBoxes[i].Hide();
                    continue;
                }
                var trigger = VoiceTriggers[i];
                _voiceBoxes[i].ShowBox(VecUtil.ToVector3(trigger.Center),
                                       VecUtil.ToVector3(trigger.Size, Vector3.one * 4f),
                                       VecUtil.ToRotation(trigger.Rot),
                                       new Color(0.7f, 0.4f, 1f, 0.9f));
            }

            // Soccer: the ball kickoff point (white ring) + goal boxes (blue = team A,
            // red = team B) — editor-only.
            if (Ball?.Center != null)
                _ballRing.ShowRing(VecUtil.ToVector3(Ball.Center), Mathf.Max(0.25f, Ball.Radius),
                                   new Color(0.95f, 0.95f, 1f, 0.95f));
            else
                _ballRing.Hide();

            // The 3D scoreboard: live score while a match runs, 0-0 while editing.
            if (Scoreboard?.Pos != null)
                _scoreboardRenderer.Draw(Scoreboard, PlayMode.ScoreA, PlayMode.ScoreB);
            else
                _scoreboardRenderer.Hide();

            while (_soccerGoalBoxes.Count < SoccerGoals.Count)
                _soccerGoalBoxes.Add(new LineBox($"FIH_Line_EdSoccer{_soccerGoalBoxes.Count}"));
            for (int i = 0; i < _soccerGoalBoxes.Count; i++)
            {
                if (i >= SoccerGoals.Count || SoccerGoals[i]?.Center == null)
                {
                    _soccerGoalBoxes[i].Hide();
                    continue;
                }
                var g = SoccerGoals[i];
                var col = g.Team == 0 ? new Color(0.3f, 0.6f, 1f, 0.95f) : new Color(1f, 0.35f, 0.35f, 0.95f);
                _soccerGoalBoxes[i].ShowBox(VecUtil.ToVector3(g.Center),
                                            VecUtil.ToVector3(g.Size, Vector3.one * 4f),
                                            VecUtil.ToRotation(g.Rot), col);
            }

            UpdateNetworkMechanicArcPreviews();

            if (AutoLaunchStart.HasValue)
                _autoLaunchStartMarker.ShowRing(AutoLaunchStart.Value + Vector3.up * 0.15f, 0.7f,
                    new Color(0.2f, 1f, 0.45f, 0.95f));
            else
                _autoLaunchStartMarker.Hide();
            if (AutoLaunchEnd.HasValue)
                _autoLaunchEndMarker.ShowRing(AutoLaunchEnd.Value + Vector3.up * 0.15f, 0.7f,
                    new Color(1f, 0.75f, 0.15f, 0.95f));
            else
                _autoLaunchEndMarker.Hide();
            if (AutoLaunchStart.HasValue && AutoLaunchEnd.HasValue)
                _autoLaunchGuide.ShowLine(AutoLaunchStart.Value, AutoLaunchEnd.Value,
                    new Color(0.7f, 0.7f, 0.7f, 0.55f));
            else
                _autoLaunchGuide.Hide();
        }

        // What an arc preview was last sampled for. The sampling casts up to 100 rays and
        // walks the mechanic's colliders, so it only reruns when the mechanic moved or its
        // launch settings changed, plus once a second for world geometry edited around it.
        private class ArcPreviewKey
        {
            public string Uid;
            public Vector3 Pos;
            public Quaternion Rot;
            public Vector3 Scale;
            public float Force;
            public float Angle;
            public float[] Target;
            public float RefreshAt;
        }
        private readonly List<ArcPreviewKey> _networkArcKeys = new List<ArcPreviewKey>();
        private const float ARC_PREVIEW_REFRESH_SECONDS = 1f;

        private readonly List<PlacedObject> _networkMechanicsScratch = new List<PlacedObject>();

        private void UpdateNetworkMechanicArcPreviews()
        {
            var networkMechanics = _networkMechanicsScratch;
            networkMechanics.Clear();
            foreach (var placed in PlacedManager.Placed)
                if (placed != null && (placed.NetworkBoostForce.HasValue || placed.NetworkCannonForce.HasValue)
                    && placed.Root != null)
                    networkMechanics.Add(placed);

            while (_networkArcLines.Count < networkMechanics.Count)
            {
                _networkArcLines.Add(new LineBox($"FIH_Line_NetworkArc{_networkArcLines.Count}"));
                _networkArcKeys.Add(new ArcPreviewKey());
            }

            for (int i = 0; i < _networkArcLines.Count; i++)
            {
                if (i >= networkMechanics.Count)
                {
                    _networkArcLines[i].Hide();
                    _networkArcKeys[i].Uid = null;
                    continue;
                }

                var placed = networkMechanics[i];
                var rootT = placed.Root.transform;
                var key = _networkArcKeys[i];
                Vector3 rootPos = rootT.position;
                Quaternion rootRot = rootT.rotation;
                Vector3 rootScale = rootT.localScale;
                float keyForce = placed.NetworkBoostForce ?? placed.NetworkCannonForce ?? 20f;
                float keyAngle = placed.NetworkBoostAngle ?? placed.NetworkCannonAngle ?? 45f;
                if (_networkArcLines[i].Visible && key.Uid == placed.Uid
                    && key.Pos == rootPos && key.Rot == rootRot && key.Scale == rootScale
                    && key.Force == keyForce && key.Angle == keyAngle
                    && SameTarget(key.Target, placed.CannonTarget)
                    && Time.unscaledTime < key.RefreshAt)
                    continue;
                key.Uid = placed.Uid;
                key.Pos = rootPos;
                key.Rot = rootRot;
                key.Scale = rootScale;
                key.Force = keyForce;
                key.Angle = keyAngle;
                key.Target = (float[])placed.CannonTarget?.Clone();
                key.RefreshAt = Time.unscaledTime + ARC_PREVIEW_REFRESH_SECONDS;

                var bounds = ObjectCatalog.ComputeColliderBounds(placed.Root);
                Vector3 start = bounds.center + Vector3.up * Mathf.Max(0.1f, bounds.extents.y);
                float force = placed.NetworkBoostForce ?? placed.NetworkCannonForce ?? 20f;
                float angle = placed.NetworkBoostAngle ?? placed.NetworkCannonAngle ?? 45f;
                Vector3 velocity;

                if (placed.NetworkBoostForce.HasValue)
                {
                    // Variants such as Candyland rotate the functional pad component
                    // independently of the NetworkObject root. Ask the actual game component
                    // for the same direction it uses on contact instead of guessing from
                    // root.forward and targetAngle.
                    var pad = placed.Root.GetComponentInChildren<
                        EHS.Interactables.BoostPad.NetworkedInteractableBoostPad>(true);
                    Vector3 shootDirection = pad != null ? pad.FindShootDirection()
                        : placed.ScenePad != null ? ScenePadShootDirection(placed.ScenePad) : Vector3.zero;
                    GameObject padObject = pad != null ? pad.gameObject : placed.ScenePad?.gameObject;
                    if (shootDirection.sqrMagnitude > 0.001f)
                    {
                        velocity = shootDirection.normalized * force;
                        var triggerBounds = ObjectCatalog.ComputeColliderBounds(padObject);
                        if (triggerBounds.size.sqrMagnitude > 0.001f)
                            start = triggerBounds.center;
                    }
                    else
                    {
                        velocity = LaunchVelocityFromRoot(placed.Root.transform, force, angle);
                    }
                }
                else
                {
                    // The barrel can be rotated independently of the network root.
                    // Use the same direction as the native cannon launch routine.
                    var cannon = placed.Root.GetComponentInChildren<
                        EHS.Interactables.Cannon.NetworkedInteractableCannon>(true);
                    Vector3 shootDirection = cannon != null ? cannon.FindShootDirection() : Vector3.zero;
                    if (shootDirection.sqrMagnitude > 0.001f)
                    {
                        velocity = shootDirection.normalized * force;
                        if (cannon.visualCannonBarrel != null)
                            start = cannon.visualCannonBarrel.position;
                        else if (cannon.cannonCollider != null)
                            start = cannon.cannonCollider.bounds.center;
                    }
                    else
                    {
                        velocity = LaunchVelocityFromRoot(placed.Root.transform, force, angle);
                    }
                }

                var points = new List<Vector3> { start };
                Vector3 previous = start;
                Vector3 point = start;
                Vector3? landingTarget = placed.CannonTarget != null
                    ? VecUtil.ToVector3(placed.CannonTarget) : (Vector3?)null;
                Vector3 landingFlatDirection = landingTarget.HasValue
                    ? Vector3.ProjectOnPlane(landingTarget.Value - start, Vector3.up)
                    : Vector3.zero;
                float landingFlatDistance = landingFlatDirection.magnitude;
                if (landingFlatDistance > 0.001f) landingFlatDirection /= landingFlatDistance;
                float damping = Finder.GetCachedPlayerRigidbody()?.linearDamping ?? 0f;
                const float step = 0.05f;
                for (int sample = 1; sample <= 100; sample++)
                {
                    // Unity applies gravity and linear damping continuously. Numerical
                    // integration is closer than the previous drag-free parabola and also
                    // lets the collision test follow the displayed curve segment-by-segment.
                    velocity += Physics.gravity * step;
                    if (damping > 0f) velocity /= 1f + damping * step;
                    point += velocity * step;

                    // An auto-aim target represents the landing point, not merely a point
                    // that the infinite parabola happens to pass. End the guide only after
                    // it reaches the target horizontally while travelling downwards.
                    if (landingTarget.HasValue && landingFlatDistance > 0.001f
                        && velocity.y < 0f
                        && Vector3.Dot(Vector3.ProjectOnPlane(point - start, Vector3.up),
                            landingFlatDirection) >= landingFlatDistance)
                    {
                        points.Add(landingTarget.Value);
                        break;
                    }

                    Vector3 segment = point - previous;
                    if (segment.sqrMagnitude > 0.0001f)
                    {
                        // RaycastAll avoids the IL2CPP out-parameter overload and lets us skip
                        // the mechanic's own collider surrounding the launch point.
                        RaycastHit? firstWorldHit = null;
                        foreach (var hit in Physics.RaycastAll(previous, segment.normalized,
                                     segment.magnitude, Physics.DefaultRaycastLayers,
                                     QueryTriggerInteraction.Ignore))
                        {
                            if (PlacedManager.FromTransform(hit.transform) == placed) continue;
                            // Launch origins often sit inside a surrounding map collider.
                            // Ignoring the first 0.2 seconds prevents a zero-length preview.
                            if (sample <= 4) continue;
                            if (!firstWorldHit.HasValue || hit.distance < firstWorldHit.Value.distance)
                                firstWorldHit = hit;
                        }
                        if (firstWorldHit.HasValue)
                        {
                            points.Add(firstWorldHit.Value.point);
                            break;
                        }
                    }
                    points.Add(point);
                    previous = point;
                }

                Color color = placed.NetworkBoostForce.HasValue
                    ? new Color(0.2f, 1f, 0.45f, 0.9f)
                    : new Color(0.3f, 0.75f, 1f, 0.9f);
                _networkArcLines[i].ShowPath(points, color);
            }
        }

        private static bool SameTarget(float[] a, float[] b)
        {
            if (a == null || b == null) return a == b;
            if (a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++)
                if (a[i] != b[i]) return false;
            return true;
        }

        private static Vector3 LaunchVelocityFromRoot(Transform root, float force, float angle)
        {
            Vector3 forward = Vector3.ProjectOnPlane(root.forward, Vector3.up);
            if (forward.sqrMagnitude < 0.001f) forward = Vector3.forward;
            forward.Normalize();
            float radians = angle * Mathf.Deg2Rad;
            return forward * (Mathf.Cos(radians) * force)
                 + Vector3.up * (Mathf.Sin(radians) * force);
        }

        private void HideMarkerVisuals()
        {
            _goalBox.Hide();
            _spawnBox.Hide();
            foreach (var box in _checkpointBoxes) box.Hide();
            foreach (var box in _resetBoxes) box.Hide();
            foreach (var box in _voiceBoxes) box.Hide();
            foreach (var line in _networkArcLines) line.Hide();
            _autoLaunchStartMarker.Hide();
            _autoLaunchEndMarker.Hide();
            _autoLaunchGuide.Hide();
            foreach (var box in _multiBoxes) box.Hide();
            _ballRing.Hide();
            foreach (var box in _soccerGoalBoxes) box.Hide();
            _scoreboardRenderer.Hide();
        }

        private bool AnyTextFieldFocused() => _menu.HasFocusedTextField || _mapsHub.HasFocusedTextField;

        // ─────────────────────────────────────────────────────────────── undo ──

        private void CaptureTransformUndo(GameObject go, bool isRaw)
        {
            if (go == null) return;
            var t = go.transform;
            _pendingUndoGo = go;
            _pendingUndoRaw = isRaw;
            _pendingUndoPos = t.position;
            _pendingUndoRot = t.rotation;
            _pendingUndoScale = t.localScale;
        }

        private void PushTransformUndoIfChanged()
        {
            var go = _pendingUndoGo;
            _pendingUndoGo = null;
            if (go == null) return;

            var t = go.transform;
            if (Vector3.Distance(t.position, _pendingUndoPos) < 0.001f &&
                Quaternion.Angle(t.rotation, _pendingUndoRot) < 0.01f &&
                Vector3.Distance(t.localScale, _pendingUndoScale) < 0.001f)
                return;

            Vector3 pos = _pendingUndoPos;
            Quaternion rot = _pendingUndoRot;
            Vector3 scale = _pendingUndoScale;
            bool raw = _pendingUndoRaw;
            Undo.Push($"transform of {go.name}", () =>
            {
                if (go == null) return;
                var tt = go.transform;
                tt.position = pos;
                tt.rotation = rot;
                tt.localScale = scale;
                if (raw) LevelEdits.RecordTransform(go);
                SetDirty();
            });
        }

        private void ClearPendingUndo()
        {
            _pendingUndoGo = null;
            _pendingMarkerUndo = null;
        }

        // Deep copy of every marker (spawn/goal/checkpoints/resets) as a restore closure.
        private Action CaptureMarkersState()
        {
            var spawn = Spawn == null ? null
                : new SpawnPointData { Pos = (float[])Spawn.Pos?.Clone(), Yaw = Spawn.Yaw };
            var goal = Goal == null ? null
                : new GoalZoneData
                {
                    Center = (float[])Goal.Center?.Clone(),
                    Size = (float[])Goal.Size?.Clone(),
                    Rot = (float[])Goal.Rot?.Clone(),
                };
            // Uid must survive the round-trip: losing it makes multiplayer sync see the
            // marker as deleted and broadcast DELETEs to every peer after a Ctrl+Z.
            var cps = new List<CheckpointData>();
            foreach (var c in Checkpoints)
                cps.Add(new CheckpointData
                {
                    Uid = c.Uid,
                    Pos = (float[])c.Pos?.Clone(),
                    Yaw = c.Yaw,
                    Radius = c.Radius,
                    Size = (float[])c.Size?.Clone(),
                    Rot = (float[])c.Rot?.Clone(),
                });
            var zones = new List<ResetZoneData>();
            foreach (var z in ResetZones)
                zones.Add(new ResetZoneData
                {
                    Uid = z.Uid,
                    Center = (float[])z.Center?.Clone(),
                    Size = (float[])z.Size?.Clone(),
                    Rot = (float[])z.Rot?.Clone(),
                });
            var ball = Ball == null ? null
                : new BallData { Uid = Ball.Uid, Center = (float[])Ball.Center?.Clone(), Radius = Ball.Radius };
            var goals = new List<SoccerGoalData>();
            foreach (var g in SoccerGoals)
                goals.Add(new SoccerGoalData
                {
                    Uid = g.Uid,
                    Center = (float[])g.Center?.Clone(),
                    Size = (float[])g.Size?.Clone(),
                    Rot = (float[])g.Rot?.Clone(),
                    Team = g.Team,
                });
            var scoreboard = Scoreboard == null ? null
                : new ScoreboardData
                {
                    Uid = Scoreboard.Uid,
                    Pos = (float[])Scoreboard.Pos?.Clone(),
                    Rot = (float[])Scoreboard.Rot?.Clone(),
                    Scale = Scoreboard.Scale,
                };
            var voices = new List<VoiceTriggerData>();
            foreach (var v in VoiceTriggers)
                voices.Add(new VoiceTriggerData
                {
                    Uid = v.Uid,
                    Center = (float[])v.Center?.Clone(),
                    Size = (float[])v.Size?.Clone(),
                    Rot = (float[])v.Rot?.Clone(),
                    AudioHash = v.AudioHash,
                    AudioName = v.AudioName,
                    OncePerRun = v.OncePerRun,
                });

            return () =>
            {
                Spawn = spawn;
                Goal = goal;
                Checkpoints = cps;
                ResetZones = zones;
                Ball = ball;
                SoccerGoals = goals;
                Scoreboard = scoreboard;
                // A co-editor's undo must not roll back the owner's voice-line changes.
                if (OwnsCurrentMap) VoiceTriggers = voices;
                if (SelectionSys.Current.IsMarker) SelectionSys.Deselect();
                SetDirty();
            };
        }

        // ─────────────────────────────────────────────────────── multi-selection ──

        private void BeginMultiDrag()
        {
            _multiDragStarts.Clear();
            _multiDragCentroid = MultiCentroid();
            foreach (var m in SelectionSys.Multi)
            {
                if (m.Target == null) continue;
                if (m.IsRaw) LevelEdits.CaptureOriginal(m.Raw);
                var t = m.Target.transform;
                _multiDragStarts.Add(new MultiDragStart
                {
                    Go = m.Target,
                    Raw = m.IsRaw,
                    Pos = t.position,
                    Rot = t.rotation,
                    Scale = t.localScale,
                });
            }
            _pendingMarkerUndo = CaptureMultiState();
        }

        // Move/rotate/scale every member by the proxy's delta, pivoting on the centroid
        // (Blender-style group transform).
        private void ApplyMultiDrag()
        {
            var p = MultiProxy().transform;
            Vector3 dPos = p.position - _multiDragCentroid;
            Quaternion dRot = p.rotation;                    // started as identity
            float f = Mathf.Max(0.05f, Mathf.Max(p.localScale.x, Mathf.Max(p.localScale.y, p.localScale.z)));

            foreach (var start in _multiDragStarts)
            {
                if (start.Go == null) continue;
                var t = start.Go.transform;
                t.position = _multiDragCentroid + dPos + dRot * ((start.Pos - _multiDragCentroid) * f);
                t.rotation = dRot * start.Rot;
                t.localScale = start.Scale * f;
            }
        }

        // One restore closure for the whole group (single Ctrl+Z entry).
        private Action CaptureMultiState()
        {
            var snap = new List<MultiDragStart>();
            foreach (var m in SelectionSys.Multi)
            {
                if (m.Target == null) continue;
                var t = m.Target.transform;
                snap.Add(new MultiDragStart
                {
                    Go = m.Target,
                    Raw = m.IsRaw,
                    Pos = t.position,
                    Rot = t.rotation,
                    Scale = t.localScale,
                });
            }
            return () =>
            {
                foreach (var s in snap)
                {
                    if (s.Go == null) continue;
                    var t = s.Go.transform;
                    t.position = s.Pos;
                    t.rotation = s.Rot;
                    t.localScale = s.Scale;
                    if (s.Raw) LevelEdits.RecordTransform(s.Go);
                }
                SetDirty();
            };
        }

        private void MultiTransform(string undoLabel, Action<Transform, Vector3> apply)
        {
            Undo.Push(undoLabel, CaptureMultiState());
            Vector3 centroid = MultiCentroid();
            foreach (var m in SelectionSys.Multi)
            {
                if (m.Target == null) continue;
                if (m.IsRaw) LevelEdits.CaptureOriginal(m.Raw);
                apply(m.Target.transform, centroid);
                if (m.IsRaw) LevelEdits.RecordTransform(m.Raw);
            }
            SetDirty();
        }

        private void MultiDelete()
        {
            var placedDatas = new List<MapObjectData>();
            var hiddenRaws = new List<GameObject>();
            foreach (var m in SelectionSys.Multi)
            {
                if (m.IsPlaced && m.Placed.Root != null)
                {
                    placedDatas.Add(m.Placed.ToData());
                    PlacedManager.Delete(m.Placed);
                }
                else if (m.IsRaw && m.Raw != null)
                {
                    LevelEdits.Hide(m.Raw);
                    hiddenRaws.Add(m.Raw);
                }
            }
            int total = placedDatas.Count + hiddenRaws.Count;
            SelectionSys.Deselect();

            Undo.Push($"group delete ({total} objects)", () =>
            {
                foreach (var data in placedDatas)
                {
                    var src = Catalog.ResolveSource(data.Source, data.SourceName);
                    if (src == null) continue;
                    PlacedManager.Spawn(src, data.Source, data.SourceName,
                        VecUtil.ToVector3(data.Pos),
                        Quaternion.Euler(VecUtil.ToVector3(data.Rot)),
                        VecUtil.ToVector3(data.Scale, Vector3.one),
                        data.Tint, restore: data);
                }
                foreach (var raw in hiddenRaws)
                {
                    var record = LevelEdits.Find(raw);
                    if (record != null)
                    {
                        LevelEdits.Unhide(record);
                        LevelEdits.RecordTransform(raw);
                    }
                }
                SetDirty();
            });

            SetDirty();
            ShowToast($"Deleted {total} objects (placed removed, level objects hidden)");
        }

        private void MultiDuplicate()
        {
            Vector3 offset = Vector3.up * 0.5f + CameraAxisForward() * 1.5f;
            var copies = new List<PlacedObject>();
            foreach (var m in SelectionSys.Multi)
            {
                if (m.Target == null) continue;
                GameObject source = m.Target;
                string path = m.IsPlaced ? m.Placed.SourcePath : ObjectCatalog.BuildPath(m.Raw.transform);
                string name = m.IsPlaced ? m.Placed.SourceName : m.Raw.name;
                TintColor tint = m.IsPlaced ? m.Placed.Tint : TintColor.None;
                // A duplicate is a new independent object: fresh Uid, no inherited group.
                var restore = m.IsPlaced ? m.Placed.ToData() : null;
                if (restore != null) { restore.Uid = null; restore.GroupId = null; }

                var t = source.transform;
                var copy = PlacedManager.Spawn(source, path, name, t.position + offset, t.rotation, t.localScale, tint, restore);
                if (copy == null) continue;
                copies.Add(copy);
            }
            if (copies.Count == 0) return;

            var undoCopies = new List<PlacedObject>(copies);
            Undo.Push($"group duplicate ({copies.Count})", () =>
            {
                foreach (var c in undoCopies)
                {
                    if (SelectionSys.Current.Placed == c) SelectionSys.Deselect();
                    PlacedManager.Delete(c);
                }
                SelectionSys.PruneMulti();
                SetDirty();
            });

            // The copies become the new group.
            var newMembers = new List<Selection>();
            foreach (var c in copies) newMembers.Add(new Selection { Placed = c });
            SelectionSys.SetMulti(newMembers);
            SetDirty();
            ShowToast($"Duplicated {copies.Count} objects");
        }

        // ──────────────────────────────────────────────────────────── grouping ──

        // Turns the current multi-selection into a persistent group: selecting any
        // member later (world click or LIST row) reselects the whole set.
        public void GroupSelected()
        {
            if (ReadOnlyBlock()) return;
            var members = new List<PlacedObject>();
            foreach (var m in SelectionSys.IsMulti ? SelectionSys.Multi : new List<Selection> { SelectionSys.Current })
                if (m.IsPlaced && m.Placed.Root != null) members.Add(m.Placed);
            if (members.Count < 2)
            {
                ShowToast("Select 2+ objects (Ctrl+Click) to group them");
                return;
            }

            var prevIds = new Dictionary<PlacedObject, string>();
            foreach (var p in members) prevIds[p] = p.GroupId;

            string groupId = Guid.NewGuid().ToString("N");
            foreach (var p in members) p.GroupId = groupId;

            Undo.Push($"group {members.Count} objects", () =>
            {
                foreach (var kv in prevIds)
                    if (kv.Key.Root != null) kv.Key.GroupId = kv.Value;
                SetDirty();
            });

            SetDirty();
            ShowToast($"Grouped {members.Count} objects — click any of them to reselect the group");
        }

        public void UngroupSelected()
        {
            if (ReadOnlyBlock()) return;
            var members = new List<PlacedObject>();
            foreach (var m in SelectionSys.IsMulti ? SelectionSys.Multi : new List<Selection> { SelectionSys.Current })
                if (m.IsPlaced && m.Placed.Root != null && m.Placed.GroupId != null) members.Add(m.Placed);
            if (members.Count == 0) return;

            var prevIds = new Dictionary<PlacedObject, string>();
            foreach (var p in members) prevIds[p] = p.GroupId;
            foreach (var p in members) p.GroupId = null;

            Undo.Push($"ungroup {members.Count} objects", () =>
            {
                foreach (var kv in prevIds)
                    if (kv.Key.Root != null) kv.Key.GroupId = kv.Value;
                SetDirty();
            });

            SetDirty();
            ShowToast($"Ungrouped {members.Count} objects");
        }

        // ────────────────────────────────────────────────────────────── color ──

        private IEnumerable<PlacedObject> ColorTargets()
        {
            if (SelectionSys.IsMulti)
            {
                foreach (var m in SelectionSys.Multi)
                    if (m.IsPlaced && m.Placed.Root != null) yield return m.Placed;
            }
            else if (SelectionSys.Current.IsPlaced && SelectionSys.Current.Placed.Root != null)
            {
                yield return SelectionSys.Current.Placed;
            }
        }

        private void PushColorUndo(List<PlacedObject> targets)
        {
            var prev = new List<(PlacedObject p, TintColor tint, float[] custom)>();
            foreach (var p in targets) prev.Add((p, p.Tint, (float[])p.CustomColor?.Clone()));
            Undo.Push($"color change ({targets.Count})", () =>
            {
                foreach (var (p, tint, custom) in prev)
                {
                    if (p.Root == null) continue;
                    if (custom != null) PlacedManager.ApplyCustomColor(p, new Color(custom[0], custom[1], custom[2]));
                    else PlacedManager.ApplyTint(p, tint);
                }
                SetDirty();
            });
        }

        public void TintSelected(TintColor tint)
        {
            if (ReadOnlyBlock()) return;
            var targets = new List<PlacedObject>(ColorTargets());
            if (targets.Count == 0) return;
            PushColorUndo(targets);
            foreach (var p in targets) PlacedManager.ApplyTint(p, tint);
            SetDirty();
        }

        public void SetCustomColorSelected(Color color)
        {
            if (ReadOnlyBlock()) return;
            var targets = new List<PlacedObject>(ColorTargets());
            if (targets.Count == 0)
            {
                ShowToast("Select an object first");
                return;
            }
            PushColorUndo(targets);
            foreach (var p in targets) PlacedManager.ApplyCustomColor(p, color);
            SetDirty();
            ShowToast($"Color applied to {targets.Count} object(s)");
        }

        public void ClearColorSelected()
        {
            if (ReadOnlyBlock()) return;
            var targets = new List<PlacedObject>(ColorTargets());
            if (targets.Count == 0) return;
            PushColorUndo(targets);
            foreach (var p in targets) PlacedManager.ClearColor(p);
            SetDirty();
        }

        public void UndoLast()
        {
            if (Undo.Undo(out string label))
                ShowToast($"Undone: {label}  ({Undo.Count} more)");
            else
                ShowToast("Nothing to undo");
        }

        private void HandleWorldClick()
        {
            // RMB owns the pointer while rotating the editor camera. Test the physical
            // button as well as our state flag so the very first/last transition frame
            // cannot leak a left click through to stamping, picking, or a gizmo handle.
            if (_rightMouseLook || UnityEngine.Input.GetMouseButton(1))
            {
                if (Gizmo.IsDragging)
                {
                    Gizmo.CancelDrag();
                    ClearPendingUndo();
                }
                return;
            }

            // Ongoing gizmo drag owns the mouse until release.
            if (Gizmo.IsDragging)
            {
                bool multi = SelectionSys.IsMulti;
                if (!UnityEngine.Input.GetMouseButton(0))
                {
                    Gizmo.EndDrag();
                    var dragged = SelectionSys.Current;
                    if (multi)
                    {
                        foreach (var start in _multiDragStarts)
                            if (start.Raw && start.Go != null) LevelEdits.RecordTransform(start.Go);
                    }
                    else if (dragged.IsRaw)
                    {
                        LevelEdits.RecordTransform(dragged.Raw);
                    }
                    if (_pendingMarkerUndo != null)
                    {
                        string label = multi
                            ? $"group edit ({SelectionSys.Multi.Count} objects)"
                            : $"edit of {dragged.DisplayName}";
                        Undo.Push(label, _pendingMarkerUndo);
                        _pendingMarkerUndo = null;
                    }
                    else
                    {
                        PushTransformUndoIfChanged();
                    }
                    SetDirty();
                }
                else
                {
                    var dragRay = MouseRay();
                    if (dragRay.HasValue) Gizmo.UpdateDrag(dragRay.Value);
                    if (multi) ApplyMultiDrag();
                }
                return;
            }

            if (!UnityEngine.Input.GetMouseButtonDown(0)) return;
            // Ask the windows directly whether the mouse is on them — clicks on the menu
            // must never reach the world.
            if (_menu.ContainsMouse() || _mapsHub.ContainsMouse()) return;

            var ray = MouseRay();
            if (!ray.HasValue) return;

            // Ctrl+Click = multi-selection toggle; it never grabs the gizmo or stamps.
            bool ctrlClick = Input.IsCtrlHeld();

            // Gizmo handles win over selection picking — on clones, level objects and
            // marker proxies alike. Skipped on play-only maps (no editing gizmo).
            var gizmoTarget = ReadOnly ? null : GizmoTarget();
            if (!ctrlClick && gizmoTarget != null && Gizmo.TryBeginDrag(ray.Value, gizmoTarget, Camera.main))
            {
                if (SelectionSys.IsMulti)
                {
                    BeginMultiDrag();
                    return;
                }

                // Capture the pristine state of a level object before the drag mutates it.
                if (SelectionSys.Current.IsRaw) LevelEdits.CaptureOriginal(SelectionSys.Current.Raw);

                // Arm the Ctrl+Z entry for this drag.
                if (SelectionSys.Current.IsMarker)
                    _pendingMarkerUndo = CaptureMarkersState();
                else
                    CaptureTransformUndo(gizmoTarget.gameObject, SelectionSys.Current.IsRaw);
                return;
            }

            var previousSelection = SelectionSys.Current;
            bool hit = SelectionSys.PickAtMouse(UnlockOriginals, PickInvisible, out Vector3 hitPoint,
                additive: ctrlClick);

            if (ctrlClick)
            {
                // Only merge when the click actually picked something (PickAtMouse
                // leaves Current untouched on empty space).
                if (!ReferenceEquals(SelectionSys.Current, previousSelection))
                {
                    SelectionSys.CtrlMerge(previousSelection);
                    if (SelectionSys.IsMulti)
                        ShowToast($"{SelectionSys.Multi.Count} objects selected (Ctrl+Click to add/remove)");
                }
                return;
            }

            // Markers (goal/spawn boxes have no colliders): select whichever is closer
            // than the physics hit, so they're clickable like any other object.
            float worldDist = hit
                ? Vector3.Distance(ray.Value.origin, hitPoint)
                : float.MaxValue;
            string marker = null;
            int markerIndex = 0;
            float markerDist = worldDist;
            if (Goal?.Center != null)
            {
                if (SelectionSystem.RayIntersectsOBB(ray.Value, VecUtil.ToVector3(Goal.Center),
                        VecUtil.ToVector3(Goal.Size, Vector3.one * 4f), VecUtil.ToRotation(Goal.Rot),
                        out float d) && d < markerDist)
                    { marker = "goal"; markerIndex = 0; markerDist = d; }
            }
            if (Spawn?.Pos != null)
            {
                var b = new Bounds(VecUtil.ToVector3(Spawn.Pos) + Vector3.up * 1f, new Vector3(1f, 2f, 1f));
                if (SelectionSystem.RayIntersectsAABB(ray.Value, b, out float d) && d < markerDist)
                    { marker = "spawn"; markerIndex = 0; markerDist = d; }
            }
            for (int i = 0; i < Checkpoints.Count; i++)
            {
                var cp = Checkpoints[i];
                if (cp?.Pos == null) continue;
                if (cp.Size != null)
                {
                    if (SelectionSystem.RayIntersectsOBB(ray.Value, VecUtil.ToVector3(cp.Pos),
                            VecUtil.ToVector3(cp.Size, Vector3.one * 4f), VecUtil.ToRotation(cp.Rot),
                            out float bd) && bd < markerDist)
                        { marker = "checkpoint"; markerIndex = i; markerDist = bd; }
                    continue;
                }
                float r = Mathf.Max(0.5f, cp.Radius);
                var b = new Bounds(VecUtil.ToVector3(cp.Pos) + Vector3.up * 1f, Vector3.one * r * 2f);
                if (SelectionSystem.RayIntersectsAABB(ray.Value, b, out float d) && d < markerDist)
                    { marker = "checkpoint"; markerIndex = i; markerDist = d; }
            }
            for (int i = 0; i < ResetZones.Count; i++)
            {
                var zone = ResetZones[i];
                if (zone?.Center == null) continue;
                if (SelectionSystem.RayIntersectsOBB(ray.Value, VecUtil.ToVector3(zone.Center),
                        VecUtil.ToVector3(zone.Size, Vector3.one * 4f), VecUtil.ToRotation(zone.Rot),
                        out float d) && d < markerDist)
                    { marker = "reset"; markerIndex = i; markerDist = d; }
            }
            for (int i = 0; i < VoiceTriggers.Count; i++)
            {
                var trigger = VoiceTriggers[i];
                if (trigger?.Center == null) continue;
                if (SelectionSystem.RayIntersectsOBB(ray.Value, VecUtil.ToVector3(trigger.Center),
                        VecUtil.ToVector3(trigger.Size, Vector3.one * 4f), VecUtil.ToRotation(trigger.Rot),
                        out float d) && d < markerDist)
                    { marker = "voice"; markerIndex = i; markerDist = d; }
            }
            if (Ball?.Center != null)
            {
                float r = Mathf.Max(0.25f, Ball.Radius);
                var b = new Bounds(VecUtil.ToVector3(Ball.Center), Vector3.one * r * 2f);
                if (SelectionSystem.RayIntersectsAABB(ray.Value, b, out float d) && d < markerDist)
                    { marker = "ball"; markerIndex = 0; markerDist = d; }
            }
            for (int i = 0; i < SoccerGoals.Count; i++)
            {
                var goal = SoccerGoals[i];
                if (goal?.Center == null) continue;
                if (SelectionSystem.RayIntersectsOBB(ray.Value, VecUtil.ToVector3(goal.Center),
                        VecUtil.ToVector3(goal.Size, Vector3.one * 4f), VecUtil.ToRotation(goal.Rot),
                        out float d) && d < markerDist)
                    { marker = "soccergoal"; markerIndex = i; markerDist = d; }
            }
            if (Scoreboard?.Pos != null)
            {
                // Board plane ≈ 4×2 digit-units drawn at scale*0.5 → half-metre depth.
                float s = Mathf.Max(0.2f, Scoreboard.Scale) * 0.5f;
                if (SelectionSystem.RayIntersectsOBB(ray.Value, VecUtil.ToVector3(Scoreboard.Pos),
                        new Vector3(4.6f * s, 2.4f * s, 0.6f), VecUtil.ToRotation(Scoreboard.Rot),
                        out float d) && d < markerDist)
                    { marker = "scoreboard"; markerIndex = 0; markerDist = d; }
            }
            if (marker != null)
            {
                SelectionSys.SelectMarker(marker, markerIndex);
                return;
            }

            // Stamp placement only when the master mouse-place switch is on.
            if (MousePlaceEnabled && StampEntry != null && hit)
            {
                var entry = StampEntry;
                // One stamp = one copy; picking STAMP again places another.
                StampEntry = null;
                PlaceEntryAt(entry, hitPoint);
            }
        }

        private Ray? MouseRay()
        {
            var cam = Camera.main;
            if (cam == null) return null;
            return cam.ScreenPointToRay(UnityEngine.Input.mousePosition);
        }

        private void HandleEditKeys()
        {
            // Play-only map: no keyboard editing at all (undo/save/etc. are gated too).
            if (ReadOnly) return;

            var sel = SelectionSys.Current;

            // Gizmo mode hotkeys (1/2/3, like Unity's W/E/R but free of fly-key conflicts)
            if (Input.WasKeyPressed("gzMove", KeyCode.Alpha1)) Gizmo.Mode = GizmoMode.Move;
            if (Input.WasKeyPressed("gzRot", KeyCode.Alpha2)) Gizmo.Mode = GizmoMode.Rotate;
            if (Input.WasKeyPressed("gzScale", KeyCode.Alpha3)) Gizmo.Mode = GizmoMode.Scale;

            if (Input.IsCtrlHeld() && Input.WasKeyPressed("dup", KeyCode.D))
            {
                DuplicateSelected();
                return;
            }

            if (!sel.IsValid) return;

            float step = EditorConfig.Settings.NudgeStep * MoveSpeedMultiplier;

            // Camera-relative nudge snapped to world axes so the arrows always mean
            // "away from me / towards me / left / right" as seen on screen.
            Vector3 fwd = CameraAxisForward();
            Vector3 right = Quaternion.Euler(0, 90, 0) * fwd;

            if (Input.WasKeyPressed("nUp", KeyCode.UpArrow)) MoveSelected(fwd * step);
            if (Input.WasKeyPressed("nDown", KeyCode.DownArrow)) MoveSelected(-fwd * step);
            if (Input.WasKeyPressed("nLeft", KeyCode.LeftArrow)) MoveSelected(-right * step);
            if (Input.WasKeyPressed("nRight", KeyCode.RightArrow)) MoveSelected(right * step);
            if (Input.WasKeyPressed("nPgUp", KeyCode.PageUp)) MoveSelected(Vector3.up * step);
            if (Input.WasKeyPressed("nPgDn", KeyCode.PageDown)) MoveSelected(Vector3.down * step);

            if (Input.WasKeyPressed("rotL", KeyCode.LeftBracket)) RotateSelectedY(-RotateStepDegrees);
            if (Input.WasKeyPressed("rotR", KeyCode.RightBracket)) RotateSelectedY(RotateStepDegrees);

            if (Input.WasKeyPressed("scUp", KeyCode.KeypadPlus) || Input.WasKeyPressed("scUp2", KeyCode.Equals))
                ScaleSelected(ScaleStep);
            if (Input.WasKeyPressed("scDn", KeyCode.KeypadMinus) || Input.WasKeyPressed("scDn2", KeyCode.Minus))
                ScaleSelected(-ScaleStep);

            if (Input.WasKeyPressed("del", KeyCode.Delete)) DeleteSelected();
        }

        private Vector3 CameraAxisForward()
        {
            var cam = Finder.FindCameraTransform();
            Vector3 fwd = cam != null ? cam.forward : Vector3.forward;
            fwd.y = 0;
            if (fwd.sqrMagnitude < 0.001f) fwd = Vector3.forward;
            fwd.Normalize();
            // Snap to the nearest world axis
            return Mathf.Abs(fwd.x) > Mathf.Abs(fwd.z)
                ? new Vector3(Mathf.Sign(fwd.x), 0, 0)
                : new Vector3(0, 0, Mathf.Sign(fwd.z));
        }

        // ─────────────────────────────────────────────────────── mode switching ──

        public void SetMode(EditorMode newMode)
        {
            if (newMode == Mode) return;
            _timesViewer?.Close();   // the Off-mode windows never outlive a mode change
            if (Mode == EditorMode.Off) _mapsHub?.Close();   // (leaving Editor closes it below)
            // Play-only maps lock the WHOLE editor, not just the edit operations —
            // otherwise fly mode + closing the mod mid-course is a free teleport cheat
            // ("start the run from wherever I flew to"). Play ↔ Off only; discarding
            // the map (F6 twice) is the only way back into the editor.
            if (newMode == EditorMode.Editor && ReadOnly)
            {
                ShowToast($"Play-only map — editor locked. {EditorConfig.Settings.TogglePlayKey}: play it, " +
                          $"{EditorConfig.Settings.ToggleEditorKey} twice: discard it");
                return;
            }
            var old = Mode;
            Mode = newMode;
            // Every mode change teleports or freezes things: let go of anything holding
            // the player first, as the game does before its own teleports.
            PlayerAttachments.ReleaseAll(Finder.FindPlayer());

            try
            {
                // Leave old mode
                if (old == EditorMode.Editor)
                {
                    // Closing the editor / starting a run are the moments a crash hurts
                    // most — snapshot to the autosave right now.
                    AutosaveNow("leaving editor");
                    if (CursorFree) SetCursorFree(false);
                    _mapsHub.Close();
                    Fly.Exit();
                    Highlight.Hide();
                    Gizmo.CancelDrag();
                    Gizmo.Hide();
                    Xray.HideAll();
                    HideMarkerVisuals();
                }
                else if (old == EditorMode.Play)
                {
                    PlayMode.Exit();
                }

                // Enter new mode
                if (newMode == EditorMode.Editor)
                {
                    // In the background: the first sweep of a full-game level froze the
                    // game for seconds. The cached catalog shows meanwhile.
                    if (!Catalog.HasScanned) Catalog.BeginScan();
                    // Arm the warm-up rescans once per scene: lazily-loaded content
                    // appears during the first minute, then the catalog stabilizes.
                    if (_warmupBaseTime < 0) _warmupBaseTime = Time.time;
                    if (_workingSnapshot == null) NewMap(silent: true);
                    Fly.Enter();
                    Multiplayer.OnEnteredEditor();   // apply a map queued during Play
                    var k = EditorConfig.Settings;
                    ShowToast($"EDITOR — {k.ToggleCursorKey}: free cursor, {k.MapsHubKey}: maps, {k.TogglePlayKey}: Play mode, {k.ToggleEditorKey}: close");
                }
                else if (newMode == EditorMode.Play)
                {
                    RefreshSnapshot();
                    if (string.IsNullOrEmpty(MapId)) MapId = Guid.NewGuid().ToString("N");
                    // Re-sweep: some zones are spawnable and may have appeared since load.
                    RespawnZoneGuard.DisableAll();
                    PlayMode.Enter(Spawn, Goal, BaseMode == MapBaseMode.Blank, MapName, MapId,
                        Checkpoints, ResetZones, Ball, SoccerGoals, VoiceTriggers);
                    ShowToast($"PLAY — {EditorConfig.Settings.RestartRunKey} / pad X: retry (last coin), Shift+{EditorConfig.Settings.RestartRunKey} / LB+X: full restart, {EditorConfig.Settings.TogglePlayKey}: editor");
                }

                Features.ModeChanged(old, newMode);
                MapEditorPlugin.Logger.LogInfo($"[MODE] {old} → {newMode}");
            }
            catch (Exception ex)
            {
                MapEditorPlugin.Logger.LogError($"[MODE] Error switching mode: {ex}");
            }
        }

        public void SetCursorFree(bool free)
        {
            EndRightMouseLook();
            CursorFree = free;
            try
            {
                if (free)
                {
                    if (!_devicesDisabled)
                    {
                        // Kill the game's input (camera look, pause menu) while we use the
                        // mouse; our own UI reads legacy Input, which keeps working.
                        if (UnityEngine.InputSystem.Keyboard.current != null)
                            UnityEngine.InputSystem.InputSystem.DisableDevice(UnityEngine.InputSystem.Keyboard.current);
                        if (UnityEngine.InputSystem.Mouse.current != null)
                            UnityEngine.InputSystem.InputSystem.DisableDevice(UnityEngine.InputSystem.Mouse.current);
                        _devicesDisabled = true;
                    }
                    Cursor.lockState = CursorLockMode.None;
                    Cursor.visible = true;
                }
                else
                {
                    if (_devicesDisabled)
                    {
                        if (UnityEngine.InputSystem.Keyboard.current != null)
                            UnityEngine.InputSystem.InputSystem.EnableDevice(UnityEngine.InputSystem.Keyboard.current);
                        if (UnityEngine.InputSystem.Mouse.current != null)
                            UnityEngine.InputSystem.InputSystem.EnableDevice(UnityEngine.InputSystem.Mouse.current);
                        _devicesDisabled = false;
                    }
                    Cursor.lockState = CursorLockMode.Locked;
                    Cursor.visible = false;
                    Input.ResetEdges();
                    _menu.UnfocusFields();
                    _mapsHub.UnfocusFields();
                }
            }
            catch (Exception ex)
            {
                MapEditorPlugin.Logger.LogWarning($"[CURSOR] Error toggling cursor: {ex.Message}");
            }
            if (EditorConfig.VerboseLogs)
                MapEditorPlugin.Logger.LogInfo($"[CURSOR] free={free}");
        }

        // Independent of SetCursorFree/CursorFree (an Editor-mode concept): Play mode
        // never otherwise touches cursor lock, but the post-run upload prompt needs a
        // clickable cursor for its buttons. Self-corrects every frame, so leaving Play
        // (or the prompt closing) while it's active restores the game's own cursor
        // control on the very next Update().
        private bool _playPromptCursorFree;

        private void UpdatePlayPromptCursor()
        {
            // Windows outside editor mode that need a clickable cursor: the post-run
            // upload prompt (Play), the play-only leaderboard viewer and the maps hub (Off).
            bool wantFree = (Mode == EditorMode.Play && PlayMode.UploadPrompt == UploadPromptState.Offered)
                || (Mode == EditorMode.Off && ((_timesViewer != null && _timesViewer.Visible)
                                               || (_mapsHub != null && _mapsHub.Visible)));
            if (wantFree == _playPromptCursorFree) return;
            _playPromptCursorFree = wantFree;

            try
            {
                if (wantFree)
                {
                    if (UnityEngine.InputSystem.Keyboard.current != null)
                        UnityEngine.InputSystem.InputSystem.DisableDevice(UnityEngine.InputSystem.Keyboard.current);
                    if (UnityEngine.InputSystem.Mouse.current != null)
                        UnityEngine.InputSystem.InputSystem.DisableDevice(UnityEngine.InputSystem.Mouse.current);
                    Cursor.lockState = CursorLockMode.None;
                    Cursor.visible = true;
                }
                else
                {
                    if (UnityEngine.InputSystem.Keyboard.current != null)
                        UnityEngine.InputSystem.InputSystem.EnableDevice(UnityEngine.InputSystem.Keyboard.current);
                    if (UnityEngine.InputSystem.Mouse.current != null)
                        UnityEngine.InputSystem.InputSystem.EnableDevice(UnityEngine.InputSystem.Mouse.current);
                    Cursor.lockState = CursorLockMode.Locked;
                    Cursor.visible = false;
                }
            }
            catch (Exception ex)
            {
                MapEditorPlugin.Logger.LogWarning($"[PLAY] Upload-prompt cursor toggle error: {ex.Message}");
            }
        }

        // ───────────────────────────────────────────────────────── map lifecycle ──

        private float _readOnlyToastAt = -99f;

        // The times-viewer's compatibility action uses the same unload-and-return path
        // as F6 while playing a downloaded map.
        public void DiscardPlayOnlyMap()
        {
            ExitDownloadedPlayOnlyMap();
        }

        private void CaptureDownloadedMapReturn()
        {
            var player = Finder.FindPlayerTransform();
            if (player == null) { _hasDownloadedMapReturn = false; return; }
            _downloadedMapReturnPos = player.position;
            _downloadedMapReturnYaw = player.eulerAngles.y;
            _hasDownloadedMapReturn = true;
        }

        public void ExitDownloadedPlayOnlyMap()
        {
            if (!ReadOnly) return;
            Vector3 returnPos = _downloadedMapReturnPos;
            float returnYaw = _downloadedMapReturnYaw;
            bool restorePosition = _hasDownloadedMapReturn;

            SetMode(EditorMode.Off);
            NewMap(silent: true); // despawn objects, restore level edits/base, clear markers/session
            _hasDownloadedMapReturn = false;

            if (restorePosition)
                PlayMode.TeleportToPosition(returnPos, returnYaw);
            ShowToast(restorePosition
                ? "Downloaded map unloaded — returned to previous position"
                : "Downloaded map unloaded");
        }
        // Returns true (and nags, throttled) when the current map is play-only, so edit
        // operations can early-return. Selection/teleport/play stay allowed.
        public bool ReadOnlyBlock()
        {
            if (!ReadOnly) return false;
            if (Time.unscaledTime - _readOnlyToastAt > 2f)
            {
                _readOnlyToastAt = Time.unscaledTime;
                ShowToast("This map is play-only — the creator locked editing");
            }
            return true;
        }

        public void SetDirty()
        {
            Dirty = true;
            if (_autosaveDirtySince < 0) _autosaveDirtySince = Time.unscaledTime;
            RefreshSnapshot();
            Multiplayer?.NotifyDirty();
        }

        private void RefreshSnapshot()
        {
            _workingSnapshot = BuildMapFile();
        }

        public MapFile BuildMapFile()
        {
            // Unresolved (pending) objects ride along in every snapshot: saves keep
            // them, and the sync diff never mistakes them for deletions.
            var objects = PlacedManager.Snapshot();
            if (_unresolvedObjects.Count > 0) objects.AddRange(_unresolvedObjects);
            return new MapFile
            {
                FormatVersion = MapFile.CURRENT_FORMAT_VERSION,
                MapId = MapId,
                Editable = Editable,
                AuthorName = AuthorName,
                AuthorSteamId = AuthorSteamId,
                OwnerSteamId = OwnerSteamId,
                Name = MapName,
                BaseMode = BaseMode,
                GameScene = _lastSceneName,
                Spawn = Spawn,
                Goal = Goal,
                Objects = objects,
                LevelEdits = LevelEdits.Snapshot(),
                Checkpoints = new List<CheckpointData>(Checkpoints),
                ResetZones = new List<ResetZoneData>(ResetZones),
                Ball = Ball,
                SoccerGoals = new List<SoccerGoalData>(SoccerGoals),
                Scoreboard = Scoreboard,
                VoiceTriggers = new List<VoiceTriggerData>(VoiceTriggers),
                PackageAssets = _packageAssets,
                PackageCodeHash = _packageCodeHash,
            };
        }

        private void UpdateAutosave()
        {
            if (!Dirty || _autosaveDirtySince < 0) return;
            if (Time.unscaledTime - _autosaveDirtySince < EditorConfig.Settings.AutosaveIntervalSeconds) return;
            AutosaveNow("interval");
        }

        private void AutosaveNow(string reason)
        {
            if (!Dirty) return;
            try
            {
                RefreshSnapshot();
                Maps.SaveAutosave(_workingSnapshot);
                LastAutosaveTime = Time.unscaledTime;
                _autosaveDirtySince = Time.unscaledTime; // keep autosaving while still dirty
                MapEditorPlugin.Logger.LogInfo($"[MAP] Autosaved ({reason}).");
            }
            catch (Exception ex)
            {
                MapEditorPlugin.Logger.LogError($"[MAP] Autosave error: {ex.Message}");
            }
        }

        // Ctrl+S: overwrite the current file, or create one from the map name.
        public void QuickSave()
        {
            if (ReadOnlyBlock()) return;
            if (!SaveOverwrite())
                SaveAsNew(MapName);
        }

        public void NewMap(bool silent = false)
        {
            PlacedManager.WipeAll();
            _packageAssets = new List<MapPackageAsset>();
            _packageCodeHash = null;
            PackageBehaviors.SetAssets(_packageAssets, null);
            PackageGeometry.SetAssets(_packageAssets);
            Catalog.SetPackageEntries(PackageGeometry.Names);
            LevelEdits.RestoreAll();
            SelectionSys.Deselect();
            BlankCanvas.Restore();
            MapName = "Untitled";
            MapId = System.Guid.NewGuid().ToString("N");
            Editable = true;
            AuthorName = null;
            AuthorSteamId = 0;
            // A fresh map belongs to whoever creates it; 0 without Steam (see MapOwnership).
            OwnerSteamId = LocalSteamId;
            ReadOnly = false;
            CurrentFileName = null;
            BaseMode = MapBaseMode.Overlay;
            Spawn = null;
            Goal = null;
            Checkpoints.Clear();
            ResetZones.Clear();
            Ball = null;
            SoccerGoals.Clear();
            Scoreboard = null;
            VoiceTriggers.Clear();
            _unresolvedObjects.Clear();
            Dirty = false;
            _autosaveDirtySince = -1f;
            LoadReport = "";
            Undo.Clear();
            ClearPendingUndo();
            RefreshSnapshot();

            // WipeAll may destroy the downloaded platform currently beneath the player.
            // Unity then omits OnCollisionExit, leaving GroundContact convinced the
            // player is grounded forever (and re-arming jump in mid-air). Destroy is
            // deferred, so purge dead contacts a couple of frames after this swap.
            GroundContactFix.ScheduleAfterMapSwap();

            // A user-invoked "New map" wipes the co-edit session for everyone (DELETEs
            // for every synced key). The SILENT call — the editor's first-open default
            // init — must never broadcast: it races the initial seed from peers and
            // could clobber their map with an empty "Untitled".
            if (!silent)
            {
                Multiplayer?.NotifyDirty();
                ShowToast("New empty map");
            }
        }

        public bool SaveOverwrite()
        {
            if (string.IsNullOrEmpty(CurrentFileName)) return false;
            try
            {
                RefreshSnapshot();
                Maps.Save(_workingSnapshot, CurrentFileName);
                Dirty = false;
                _autosaveDirtySince = -1f;
                ShowToast($"Saved \"{MapName}\" ({PlacedManager.Count} objects)");
                return true;
            }
            catch (Exception ex)
            {
                MapEditorPlugin.Logger.LogError($"[MAP] Save error: {ex}");
                ShowToast($"ERROR saving: {ex.Message}");
                return false;
            }
        }

        public bool SaveAsNew(string name)
        {
            if (ReadOnlyBlock()) return false;
            if (string.IsNullOrWhiteSpace(name)) name = MapName;
            MapName = name.Trim();
            string fileName = Maps.CreateAvailableName(MapName, CurrentFileName);

            CurrentFileName = fileName;
            return SaveOverwrite();
        }

        public void LoadMap(string fileName)
        {
            try
            {
                var map = Maps.Load(fileName);
                ApplyMapFile(map, resetDirty: true);
                // Autosave slots are recovery buffers, never a save target.
                CurrentFileName = fileName.StartsWith(MapSerializer.AUTOSAVE_NAME) ? null : fileName;
                ShowToast($"Loaded \"{MapName}\" — {LoadReport}");
                // Play-only: never leave the user sitting in the editor with fly mode.
                if (ReadOnly && Mode == EditorMode.Editor)
                {
                    SetMode(EditorMode.Play);
                    ShowToast($"\"{MapName}\" is play-only — straight into Play. {EditorConfig.Settings.TogglePlayKey}: stop playing");
                }
            }
            catch (Exception ex)
            {
                MapEditorPlugin.Logger.LogError($"[MAP] Load error: {ex}");
                ShowToast($"ERROR loading \"{fileName}\": {ex.Message}");
            }
        }

        // ─────────────────────────────────────────────────────── online maps ──

        // Whether the local player owns this online map (has its secret token).
        public bool OwnsOnlineMap(string mapId)
            => !string.IsNullOrEmpty(mapId) && EditorConfig.Settings.OwnerTokens.ContainsKey(mapId);

        // Upload the current working map to the community library. Stamps author from
        // Steam, mints an owner token on first upload (kept locally). editable=false
        // marks it play-only for everyone else.
        public void UploadCurrentMap(bool editable)
        {
            if (!OnlineMaps.Configured) { ShowToast("Online maps not configured"); return; }
            // The online library transports map JSON, not package binary entries.
            if (_packageAssets.Count > 0) { ShowToast("Packaged geometry maps must be shared as .fihmap.zip files"); return; }
            if (ReadOnly) { ShowToast("Play-only maps cannot be uploaded"); return; }
            if (!HasWorkingContent()) { ShowToast("Nothing to upload — the map is empty"); return; }
            // A play-only map without a spawn would "play from wherever you stand" —
            // trivially cheatable. Force the author to define the intended start.
            if (!editable && Spawn?.Pos == null)
            {
                ShowToast("Play-only maps need a spawn — Set Spawn Here (TOOLS) first");
                return;
            }
            if (string.IsNullOrEmpty(MapId)) MapId = Guid.NewGuid().ToString("N");

            var (sid, name) = SteamIdentity();

            // Reuse our token if we've uploaded this map before, else mint a candidate token.
            // Do NOT persist the candidate token until the server confirms the upload.
            string uploadMapId = MapId;
            if (!EditorConfig.Settings.OwnerTokens.TryGetValue(uploadMapId, out string token))
            {
                token = Guid.NewGuid().ToString("N");
            }

            var map = BuildMapFile();
            map.AuthorName = name;
            map.AuthorSteamId = sid;
            // Owner-less older maps get the uploader as owner in the published copy too.
            if (map.OwnerSteamId == 0) map.OwnerSteamId = sid;
            map.Editable = editable;

            ShowToast("Uploading map…");
            OnlineMaps.Upload(map, token, result => RunOnMainThread(() =>
            {
                if (result == "inserted" || result == "updated")
                {
                    EditorConfig.Settings.OwnerTokens[uploadMapId] = token;
                    EditorConfig.Save();

                    AuthorName = name;
                    AuthorSteamId = sid;
                    // The server just accepted our token: stamp older owner-less maps.
                    if (OwnerSteamId == 0) OwnerSteamId = sid;
                    Editable = editable;
                    RefreshReadOnly();
                    RefreshSnapshot();

                    ShowToast($"Map uploaded ({(editable ? "editable" : "play-only")}) — \"{MapName}\"");
                    OnlineMaps.RefreshList(force: true);
                    // Clips can only be attached once the server knows this map's token.
                    // Always runs, even with no triggers, so removed clips get unlinked.
                    VoiceClips.UploadForMap(uploadMapId, token, map.VoiceTriggers, summary => ShowToast(summary, 5f));
                }
                else if (result == "forbidden")
                {
                    ShowToast("Upload rejected: this map id belongs to someone else");
                }
                else
                {
                    ShowToast($"Upload failed: {result}");
                }
            }));
        }

        // Download an online map and load it. If it's play-only and we don't own it,
        // ApplyMapFile sets ReadOnly.
        public void DownloadAndLoadMap(string mapId)
        {
            if (!OnlineMaps.Configured) { ShowToast("Online maps not configured"); return; }
            ShowToast("Downloading map…");
            OnlineMaps.Download(mapId,
                onLoaded: map => RunOnMainThread(() =>
                {
                    try
                    {
                        bool playOnlyDownload = !map.Editable
                            && !EditorConfig.Settings.OwnerTokens.ContainsKey(map.MapId ?? "");
                        if (playOnlyDownload) CaptureDownloadedMapReturn();
                        else _hasDownloadedMapReturn = false;
                        ApplyMapFile(map, resetDirty: true);
                        CurrentFileName = null;   // an online map isn't a local file yet
                        ShowToast($"Loaded \"{MapName}\"{(ReadOnly ? " (play-only)" : "")} — {LoadReport}");
                        // A play-only download must always activate PlayModeController.
                        // Downloads can start from the Off-mode map browser as well as
                        // Editor; leaving Mode Off makes data-driven reset zones inert
                        // even though native RespawnOnTouch objects still function.
                        if (ReadOnly && Mode != EditorMode.Play)
                        {
                            SetMode(EditorMode.Play);
                            ShowToast($"\"{MapName}\" is play-only — straight into Play. {EditorConfig.Settings.TogglePlayKey}: stop playing");
                        }
                    }
                    catch (Exception ex)
                    {
                        ShowToast($"Load error: {ex.Message}");
                    }
                }),
                onError: err => RunOnMainThread(() => ShowToast($"Download failed: {err}")));
        }

        // Delete one of your own online maps (owner-token gated server-side).
        public void DeleteOnlineMap(string mapId)
        {
            if (!EditorConfig.Settings.OwnerTokens.TryGetValue(mapId, out string token))
            {
                ShowToast("You can only delete maps you uploaded");
                return;
            }
            OnlineMaps.Delete(mapId, token, result => RunOnMainThread(() =>
            {
                if (result == "deleted")
                {
                    EditorConfig.Settings.OwnerTokens.Remove(mapId);
                    EditorConfig.Save();
                    ShowToast("Online map deleted");
                    OnlineMaps.RefreshList(force: true);
                }
                else if (result == "forbidden")
                {
                    EditorConfig.Settings.OwnerTokens.Remove(mapId);
                    EditorConfig.Save();
                    ShowToast("Delete rejected: you do not own this map");
                    OnlineMaps.RefreshList(force: true);
                }
                else ShowToast($"Delete failed: {result}");
            }));
        }

        // Whether the working map has anything worth sending to a joining peer.
        public bool HasMapContent() => HasWorkingContent();

        // ───────────────────────────────────────────── remote sync (multiplayer) ──
        // Applied by MultiplayerSync when an incoming op wins its per-key
        // last-writer-wins check. Each mutates exactly one unit directly — no wipe,
        // no full rebuild — so co-editing with several people never stutters and
        // never rolls back a newer edit that happened to arrive out of order.

        public void ApplyRemoteObjectUpsert(MapObjectData data)
        {
            if (string.IsNullOrEmpty(data?.Uid)) return;
            try
            {
                var existing = PlacedManager.FindByUid(data.Uid);
                // The host owns network objects: new settings from a peer need a respawn
                // so FishNet ships the new spawner data to everyone.
                if (existing?.NetworkSpawner != null && existing.NetworkSettingsDiffer(data))
                {
                    ReplacePlacedFromData(data.Uid, data, SelectionSys.Current.Placed == existing);
                    return;
                }
                if (existing != null && existing.Root != null)
                {
                    var t = existing.Root.transform;
                    PlacedManager.SetAuthoredPose(existing,
                        VecUtil.ToVector3(data.Pos, t.position),
                        Quaternion.Euler(VecUtil.ToVector3(data.Rot, t.eulerAngles)),
                        VecUtil.ToVector3(data.Scale, t.localScale));
                    existing.GroupId = data.GroupId;
                    if (data.CustomColor != null && data.CustomColor.Length >= 3)
                        PlacedManager.ApplyCustomColor(existing, new Color(data.CustomColor[0], data.CustomColor[1], data.CustomColor[2]));
                    else
                        PlacedManager.ApplyTint(existing, data.Tint);
                    if (data.CannonTarget != null) existing.CannonTarget = (float[])data.CannonTarget.Clone();
                    existing.CopyNetworkSettingsFrom(data);
                    PlacedObjectManager.ApplyScenePadSettings(existing);
                }
                else
                {
                    if (!Catalog.HasScanned) Catalog.Scan();
                    var source = Catalog.ResolveSource(data.Source, data.SourceName);
                    if (source == null)
                    {
                        // Keep it pending instead of dropping it: dropping would make our
                        // next diff broadcast a phantom DELETE and erase it for the peer
                        // who placed it. The retry loop spawns it once the source loads.
                        _unresolvedObjects.RemoveAll(o => o.Uid == data.Uid);
                        _unresolvedObjects.Add(data);
                        MapEditorPlugin.Logger.LogWarning($"[COOP] Remote object source not found (kept pending): {data.SourceName}");
                        return;
                    }
                    PlacedManager.Spawn(source, data.Source, data.SourceName,
                        VecUtil.ToVector3(data.Pos), Quaternion.Euler(VecUtil.ToVector3(data.Rot)),
                        VecUtil.ToVector3(data.Scale, Vector3.one), data.Tint, restore: data);
                }
                SetDirty();
            }
            catch (Exception ex)
            {
                MapEditorPlugin.Logger.LogWarning($"[COOP] ApplyRemoteObjectUpsert error: {ex.Message}");
            }
        }

        public void ApplyRemoteObjectDelete(string uid)
        {
            if (_unresolvedObjects.RemoveAll(o => o.Uid == uid) > 0) SetDirty();
            var p = PlacedManager.FindByUid(uid);
            if (p == null) return;
            if (SelectionSys.Current.Placed == p) SelectionSys.Deselect();
            PlacedManager.Delete(p);
            SelectionSys.PruneMulti();
            SetDirty();
        }

        public Dictionary<string, int> NetworkObjectIds() => PlacedManager.NetworkObjectIds();

        public void PlayRemotePackagedImpact(string uid, string soundHash, Vector3 point)
            => PackageBehaviors.PlayRemoteImpact(uid, soundHash, point);

        public void ApplyRemoteNetworkObjectId(string uid, int? objectId)
            => PlacedManager.SetRemoteNetworkObjectId(uid, objectId);

        public void ApplyRemoteCheckpointUpsert(CheckpointData data)
        {
            if (string.IsNullOrEmpty(data?.Uid)) return;
            int idx = Checkpoints.FindIndex(c => c.Uid == data.Uid);
            if (idx >= 0) Checkpoints[idx] = data; else Checkpoints.Add(data);
            SetDirty();
        }

        public void ApplyRemoteCheckpointDelete(string uid)
        {
            int idx = Checkpoints.FindIndex(c => c.Uid == uid);
            if (idx < 0) return;
            if (SelectionSys.Current.Marker == "checkpoint")
            {
                if (SelectionSys.Current.MarkerIndex == idx) SelectionSys.Deselect();
                // A removal below the selected index shifts the list — keep pointing at
                // the same checkpoint, not whatever slid into the old slot.
                else if (SelectionSys.Current.MarkerIndex > idx) SelectionSys.Current.MarkerIndex--;
            }
            Checkpoints.RemoveAt(idx);
            SetDirty();
        }

        public void ApplyRemoteResetZoneUpsert(ResetZoneData data)
        {
            if (string.IsNullOrEmpty(data?.Uid)) return;
            int idx = ResetZones.FindIndex(z => z.Uid == data.Uid);
            if (idx >= 0) ResetZones[idx] = data; else ResetZones.Add(data);
            SetDirty();
        }

        public void ApplyRemoteResetZoneDelete(string uid)
        {
            int idx = ResetZones.FindIndex(z => z.Uid == uid);
            if (idx < 0) return;
            if (SelectionSys.Current.Marker == "reset")
            {
                if (SelectionSys.Current.MarkerIndex == idx) SelectionSys.Deselect();
                else if (SelectionSys.Current.MarkerIndex > idx) SelectionSys.Current.MarkerIndex--;
            }
            ResetZones.RemoveAt(idx);
            SetDirty();
        }

        public void ApplyRemoteLevelEditUpsert(LevelEditData data)
        {
            if (data == null) return;
            if (!Catalog.HasScanned) Catalog.Scan();
            LevelEdits.Apply(new List<LevelEditData> { data }, Catalog, out _, out _);
            SetDirty();
        }

        public void ApplyRemoteLevelEditRevert(string path)
        {
            LevelEdits.DropPending(path);
            var go = Catalog.ResolveSource(path, null);
            if (go == null) { SetDirty(); return; }
            var record = LevelEdits.Find(go);
            if (record == null) return;
            if (SelectionSys.Current.IsRaw && SelectionSys.Current.Raw == go) SelectionSys.Deselect();
            LevelEdits.Revert(record);
            SetDirty();
        }

        public void ApplyRemoteSpawn(SpawnPointData data)
        {
            Spawn = data;
            if (SelectionSys.Current.Marker == "spawn") SelectionSys.Deselect();
            SetDirty();
        }

        public void ApplyRemoteGoal(GoalZoneData data)
        {
            Goal = data;
            if (SelectionSys.Current.Marker == "goal") SelectionSys.Deselect();
            SetDirty();
        }

        public void ApplyRemoteBaseMode(MapBaseMode mode)
        {
            if (mode == BaseMode) return;
            BaseMode = mode;
            if (mode == MapBaseMode.Blank) BlankCanvas.Apply();
            else BlankCanvas.Restore();
            SetDirty();
        }

        public void ApplyRemoteMapName(string name)
        {
            if (string.IsNullOrEmpty(name) || name == MapName) return;
            MapName = name;
            SetDirty();
        }

        // Synced so a whole-map swap re-keys everyone's leaderboard/upload identity to
        // the same map, instead of each peer keeping their previous MapId.
        public void ApplyRemoteMapId(string mapId)
        {
            if (string.IsNullOrEmpty(mapId) || mapId == MapId) return;
            MapId = mapId;
            RefreshReadOnly();   // the owner-token check keys off MapId
            SetDirty();
        }

        // Synced so a swap TO a play-only map locks every co-editor too — without this,
        // peers kept full editor powers over content they weren't meant to edit.
        public void ApplyRemoteEditable(bool editable)
        {
            if (editable != Editable)
            {
                Editable = editable;
                SetDirty();
            }
            RefreshReadOnly();
        }

        // Re-derive the play-only lock after remote Editable/MapId changes. Arrival
        // order of the two ops is not guaranteed, so both call this.
        private void RefreshReadOnly()
        {
            bool ro = !Editable && !EditorConfig.Settings.OwnerTokens.ContainsKey(MapId ?? "");
            if (ro == ReadOnly) return;
            ReadOnly = ro;
            if (ReadOnly && Mode == EditorMode.Editor)
            {
                // Kicked out mid-edit: SetMode(Play) runs the full leave-editor cleanup
                // (fly off, cursor, autosave); only ENTERING Editor is guarded.
                SetMode(EditorMode.Play);
                ShowToast("Map is play-only now — editor locked");
            }
        }

        // Soccer PLACEMENT sync (kickoff point / goal boxes / scoreboard marker) — the
        // editor-time config, not the live ball position (that's PlayModeController.
        // ApplyRemoteBall over MSG_BALL). Without this a peer who never placed soccer
        // themselves never receives it and their client silently has no match to run.
        public void ApplyRemoteBallMarker(BallData data)
        {
            Ball = data;
            if (SelectionSys.Current.Marker == "ball") SelectionSys.Deselect();
            SetDirty();
        }

        public void ApplyRemoteSoccerGoalUpsert(SoccerGoalData data)
        {
            if (string.IsNullOrEmpty(data?.Uid)) return;
            int idx = SoccerGoals.FindIndex(g => g.Uid == data.Uid);
            if (idx >= 0) SoccerGoals[idx] = data; else SoccerGoals.Add(data);
            SetDirty();
        }

        public void ApplyRemoteSoccerGoalDelete(string uid)
        {
            int idx = SoccerGoals.FindIndex(g => g.Uid == uid);
            if (idx < 0) return;
            if (SelectionSys.Current.Marker == "soccergoal")
            {
                if (SelectionSys.Current.MarkerIndex == idx) SelectionSys.Deselect();
                else if (SelectionSys.Current.MarkerIndex > idx) SelectionSys.Current.MarkerIndex--;
            }
            SoccerGoals.RemoveAt(idx);
            SetDirty();
        }

        public void ApplyRemoteScoreboard(ScoreboardData data)
        {
            Scoreboard = data;
            if (SelectionSys.Current.Marker == "scoreboard") SelectionSys.Deselect();
            SetDirty();
        }

        // The co-edited map's owner, as claimed by the owner themself (MultiplayerSync only
        // lets an editor claim its own id). Voice-line editing rights follow from it.
        public void ApplyRemoteOwner(long ownerSteamId)
        {
            if (ownerSteamId == OwnerSteamId) return;
            OwnerSteamId = ownerSteamId;
            if (SelectionSys.Current.Marker == "voice") SelectionSys.Deselect();
            SetDirty();
        }

        public void ApplyRemoteVoiceTriggerUpsert(VoiceTriggerData data)
        {
            if (string.IsNullOrEmpty(data?.Uid)) return;
            int idx = VoiceTriggers.FindIndex(v => v.Uid == data.Uid);
            if (idx >= 0) VoiceTriggers[idx] = data; else VoiceTriggers.Add(data);
            VoiceClips.EnsureAvailable(data.AudioHash, data.AudioName);
            SetDirty();
        }

        public void ApplyRemoteVoiceTriggerDelete(string uid)
        {
            int idx = VoiceTriggers.FindIndex(v => v.Uid == uid);
            if (idx < 0) return;
            if (SelectionSys.Current.Marker == "voice")
            {
                if (SelectionSys.Current.MarkerIndex == idx) SelectionSys.Deselect();
                else if (SelectionSys.Current.MarkerIndex > idx) SelectionSys.Current.MarkerIndex--;
            }
            VoiceTriggers.RemoveAt(idx);
            SetDirty();
        }

        private void ApplyMapFile(MapFile map, bool resetDirty)
        {
            if (!Catalog.HasScanned) Catalog.Scan();

            PlacedManager.WipeAll();
            _packageAssets = map.PackageAssets ?? new List<MapPackageAsset>();
            _packageCodeHash = map.PackageCodeHash;
            // Install assets before restoring placements; their package:// sources
            // must resolve before the first object is cloned.
            PackageBehaviors.SetAssets(_packageAssets, _packageCodeHash);
            PackageGeometry.SetAssets(_packageAssets);
            Catalog.SetPackageEntries(PackageGeometry.Names);

            LevelEdits.RestoreAll();
            SelectionSys.Deselect();
            Undo.Clear();
            ClearPendingUndo();

            MapName = map.Name ?? "Untitled";
            // Adopt the file's / sender's id so shared maps key the same leaderboard.
            MapId = string.IsNullOrEmpty(map.MapId) ? System.Guid.NewGuid().ToString("N") : map.MapId;
            Editable = map.Editable;
            AuthorName = map.AuthorName;
            AuthorSteamId = map.AuthorSteamId;
            OwnerSteamId = map.OwnerSteamId;
            // Older files carry no owner. Adopt it here — a local load or download, never a
            // co-edit op — when the fallback rules say this map is ours, so co-editors are
            // told who owns it instead of each one also looking like the owner.
            if (OwnerSteamId == 0 && LocalSteamId != 0 && OwnsCurrentMap) OwnerSteamId = LocalSteamId;
            // Play-only maps lock the editor — unless you're the author (you hold its
            // owner token), so you can still update your own non-editable uploads.
            ReadOnly = !map.Editable && !EditorConfig.Settings.OwnerTokens.ContainsKey(MapId);
            Spawn = map.Spawn;
            Goal = map.Goal;
            Checkpoints = map.Checkpoints != null ? new List<CheckpointData>(map.Checkpoints) : new List<CheckpointData>();
            ResetZones = map.ResetZones != null ? new List<ResetZoneData>(map.ResetZones) : new List<ResetZoneData>();
            Ball = map.Ball;
            SoccerGoals = map.SoccerGoals != null ? new List<SoccerGoalData>(map.SoccerGoals) : new List<SoccerGoalData>();
            Scoreboard = map.Scoreboard;
            VoiceTriggers = map.VoiceTriggers != null ? new List<VoiceTriggerData>(map.VoiceTriggers) : new List<VoiceTriggerData>();
            // Backfill stable ids on maps saved before multiplayer sync/grouping existed.
            foreach (var cp in Checkpoints) cp.Uid ??= Guid.NewGuid().ToString("N");
            foreach (var z in ResetZones) z.Uid ??= Guid.NewGuid().ToString("N");
            if (Ball != null) Ball.Uid ??= Guid.NewGuid().ToString("N");
            foreach (var g in SoccerGoals) g.Uid ??= Guid.NewGuid().ToString("N");
            if (Scoreboard != null) Scoreboard.Uid ??= Guid.NewGuid().ToString("N");
            foreach (var v in VoiceTriggers)
            {
                v.Uid ??= Guid.NewGuid().ToString("N");
                VoiceClips.EnsureAvailable(v.AudioHash, v.AudioName);
            }
            BaseMode = map.BaseMode;

            // Keep a rendered level material before Blank disables its renderers.
            PackageGeometry.CaptureSurfaceMaterial();
            if (BaseMode == MapBaseMode.Blank) BlankCanvas.Apply();
            else BlankCanvas.Restore();

            _unresolvedObjects.Clear();
            int loaded = 0, pending = 0;
            foreach (var obj in map.Objects)
            {
                obj.Uid ??= Guid.NewGuid().ToString("N");   // pre-v7 files: stable key for sync/retry
                var source = Catalog.ResolveSource(obj.Source, obj.SourceName);
                if (source == null)
                {
                    pending++;
                    _unresolvedObjects.Add(obj);
                    MapEditorPlugin.Logger.LogWarning(
                        $"[MAP] Source not found (kept pending, will retry) for '{obj.SourceName}' ({obj.Source})");
                    continue;
                }
                var placed = PlacedManager.Spawn(source, obj.Source, obj.SourceName,
                    VecUtil.ToVector3(obj.Pos),
                    Quaternion.Euler(VecUtil.ToVector3(obj.Rot)),
                    VecUtil.ToVector3(obj.Scale, Vector3.one),
                    obj.Tint, restore: obj);
                if (placed != null) loaded++;
                else { pending++; _unresolvedObjects.Add(obj); }
            }
            _unresolvedRetryAt = Time.time + 5f;

            LevelEdits.Apply(map.LevelEdits, Catalog, out int editsApplied, out int editsSkipped);

            // The game's touch-respawn zones must never fire while a custom map is
            // active — a half-run pipe respawn leaves IsBeingRespawned stuck and kills
            // the jump. The mod's spawn/checkpoints/reset zones own respawning here.
            RespawnZoneGuard.DisableAll();

            LoadReport = pending == 0
                ? $"{loaded} objects"
                : $"{loaded} objects, {pending} pending (source not loaded yet — kept, retrying)";
            if (editsApplied + editsSkipped > 0)
                LoadReport += editsSkipped == 0
                    ? $", {editsApplied} level edits"
                    : $", {editsApplied} level edits ({editsSkipped} pending — object not loaded yet, kept, retrying)";
            if (resetDirty)
            {
                Dirty = false;
                _autosaveDirtySince = -1f;
            }
            RefreshSnapshot();
            Features.MapApplied(map);
            // Swapping the whole working map (load / online download) must reach the
            // other editors like any other change: the per-key diff turns it into
            // DELETEs of the old content + upserts of the new. After a mere scene
            // re-apply the diff is empty, so this is a no-op there.
            Multiplayer?.NotifyDirty();
            MapEditorPlugin.Logger.LogInfo($"[MAP] Applied '{MapName}': {LoadReport}");

            // After a map swap, drop the player onto the new map's spawn — the same
            // simple trainer-style teleport used everywhere else in play.
            if (PlayMode != null && Spawn != null && Spawn.Pos != null)
            {
                try
                {
                    PlayMode.UpdateSpawn(Spawn);   // NEW map's spawn, not the previous one
                    PlayMode.TeleportToSpawn();
                }
                catch (Exception ex)
                {
                    MapEditorPlugin.Logger.LogWarning($"[MAP] Post-load teleport failed: {ex.Message}");
                }
            }

            // WipeAll just destroyed the old map's ground — possibly under the player's
            // feet, and Unity fires no OnCollisionExit for destroyed colliders. Schedule
            // a ground-contact refresh so IsTouchingGround doesn't stay true forever
            // (the "infinite jump after changing maps" bug).
            GroundContactFix.ScheduleAfterMapSwap();
        }

        public bool HasUntrustedPackageCode => PackageBehaviors.HasCode && !PackageBehaviors.CodeEnabled;
        public bool CurrentMapIsPackage => _packageAssets.Count > 0;

        public void TrustCurrentPackageCode()
        {
            // The UI exposes a deliberate enable action for untrusted C#; the host
            // stores trust by script hash after compilation succeeds.
            if (!PackageBehaviors.HasCode) return;
            try
            {
                PackageBehaviors.TrustAndEnable(PlacedManager.Placed);
                ShowToast(PackageBehaviors.CodeEnabled ? "Map C# code enabled" : "Map C# failed to compile; check the log");
            }
            catch (Exception ex)
            {
                MapEditorPlugin.Logger.LogError($"[PACKAGE] Could not enable code: {ex}");
                ShowToast("Could not enable map C#: " + ex.Message);
            }
        }

        // ──────────────────────────────────────────────────────── edit operations ──

        public void PlaceEntry(CatalogEntry entry)
        {
            var cam = Finder.FindCameraTransform();
            Vector3 pos = cam != null ? cam.position + cam.forward * 8f : Vector3.zero;
            PlaceEntryAt(entry, pos, floatingPlacement: true);
        }

        public void PlaceEntryAt(CatalogEntry entry, Vector3 point, bool floatingPlacement = false)
        {
            if (ReadOnlyBlock()) return;
            var source = Catalog.GetLiveSource(entry);
            if (source == null)
            {
                ShowToast($"Source object \"{entry.DisplayName}\" not found");
                return;
            }

            var placed = PlacedManager.Spawn(source, entry.SourcePath, entry.DisplayName,
                point, source.transform.rotation, source.transform.localScale, TintColor.None);
            if (placed == null)
            {
                ShowToast($"Failed to clone \"{entry.DisplayName}\"");
                return;
            }

            if (!floatingPlacement)
            {
                // Stamp: sit the object's bounds bottom on the clicked point.
                var bounds = ObjectCatalog.ComputeBounds(placed.Root);
                if (bounds.size != Vector3.zero)
                    placed.Root.transform.position += Vector3.up * (point.y - bounds.min.y);
            }

            var undoTarget = placed;
            Undo.Push($"place {entry.DisplayName}", () =>
            {
                if (SelectionSys.Current.Placed == undoTarget) SelectionSys.Deselect();
                PlacedManager.Delete(undoTarget);
                SetDirty();
            });

            SelectionSys.Select(placed);
            SetDirty();
        }

        public void SetAutoLaunchPoint(bool start)
        {
            var player = Finder.FindPlayerTransform();
            if (player == null) { ShowToast("Player not found"); return; }
            if (start)
            {
                AutoLaunchStart = player.position;
                ShowToast("Automatic launch point set");
            }
            else
            {
                AutoLaunchEnd = player.position;
                ShowToast("Automatic landing point set");
            }
        }

        private void UpdateRightMouseLook(bool acceptInput)
        {
            bool held = acceptInput && CursorFree && !MapsHubOpen
                && UnityEngine.Input.GetMouseButton(1);

            if (held && !_rightMouseLook)
            {
                // Do not steal a right-click that began over an editor window.
                if (_menu.ContainsMouse()) return;
                try
                {
                    if (UnityEngine.InputSystem.Mouse.current != null)
                        UnityEngine.InputSystem.InputSystem.EnableDevice(
                            UnityEngine.InputSystem.Mouse.current);
                    Cursor.lockState = CursorLockMode.Locked;
                    Cursor.visible = false;
                    _normalMouseSensitivity = SettingsGeneral.MouseSensitivity;
                    SettingsGeneral.MouseSensitivity = _normalMouseSensitivity
                        * Mathf.Clamp(EditorConfig.Settings.EditorLookSensitivity, 0.5f, 5f);
                    _mouseSensitivityOverridden = true;
                    _rightMouseLook = true;
                }
                catch (Exception ex)
                {
                    MapEditorPlugin.Logger.LogWarning($"[CAMERA] Could not begin RMB look: {ex.Message}");
                }
            }
            else if (held && _rightMouseLook)
            {
                // The game's camera/input code can re-apply its own cursor state while
                // looking. Enforce this every frame so the pointer cannot flash back on
                // screen halfway through an RMB drag.
                Cursor.lockState = CursorLockMode.Locked;
                Cursor.visible = false;
            }
            else if (!held && _rightMouseLook)
            {
                EndRightMouseLook();
            }
        }

        private void EndRightMouseLook()
        {
            if (!_rightMouseLook) return;
            try
            {
                if (_mouseSensitivityOverridden)
                {
                    SettingsGeneral.MouseSensitivity = _normalMouseSensitivity;
                    _mouseSensitivityOverridden = false;
                }
                if (_devicesDisabled && UnityEngine.InputSystem.Mouse.current != null)
                    UnityEngine.InputSystem.InputSystem.DisableDevice(
                        UnityEngine.InputSystem.Mouse.current);
                if (CursorFree)
                {
                    Cursor.lockState = CursorLockMode.None;
                    Cursor.visible = true;
                }
            }
            catch (Exception ex)
            {
                MapEditorPlugin.Logger.LogWarning($"[CAMERA] Could not end RMB look: {ex.Message}");
            }
            _rightMouseLook = false;
        }

        public void ClearAutoLaunchPoints()
        {
            AutoLaunchStart = null;
            AutoLaunchEnd = null;
        }

        // objectName: what to build — a scene pad (SceneObject_BoostPad...) or the
        // network cannon (NetworkedInteractable_Cannon).
        public void CreateAutoAimedNetworkMechanic(string objectName, float apexHeight)
        {
            if (ReadOnlyBlock()) return;
            if (!AutoLaunchStart.HasValue || !AutoLaunchEnd.HasValue)
            {
                ShowToast("Set both launch and landing points first");
                return;
            }

            if (!TryFindAutoAimSource(objectName, out var source, out string sourcePath))
            {
                ShowToast($"No \"{objectName}\" is loaded in this level right now");
                return;
            }
            bool isCannon = objectName.IndexOf("cannon", StringComparison.OrdinalIgnoreCase) >= 0;
            bool isPad = !isCannon;
            var entry = new CatalogEntry { DisplayName = objectName, SourcePath = sourcePath };

            Vector3 start = AutoLaunchStart.Value;
            Vector3 end = AutoLaunchEnd.Value;
            Vector3 velocity = SolveBallisticVelocity(start, end, apexHeight);
            Vector3 flatVelocity = Vector3.ProjectOnPlane(velocity, Vector3.up);
            if (flatVelocity.sqrMagnitude < 0.001f)
            {
                ShowToast("Launch and landing points need some horizontal separation");
                return;
            }

            float force = velocity.magnitude;
            float angle = Mathf.Atan2(velocity.y, flatVelocity.magnitude) * Mathf.Rad2Deg;
            if (force > 200f)
            {
                ShowToast($"Required force {force:0.#} exceeds the supported maximum of 200");
                return;
            }

            Quaternion rotation = Quaternion.LookRotation(flatVelocity.normalized, Vector3.up);
            var data = new MapObjectData
            {
                Uid = Guid.NewGuid().ToString("N"),
                Source = entry.SourcePath,
                SourceName = entry.DisplayName,
                Pos = VecUtil.ToArray(start),
                Rot = VecUtil.ToArray(rotation.eulerAngles),
                Scale = VecUtil.ToArray(source.transform.localScale),
                Tint = TintColor.None,
                NetworkBoostForce = isPad ? force : (float?)null,
                NetworkBoostAngle = isPad ? angle : (float?)null,
                NetworkCannonForce = isCannon ? force : (float?)null,
                NetworkCannonAngle = isCannon ? angle : (float?)null,
                NetworkCannonAirControlBlock = isCannon
                    ? PlacedManager.NetworkCannonAirControlBlock : (float?)null,
                CannonTarget = VecUtil.ToArray(end),
            };

            var placed = PlacedManager.Spawn(source, entry.SourcePath, entry.DisplayName,
                start, rotation, source.transform.localScale, TintColor.None, restore: data);
            if (placed == null)
            {
                ShowToast($"Failed to create \"{entry.DisplayName}\"");
                return;
            }

            // The configured targetAngle is interpreted by each prefab's functional child,
            // not necessarily by its NetworkObject root. Calibrate the spawned native
            // direction against the ballistic direction we actually need. This is important
            // for themed variants and ensures the endpoint is reached after the apex.
            for (int calibration = 0; calibration < 2; calibration++)
            {
                if (!TryGetActualLaunchState(placed, out Vector3 measuredStart,
                        out Vector3 measuredDirection)) break;

                Vector3 desiredVelocity = SolveBallisticVelocity(measuredStart, end, apexHeight);
                Vector3 desiredDirection = desiredVelocity.normalized;
                Vector3 measuredFlat = Vector3.ProjectOnPlane(measuredDirection, Vector3.up);
                Vector3 desiredFlat = Vector3.ProjectOnPlane(desiredDirection, Vector3.up);
                if (measuredFlat.sqrMagnitude < 0.001f || desiredFlat.sqrMagnitude < 0.001f) break;

                float measuredElevation = Mathf.Atan2(measuredDirection.y, measuredFlat.magnitude)
                    * Mathf.Rad2Deg;
                float desiredElevation = Mathf.Atan2(desiredDirection.y, desiredFlat.magnitude)
                    * Mathf.Rad2Deg;
                float elevationError = desiredElevation - measuredElevation;
                float yawError = Vector3.SignedAngle(measuredFlat, desiredFlat, Vector3.up);
                if (Mathf.Abs(elevationError) < 0.05f && Mathf.Abs(yawError) < 0.05f) break;

                var calibrated = placed.ToData();
                if (isPad)
                    calibrated.NetworkBoostAngle = Mathf.Clamp(
                        (calibrated.NetworkBoostAngle ?? angle) + elevationError, -89f, 89f);
                else
                    calibrated.NetworkCannonAngle = Mathf.Clamp(
                        (calibrated.NetworkCannonAngle ?? angle) + elevationError, -89f, 89f);
                Quaternion calibratedRotation = Quaternion.AngleAxis(yawError, Vector3.up)
                    * placed.Root.transform.rotation;
                calibrated.Rot = VecUtil.ToArray(calibratedRotation.eulerAngles);

                string calibratedUid = placed.Uid;
                if (!ReplacePlacedFromData(calibratedUid, calibrated, false)) break;
                placed = PlacedManager.FindByUid(calibratedUid);
                angle = isPad
                    ? placed.NetworkBoostAngle ?? angle
                    : placed.NetworkCannonAngle ?? angle;
            }

            // Finally solve the magnitude from the real trigger/barrel and the now-calibrated
            // native direction. The solver only accepts a descending arrival.
            if (TryGetActualLaunchState(placed, out Vector3 actualStart, out Vector3 actualDirection)
                && TrySolveLaunchSpeed(actualStart, end, actualDirection, out float correctedForce))
            {
                correctedForce = Mathf.Clamp(correctedForce, 0f, 200f);
                if (Mathf.Abs(correctedForce - force) > 0.01f)
                {
                    var corrected = placed.ToData();
                    if (isPad) corrected.NetworkBoostForce = correctedForce;
                    else corrected.NetworkCannonForce = correctedForce;
                    string uid = placed.Uid;
                    if (ReplacePlacedFromData(uid, corrected, false))
                    {
                        placed = PlacedManager.FindByUid(uid);
                        force = correctedForce;
                    }
                }
            }

            Undo.Push($"auto-place {entry.DisplayName}", () =>
            {
                if (SelectionSys.Current.Placed == placed) SelectionSys.Deselect();
                PlacedManager.Delete(placed);
                SetDirty();
            });
            SelectionSys.Select(placed);
            SetDirty();
            ClearAutoLaunchPoints();
            ShowToast($"Created {(isPad ? "boost pad" : "cannon")}: force {force:0.##}, angle {angle:0.##}°");
        }

        // Found directly rather than through the catalog, which lists the cannon only
        // under its level instance name and may not have scanned a pad yet.
        private bool TryFindAutoAimSource(string objectName, out GameObject source, out string sourcePath)
        {
            source = null;
            sourcePath = null;
            if (objectName.StartsWith("NetworkedInteractable_", StringComparison.OrdinalIgnoreCase))
            {
                var prefab = PlacedManager.FindNetworkPrefab(objectName);
                if (prefab == null) return false;
                source = prefab.gameObject;
                sourcePath = ObjectCatalog.ASSET_PREFIX + prefab.gameObject.name;
                return true;
            }
            foreach (var pad in Resources.FindObjectsOfTypeAll<EHS.SceneBoostPad>())
            {
                if (pad == null || !pad.gameObject.scene.IsValid()) continue;
                var root = SelectionSystem.PromoteToMechanicRoot(pad.transform);
                if (root.root.name == "FIH_MapObjectsRoot" || root.root.name == "FIH_SpawnRoot") continue;
                if (!string.Equals(ObjectCatalog.CleanName(root.name), objectName, StringComparison.OrdinalIgnoreCase)) continue;
                source = root.gameObject;
                sourcePath = ObjectCatalog.BuildPath(root);
                return true;
            }
            return false;
        }

        // Same formula as SceneBoostPad.FindShootDirection: forward pitched up by
        // targetAngle around the pad's right axis.
        private static Vector3 ScenePadShootDirection(EHS.SceneBoostPad pad)
        {
            var t = pad.transform;
            return Quaternion.AngleAxis(-pad.targetAngle, t.right) * t.forward;
        }

        private static bool TryGetActualLaunchState(PlacedObject placed,
            out Vector3 start, out Vector3 direction)
        {
            start = placed.Root.transform.position;
            direction = Vector3.zero;

            if (placed.ScenePad != null)
            {
                direction = ScenePadShootDirection(placed.ScenePad);
                var padBounds = ObjectCatalog.ComputeColliderBounds(placed.ScenePad.gameObject);
                if (padBounds.size.sqrMagnitude > 0.001f) start = padBounds.center;
                direction.Normalize();
                return direction.sqrMagnitude > 0.001f;
            }

            if (placed.NetworkBoostForce.HasValue)
            {
                var pad = placed.Root.GetComponentInChildren<
                    EHS.Interactables.BoostPad.NetworkedInteractableBoostPad>(true);
                if (pad == null) return false;
                direction = pad.FindShootDirection();
                var bounds = ObjectCatalog.ComputeColliderBounds(pad.gameObject);
                if (bounds.size.sqrMagnitude > 0.001f) start = bounds.center;
            }
            else if (placed.NetworkCannonForce.HasValue)
            {
                var cannon = placed.Root.GetComponentInChildren<
                    EHS.Interactables.Cannon.NetworkedInteractableCannon>(true);
                if (cannon == null) return false;
                direction = cannon.FindShootDirection();
                if (cannon.visualCannonBarrel != null) start = cannon.visualCannonBarrel.position;
                else if (cannon.cannonCollider != null) start = cannon.cannonCollider.bounds.center;
            }

            if (direction.sqrMagnitude < 0.001f) return false;
            direction.Normalize();
            return true;
        }

        private static bool TrySolveLaunchSpeed(Vector3 start, Vector3 end,
            Vector3 direction, out float speed)
        {
            speed = 0f;
            Vector3 flatDirection = Vector3.ProjectOnPlane(direction, Vector3.up);
            float horizontalFactor = flatDirection.magnitude;
            if (horizontalFactor < 0.001f) return false;
            flatDirection /= horizontalFactor;

            Vector3 delta = end - start;
            float distance = Vector3.Dot(Vector3.ProjectOnPlane(delta, Vector3.up), flatDirection);
            if (distance <= 0.01f) return false;

            float denominator = 2f * horizontalFactor * horizontalFactor
                * (distance * direction.y / horizontalFactor - delta.y);
            if (denominator <= 0.001f) return false;

            float gravity = Mathf.Max(0.01f, Mathf.Abs(Physics.gravity.y));
            speed = Mathf.Sqrt(gravity * distance * distance / denominator);
            if (float.IsNaN(speed) || float.IsInfinity(speed)) return false;

            // There can be an ascending intersection with the same height. Only accept
            // solutions where the player has passed the apex and is landing at the target.
            float flightTime = distance / (speed * horizontalFactor);
            float terminalVerticalVelocity = speed * direction.y - gravity * flightTime;
            return terminalVerticalVelocity < -0.01f;
        }

        private static Vector3 SolveBallisticVelocity(Vector3 start, Vector3 end, float apexHeight)
        {
            float gravity = Mathf.Max(0.01f, Mathf.Abs(Physics.gravity.y));
            float apex = Mathf.Max(start.y, end.y) + Mathf.Clamp(apexHeight, 0.25f, 100f);
            float verticalVelocity = Mathf.Sqrt(2f * gravity * Mathf.Max(0.01f, apex - start.y));
            float timeUp = verticalVelocity / gravity;
            float timeDown = Mathf.Sqrt(2f * Mathf.Max(0.01f, apex - end.y) / gravity);
            float totalTime = timeUp + timeDown;
            Vector3 horizontal = end - start;
            horizontal.y = 0f;
            Vector3 horizontalVelocity = horizontal / Mathf.Max(0.01f, totalTime);
            return horizontalVelocity + Vector3.up * verticalVelocity;
        }

        public void DuplicateSelected()
        {
            if (ReadOnlyBlock()) return;
            if (SelectionSys.IsMulti)
            {
                MultiDuplicate();
                return;
            }

            var sel = SelectionSys.Current;
            if (!sel.IsValid || sel.Target == null) return;

            string sourcePath;
            string sourceName;
            GameObject source;
            Vector3 scale;
            TintColor tint = TintColor.None;

            if (sel.IsPlaced)
            {
                // Clone the clone: same source identity, current transform.
                source = sel.Placed.Root;
                sourcePath = sel.Placed.SourcePath;
                sourceName = sel.Placed.SourceName;
                scale = sel.Placed.Root.transform.localScale;
                tint = sel.Placed.Tint;
            }
            else
            {
                source = sel.Raw;
                sourcePath = ObjectCatalog.BuildPath(sel.Raw.transform);
                sourceName = sel.Raw.name;
                scale = sel.Raw.transform.localScale;
            }

            var t = sel.Target.transform;
            Vector3 offset = Vector3.up * 0.5f + CameraAxisForward() * 1.5f;
            // A duplicate is a new independent object: fresh Uid, no inherited group.
            var restore = sel.IsPlaced ? sel.Placed.ToData() : null;
            if (restore != null) { restore.Uid = null; restore.GroupId = null; }
            var placed = PlacedManager.Spawn(source, sourcePath, sourceName,
                t.position + offset, t.rotation, scale, tint, restore);
            if (placed != null)
            {
                var undoTarget = placed;
                Undo.Push($"duplicate of {sourceName}", () =>
                {
                    if (SelectionSys.Current.Placed == undoTarget) SelectionSys.Deselect();
                    PlacedManager.Delete(undoTarget);
                    SetDirty();
                });

                SelectionSys.Select(placed);
                SetDirty();
                ShowToast($"Duplicated: {placed.Root.name}");
            }
        }

        // Transform that menu/keyboard mutations act on: a placed clone's root or an
        // original level object (whose pristine state gets captured first). Markers are
        // gizmo-only. Pair every use with EndTransformEdit().
        private Transform BeginTransformEdit()
        {
            if (ReadOnlyBlock()) return null;
            var sel = SelectionSys.Current;
            if (!sel.IsValid) return null;
            if (sel.IsMarker)
            {
                ShowToast("Markers: drag the gizmo, or use the Set Spawn/Goal Here buttons");
                return null;
            }
            if (sel.IsRaw) LevelEdits.CaptureOriginal(sel.Raw);
            CaptureTransformUndo(sel.Target, sel.IsRaw);
            return sel.Target.transform;
        }

        private void EndTransformEdit()
        {
            var sel = SelectionSys.Current;
            if (sel.IsRaw) LevelEdits.RecordTransform(sel.Raw);
            PushTransformUndoIfChanged();
            SetDirty();
        }

        public void MoveSelected(Vector3 delta)
        {
            if (SelectionSys.IsMulti)
            {
                MultiTransform("group move", (t, _) => t.position += delta);
                return;
            }
            var single = BeginTransformEdit();
            if (single == null) return;
            single.position += delta;
            EndTransformEdit();
        }

        public void RotateSelectedY(float degrees)
        {
            if (SelectionSys.IsMulti)
            {
                // Group rotation pivots on the centroid, like the gizmo.
                var q = Quaternion.AngleAxis(degrees, Vector3.up);
                MultiTransform("group rotate", (t, centroid) =>
                {
                    t.position = centroid + q * (t.position - centroid);
                    t.rotation = q * t.rotation;
                });
                return;
            }
            var single = BeginTransformEdit();
            if (single == null) return;
            single.Rotate(0f, degrees, 0f, Space.World);
            EndTransformEdit();
        }

        public void RotateSelected(Vector3 axis, float degrees)
        {
            var t = BeginTransformEdit();
            if (t == null) return;
            t.Rotate(axis, degrees, Space.World);
            EndTransformEdit();
        }

        // Absolute rotation: type the exact world euler angles instead of adding steps.
        public void SetRotationSelected(Vector3 euler)
        {
            var t = BeginTransformEdit();
            if (t == null) return;
            t.eulerAngles = euler;
            EndTransformEdit();
        }

        public void ScaleSelected(float delta)
        {
            if (SelectionSys.IsMulti)
            {
                MultiTransform("group scale", (t, _) =>
                {
                    var ms = t.localScale + Vector3.one * delta;
                    ms.x = Mathf.Max(0.05f, ms.x);
                    ms.y = Mathf.Max(0.05f, ms.y);
                    ms.z = Mathf.Max(0.05f, ms.z);
                    t.localScale = ms;
                });
                return;
            }
            var single = BeginTransformEdit();
            if (single == null) return;
            var s = single.localScale + Vector3.one * delta;
            s.x = Mathf.Max(0.05f, s.x);
            s.y = Mathf.Max(0.05f, s.y);
            s.z = Mathf.Max(0.05f, s.z);
            single.localScale = s;
            EndTransformEdit();
        }

        // Per-axis scale step along the object's local axes (menu buttons).
        public void ScaleSelectedAxis(int axis, float delta)
        {
            var t = BeginTransformEdit();
            if (t == null) return;
            var s = t.localScale;
            if (axis == 0) s.x = Mathf.Max(0.05f, s.x + delta);
            else if (axis == 1) s.y = Mathf.Max(0.05f, s.y + delta);
            else s.z = Mathf.Max(0.05f, s.z + delta);
            t.localScale = s;
            EndTransformEdit();
        }

        // Absolute scale: multiplier over the object's original scale, so 1 = original
        // size and 2 = twice as big regardless of previous tweaking.
        public void SetScaleFactorSelected(float factor)
        {
            factor = Mathf.Max(0.05f, factor);
            var sel = SelectionSys.Current;
            var t = BeginTransformEdit();   // arms Ctrl+Z and captures raw originals
            if (t == null) return;
            Vector3 baseScale = sel.IsPlaced
                ? sel.Placed.OriginalScale
                : LevelEdits.Find(sel.Raw)?.OrigScale ?? t.localScale;
            t.localScale = baseScale * factor;
            EndTransformEdit();
        }

        public void ResetSelected()
        {
            var sel = SelectionSys.Current;
            if (sel.IsPlaced)
            {
                var t = BeginTransformEdit();
                if (t == null) return;
                t.rotation = Quaternion.identity;
                t.localScale = sel.Placed.OriginalScale;
                EndTransformEdit();
            }
            else if (sel.IsRaw)
            {
                // Level object: back to exactly how the game placed it.
                var record = LevelEdits.Find(sel.Raw);
                if (record == null) return;   // never edited — nothing to reset
                Vector3 origPos = record.OrigPos;
                Quaternion origRot = record.OrigRot;
                Vector3 origScale = record.OrigScale;
                var t = BeginTransformEdit();
                if (t == null) return;
                t.position = origPos;
                t.rotation = origRot;
                t.localScale = origScale;
                EndTransformEdit();   // RecordTransform sees it pristine and prunes the record
            }
        }

        public void AlignSelected()
        {
            var t = BeginTransformEdit();
            if (t == null) return;
            var p = t.position;
            t.position = new Vector3(Mathf.Round(p.x * 2f) / 2f, Mathf.Round(p.y * 2f) / 2f, Mathf.Round(p.z * 2f) / 2f);
            var e = t.eulerAngles;
            t.eulerAngles = new Vector3(Mathf.Round(e.x / 15f) * 15f, Mathf.Round(e.y / 15f) * 15f, Mathf.Round(e.z / 15f) * 15f);
            EndTransformEdit();
        }

        public void DropSelectedToFloor()
        {
            var targetT = BeginTransformEdit();
            if (targetT == null) return;
            var root = targetT.gameObject;
            var bounds = ObjectCatalog.ComputeBounds(root);
            if (bounds.size == Vector3.zero) return;

            try
            {
                // Cast down from just below our own bounds so we don't hit ourselves.
                Vector3 origin = new Vector3(bounds.center.x, bounds.min.y - 0.01f, bounds.center.z);
                var hits = Physics.RaycastAll(new Ray(origin, Vector3.down), 500f);
                float bestDist = float.MaxValue;
                bool found = false;
                float floorY = 0f;
                foreach (var hit in hits)
                {
                    if (hit.collider == null) continue;
                    if (hit.collider.transform.IsChildOf(root.transform)) continue;
                    if (hit.distance < bestDist)
                    {
                        bestDist = hit.distance;
                        floorY = hit.point.y;
                        found = true;
                    }
                }
                if (!found)
                {
                    ShowToast("No floor below the object");
                    return;
                }
                root.transform.position += Vector3.up * (floorY - bounds.min.y);
                EndTransformEdit();
            }
            catch (Exception ex)
            {
                MapEditorPlugin.Logger.LogWarning($"[EDIT] DropToFloor error: {ex.Message}");
            }
        }

        public void MultiClone(int count, Vector3 direction, bool stairs)
        {
            if (ReadOnlyBlock()) return;
            var sel = SelectionSys.Current;
            if (!sel.IsValid || sel.IsMarker || sel.Target == null) return;

            GameObject sourceGo = sel.Target;
            string sourcePath = sel.IsPlaced ? sel.Placed.SourcePath : ObjectCatalog.BuildPath(sel.Raw.transform);
            string sourceName = sel.IsPlaced ? sel.Placed.SourceName : sel.Raw.name;
            TintColor tint = sel.IsPlaced ? sel.Placed.Tint : TintColor.None;

            var bounds = ObjectCatalog.ComputeBounds(sourceGo);
            if (bounds.size == Vector3.zero) return;

            float stepAlong = Mathf.Abs(Vector3.Dot(bounds.size, direction));
            if (stepAlong < 0.05f) stepAlong = 1f;
            float stepUp = stairs ? bounds.size.y : 0f;

            var t = sourceGo.transform;
            PlacedObject last = null;
            var spawnedList = new List<PlacedObject>();
            // Each copy is independent: fresh Uid per spawn, no inherited group.
            var restore = sel.IsPlaced ? sel.Placed.ToData() : null;
            if (restore != null) { restore.Uid = null; restore.GroupId = null; }
            for (int i = 1; i <= count; i++)
            {
                Vector3 shift = direction * stepAlong * i + Vector3.up * stepUp * i;
                Vector3 pos = t.position + shift;
                last = PlacedManager.Spawn(sourceGo, sourcePath, sourceName,
                    pos, t.rotation, t.localScale, tint, restore);
                if (last != null) spawnedList.Add(last);
            }
            if (last != null)
            {
                Undo.Push($"multi-clone ×{spawnedList.Count}", () =>
                {
                    foreach (var p in spawnedList)
                    {
                        if (SelectionSys.Current.Placed == p) SelectionSys.Deselect();
                        PlacedManager.Delete(p);
                    }
                    SetDirty();
                });

                SelectionSys.Select(last);
                SetDirty();
                ShowToast($"Multi-clone: {count} copies{(stairs ? " as stairs" : "")}");
            }
        }

        public void DeleteSelected()
        {
            if (ReadOnlyBlock()) return;
            if (SelectionSys.IsMulti)
            {
                MultiDelete();
                return;
            }

            var sel = SelectionSys.Current;
            if (!sel.IsValid) return;

            if (sel.IsMarker)
            {
                // Checked before the undo snapshot so a refused delete leaves no empty step.
                if (sel.Marker == "voice" && VoiceEditBlock()) return;
                Undo.Push($"delete of {sel.DisplayName}", CaptureMarkersState());
                switch (sel.Marker)
                {
                    case "goal":
                        ClearGoal();
                        ShowToast("Goal removed");
                        break;
                    case "spawn":
                        ClearSpawn();
                        ShowToast("Spawn removed");
                        break;
                    case "checkpoint":
                        if (sel.MarkerIndex < Checkpoints.Count)
                        {
                            Checkpoints.RemoveAt(sel.MarkerIndex);
                            SetDirty();
                            ShowToast("Checkpoint removed");
                        }
                        break;
                    case "reset":
                        if (sel.MarkerIndex < ResetZones.Count)
                        {
                            ResetZones.RemoveAt(sel.MarkerIndex);
                            SetDirty();
                            ShowToast("Reset trigger removed");
                        }
                        break;
                    case "ball":
                        Ball = null;
                        SetDirty();
                        ShowToast("Ball removed");
                        break;
                    case "soccergoal":
                        if (sel.MarkerIndex < SoccerGoals.Count)
                        {
                            SoccerGoals.RemoveAt(sel.MarkerIndex);
                            SetDirty();
                            ShowToast("Goal removed");
                        }
                        break;
                    case "scoreboard":
                        Scoreboard = null;
                        SetDirty();
                        ShowToast("Scoreboard removed");
                        break;
                    case "voice":
                        if (sel.MarkerIndex < VoiceTriggers.Count)
                        {
                            VoiceTriggers.RemoveAt(sel.MarkerIndex);
                            SetDirty();
                            ShowToast("Voice trigger removed");
                        }
                        break;
                }
                SelectionSys.Deselect();
                return;
            }

            if (sel.IsPlaced)
            {
                DeletePlacedSingle(sel.Placed);
                return;
            }

            // Original level object: hide it (revertible from the LIST tab), never destroy.
            var rawName = sel.Raw.name;
            var rawGo = sel.Raw;
            LevelEdits.Hide(rawGo);
            SelectionSys.Deselect();

            Undo.Push($"hide of {rawName}", () =>
            {
                var record = LevelEdits.Find(rawGo);
                if (record != null)
                {
                    LevelEdits.Unhide(record);
                    LevelEdits.RecordTransform(rawGo); // prunes the record if now pristine
                }
                SetDirty();
            });

            SetDirty();
            ShowToast($"Level object hidden: {rawName} (revert from LIST)");
        }

        // Delete exactly ONE placed object, no group expansion — the LIST tab's per-row
        // X button must remove that row only, even when the object belongs to a group
        // (Select() would pull in every member and MultiDelete the lot).
        public void DeletePlacedSingle(PlacedObject placed)
        {
            if (ReadOnlyBlock()) return;
            if (placed?.Root == null) return;

            var name = placed.Root.name;
            var data = placed.ToData();
            if (SelectionSys.Current.Placed == placed) SelectionSys.Deselect();
            PlacedManager.Delete(placed);
            SelectionSys.PruneMulti();

            Undo.Push($"delete of {name}", () =>
            {
                var src = Catalog.ResolveSource(data.Source, data.SourceName);
                if (src == null)
                {
                    ShowToast($"Undo failed: source \"{data.SourceName}\" not found");
                    return;
                }
                var respawned = PlacedManager.Spawn(src, data.Source, data.SourceName,
                    VecUtil.ToVector3(data.Pos),
                    Quaternion.Euler(VecUtil.ToVector3(data.Rot)),
                    VecUtil.ToVector3(data.Scale, Vector3.one),
                    data.Tint, restore: data);
                if (respawned != null) SelectionSys.Select(respawned);
                SetDirty();
            });

            SetDirty();
            ShowToast($"Deleted: {name}");
        }

        // edit receives a copy of the object's data and changes only its Network* fields.
        public void ApplySelectedNetworkMechanicSettings(PlacedObject placed, Action<MapObjectData> edit)
        {
            if (ReadOnlyBlock() || placed?.Root == null) return;
            if (placed.NetworkKind == NetworkMechanicKind.None && placed.ScenePad == null) return;

            var oldData = placed.ToData();
            var newData = placed.ToData();
            edit(newData);
            NetworkMechanics.Clamp(newData);
            if (!placed.NetworkSettingsDiffer(newData)) return;

            // The game's scene pad reads its values on every touch: edit it in place.
            if (placed.ScenePad != null)
            {
                Undo.Push("pad settings", () =>
                {
                    placed.CopyNetworkSettingsFrom(oldData);
                    PlacedObjectManager.ApplyScenePadSettings(placed);
                    SetDirty();
                });
                placed.CopyNetworkSettingsFrom(newData);
                PlacedObjectManager.ApplyScenePadSettings(placed);
                SetDirty();
                return;
            }

            string uid = placed.Uid;
            Undo.Push("network mechanic settings", () => ReplacePlacedFromData(uid, oldData, true));
            if (ReplacePlacedFromData(uid, newData, true))
            {
                SetDirty();
                ShowToast($"{NetworkMechanics.Label(placed.NetworkKind)} settings applied");
            }
        }

        private bool ReplacePlacedFromData(string uid, MapObjectData data, bool select)
        {
            var source = Catalog.ResolveSource(data.Source, data.SourceName);
            if (source == null)
            {
                ShowToast($"Source \"{data.SourceName}\" is not loaded");
                return false;
            }

            var current = PlacedManager.FindByUid(uid);
            if (current != null) PlacedManager.Delete(current);
            var replacement = PlacedManager.Spawn(source, data.Source, data.SourceName,
                VecUtil.ToVector3(data.Pos), Quaternion.Euler(VecUtil.ToVector3(data.Rot)),
                VecUtil.ToVector3(data.Scale, Vector3.one), data.Tint, restore: data);
            if (replacement == null) return false;
            if (select) SelectionSys.Select(replacement);
            SetDirty();
            return true;
        }

        public void WipeCustomObjects()
        {
            if (ReadOnlyBlock()) return;
            // Pending (unresolved) objects are custom objects too: the wipe takes them,
            // and the undo snapshot brings them back through the normal restore path.
            var datas = PlacedManager.Snapshot();
            datas.AddRange(_unresolvedObjects);
            int n = datas.Count;
            _unresolvedObjects.Clear();
            PlacedManager.WipeAll();
            SelectionSys.Deselect();

            Undo.Push($"wipe of {n} objects", () =>
            {
                int restored = 0;
                foreach (var data in datas)
                {
                    var src = Catalog.ResolveSource(data.Source, data.SourceName);
                    if (src == null) continue;
                    if (PlacedManager.Spawn(src, data.Source, data.SourceName,
                        VecUtil.ToVector3(data.Pos),
                        Quaternion.Euler(VecUtil.ToVector3(data.Rot)),
                        VecUtil.ToVector3(data.Scale, Vector3.one),
                        data.Tint, restore: data) != null) restored++;
                }
                SetDirty();
                ShowToast($"Restored {restored} objects");
            });

            SetDirty();
            ShowToast($"Deleted {n} custom objects");
        }

        public void TpPlayerOntoSelected()
        {
            var sel = SelectionSys.Current;
            if (!sel.IsValid || sel.Target == null) return;
            var bounds = ObjectCatalog.ComputeVisualBounds(sel.Target);
            if (bounds.size == Vector3.zero) return;

            Vector3 pos = bounds.center + Vector3.up * (bounds.extents.y + 1.5f);
            // Through the shared teleport: a bare position write was undone on clients.
            var cam = Finder.FindCameraTransform();
            PlayMode.TeleportToPosition(pos, cam != null ? cam.eulerAngles.y : 0f);
        }

        // Everyone else in the session (host or client view), with the body to teleport to.
        public List<(string Name, Transform Body)> OtherPlayers()
        {
            var players = new List<(string, Transform)>();
            try
            {
                var connected = EHS.PlayerRef.GetConnectedPlayersClientSnapshot();
                for (int i = 0; connected != null && i < connected.Count; i++)
                {
                    var player = connected[i];
                    if (player == null || EHS.PlayerRef.IsLocalPlayer(player)) continue;
                    var networked = player.PlayerNetworked;
                    if (networked == null) continue;
                    string name = networked.NicknameSyncVar?.Value;
                    players.Add((string.IsNullOrWhiteSpace(name) ? $"Player {i + 1}" : name, networked.transform));
                }
            }
            catch (Exception ex)
            {
                if (!_playerListWarned)
                {
                    _playerListWarned = true;
                    MapEditorPlugin.Logger.LogWarning($"[PLAYERS] Could not list lobby players: {ex.Message}");
                }
            }
            return players;
        }

        private bool _playerListWarned;

        // Editor only: during a Play run it would be a shortcut through the course.
        public void TeleportToPlayer(string name, Transform body)
        {
            if (Mode != EditorMode.Editor) return;
            if (body == null)
            {
                ShowToast($"{name} is no longer in the session");
                return;
            }
            // Just above them, so the two bodies don't overlap on arrival.
            var cam = Finder.FindCameraTransform();
            float yaw = cam != null ? cam.eulerAngles.y : 0f;
            PlayMode.TeleportToPosition(body.position + Vector3.up * 1.5f, yaw);
            ShowToast($"Teleported to {name}");
        }

        public void BringSelectedHere()
        {
            var cam = Finder.FindCameraTransform();
            if (cam == null) return;
            Vector3 dest = cam.position + cam.forward * 6f;

            if (SelectionSys.Current.IsMarker)
            {
                ShowToast("Bring works on objects");
                return;
            }

            var t = BeginTransformEdit();
            if (t == null) return;
            t.position = dest;
            EndTransformEdit();
        }

        public void RevertLevelEdit(LevelEditRecord record)
        {
            if (record == null) return;
            if (SelectionSys.Current.IsRaw && SelectionSys.Current.Raw == record.Target)
                SelectionSys.Deselect();
            LevelEdits.Revert(record);
            SetDirty();
            ShowToast($"Level edit reverted: {record.Name}");
        }

        public void RestoreAllLevelEdits()
        {
            int n = LevelEdits.Count;
            if (SelectionSys.Current.IsRaw) SelectionSys.Deselect();
            LevelEdits.RestoreAll();
            SetDirty();
            ShowToast($"Reverted {n} level edits");
        }

        // ─────────────────────────────────────────────────────── spawn/goal/base ──

        public void SetSpawnHere()
        {
            if (ReadOnlyBlock()) return;
            var t = Finder.FindPlayerTransform();
            var cam = Finder.FindCameraTransform();
            if (t == null) return;
            Undo.Push("spawn change", CaptureMarkersState());
            Markers.SetSpawn(VecUtil.ToArray(t.position), cam != null ? cam.eulerAngles.y : t.eulerAngles.y);
            SetDirty();
            ShowToast("Map spawn placed here");
        }

        public void ClearSpawn()
        {
            if (Spawn != null) Undo.Push("spawn removal", CaptureMarkersState());
            Markers.ClearSpawn();
            if (SelectionSys.Current.Marker == "spawn") SelectionSys.Deselect();
            SetDirty();
        }

        public void SetGoalHere()
        {
            if (ReadOnlyBlock()) return;
            var t = Finder.FindPlayerTransform();
            if (t == null) return;
            Undo.Push("goal change", CaptureMarkersState());
            Markers.SetGoal(VecUtil.ToArray(t.position + Vector3.up * 1f));
            SetDirty();
            ShowToast("Goal placed here");
        }

        public void ClearGoal()
        {
            if (Goal != null) Undo.Push("goal removal", CaptureMarkersState());
            Markers.ClearGoal();
            if (SelectionSys.Current.Marker == "goal") SelectionSys.Deselect();
            SetDirty();
        }

        public void AddCheckpointHere()
        {
            if (ReadOnlyBlock()) return;
            var t = Finder.FindPlayerTransform();
            var cam = Finder.FindCameraTransform();
            if (t == null) return;
            Undo.Push("checkpoint add", CaptureMarkersState());
            Markers.AddCheckpoint(VecUtil.ToArray(t.position),
                cam != null ? cam.eulerAngles.y : t.eulerAngles.y, box: false);
            SelectionSys.SelectMarker("checkpoint", Checkpoints.Count - 1);
            SetDirty();
            ShowToast($"Checkpoint #{Checkpoints.Count} placed here");
        }

        // Goal-style checkpoint: an oriented box (movable/rotatable/scalable with the
        // gizmo) that acts exactly like a coin — touching it sets the respawn point.
        public void AddBoxCheckpointHere()
        {
            if (ReadOnlyBlock()) return;
            var t = Finder.FindPlayerTransform();
            var cam = Finder.FindCameraTransform();
            if (t == null) return;
            Undo.Push("checkpoint add", CaptureMarkersState());
            Markers.AddCheckpoint(VecUtil.ToArray(t.position + Vector3.up * 1f),
                cam != null ? cam.eulerAngles.y : t.eulerAngles.y, box: true);
            SelectionSys.SelectMarker("checkpoint", Checkpoints.Count - 1);
            SetDirty();
            ShowToast($"Box checkpoint #{Checkpoints.Count} placed here — scale/rotate it with the gizmo");
        }

        public void AddResetZoneHere()
        {
            if (ReadOnlyBlock()) return;
            var t = Finder.FindPlayerTransform();
            if (t == null) return;
            Undo.Push("reset-trigger add", CaptureMarkersState());
            Markers.AddResetZone(VecUtil.ToArray(t.position + Vector3.up * 1f));
            SelectionSys.SelectMarker("reset", ResetZones.Count - 1);
            SetDirty();
            ShowToast($"Reset trigger #{ResetZones.Count} placed here (invisible in play)");
        }

        // ──────────────────────────────────────────────────────── voice lines ──

        public void AddVoiceTriggerHere()
        {
            if (VoiceEditBlock()) return;
            var t = Finder.FindPlayerTransform();
            if (t == null) return;
            Undo.Push("voice-trigger add", CaptureMarkersState());
            var trigger = Markers.AddVoiceTrigger(VecUtil.ToArray(t.position + Vector3.up * 1f));
            // Start with the first usable clip so a fresh trigger is audible straight away.
            var first = NextUsableClip(-1, 1);
            if (first != null)
            {
                trigger.AudioHash = first.Hash;
                trigger.AudioName = first.Name;
            }
            SelectionSys.SelectMarker("voice", VoiceTriggers.Count - 1);
            SetDirty();
            ShowToast(first != null
                ? $"Voice trigger #{VoiceTriggers.Count} placed — pick its clip in SELECT"
                : $"Voice trigger placed, but no audio under 1 MB found in {VoiceLineLibrary.Folder}");
        }

        // Next clip from `from` in `step` direction that other players can receive (the
        // server refuses anything over 1 MB); null when there is none.
        private VoiceLineLibrary.Clip NextUsableClip(int from, int step)
        {
            var clips = VoiceLineLibrary.Clips;
            for (int n = 1; n <= clips.Count; n++)
            {
                int i = (((from + step * n) % clips.Count) + clips.Count) % clips.Count;
                if (clips[i].Size <= VoiceLineLibrary.MAX_CLIP_BYTES) return clips[i];
            }
            return null;
        }

        // Step the selected trigger's clip through the Audio folder (the menu has no list
        // widget, and IMGUI has no file picker under IL2CPP).
        public void CycleVoiceTriggerClip(int index, int step)
        {
            if (VoiceEditBlock()) return;
            if (index < 0 || index >= VoiceTriggers.Count) return;
            var trigger = VoiceTriggers[index];
            var clips = VoiceLineLibrary.Clips;
            int current = -1;
            for (int i = 0; i < clips.Count; i++)
                if (clips[i].Hash == trigger.AudioHash) { current = i; break; }
            var next = current < 0 ? NextUsableClip(-1, 1) : NextUsableClip(current, step);
            if (next == null)
            {
                ShowToast($"No audio under 1 MB in {VoiceLineLibrary.Folder}");
                return;
            }
            Undo.Push("voice clip change", CaptureMarkersState());
            trigger.AudioHash = next.Hash;
            trigger.AudioName = next.Name;
            SetDirty();
        }

        private bool _browsingVoiceClip;

        // Pick a clip from anywhere on the PC: it's copied into the Audio folder (so it gets
        // published with the map) and assigned to the trigger.
        public void BrowseVoiceTriggerClip(int index)
        {
            if (VoiceEditBlock()) return;
            if (index < 0 || index >= VoiceTriggers.Count) return;
            if (_browsingVoiceClip)
            {
                ShowToast("The file dialog is already open (it may be behind the game window)");
                return;
            }
            _browsingVoiceClip = true;
            // Resolve by Uid on return: a co-editor may reorder or delete triggers meanwhile.
            string uid = VoiceTriggers[index].Uid;
            NativeFileDialog.OpenAudioFile((path, dialogError) => RunOnMainThread(() =>
            {
                _browsingVoiceClip = false;
                if (dialogError != null)
                {
                    MapEditorPlugin.Logger.LogWarning($"[VOICE] File dialog failed: {dialogError}");
                    ShowToast($"File dialog unavailable — drop audio into {VoiceLineLibrary.Folder}");
                    return;
                }
                if (path == null || VoiceEditBlock()) return;
                int idx = VoiceTriggers.FindIndex(v => v.Uid == uid);
                if (idx < 0) { ShowToast("That voice trigger was removed"); return; }

                var clip = VoiceLineLibrary.Import(path, out string importError);
                if (clip == null) { ShowToast(importError); return; }
                Undo.Push("voice clip change", CaptureMarkersState());
                VoiceTriggers[idx].AudioHash = clip.Hash;
                VoiceTriggers[idx].AudioName = clip.Name;
                SetDirty();
                ShowToast($"'{clip.Name}' is in the Audio folder and assigned");
            }));
        }

        public void ToggleVoiceTriggerOncePerRun(int index)
        {
            if (VoiceEditBlock()) return;
            if (index < 0 || index >= VoiceTriggers.Count) return;
            Undo.Push("voice trigger repeat change", CaptureMarkersState());
            VoiceTriggers[index].OncePerRun = !VoiceTriggers[index].OncePerRun;
            SetDirty();
        }

        public void PreviewVoiceTrigger(int index)
        {
            if (index < 0 || index >= VoiceTriggers.Count) return;
            var trigger = VoiceTriggers[index];
            if (string.IsNullOrEmpty(trigger.AudioHash)) { ShowToast("This trigger has no clip yet"); return; }
            VoiceLinePlayer.Play(trigger.AudioHash, trigger.AudioName);
        }

        public void RescanVoiceLibrary()
        {
            VoiceLineLibrary.Rescan();
            ShowToast($"{VoiceLineLibrary.Clips.Count} audio clip(s) in {VoiceLineLibrary.Folder}");
        }

        // ───────────────────────────────────────────────────────────── soccer ──

        // Place (or move) the single ball kickoff / centre point at the player.
        public void PlaceBallHere()
        {
            if (ReadOnlyBlock()) return;
            var t = Finder.FindPlayerTransform();
            if (t == null) return;
            Undo.Push("ball placement", CaptureMarkersState());
            Markers.PlaceBall(VecUtil.ToArray(t.position + Vector3.up * 1f));
            SelectionSys.SelectMarker("ball", 0);
            SetDirty();
            ShowToast("Ball kickoff point placed — scale it with the gizmo to size the ball");
        }

        public void RemoveBall()
        {
            if (Ball != null) Undo.Push("ball removal", CaptureMarkersState());
            Markers.RemoveBall();
            if (SelectionSys.Current.Marker == "ball") SelectionSys.Deselect();
            SetDirty();
        }

        public void AddSoccerGoalHere(int team)
        {
            if (ReadOnlyBlock()) return;
            var t = Finder.FindPlayerTransform();
            if (t == null) return;
            Undo.Push("goal box add", CaptureMarkersState());
            Markers.AddSoccerGoal(VecUtil.ToArray(t.position + Vector3.up * 1f), team);
            SelectionSys.SelectMarker("soccergoal", SoccerGoals.Count - 1);
            SetDirty();
            ShowToast($"Goal (Team {(team == 0 ? "A" : "B")}) added — scale/rotate it with the gizmo");
        }

        // Place (or move) the 3D scoreboard in front of the camera, facing the player.
        public void PlaceScoreboardHere()
        {
            if (ReadOnlyBlock()) return;
            var cam = Finder.FindCameraTransform();
            var t = Finder.FindPlayerTransform();
            if (cam == null && t == null) return;

            Vector3 basePos = cam != null ? cam.position + cam.forward * 8f : t.position + Vector3.up * 3f;
            float yaw = cam != null ? cam.eulerAngles.y + 180f : 0f;   // face back at the camera

            Undo.Push("scoreboard placement", CaptureMarkersState());
            Markers.PlaceScoreboard(VecUtil.ToArray(basePos + Vector3.up * 1.5f), new float[] { 0f, yaw, 0f });
            SelectionSys.SelectMarker("scoreboard", 0);
            SetDirty();
            ShowToast("Scoreboard placed — move/rotate/scale it with the gizmo");
        }

        // Flip which team a goal box belongs to (menu button on the selected goal).
        public void ToggleSoccerGoalTeam(int index)
        {
            if (ReadOnlyBlock()) return;
            if (index < 0 || index >= SoccerGoals.Count) return;
            Undo.Push("goal team change", CaptureMarkersState());
            Markers.ToggleSoccerGoalTeam(index);
            SetDirty();
        }

        public void AdjustGoalSize(float delta)
        {
            if (ReadOnlyBlock()) return;
            if (Goal == null) return;
            Undo.Push("goal resize", CaptureMarkersState());
            var size = VecUtil.ToVector3(Goal.Size, Vector3.one * 4f) + Vector3.one * delta;
            size.x = Mathf.Max(1f, size.x);
            size.y = Mathf.Max(1f, size.y);
            size.z = Mathf.Max(1f, size.z);
            Goal.Size = VecUtil.ToArray(size);
            SetDirty();
        }

        // "Clear space" button: hide the whole original level like Blank canvas does,
        // but with no starting platform and no spawn changes — a truly empty void.
        public void WipeLevelGeometry()
        {
            if (ReadOnlyBlock()) return;
            if (BaseMode == MapBaseMode.Blank)
            {
                ShowToast("Level is already hidden (Blank canvas)");
                return;
            }
            Undo.Push("level wipe", () => SetBaseMode(MapBaseMode.Overlay));
            BaseMode = MapBaseMode.Blank;
            BlankCanvas.Apply();
            SetDirty();
            ShowToast("Level wiped — clean space. Overlay (or Ctrl+Z) brings it back.");
        }

        public void SetBaseMode(MapBaseMode mode)
        {
            if (ReadOnlyBlock()) return;
            if (mode == BaseMode) return;
            BaseMode = mode;

            if (mode == MapBaseMode.Blank)
            {
                BlankCanvas.Apply();
                if (PlacedManager.Count == 0)
                    CreateStartingPlatform();
                ShowToast("Blank canvas: original level hidden");
            }
            else
            {
                BlankCanvas.Restore();
                ShowToast("Overlay mode: original level visible");
            }
            SetDirty();
        }

        private void CreateStartingPlatform()
        {
            // Prefer cloning a real platform from the catalog (guaranteed valid URP material).
            CatalogEntry best = null;
            foreach (var e in Catalog.Entries)
            {
                if (e.Category != "Platforms" && e.Category != "Large") continue;
                if (e.BoundsSize.y > 4f) continue;
                if (e.BoundsSize.x < 3f || e.BoundsSize.z < 3f) continue;
                if (best == null || e.BoundsSize.x * e.BoundsSize.z > best.BoundsSize.x * best.BoundsSize.z)
                    best = e;
            }
            if (best == null && Catalog.Entries.Count > 0)
            {
                // Fallback: flattest object available
                foreach (var e in Catalog.Entries)
                    if (best == null || e.BoundsSize.y < best.BoundsSize.y) best = e;
            }
            if (best == null)
            {
                ShowToast("Catalog empty: could not create starting platform");
                return;
            }

            var playerT = Finder.FindPlayerTransform();
            Vector3 basePos = playerT != null ? playerT.position : Vector3.zero;
            PlaceEntryAt(best, basePos + Vector3.down * 2f, floatingPlacement: true);

            var placed = SelectionSys.Current.Placed;
            if (placed != null)
            {
                var bounds = ObjectCatalog.ComputeBounds(placed.Root);
                Vector3 top = bounds.center + Vector3.up * (bounds.extents.y + 1.5f);
                var rb = Finder.GetCachedPlayerRigidbody();
                var t = Finder.FindPlayerTransform();
                if (rb != null) rb.position = top;
                if (t != null) t.position = top;

                Spawn = new SpawnPointData { Pos = VecUtil.ToArray(top), Yaw = 0f };
                SetDirty();
            }
        }
    }
}
