using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using Steamworks;
using UnityEngine;

namespace FIHMapEditor
{
    // Co-edit over Steam P2P: every modded player's edits sync automatically to every
    // other modded player in the lobby — no menu toggle. Rides the classic
    // SteamNetworking P2P API on our own channel, fully independent from the game's
    // FishySteamworks traffic. The game's SteamManager already initialized SteamAPI;
    // we must never call SteamAPI.Init/Shutdown ourselves.
    //
    // Protocol: per-KEY last-writer-wins (a "key" is one object/checkpoint/reset zone/
    // level edit/spawn/goal/base-mode/map-name — see BuildCurrentSnapshotJson). Every
    // change is diffed against the last-sent snapshot and sent as a small batch of ops,
    // each carrying a monotonically increasing per-key revision + the sender's SteamID
    // as a tie-breaker. Applying an op mutates ONLY that one unit directly (move an
    // existing GameObject, spawn/delete one clone...) — never a full map rebuild — so:
    //   - three or more people editing DIFFERENT objects never conflict (different keys)
    //   - a stale/out-of-order op can never roll back a newer edit (rev comparison)
    //   - steady-state editing never stutters (only the changed unit is touched)
    // A brand-new peer's full state is served on request as one batch of upserts, using
    // the exact same op format and the real (rev, editor) each key was last set to.
    //
    // Session handshake without callbacks: both sides beacon HELLO to every lobby
    // member — mutual SendP2PPacket implicitly accepts the P2P session.
    public class MultiplayerSync
    {
        private const int CHANNEL = 42;
        private static readonly byte[] MAGIC = { (byte)'F', (byte)'I', (byte)'H', (byte)'2' };
        private const byte MSG_HELLO = 1;
        private const byte MSG_OPS = 2;
        private const byte MSG_REQUEST = 3;
        private const byte MSG_BALL = 4;   // soccer ball state / kick requests
        private const byte MSG_IMPACT = 5; // one packaged impact sound, not audio bytes

        private const float HELLO_INTERVAL = 3f;
        private const float PEER_TIMEOUT = 10f;
        private const float BROADCAST_DEBOUNCE = 1.5f;
        private const int MAX_PACKET = 900_000;   // classic P2P reliable limit is ~1 MB

        private class Peer
        {
            public ulong Id;
            public string Name = "?";
            public float LastHello;
            // From the structured HELLO: whether the peer is currently in Play mode on
            // a ball map, and which map. Ball authority is only contested among peers
            // actually PLAYING the same map — a lobby idler with a low SteamID must
            // never be "authority" of a match it isn't even simulating.
            public bool InPlay;
            public string MapId = "";
        }

        // Structured HELLO payload. Legacy clients sent the bare persona name; parsing
        // falls back to that, leaving InPlay=false (legacy peers never win elections).
        private class HelloEnvelope
        {
            public string N { get; set; }
            public bool P { get; set; }
            public string M { get; set; }
        }

        // One change to one syncable unit. Payload is that unit's own JSON (or null for
        // a delete/clear) — a small amount of double-encoding for a lot of protocol
        // simplicity (one envelope shape for every kind of change).
        private class SyncOp
        {
            public string Key { get; set; }
            public int Kind { get; set; }
            public int Rev { get; set; }
            public ulong Editor { get; set; }
            public string Payload { get; set; }
        }

        // Soccer ball state (authority → followers) or kick request (follower → authority).
        private class BallEnvelope
        {
            public string MapId { get; set; }
            public float[] P { get; set; }
            public float[] V { get; set; }
            public int A { get; set; }
            public int B { get; set; }
            public bool K { get; set; }   // true = kick request
        }

        private class ImpactEnvelope
        {
            public string MapId { get; set; }
            public string Uid { get; set; }
            public string SoundHash { get; set; }
            public long Sequence { get; set; }
            public float[] Point { get; set; }
        }

        // Kinds
        private const int K_OBJ_UPSERT = 0, K_OBJ_DELETE = 1;
        private const int K_CP_UPSERT = 2, K_CP_DELETE = 3;
        private const int K_RZ_UPSERT = 4, K_RZ_DELETE = 5;
        private const int K_LVL_UPSERT = 6, K_LVL_REVERT = 7;
        private const int K_SPAWN = 8, K_SPAWN_CLEAR = 9;
        private const int K_GOAL = 10, K_GOAL_CLEAR = 11;
        private const int K_BASEMODE = 12, K_MAPNAME = 13;
        private const int K_MAPID = 14;   // whole-map swaps re-key the leaderboard too
        private const int K_EDITABLE = 15; // play-only lock must follow a synced map swap

        // Soccer PLACEMENT (kickoff point, goal boxes, scoreboard marker) — editor-time
        // config, distinct from the live ball position/velocity broadcast over MSG_BALL.
        // Without these, a peer who never placed soccer themselves never gets it: their
        // client has no Ball/SoccerGoals, so it never spawns the ball or runs
        // UpdateSoccer at all — which is why "the ball freezes and clients don't see it"
        // (the other side simply never received what to simulate).
        private const int K_BALL = 16, K_BALL_CLEAR = 17;
        private const int K_SOCCERGOAL_UPSERT = 18, K_SOCCERGOAL_DELETE = 19;
        private const int K_SCOREBOARD = 20, K_SCOREBOARD_CLEAR = 21;
        // Voice lines are owner-only (MapOwnership): "owner" travels with the map like
        // "mapid", and vt: ops are dropped unless they come from that owner.
        private const int K_OWNER = 22;
        private const int K_VT_UPSERT = 23, K_VT_DELETE = 24;
        // FishNet ObjectId of a host-spawned network object, so clients can adopt the
        // replica under their placed object. Host-derived; clients only mirror it.
        private const int K_NETID = 25, K_NETID_CLEAR = 26;

