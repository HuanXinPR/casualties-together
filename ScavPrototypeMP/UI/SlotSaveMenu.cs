using CasualtiesTogetherUtils;
using Newtonsoft.Json.Linq;
using System;
using System.IO;
using System.Reflection;
using UnityEngine;

namespace Together;

// 层末保存退出时打开槽位选择界面；点击任一槽位即选定该槽位并执行原版 SaveAndExit 写盘返回主菜单。
// 双模降级：存在 CUCoreLib 1.2.0+ 且布局打开成功时使用 SlotSave.cclui.json；否则无损降级为居中 IMGUI 选槽位窗口，零 LogError。
public static class SlotSaveMenu {
    const string Layout = "SlotSave.cclui.json";

    static object _screen;
    static WorldGeneration _world;
    static bool _saving;
    static bool _fallbackOpen;
    static string[] _fallbackRows;
    static Vector2 _fallbackScroll;
    static readonly Host _host = new Host();

    internal static bool IsFallbackOpen => _fallbackOpen;
    internal static bool IsOpenOrSaving => _saving || _fallbackOpen || ScreenIsOpen();

    public static bool Open(WorldGeneration world) {
        if (world == null || _saving || _fallbackOpen || ScreenIsOpen())
            return false;

        Type ui = CoreUiBridge.Ui;
        string json = ui != null ? LoadLayout() : null;
        if (ui != null && json != null) {
            _world = world;
            _screen = CoreUiBridge.OpenScreen(json, _host);
            if (_screen != null) {
                _screen.GetType().GetEvent("Closed")?.AddEventHandler(_screen, (Action)OnClosed);
                if (Fill())
                    return true;
                // 布局缺少 Spawn/slotRow 绑定时立即关闭残缺 uGUI 并转入 IMGUI，避免卡在空窗无法存盘
                Close();
            }
            _world = null;
        }

        // 未安装/旧版 CUCoreLib、布局缺失或打开失败时一次性缓存槽位摘要并打开内置 IMGUI 降级窗口
        _world = world;
        _fallbackOpen = true;
        _fallbackScroll = Vector2.zero;
        _fallbackRows = BuildFallbackRows();
        return true;
    }

    internal static void DrawFallbackWindow() {
        if (!_fallbackOpen)
            return;
        // 断线或世界对象已销毁时自动关闭，避免主菜单残留无效存盘弹窗
        if (!Net.IsRunning || _world == null) {
            Close();
            return;
        }

        Event ev = Event.current;
        if (ev != null && ev.type == EventType.KeyDown && ev.keyCode == KeyCode.Escape) {
            ev.Use();
            Util.PlayUISound(PlayerCamera.UISoundType.Close);
            Close();
            return;
        }

        if (_fallbackRows == null)
            _fallbackRows = BuildFallbackRows();

        float scale = Mathf.Max(0.75f, UIMainMenu.GetMenuUIScale());
        float w = Mathf.Min(Screen.width - 40f, 540f * scale);
        float h = Mathf.Min(Screen.height - 40f, 560f * scale);
        Rect box = new Rect((Screen.width - w) * 0.5f, (Screen.height - h) * 0.5f, w, h);

        UIBullshit._GUI_9SlicePanel(box, 1f, 0.96f, true);
        UIBullshit.IS_CURSOR_OVERLAPPING = true;

        float pad = 16f * scale;
        Rect inner = new Rect(box.x + pad, box.y + pad, box.width - pad * 2f, box.height - pad * 2f);

        int pickedSlot = -1;
        bool closeRequested = false;

        GUILayout.BeginArea(inner);
        GUILayout.BeginHorizontal();
        var titleStyle = new GUIStyle(GUI.skin.label) {
            alignment = TextAnchor.MiddleLeft,
            wordWrap = false,
            fontSize = Mathf.Max(14, GUI.skin.label.fontSize + 4)
        };
        GUILayout.Label("Save slot", titleStyle);
        GUILayout.FlexibleSpace();
        if (GUILayout.Button("X", GUILayout.Width(32f * scale), GUILayout.Height(30f * scale))) {
            Util.PlayUISound(PlayerCamera.UISoundType.Close);
            closeRequested = true;
        }
        GUILayout.EndHorizontal();

        GUILayout.Space(8f * scale);
        _fallbackScroll = GUILayout.BeginScrollView(_fallbackScroll);
        var rowStyle = new GUIStyle(GUI.skin.button) {
            alignment = TextAnchor.MiddleLeft,
            wordWrap = false
        };
        rowStyle.padding = new RectOffset(Mathf.RoundToInt(12f * scale), Mathf.RoundToInt(12f * scale), rowStyle.padding.top, rowStyle.padding.bottom);

        for (int i = 0; i < _fallbackRows.Length; i++) {
            int slot = SavesystemPatch.MinSlot + i;
            if (GUILayout.Button(_fallbackRows[i] ?? ("Slot " + slot), rowStyle, GUILayout.Height(36f * scale))) {
                Util.PlayUISound(PlayerCamera.UISoundType.MiniClick);
                pickedSlot = slot;
            }
            GUILayout.Space(4f * scale);
        }
        GUILayout.EndScrollView();

        GUILayout.Space(8f * scale);
        if (GUILayout.Button(Lang.Get("mmct_profile_bancancel"), GUILayout.Height(34f * scale))) {
            Util.PlayUISound(PlayerCamera.UISoundType.Close);
            closeRequested = true;
        }
        GUILayout.EndArea();

        if (pickedSlot >= SavesystemPatch.MinSlot)
            Commit(pickedSlot);
        else if (closeRequested)
            Close();
    }

