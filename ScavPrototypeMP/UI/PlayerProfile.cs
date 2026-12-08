using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using CasualtiesTogetherUtils;
using LiteNetLib;
using LiteNetLib.Utils;
using UnityEngine;

namespace Together;

// Read-only view of a player's consent settings. Remote settings are asked for when the window opens.
// 双模视图：安装 CUCoreLib 时打开 PlayerProfile.cclui.json；未安装时使用内置 IMGUI 窗口展示同一份档案数据。
public static class PlayerProfile {
    const string Msg = "together.profile";
    const string Layout = "PlayerProfile.cclui.json";

    static bool _registered;
    static object _screen;

    static bool _fallbackOpen;
    static ScavPlayer _fallbackPlayer;
    static string _fallbackTitle = "";
    static string _fallbackWaiting = "";
    static readonly List<string> _fallbackLines = new List<string>(12);
    static Vector2 _fallbackScroll;

    internal static bool IsFallbackOpen => _fallbackOpen;

    internal static void Register() {
        if (_registered)
            return;
        _registered = true;
        Multiplayer.RegisterCustomClientReceiver(Msg, OnClient);
        Multiplayer.RegisterCustomServerReceiver(Msg, OnServer);
    }

    public static void Open(ScavPlayer player) {
        if (player == null)
            return;
        Register();
        Close();
        Type ui = PlayerRadial.CoreUi();
        string json = ui != null ? LoadLayout(Layout) : null;
        if (ui != null && json != null) {
            MethodInfo open = ui.GetMethod("Open", new[] { typeof(string), typeof(object) });
            if (open != null) {
                _screen = open.Invoke(null, new object[] { json, null });
                if (_screen != null) {
                    SetText("title", player.playerName ?? "");
                    if (player.IsLocal || !Net.IsRunning) {
                        SetText("waiting", "");
                        ProfileConsent.FillView(ProfileConsent.SnapshotJson(), SetText);
                        return;
                    }
                    SetText("waiting", Lang.Get("plrint_profile_waiting"));
                    Ask(player);
                    return;
                }
            }
        }

        // 未安装 CUCoreLib 或布局打开失败时无损降级至轻量 IMGUI 档案窗口
        _fallbackOpen = true;
        _fallbackPlayer = player;
        _fallbackTitle = player.playerName ?? "";
        _fallbackLines.Clear();
        _fallbackScroll = Vector2.zero;
        if (player.IsLocal || !Net.IsRunning) {
            _fallbackWaiting = "";
            FillFallback(ProfileConsent.SnapshotJson());
            return;
        }
        _fallbackWaiting = Lang.Get("plrint_profile_waiting");
        Ask(player);
    }

    internal static void DrawFallbackWindow() {
        if (!_fallbackOpen)
            return;
        if (!Net.IsRunning && _fallbackPlayer != null && !_fallbackPlayer.IsLocal) {
            Close();
            return;
        }
        Event ev = Event.current;
        if (ev != null && ev.type == EventType.KeyDown && ev.keyCode == KeyCode.Escape) {
            ev.Use();
            Close();
            return;
        }

        float scale = Mathf.Max(0.75f, UIMainMenu.GetMenuUIScale());
        float w = Mathf.Min(Screen.width - 40f, 540f * scale);
        float h = Mathf.Min(Screen.height - 40f, 560f * scale);
        Rect box = new Rect((Screen.width - w) * 0.5f, (Screen.height - h) * 0.5f, w, h);

        UIBullshit._GUI_9SlicePanel(box, 1f, 0.96f, true);
        UIBullshit.IS_CURSOR_OVERLAPPING = true;

        float pad = 16f * scale;
        Rect inner = new Rect(box.x + pad, box.y + pad, box.width - pad * 2f, box.height - pad * 2f);

        bool closeRequested = false;
        GUILayout.BeginArea(inner);
        GUILayout.BeginHorizontal();
        var titleStyle = new GUIStyle(GUI.skin.label) {
            alignment = TextAnchor.MiddleLeft,
            wordWrap = false,
            fontSize = Mathf.Max(14, GUI.skin.label.fontSize + 4)
        };
        if (_fallbackPlayer != null)
            titleStyle.normal.textColor = _fallbackPlayer.playerColor;
        GUILayout.Label(_fallbackTitle, titleStyle);
        GUILayout.FlexibleSpace();
        if (_fallbackPlayer != null && !_fallbackPlayer.IsLocal) {
            bool trusted = TrustList.IsTrusted(_fallbackPlayer.SteamId, _fallbackPlayer.playerName);
            string trustLabel = Lang.Get(trusted ? "plrint_untrust" : "plrint_trust");
            if (GUILayout.Button(trustLabel, GUILayout.Height(30f * scale))) {
                Util.PlayUISound(PlayerCamera.UISoundType.MiniClick);
                if (trusted)
                    TrustList.Remove(TrustList.Get(_fallbackPlayer.SteamId, _fallbackPlayer.playerName));
                else
                    TrustList.AddOrUpdate(_fallbackPlayer.playerName, _fallbackPlayer.SteamId, null);
            }
            GUILayout.Space(8f * scale);
        }
        if (GUILayout.Button("X", GUILayout.Width(32f * scale), GUILayout.Height(30f * scale))) {
            Util.PlayUISound(PlayerCamera.UISoundType.Close);
            closeRequested = true;
        }
        GUILayout.EndHorizontal();

        GUILayout.Space(8f * scale);
        _fallbackScroll = GUILayout.BeginScrollView(_fallbackScroll);
        if (!string.IsNullOrEmpty(_fallbackWaiting)) {
            GUILayout.Label(_fallbackWaiting);
        } else {
            var lineStyle = new GUIStyle(GUI.skin.label) {
                wordWrap = true,
                alignment = TextAnchor.UpperLeft
            };
            for (int i = 0; i < _fallbackLines.Count; i++) {
                GUILayout.BeginVertical(GUI.skin.box);
                GUILayout.Label(_fallbackLines[i], lineStyle);
                GUILayout.EndVertical();
            }
        }
        GUILayout.EndScrollView();

        GUILayout.Space(8f * scale);
        if (GUILayout.Button(Lang.Get("mmct_profile_bancancel"), GUILayout.Height(34f * scale))) {
            Util.PlayUISound(PlayerCamera.UISoundType.Close);
            closeRequested = true;
        }
        GUILayout.EndArea();
        if (closeRequested)
            Close();
    }