        private static readonly JsonSerializerOptions JsonOpts = new JsonSerializerOptions
        {
            Converters = { new JsonStringEnumConverter() },
        };

        private readonly IMultiplayerEditorContext _c;
        private readonly Dictionary<ulong, Peer> _peers = new Dictionary<ulong, Peer>();
        // Suppress duplicate or delayed impact packets independently per sender.
        private readonly Dictionary<ulong, long> _lastImpactSequence = new Dictionary<ulong, long>();
        private long _nextImpactSequence;

        // Always on: discovery is idle-cheap in singleplayer, and syncing must never
        // depend on someone remembering a menu toggle.
        public string LastSyncInfo { get; private set; } = "";

        private float _nextHelloAt;
        private float _nextLobbyRefreshAt;
        private float _broadcastAt = -1f;         // pending debounced broadcast, -1 = none
        private bool _applyingRemote;

        // Per-key LWW state: the (revision, editor SteamID) currently applied, and the
        // JSON we last sent/accepted for it (used both to diff local changes and to
        // seed a new peer's full state without re-deriving fresh revisions).
        private readonly Dictionary<string, (int rev, ulong editor)> _appliedRevs = new Dictionary<string, (int, ulong)>();
        private Dictionary<string, string> _lastSentJson = new Dictionary<string, string>();

        // Ops received while the local player is in the middle of a run — applied once
        // they return to the editor, so a sync never disturbs an active Play session.
        private readonly List<SyncOp> _queuedOps = new List<SyncOp>();

        // Lobby lookup via Il2Cpp reflection (type name may move between game versions),
        // cached with cooldown (GameObjectFinder pattern).
        private MonoBehaviour _lobby;
        private Il2CppSystem.Reflection.MethodInfo _getLobbyMembers;
        private float _lobbySearchCooldown;
        private ulong _selfId;
        private readonly List<ulong> _lobbyMembers = new List<ulong>();
        private int _lastLoggedMemberCount = -1;

        public MultiplayerSync(IMultiplayerEditorContext controller)
        {
            _c = controller;
        }

        public int PeerCount
        {
            get
            {
                int n = 0;
                foreach (var p in _peers.Values)
                    if (Time.unscaledTime - p.LastHello < PEER_TIMEOUT) n++;
                return n;
            }
        }

        public string StatusLine
        {
            get
            {
                if (_lobby == null) return "looking for the game's lobby…";
                if (_lobbyMembers.Count == 0) return "solo (no other players in lobby)";
                int peers = PeerCount;
                return peers == 0
                    ? $"{_lobbyMembers.Count} player(s) in lobby — none with the mod yet"
                    : $"syncing with {peers} modded player(s) ({_lobbyMembers.Count} in lobby)";
            }
        }

        // Local edit happened: schedule a debounced diff+broadcast.
        public void NotifyDirty()
        {
            if (_applyingRemote) return;
            _broadcastAt = Time.unscaledTime + BROADCAST_DEBOUNCE;
        }

        // Flush anything that arrived while we were away from the editor (Play mode /
        // scene reload), in arrival order — the per-op revision check makes the result
        // the same regardless of order, so this is just "catch up now".
        public void OnEnteredEditor()
        {
            if (_queuedOps.Count == 0) return;
            var ops = new List<SyncOp>(_queuedOps);
            _queuedOps.Clear();
            _applyingRemote = true;
            try { foreach (var op in ops) ApplyVisual(op); }
            finally { _applyingRemote = false; }
        }

        public void OnSceneLeft()
        {
            _broadcastAt = -1f;
            _lobby = null;
            _lastLoggedMemberCount = -1;
            _lastImpactSequence.Clear();
        }

        // Offline builds (playtests) never initialise Steamworks, so every Steam call throws.
        // Polling that each frame flooded the log; say it once and check back occasionally in
        // case Steam comes up later.
        private const float STEAM_RETRY_SECONDS = 10f;
        private float _steamRetryAt;
        private bool _steamUnavailableLogged;

        public void Update()
        {
            if (Time.unscaledTime < _steamRetryAt) return;
            try
            {
                if (Time.unscaledTime >= _nextLobbyRefreshAt)
                {
                    _nextLobbyRefreshAt = Time.unscaledTime + 3f;
                    RefreshLobbyMembers();
                }

                if (_lobbyMembers.Count > 0 && Time.unscaledTime >= _nextHelloAt)
                {
                    _nextHelloAt = Time.unscaledTime + HELLO_INTERVAL;
                    SendHello();
                }

                DrainPackets();

                if (_broadcastAt > 0 && Time.unscaledTime >= _broadcastAt)
                {
                    _broadcastAt = -1f;
                    BroadcastPendingDiff();
                }
            }
            // Matched on the message, not the type: under IL2CPP the game's exception arrives
            // wrapped in an Il2CppException, never as a managed InvalidOperationException.
            catch (Exception ex) when (ex.Message.Contains("Steamworks is not initialized"))
            {
                _steamRetryAt = Time.unscaledTime + STEAM_RETRY_SECONDS;
                if (!_steamUnavailableLogged)
                {
                    _steamUnavailableLogged = true;
                    MapEditorPlugin.Logger.LogInfo("[COOP] Steam is not available (offline build?) — co-edit disabled until it is.");
                }
            }
            catch (Exception ex)
            {
                MapEditorPlugin.Logger.LogWarning($"[COOP] Update error: {ex.Message}");
            }
        }