    static string[] BuildFallbackRows() {
        int count = Mathf.Max(0, SavesystemPatch.MaxSlot - SavesystemPatch.MinSlot + 1);
        string[] rows = new string[count];
        for (int i = 0; i < count; i++)
            rows[i] = RowLabel(SavesystemPatch.MinSlot + i);
        return rows;
    }

    static bool Fill() {
        MethodInfo spawn = _screen?.GetType().GetMethod("Spawn");
        if (spawn == null)
            return false;
        int spawned = 0;
        for (int slot = SavesystemPatch.MinSlot; slot <= SavesystemPatch.MaxSlot; slot++) {
            object item = spawn.Invoke(_screen, new object[] { "slotRow" });
            if (item == null)
                continue;
            item.GetType().GetMethod("SetText")?.Invoke(item, new object[] { "slotRow", RowLabel(slot) });
            int picked = slot;
            Action click = () => Commit(picked);
            item.GetType().GetMethod("OnClick")?.Invoke(item, new object[] { "slotRow", click });
            spawned++;
        }
        return spawned > 0;
    }

    static void Commit(int slot) {
        if (!Net.IsRunning || _world == null) {
            Close();
            return;
        }
        if (_saving || !SavesystemPatch.TrySelectSlot(slot))
            return;
        _saving = true;
        WorldGeneration world = _world;
        try {
            Close();
            if (world != null)
                WorldGenerationSaveAndExitPatch.RunOriginal(world);
            else
                LayerExitWhenHostDead.ClearSaveBusy();
        } finally {
            _saving = false;
            _world = null;
        }
    }

    static void OnClosed() {
        _screen = null;
        if (!_saving) {
            _world = null;
            LayerExitWhenHostDead.ClearSaveBusy();
        }
    }

    public static void Close() {
        _fallbackOpen = false;
        _fallbackRows = null;
        if (!_saving) {
            _world = null;
            LayerExitWhenHostDead.ClearSaveBusy();
        }
        if (_screen == null)
            return;
        object screen = _screen;
        _screen = null;
        screen.GetType().GetMethod("Close")?.Invoke(screen, null);
    }

    static bool ScreenIsOpen() {
        if (_screen == null)
            return false;
        PropertyInfo open = _screen.GetType().GetProperty("IsOpen");
        if (open != null && open.GetValue(_screen) is bool value && value)
            return true;
        _screen = null;
        return false;
    }

    static string RowLabel(int slot) {
        if (!TryFaceFile(slot, out string path))
            return "Slot " + slot + "    Empty";
        if (path == null)
            return "Slot " + slot + "    Save";
        try {
            JObject obj = JObject.Parse(SaveSystem.Unzip(File.ReadAllBytes(path)));
            if (obj == null)
                return "Slot " + slot + "    Save";
            string name = CharacterName(SavesystemPatch.SaveInt(obj["character"]));
            int id = SavesystemPatch.SaveInt(obj["cId"]);
            int layer = SavesystemPatch.SaveInt(obj["biome"]);
            string idBit = id > 0 ? "  #" + id : "";
            string layerBit = layer > 0 ? "  Layer " + layer : "";
            return "Slot " + slot + "    " + name + idBit + layerBit + "  " + Clock(SavesystemPatch.SaveFloat(obj["runTime"]));
        } catch (Exception e) {
            Plugin.log.LogWarning("Slot " + slot + " could not be read: " + e.Message);
            return "Slot " + slot + "    Save";
        }
    }

    static bool TryFaceFile(int slot, out string path) {
        path = null;
        string root = SavesystemPatch.mpsavefolder;
        if (string.IsNullOrEmpty(root))
            return false;
        string face = Path.Combine(root, "slot" + slot + ".sv");
        if (File.Exists(face)) {
            path = face;
            return true;
        }
        string folder = Path.Combine(root, "slot" + slot);
        if (!Directory.Exists(folder))
            return false;
        string[] bodies = Directory.GetFiles(folder, "*.sv");
        if (bodies.Length > 0) {
            path = bodies[0];
            return true;
        }
        return File.Exists(Path.Combine(folder, "mp.json"));
    }

    static string CharacterName(int character) {
        string key = character == 1 ? "milky" : character == 2 ? "dune" : "experiment";
        try {
            string name = Locale.GetOther(key);
            return string.IsNullOrEmpty(name) ? key : name;
        } catch (Exception) {
            return key;
        }
    }

    static string Clock(float seconds) {
        int s = Mathf.Max(0, (int)seconds);
        if (s < 60)
            return s + "s";
        int m = s / 60;
        if (m < 60)
            return m + "m";
        return (m / 60) + "h " + (m % 60) + "m";
    }

    static string LoadLayout() {
        return CoopModAssets.ReadResourceString($"ui.{Layout}");
    }

    sealed class Host {
    }
}