    static void FillFallback(string json) {
        _fallbackLines.Clear();
        ProfileConsent.FillView(json, (_, text) => {
            if (!string.IsNullOrEmpty(text))
                _fallbackLines.Add(text);
        });
    }

    static void Ask(ScavPlayer target) {
        if (Net.IsServer) {
            Request(ScavPlayer.LocalPlayer, target.playerId);
            return;
        }
        NetDataWriter writer = Multiplayer.CreateNamedWriter(Msg);
        writer.Put("ask");
        writer.Put(target.playerId.id);
        Net.Client_Send(DeliveryMethod.ReliableOrdered, writer);
    }

    static void Request(ScavPlayer asker, ushort targetId) {
        ScavPlayer target = ById(targetId);
        if (target == null)
            return;
        if (target.IsLocal) {
            Deliver(asker, ProfileConsent.SnapshotJson());
            return;
        }
        NetDataWriter writer = Multiplayer.CreateNamedWriter(Msg);
        writer.Put("ask");
        writer.Put(asker != null ? asker.playerId.id : (ushort)0);
        Net.Server_SendTo(DeliveryMethod.ReliableOrdered, writer, target);
    }

    static void Deliver(ScavPlayer asker, string json) {
        if (asker == null || asker.IsLocal) {
            Show(json);
            return;
        }
        NetDataWriter writer = Multiplayer.CreateNamedWriter(Msg);
        writer.Put("show");
        writer.Put(json ?? "");
        Net.Server_SendTo(DeliveryMethod.ReliableOrdered, writer, asker);
    }

    static void Show(string json) {
        if (_screen != null) {
            SetText("waiting", "");
            ProfileConsent.FillView(json, SetText);
            return;
        }
        if (_fallbackOpen) {
            _fallbackWaiting = "";
            FillFallback(json);
        }
    }

    static void OnServer(ScavPlayer sender, NetDataReader reader) {
        string kind = reader.GetString();
        if (kind == "ask") {
            Request(sender, reader.GetUShort());
            return;
        }
        if (kind != "share")
            return;
        ushort askerId = reader.GetUShort();
        string json = reader.GetString();
        Deliver(ById(askerId), json);
    }

    static void OnClient(NetDataReader reader) {
        string kind = reader.GetString();
        if (kind == "ask") {
            ushort askerId = reader.GetUShort();
            NetDataWriter writer = Multiplayer.CreateNamedWriter(Msg);
            writer.Put("share");
            writer.Put(askerId);
            writer.Put(ProfileConsent.SnapshotJson());
            Net.Client_Send(DeliveryMethod.ReliableOrdered, writer);
            return;
        }
        if (kind == "show")
            Show(reader.GetString());
    }

    static ScavPlayer ById(ushort id) {
        foreach (ScavPlayer player in ScavPlayer.AllPlayers) {
            if (player != null && player.playerId.id == id)
                return player;
        }
        return null;
    }

    public static void Close() {
        _fallbackOpen = false;
        _fallbackPlayer = null;
        _fallbackWaiting = "";
        _fallbackLines.Clear();
        if (_screen == null)
            return;
        object screen = _screen;
        _screen = null;
        screen.GetType().GetMethod("Close")?.Invoke(screen, null);
    }

    static void SetText(string id, string text) {
        if (_screen == null)
            return;
        _screen.GetType().GetMethod("SetText")?.Invoke(_screen, new object[] { id, text ?? "" });
    }

    static string LoadLayout(string name) {
        using (Stream stream = PlayerRadial.OpenEmbeddedUiResource(name)) {
            if (stream == null)
                return null;
            using (var reader = new StreamReader(stream))
                return reader.ReadToEnd();
        }
    }
}