        // "Send map now" button: force an immediate diff+broadcast instead of waiting
        // for the debounce.
        public void ForceBroadcast()
        {
            _broadcastAt = -1f;
            BroadcastPendingDiff();
        }

        // ───────────────────────────────────────────────────────────── discovery ──

        private void RefreshLobbyMembers()
        {
            _lobbyMembers.Clear();
            try
            {
                if (_lobby == null)
                {
                    if (Time.unscaledTime < _lobbySearchCooldown) return;
                    FindLobbyObject();
                    if (_lobby == null)
                    {
                        _lobbySearchCooldown = Time.unscaledTime + 5f;
                        return;
                    }
                }

                if (_selfId == 0)
                    _selfId = SteamUser.GetSteamID().m_SteamID;

                var boxed = _getLobbyMembers.Invoke(_lobby, null);
                if (boxed != null)
                {
                    // The boxed result is an Il2Cpp array; rewrap it from the raw pointer.
                    var members = new Il2CppStructArray<CSteamID>(boxed.Pointer);
                    foreach (var m in members)
                    {
                        ulong id = m.m_SteamID;
                        if (id == 0 || id == _selfId) continue;
                        _lobbyMembers.Add(id);
                    }
                }

                // Second route: ask Steam directly with the lobby id from the manager.
                if (_lobbyMembers.Count == 0)
                    RefreshViaMatchmaking();

                if (_lobbyMembers.Count != _lastLoggedMemberCount)
                {
                    _lastLoggedMemberCount = _lobbyMembers.Count;
                    MapEditorPlugin.Logger.LogInfo($"[COOP] Lobby members (excluding self): {_lobbyMembers.Count}");
                }
            }
            catch (Exception ex)
            {
                MapEditorPlugin.Logger.LogWarning($"[COOP] Lobby refresh error: {ex.Message}");
                _lobby = null;
                _getLobbyMembers = null;
                _lobbySearchCooldown = Time.unscaledTime + 5f;
            }
        }

        // Fallback path: read the manager's CurrentLobbySteamId property and enumerate
        // members through SteamMatchmaking ourselves.
        private void RefreshViaMatchmaking()
        {
            try
            {
                var prop = _lobby.GetIl2CppType().GetProperty("CurrentLobbySteamId");
                var getter = prop?.GetGetMethod();
                var boxed = getter?.Invoke(_lobby, null);
                if (boxed == null) return;

                var lobbyId = boxed.Unbox<CSteamID>();
                if (lobbyId.m_SteamID == 0) return;

                int n = SteamMatchmaking.GetNumLobbyMembers(lobbyId);
                for (int i = 0; i < n; i++)
                {
                    ulong id = SteamMatchmaking.GetLobbyMemberByIndex(lobbyId, i).m_SteamID;
                    if (id == 0 || id == _selfId) continue;
                    if (!_lobbyMembers.Contains(id)) _lobbyMembers.Add(id);
                }
            }
            catch (Exception ex)
            {
                MapEditorPlugin.Logger.LogWarning($"[COOP] Matchmaking fallback error: {ex.Message}");
            }
        }

        // The game's lobby manager is EHS.Steam.SteamManager (verified via interop
        // reflection): a MonoBehaviour exposing GetLobbyMembers(). Match by METHOD, not
        // by an exact type name, so build renames don't break discovery again.
        private void FindLobbyObject()
        {
            // Known type first: a native search by type, instead of wrapping and reflecting
            // every MonoBehaviour in the scene (a visible hitch every 5 s while no lobby
            // manager is found). The by-method sweep stays as the rename fallback.
            try
            {
                var known = UnityEngine.Object.FindObjectOfType<EHS.Steam.SteamManager>();
                var knownMethod = known?.GetIl2CppType().GetMethod("GetLobbyMembers");
                if (knownMethod != null)
                {
                    _lobby = known;
                    _getLobbyMembers = knownMethod;
                    MapEditorPlugin.Logger.LogInfo($"[COOP] Lobby manager found: {known.GetIl2CppType().FullName}");
                    return;
                }
            }
            catch (Exception ex)
            {
                MapEditorPlugin.Logger.LogWarning($"[COOP] SteamManager lookup failed, scanning by method: {ex.Message}");
            }

            foreach (var mb in UnityEngine.Object.FindObjectsOfType<MonoBehaviour>())
            {
                if (mb == null) continue;
                Il2CppSystem.Type type = null;
                try { type = mb.GetIl2CppType(); }
                catch { }
                if (type == null || !type.Name.Contains("Steam")) continue;

                Il2CppSystem.Reflection.MethodInfo method = null;
                try { method = type.GetMethod("GetLobbyMembers"); }
                catch { }
                if (method == null) continue;

                _lobby = mb;
                _getLobbyMembers = method;
                MapEditorPlugin.Logger.LogInfo($"[COOP] Lobby manager found: {type.FullName}");
                return;
            }
        }

        // ────────────────────────────────────────────────────────────── snapshot ──

        // One JSON entry per syncable unit, keyed so different objects/markers never
        // collide and can be diffed/applied independently.
        private Dictionary<string, string> BuildCurrentSnapshotJson()
        {
            var map = _c.BuildMapFile();
            var snap = new Dictionary<string, string>();

            foreach (var obj in map.Objects)
                if (!string.IsNullOrEmpty(obj.Uid))
                    snap["obj:" + obj.Uid] = JsonSerializer.Serialize(obj, JsonOpts);
            foreach (var cp in map.Checkpoints)
                if (!string.IsNullOrEmpty(cp.Uid))
                    snap["cp:" + cp.Uid] = JsonSerializer.Serialize(cp, JsonOpts);
            foreach (var z in map.ResetZones)
                if (!string.IsNullOrEmpty(z.Uid))
                    snap["rz:" + z.Uid] = JsonSerializer.Serialize(z, JsonOpts);
            foreach (var le in map.LevelEdits)
                if (!string.IsNullOrEmpty(le.Path))
                    snap["lvl:" + le.Path] = JsonSerializer.Serialize(le, JsonOpts);
            if (map.Spawn != null) snap["spawn"] = JsonSerializer.Serialize(map.Spawn, JsonOpts);
            if (map.Goal != null) snap["goal"] = JsonSerializer.Serialize(map.Goal, JsonOpts);
            snap["basemode"] = JsonSerializer.Serialize(map.BaseMode.ToString());
            snap["mapname"] = JsonSerializer.Serialize(map.Name ?? "");
            snap["mapid"] = JsonSerializer.Serialize(map.MapId ?? "");
            snap["editable"] = JsonSerializer.Serialize(map.Editable);
            snap["owner"] = JsonSerializer.Serialize(map.OwnerSteamId);
            if (map.Ball != null) snap["ball"] = JsonSerializer.Serialize(map.Ball, JsonOpts);
            foreach (var g in map.SoccerGoals)
                if (!string.IsNullOrEmpty(g.Uid))
                    snap["soccergoal:" + g.Uid] = JsonSerializer.Serialize(g, JsonOpts);
            if (map.Scoreboard != null) snap["scoreboard"] = JsonSerializer.Serialize(map.Scoreboard, JsonOpts);
            foreach (var vt in map.VoiceTriggers)
                if (!string.IsNullOrEmpty(vt.Uid))
                    snap["vt:" + vt.Uid] = JsonSerializer.Serialize(vt, JsonOpts);
            // Clients mirror what they received, so their diff never turns these into deletes.
            foreach (var kv in _c.NetworkObjectIds())
                snap["net:" + kv.Key] = JsonSerializer.Serialize(kv.Value);
            return snap;
        }

        private static int KindForUpsert(string key)
        {
            if (key.StartsWith("obj:")) return K_OBJ_UPSERT;
            if (key.StartsWith("cp:")) return K_CP_UPSERT;
            if (key.StartsWith("rz:")) return K_RZ_UPSERT;
            if (key.StartsWith("lvl:")) return K_LVL_UPSERT;
            if (key == "spawn") return K_SPAWN;
            if (key == "goal") return K_GOAL;
            if (key == "basemode") return K_BASEMODE;
            if (key == "mapname") return K_MAPNAME;
            if (key == "mapid") return K_MAPID;
            if (key == "editable") return K_EDITABLE;
            if (key == "ball") return K_BALL;
            if (key.StartsWith("soccergoal:")) return K_SOCCERGOAL_UPSERT;
            if (key == "scoreboard") return K_SCOREBOARD;
            if (key == "owner") return K_OWNER;
            if (key.StartsWith("vt:")) return K_VT_UPSERT;
            if (key.StartsWith("net:")) return K_NETID;
            return -1;
        }

        private static int KindForDelete(string key)
        {
            if (key.StartsWith("obj:")) return K_OBJ_DELETE;
            if (key.StartsWith("cp:")) return K_CP_DELETE;
            if (key.StartsWith("rz:")) return K_RZ_DELETE;
            if (key.StartsWith("lvl:")) return K_LVL_REVERT;
            if (key == "spawn") return K_SPAWN_CLEAR;
            if (key == "goal") return K_GOAL_CLEAR;
            if (key == "ball") return K_BALL_CLEAR;
            if (key.StartsWith("soccergoal:")) return K_SOCCERGOAL_DELETE;
            if (key == "scoreboard") return K_SCOREBOARD_CLEAR;
            if (key.StartsWith("vt:")) return K_VT_DELETE;
            if (key.StartsWith("net:")) return K_NETID_CLEAR;
            return -1; // basemode/mapname/mapid/editable/owner are never absent
        }

        // Diffs the live map against what we last sent, bumping this session's own
        // per-key revision for anything that changed. Pure bookkeeping — callers decide
        // whether/where to send the resulting ops.
        private List<SyncOp> ComputeDiff()
        {
            // Normally set during lobby discovery, but a diff can run before the lobby
            // is found (a peer's HELLO can arrive first) — ops stamped with Editor=0
            // would lose every same-rev tie-break, so resolve the id here too.
            if (_selfId == 0)
                try { _selfId = SteamUser.GetSteamID().m_SteamID; } catch { }

            var current = BuildCurrentSnapshotJson();
            var ops = new List<SyncOp>();

            foreach (var kv in current)
            {
                if (_lastSentJson.TryGetValue(kv.Key, out var prev) && prev == kv.Value) continue;
                int rev = (_appliedRevs.TryGetValue(kv.Key, out var cur) ? cur.rev : 0) + 1;
                _appliedRevs[kv.Key] = (rev, _selfId);
                ops.Add(new SyncOp { Key = kv.Key, Kind = KindForUpsert(kv.Key), Rev = rev, Editor = _selfId, Payload = kv.Value });
            }
            foreach (var key in _lastSentJson.Keys)
            {
                if (current.ContainsKey(key)) continue;
                int kind = KindForDelete(key);
                if (kind < 0) continue;
                int rev = (_appliedRevs.TryGetValue(key, out var cur) ? cur.rev : 0) + 1;
                _appliedRevs[key] = (rev, _selfId);
                ops.Add(new SyncOp { Key = key, Kind = kind, Rev = rev, Editor = _selfId, Payload = null });
            }

            _lastSentJson = current;
            return ops;
        }

        // Everything currently live, as upserts — the exact same op format as a normal
        // diff, so a joining peer's application code path is identical either way.
        private List<SyncOp> ComputeFullSeed()
        {
            var pending = ComputeDiff();
            var ops = new List<SyncOp>(pending);
            var seen = new HashSet<string>();
            foreach (var op in pending) seen.Add(op.Key);

            foreach (var kv in _lastSentJson)
            {
                if (seen.Contains(kv.Key)) continue;
                if (!_appliedRevs.TryGetValue(kv.Key, out var rev)) continue;
                ops.Add(new SyncOp { Key = kv.Key, Kind = KindForUpsert(kv.Key), Rev = rev.rev, Editor = rev.editor, Payload = kv.Value });
            }
            return ops;
        }

        // ─────────────────────────────────────────────────────────────── sending ──

        private void SendHello()
        {
            string name = "player";
            try { name = SteamFriends.GetPersonaName(); } catch { }
            var env = new HelloEnvelope
            {
                N = name,
                P = _c.Mode == EditorMode.Play && _c.Ball != null,
                M = _c.MapId ?? "",
            };
            var payload = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(env, JsonOpts));
            foreach (var id in _lobbyMembers)
                SendTo(id, MSG_HELLO, payload);
        }

        private void BroadcastPendingDiff()
        {
            // Solo: skip the diff entirely — it serializes every object of the map. The
            // changes aren't lost: _lastSentJson still holds the last sent state, so the
            // first diff once a peer shows up (their REQUEST runs ComputeFullSeed) covers
            // everything changed meanwhile.
            var fresh = FreshPeers();
            if (fresh.Count == 0) return;

            var ops = ComputeDiff();
            if (ops.Count == 0) return;

            SendOps(fresh.Select(p => p.Id), ops);
            LastSyncInfo = $"sent {ops.Count} change(s) to {fresh.Count} peer(s)";
            MapEditorPlugin.Logger.LogInfo($"[COOP] {LastSyncInfo}");
        }

        // A batch that doesn't fit one packet (a big map's full seed) is split: dropping
        // it lost those changes for good, since ComputeDiff already counts them as sent.
        // Each op stands on its own, and reliable packets on one channel arrive in order,
        // so "owner" goes first: the receiver judges vt: ops by it.
        private void SendOps(IEnumerable<ulong> targets, List<SyncOp> ops)
        {
            var ids = targets.ToList();
            SendOpsChunk(ids, ops.OrderBy(o => o.Key == "owner" ? 0 : 1).ToList());
        }

        private void SendOpsChunk(List<ulong> ids, List<SyncOp> ops)
        {
            byte[] payload;
            try
            {
                string json = JsonSerializer.Serialize(ops, JsonOpts);
                payload = Gzip(Encoding.UTF8.GetBytes(json));
            }
            catch (Exception ex)
            {
                MapEditorPlugin.Logger.LogWarning($"[COOP] Ops serialize error: {ex.Message}");
                return;
            }
            if (payload.Length > MAX_PACKET)
            {
                if (ops.Count == 1)
                {
                    MapEditorPlugin.Logger.LogWarning(
                        $"[COOP] '{ops[0].Key}' alone is {payload.Length / 1024} KB — too large to sync.");
                    _c.ShowToast("Co-edit: one change is too large to sync");
                    return;
                }
                int half = ops.Count / 2;
                SendOpsChunk(ids, ops.GetRange(0, half));
                SendOpsChunk(ids, ops.GetRange(half, ops.Count - half));
                return;
            }
            foreach (var id in ids)
                SendTo(id, MSG_OPS, payload);
        }

        private List<Peer> FreshPeers()
        {
            var list = new List<Peer>();
            foreach (var p in _peers.Values)
                if (Time.unscaledTime - p.LastHello < PEER_TIMEOUT) list.Add(p);
            return list;
        }

        // ─────────────────────────────────────────────────────────── soccer ball ──

        public ulong SelfId
        {
            get
            {
                if (_selfId == 0)
                    try { _selfId = SteamUser.GetSteamID().m_SteamID; } catch { }
                return _selfId;
            }
        }

        // The lowest modded SteamID AMONG THE PLAYERS ACTUALLY IN PLAY ON THIS MAP
        // simulates the ball and counts goals; the rest run followers. A lobby member
        // who is editing / idling / on another map never wins the election — electing
        // someone who isn't simulating left every real player ball-less ("desync").
        // Alone (no fresh playing peers) = always authority.
        public bool IsBallAuthority
        {
            get
            {
                if (SelfId == 0) return true;
                foreach (var p in FreshPeers())
                {
                    if (p.Id == 0 || p.Id >= _selfId) continue;
                    if (!p.InPlay) continue;
                    if (!string.IsNullOrEmpty(p.MapId) && p.MapId != (_c.MapId ?? "")) continue;
                    return false;
                }
                return true;
            }
        }

        // Broadcast ball state (authority) or a kick request (follower). Tiny payload,
        // sent uncompressed-ish (gzip anyway for the shared framing).
        public void SendBall(Vector3 pos, Vector3 vel, int a, int b, bool kick)
        {
            try
            {
                var fresh = FreshPeers();
                if (fresh.Count == 0) return;

                var env = new BallEnvelope
                {
                    MapId = _c.MapId,
                    P = VecUtil.ToArray(pos),
                    V = VecUtil.ToArray(vel),
                    A = a,
                    B = b,
                    K = kick,
                };
                var payload = Gzip(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(env, JsonOpts)));
                foreach (var peer in fresh)
                    SendTo(peer.Id, MSG_BALL, payload);
            }
            catch (Exception ex)
            {
                MapEditorPlugin.Logger.LogWarning($"[COOP] Ball send error: {ex.Message}");
            }
        }

        // The colliding player's client is the source of truth for an impact. Peers
        // already have the clip in their map package, so only its identity and the
        // 3D contact point cross the wire.
        public void SendPackagedImpact(string uid, string soundHash, Vector3 point)
        {
            string mapId = _c.MapId;
            // A loaded map keeps its package behaviors running in normal gameplay,
            // where editor mode is Off. Impact replication must work there too.
            if (string.IsNullOrEmpty(mapId) || string.IsNullOrEmpty(uid)
                || string.IsNullOrEmpty(soundHash)) return;
            try
            {
                var peers = FreshPeers().Where(p => p.MapId == mapId).ToList();
                if (peers.Count == 0) return;
                var envelope = new ImpactEnvelope
                {
                    MapId = mapId,
                    Uid = uid,
                    SoundHash = soundHash,
                    Sequence = ++_nextImpactSequence,
                    Point = VecUtil.ToArray(point),
                };
                var payload = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(envelope));
                foreach (var peer in peers) SendTo(peer.Id, MSG_IMPACT, payload);
            }
            catch (Exception ex)
            {
                MapEditorPlugin.Logger.LogWarning($"[COOP] Impact send error: {ex.Message}");
            }
        }

        private void SendTo(ulong steamId, byte type, byte[] payload)
        {
            try
            {
                var data = new byte[MAGIC.Length + 1 + payload.Length];
                Array.Copy(MAGIC, data, MAGIC.Length);
                data[MAGIC.Length] = type;
                Array.Copy(payload, 0, data, MAGIC.Length + 1, payload.Length);

                SteamNetworking.SendP2PPacket(new CSteamID(steamId), data, (uint)data.Length,
                    EP2PSend.k_EP2PSendReliable, CHANNEL);
            }
            catch (Exception ex)
            {
                MapEditorPlugin.Logger.LogWarning($"[COOP] Send error: {ex.Message}");
            }
        }

        // ───────────────────────────────────────────────────────────── receiving ──

        private void DrainPackets()
        {
            int safety = 16;
            while (safety-- > 0 && SteamNetworking.IsP2PPacketAvailable(out uint size, CHANNEL))
            {
                // Must pass a real Il2Cpp array: the implicit byte[] conversion would
                // hand Steam a temporary copy and our managed buffer would stay empty.
                var buffer = new Il2CppStructArray<byte>(size);
                if (!SteamNetworking.ReadP2PPacket(buffer, size, out uint msgSize, out CSteamID sender, CHANNEL))
                    break;

                if (msgSize < MAGIC.Length + 1) continue;
                var data = new byte[msgSize];
                for (int i = 0; i < msgSize; i++) data[i] = buffer[i];

                bool magicOk = true;
                for (int i = 0; i < MAGIC.Length; i++)
                    if (data[i] != MAGIC[i]) { magicOk = false; break; }
                if (!magicOk) continue;

                byte type = data[MAGIC.Length];
                var payload = new byte[msgSize - MAGIC.Length - 1];
                Array.Copy(data, MAGIC.Length + 1, payload, 0, payload.Length);

                HandleMessage(sender.m_SteamID, type, payload);
            }
        }

        private void HandleMessage(ulong senderId, byte type, byte[] payload)
        {
            try
            {
                switch (type)
                {
                    case MSG_HELLO:
                    {
                        bool isNew = !_peers.TryGetValue(senderId, out var peer);
                        if (isNew || Time.unscaledTime - peer.LastHello >= PEER_TIMEOUT)
                            _lastImpactSequence.Remove(senderId);
                        if (isNew)
                        {
                            peer = new Peer { Id = senderId };
                            _peers[senderId] = peer;
                        }
                        peer.LastHello = Time.unscaledTime;
                        try
                        {
                            string raw = Encoding.UTF8.GetString(payload);
                            try
                            {
                                var env = JsonSerializer.Deserialize<HelloEnvelope>(raw, JsonOpts);
                                peer.Name = string.IsNullOrEmpty(env?.N) ? raw : env.N;
                                peer.InPlay = env?.P ?? false;
                                peer.MapId = env?.M ?? "";
                            }
                            catch
                            {
                                // Legacy bare-name HELLO from an old client.
                                peer.Name = raw;
                                peer.InPlay = false;
                                peer.MapId = "";
                            }
                        }
                        catch { }
                        if (isNew)
                        {
                            MapEditorPlugin.Logger.LogInfo($"[COOP] Modded peer joined: {peer.Name} ({senderId})");
                            _c.ShowToast($"Co-edit: {peer.Name} is here with the mod");
                            // Late joiner: ask them for their current state too — whoever
                            // has content answers (possibly both, harmlessly).
                            SendTo(senderId, MSG_REQUEST, Array.Empty<byte>());
                        }
                        break;
                    }

                    case MSG_OPS:
                    {
                        var json = Encoding.UTF8.GetString(Gunzip(payload));
                        var ops = JsonSerializer.Deserialize<List<SyncOp>>(json, JsonOpts);
                        if (ops == null) break;

                        bool deferVisuals = _c.Mode == EditorMode.Play;
                        _applyingRemote = true;
                        int accepted = 0;
                        // Owner-only voice lines: an editor may only claim ownership for
                        // itself (seeds keep the original editor, so relays still pass), and
                        // "owner" is settled before this batch's vt: ops are judged by it.
                        long owner = _c.OwnerSteamId;
                        try
                        {
                            foreach (var op in ops.OrderBy(o => o.Key == "owner" ? 0 : 1))
                            {
                                if (op.Key == "owner")
                                {
                                    long claimed = Deserialize<long>(op.Payload);
                                    if (claimed != 0 && (ulong)claimed != op.Editor) continue;
                                    if (!TryAcceptOp(op)) continue;
                                    owner = claimed;
                                }
                                else if (op.Key.StartsWith("vt:") && !MapOwnership.AcceptsPeerChange(owner, op.Editor))
                                {
                                    continue;
                                }
                                else if (!TryAcceptOp(op)) continue;
                                accepted++;
                                // Network ids are bookkeeping, not visuals: the replica
                                // exists in Play too and must be adoptable right away.
                                if (deferVisuals && !op.Key.StartsWith("net:")) _queuedOps.Add(op);
                                else ApplyVisual(op);
                            }
                        }
                        finally { _applyingRemote = false; }

                        if (accepted > 0)
                            LastSyncInfo = $"received {accepted} change(s)"
                                + (deferVisuals ? " (applying after Play)" : "");
                        break;
                    }

                    case MSG_REQUEST:
                    {
                        if (_c.HasMapContent())
                        {
                            var seed = ComputeFullSeed();
                            if (seed.Count > 0) SendOps(new[] { senderId }, seed);
                        }
                        break;
                    }

                    case MSG_BALL:
                    {
                        var json = Encoding.UTF8.GetString(Gunzip(payload));
                        var env = JsonSerializer.Deserialize<BallEnvelope>(json, JsonOpts);
                        if (env?.P == null) break;
                        // Only the same map's match matters.
                        if (!string.IsNullOrEmpty(env.MapId) && env.MapId != _c.MapId) break;

                        Vector3 pos = VecUtil.ToVector3(env.P);
                        Vector3 vel = VecUtil.ToVector3(env.V);
                        int a = env.A, b = env.B;
                        bool kick = env.K;
                        _c.RunOnMainThread(() => _c.PlayMode.ApplyRemoteBall(senderId, pos, vel, a, b, kick));
                        break;
                    }

                    case MSG_IMPACT:
                    {
                        // Only accept events from a live peer on the same map. The
                        // receiver also verifies the clip hash before playback.
                        if (payload.Length > 1024
                            || !_peers.TryGetValue(senderId, out var peer)
                            || Time.unscaledTime - peer.LastHello >= PEER_TIMEOUT) break;
                        var env = JsonSerializer.Deserialize<ImpactEnvelope>(payload, JsonOpts);
                        if (env == null || string.IsNullOrEmpty(env.MapId)
                            || env.MapId != _c.MapId || peer.MapId != env.MapId
                            || string.IsNullOrEmpty(env.Uid) || env.Uid.Length > 128
                            || env.SoundHash?.Length != 64 || env.Sequence <= 0
                            || env.Point?.Length != 3
                            || !float.IsFinite(env.Point[0]) || !float.IsFinite(env.Point[1])
                            || !float.IsFinite(env.Point[2])) break;
                        // A reconnect can restart sequence numbers; the HELLO path
                        // drops that sender's prior high-water mark on timeout.
                        if (_lastImpactSequence.TryGetValue(senderId, out long last)
                            && env.Sequence <= last) break;
                        _lastImpactSequence[senderId] = env.Sequence;
                        string mapId = env.MapId;
                        string uid = env.Uid;
                        string soundHash = env.SoundHash;
                        Vector3 point = VecUtil.ToVector3(env.Point);
                        _c.RunOnMainThread(() =>
                        {
                            if (_c.MapId == mapId)
                                _c.PlayRemotePackagedImpact(uid, soundHash, point);
                        });
                        break;
                    }
                }
            }
            catch (Exception ex)
            {
                MapEditorPlugin.Logger.LogWarning($"[COOP] Message error (type {type}): {ex.Message}");
            }
        }

        // Per-key LWW check: does this op beat what we currently have for its key? If so,
        // records the new state immediately (so a re-check — e.g. a duplicate resend —
        // never double-applies) and returns true. Purely bookkeeping; ApplyVisual does
        // the actual game-state mutation, separately, so a deferred-to-Play-end op can
        // be visually applied later without re-running (and failing) this check.
        private bool TryAcceptOp(SyncOp op)
        {
            var local = _appliedRevs.TryGetValue(op.Key, out var cur) ? cur : (rev: 0, editor: 0UL);
            bool wins = op.Rev > local.rev || (op.Rev == local.rev && op.Editor > local.editor);
            if (!wins) return false;

            _appliedRevs[op.Key] = (op.Rev, op.Editor);
            if (op.Payload != null) _lastSentJson[op.Key] = op.Payload;
            else _lastSentJson.Remove(op.Key);
            return true;
        }

        private void ApplyVisual(SyncOp op)
        {
            try
            {
                switch (op.Kind)
                {
                    case K_OBJ_UPSERT: _c.ApplyRemoteObjectUpsert(Deserialize<MapObjectData>(op.Payload)); break;
                    case K_OBJ_DELETE: _c.ApplyRemoteObjectDelete(op.Key.Substring(4)); break;
                    case K_CP_UPSERT: _c.ApplyRemoteCheckpointUpsert(Deserialize<CheckpointData>(op.Payload)); break;
                    case K_CP_DELETE: _c.ApplyRemoteCheckpointDelete(op.Key.Substring(3)); break;
                    case K_RZ_UPSERT: _c.ApplyRemoteResetZoneUpsert(Deserialize<ResetZoneData>(op.Payload)); break;
                    case K_RZ_DELETE: _c.ApplyRemoteResetZoneDelete(op.Key.Substring(3)); break;
                    case K_LVL_UPSERT: _c.ApplyRemoteLevelEditUpsert(Deserialize<LevelEditData>(op.Payload)); break;
                    case K_LVL_REVERT: _c.ApplyRemoteLevelEditRevert(op.Key.Substring(4)); break;
                    case K_SPAWN: _c.ApplyRemoteSpawn(Deserialize<SpawnPointData>(op.Payload)); break;
                    case K_SPAWN_CLEAR: _c.ApplyRemoteSpawn(null); break;
                    case K_GOAL: _c.ApplyRemoteGoal(Deserialize<GoalZoneData>(op.Payload)); break;
                    case K_GOAL_CLEAR: _c.ApplyRemoteGoal(null); break;
                    case K_BASEMODE:
                        _c.ApplyRemoteBaseMode(Enum.Parse<MapBaseMode>(Deserialize<string>(op.Payload)));
                        break;
                    case K_MAPNAME: _c.ApplyRemoteMapName(Deserialize<string>(op.Payload)); break;
                    case K_MAPID: _c.ApplyRemoteMapId(Deserialize<string>(op.Payload)); break;
                    case K_EDITABLE: _c.ApplyRemoteEditable(Deserialize<bool>(op.Payload)); break;
                    case K_BALL: _c.ApplyRemoteBallMarker(Deserialize<BallData>(op.Payload)); break;
                    case K_BALL_CLEAR: _c.ApplyRemoteBallMarker(null); break;
                    case K_SOCCERGOAL_UPSERT: _c.ApplyRemoteSoccerGoalUpsert(Deserialize<SoccerGoalData>(op.Payload)); break;
                    case K_SOCCERGOAL_DELETE: _c.ApplyRemoteSoccerGoalDelete(op.Key.Substring("soccergoal:".Length)); break;
                    case K_SCOREBOARD: _c.ApplyRemoteScoreboard(Deserialize<ScoreboardData>(op.Payload)); break;
                    case K_SCOREBOARD_CLEAR: _c.ApplyRemoteScoreboard(null); break;
                    case K_OWNER: _c.ApplyRemoteOwner(Deserialize<long>(op.Payload)); break;
                    case K_VT_UPSERT: _c.ApplyRemoteVoiceTriggerUpsert(Deserialize<VoiceTriggerData>(op.Payload)); break;
                    case K_VT_DELETE: _c.ApplyRemoteVoiceTriggerDelete(op.Key.Substring(3)); break;
                    case K_NETID: _c.ApplyRemoteNetworkObjectId(op.Key.Substring(4), Deserialize<int>(op.Payload)); break;
                    case K_NETID_CLEAR: _c.ApplyRemoteNetworkObjectId(op.Key.Substring(4), null); break;
                }
            }
            catch (Exception ex)
            {
                MapEditorPlugin.Logger.LogWarning($"[COOP] Apply op error (kind {op.Kind}, key {op.Key}): {ex.Message}");
            }
        }

        private static T Deserialize<T>(string json)
            => json == null ? default : JsonSerializer.Deserialize<T>(json, JsonOpts);

        // ──────────────────────────────────────────────────────────────── gzip ──

        private static byte[] Gzip(byte[] data)
        {
            using var output = new MemoryStream();
            using (var gz = new GZipStream(output, System.IO.Compression.CompressionLevel.Fastest))
                gz.Write(data, 0, data.Length);
            return output.ToArray();
        }

        private static byte[] Gunzip(byte[] data)
        {
            using var input = new MemoryStream(data);
            using var gz = new GZipStream(input, CompressionMode.Decompress);
            using var output = new MemoryStream();
            gz.CopyTo(output);
            return output.ToArray();
        }
    }
}
