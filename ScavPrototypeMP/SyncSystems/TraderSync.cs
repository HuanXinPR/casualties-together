using CasualtiesTogetherUtils;
using HarmonyLib;
using LiteNetLib;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using Together;
using Unity.VisualScripting;
using UnityEngine;
using static Together.TrackerTrader;
using static TraderScript;

namespace Together;



public class TrackerTrader : BaseComponentTracker<TraderScript> {
    public static TraderScript currentTrader;

    public struct TraderStatePacket : INetSerializeByMemcpy {

        public float reputation;
        public float hostility;

        public bool freeDressing;
        public bool didHug;
        public byte freeAmount; // its guranteed to be between 0 and 4

        public float haggleAmount;

        public ushort valueGiven; // but honestly they both cant even reach 255
        public ushort totalValueGiven;

        public TraderStatePacket(TrackerTrader tracker) {
            var trader = tracker.og;
            reputation = trader.reputation;
            hostility = trader.hostility;
            freeDressing = trader.freeDressing;
            didHug = trader.didHug;
            freeAmount = (byte)trader.freeAmount;
            haggleAmount = trader.haggleAmount;
            valueGiven = (ushort)trader.valueGiven;
            totalValueGiven = (ushort)trader.totalValueGiven;
        }
        public void Apply(TrackerTrader tracker) {
            var trader = tracker.og;
            trader.reputation = reputation;
            TraderWindup.Note(trader, hostility);
            trader.freeDressing = freeDressing;
            trader.didHug = didHug;
            trader.freeAmount = freeAmount;
            trader.haggleAmount = haggleAmount;
            trader.valueGiven = valueGiven;
            trader.totalValueGiven = totalValueGiven;
        }

    }

    public BodyGetterOverrider bgo => this.GetOrAddComponent<BodyGetterOverrider>();

    // accessed by get_body in the override TraderScript
    public Body focused_body {
        get {
            return bgo.body;
        }
        set {
            bgo.body = value;
        }
    }


    public bool CanBeRecruited_ForRespawn() {
        return build.GetHealth() > 200 && og.reputation > og.minHugReputation;
    }

    public bool is_registered => (tracker != null);
    public SyncInfo si => tracker?.syncInfo;

    // 商人 12 格怒气递增判定需遍历全部存活玩家；旧版 GetNearestBody 会漏掉远处尚未绑定/激活 Tracker 的玩家实体
    internal static Body ClosestLiving(Vector2 pos) {
        Body best = null;
        float bestSqr = float.PositiveInfinity;
        foreach (ScavPlayer plr in ScavPlayer.AllLivingPlayers) {
            if (plr == null || plr.body == null || !plr.body.alive) {
                continue;
            }
            float d = ((Vector2)plr.body.transform.position - pos).sqrMagnitude;
            if (d < bestSqr) {
                bestSqr = d;
                best = plr.body;
            }
        }
        return best;
    }

    public bool asked_for_inv { get; private set; }
    public bool received_their_inv;// { get; private set; }

    public BuildingEntity build => GetComponent<BuildingEntity>();

    readonly HashSet<Body> griefNear = new HashSet<Body>();





    float doublesendRepState = 0;
    public void Server_AnnounceTraderReputationState(in IReadOnlyList<knetid> to_who = null) {
        if (Net.IsClient || (og == null)) {
            return;
        }
        if (!is_registered) {
            NetObjectRegistry.NewGO(gameObject);
            if (!is_registered) {
                log.error($"SERVER: trader snapshot skipped, {build?.id} is not registered");
                return;
            }
        }
        if ((to_who != null) && (to_who.Count == 1)) {
            TraderCommit.PublishTo(og, to_who[0]);
            return;
        }
        TraderCommit.Publish(og);
    }

    public void Server_SendTraderInventory(knetid clientId) {
        if (og == null) {
            return;
        }
        TraderCommit.PublishTo(og, clientId);
    }

    public void Server_SendTraderInventory(List<knetid> clients_to_enlighten) {
        if ((og == null) || (clients_to_enlighten == null) || (clients_to_enlighten.Count == 0)) {
            return;
        }
        if (clients_to_enlighten.Count == 1) {
            TraderCommit.PublishTo(og, clients_to_enlighten[0]);
            return;
        }
        TraderCommit.Publish(og);
    }


    protected override void TrackerAwake() { // called in Awake()

        var owro = this.GetOrAddComponent<OnWillRenderObject_ForceForMPComponent>();
        owro.target = og;
        // 摊位数量极少，豁免 ChunkSleep 防止房主镜头离开后商人在客户端面前停止挥砍或敌意递增
        ChunkSleep.Ignore(gameObject);
        HookTraderPin();

    }

    void OnEnable() {
        if (Net.IsClient) {
            TraderCommit.Ask(this);
        }
    }

    private static bool pinHooked;

    private static void HookTraderPin() {
        if (pinHooked) {
            return;
        }
        pinHooked = true;
        Camera.onPostRender += PinOpenTrader;
    }

    // 校验当前钉住的商人仍处于合法可交易状态（存活、非敌对、血量 > 200f，且本地角色存活清醒并在 8 格内）
    internal static bool CanKeepTradeMenuOpen(TraderScript trader) {
        if (trader == null || trader.hostile)
            return false;
        if (!trader.TryGetComponent(out BuildingEntity b) || b == null || b.GetHealth() <= 200f)
            return false;
        if (!Util.TryGetLocalBody(out Body local) || local == null || !local.alive || !local.conscious)
            return false;
        return Vector2.Distance(trader.transform.position, local.transform.position) <= 8f;
    }

    internal static void ReleasePinnedTradeMenu(PlayerCamera cam) {
        currentTrader = null;
        if (cam == null)
            return;
        cam.currentTrader = null;
        if (cam.tradeMenu != null && cam.tradeMenu.activeSelf)
            cam.ToggleTradeMenu();
    }

    // stock LateUpdate clears currentTrader, and the next Update closes the menu while it is empty.
    // onPreRender never ran on the trader. this camera callback is after OnWillRenderObject,
    // so the trader the menu was opened on wins over a neighbour.
    private static void PinOpenTrader(Camera _) {
        PlayerCamera cam = PlayerCamera.main;
        if (!Util.IsInTradingMenu() || (cam is null)) {
            return;
        }
        if (!CanKeepTradeMenuOpen(currentTrader)) {
            ReleasePinnedTradeMenu(cam);
            return;
        }
        cam.currentTrader = currentTrader;
        TraderPinLog.Sample("pin");
        TrackerTrader tt = currentTrader.GetOrAddComponent<TrackerTrader>();
        tt.focused_body = Util.GetLocalBody();
    }


    void Start() {

        if (Net.IsRunning && Net.IsClient) {
            StartCoroutine(AskWhenReady());
        }
        if (Net.IsRunning && Net.IsServer) {
            StartCoroutine(HostRefresh());
        }


        // fix the bug that makes traders teleport to world center (only if the traders is spawned through non-worldgen means aka command)
        if (og.MoveRange.min == 0 && og.MoveRange.max == 0) {
            og.MoveRange = new RangeF(og.transform.position.x - 5, og.transform.position.x + 5);
        }

        StartCoroutine(ScanForNearestBody());
    }




    // https://docs.unity3d.com/6000.0/Documentation/Manual/execution-order.html
    // i need this execute before OnWillRenderObject, cuz i need to force call it when its outside of hosts view
    void LateUpdate() {
        if (!Net.IsRunning) return;

        if (og.hostile) {
            build.cantHit = false;
            if (!gameObject.activeSelf) {
                gameObject.SetActive(true);
            }
            ChunkSleep.Ignore(gameObject);
        }

        // 原版 OnWillRenderObject 无距离限制直接惩罚 PlayerCamera.main.body；联机提前在此接管并按摊位 16 格范围结算目击者与凶手罪责
        ClaimDeathGuilt();

        if (Net.IsServer && is_registered) {

            if (doublesendRepState > 0) {
                doublesendRepState -= Time.deltaTime;

                if (doublesendRepState < 0) {
                    Server_AnnounceTraderReputationState();
                    doublesendRepState = -900; // reset it again
                }
            }

        }

    }

    const float TraderDeathGuiltRange = 16f;

    // 替代旧版 DoMoodPenaltyInRadius(focused_body, ...)：既防止远程爆炸致死时 focused_body == null 抛 NRE，又确保真正在摊位行凶的玩家不漏扣创伤/心情
    internal void ClaimDeathGuilt() {
        if (!Net.IsRunning || og == null || build == null || build.GetHealth() >= 200f) {
            return;
        }
        Traverse flag = Traverse.Create(og).Field("didDeathMoodDebuff");
        if ((bool)flag.GetValue()) {
            return;
        }
        flag.SetValue(true);
        build.description = Locale.GetBuilding("traderdscdead");
        build.fullName = Locale.GetBuilding("corpseseen");
        UsableObject use = GetComponent<UsableObject>();
        if (use != null) {
            Destroy(use);
        }
        if (!Net.IsServer) {
            return;
        }

        og.DropInventory();
        StampGrief();
        Vector2 pos = transform.position;
        NetBody nearest = null;
        float nearestSqr = float.PositiveInfinity;
        foreach (Body b in griefNear) {
            if (b == null || !b.alive || !b.TryGetNetBody(out NetBody witness) || !witness.IsPlayer) {
                continue;
            }
            float sqr = ((Vector2)b.transform.position - pos).sqrMagnitude;
            if (sqr < nearestSqr) {
                nearestSqr = sqr;
                nearest = witness;
            }
            if (b.charType == 2) {
                continue;
            }
            b.happiness -= 10f;
            b.traumaAmount += 30f;
            float sick = 30f;
            if (b.mindWipe != null) {
                sick *= 0.5f;
            }
            b.sicknessAmount += sick;
            witness.last_mood = b.happiness;
            b.StartCoroutine(b.Cry());
            if (b.talker != null) {
                b.talker.Talk(Locale.GetCharacter("murderregret"));
            }
            MedicalSync.Server_QueueSendCharacterHealth(witness);
        }
        if (nearest != null && nearest.body != null) {
            SkillSync.HostGrant(nearest.body, 1, 60f);
        }
        Body local = Util.GetLocalBody();
        if (local != null && griefNear.Contains(local)) {
            SteamManager.TryUnlockAchievement("MYSURVIVALOVERYOURS");
        }
    }

    void StampGrief() {
        griefNear.Clear();
        Collider2D[] hits = Physics2D.OverlapCircleAll(transform.position, TraderDeathGuiltRange, LayerMask.GetMask("Body", "Limb"));
        for (int i = 0; i < hits.Length; i++) {
            Collider2D hit = hits[i];
            if (hit == null) {
                continue;
            }
            Body body = hit.GetComponent<Body>();
            if (body == null) {
                Limb limb = hit.GetComponent<Limb>();
                if (limb != null) {
                    body = limb.body;
                }
            }
            if (body == null || !body.alive) {
                continue;
            }
            griefNear.Add(body);
        }
    }

    private IEnumerator ScanForNearestBody() {
        while (this.gameObject && this.og) {
            if (Net.IsRunning) {
                bgo.SetNearestBody();
                if (tracker && !tracker.isNearby) {
                    yield return new WaitForSecondsRealtime(2.1021504f);
                }
            }
            yield return new WaitForSecondsRealtime(0.1021504f);
        }
    }

    private IEnumerator AskWhenReady() {
        while (Net.IsClient && Net.IsRunning && !received_their_inv) {
            SyncInfo si = this.si;
            if ((si != null) && (si.syncId != 0)) {
                TraderCommit.Ask(this);
            }
            yield return new WaitForSecondsRealtime(0.5f);
        }
    }

    // 服务端每秒向范围内客户端同步一次摊位状态，消除声望、库存与敌意进度长期漂移
    private IEnumerator HostRefresh() {
        yield return new WaitForSecondsRealtime(UnityEngine.Random.Range(0.05f, 1f));
        while (this && og) {
            if (Net.IsServer && Net.IsRunning && is_registered) {
                TraderCommit.Publish(og);
            }
            yield return new WaitForSecondsRealtime(1f);
        }
    }

}



[HarmonyPatch(typeof(TraderScript), nameof(TraderScript.Start))]
static class TraderScript_Start_MultiplayerPatch {
    // stock Start rolls a fresh list and sets reputation back to 100.
    // a reply that arrived first was wiped, and the host copy never came back until a sale.
    static bool Prefix(TraderScript __instance) {
        if (!Net.IsRunning || !Net.IsClient) {
            return true;
        }
        __instance.standAmount = 0f;
        if (__instance.items == null) {
            __instance.items = new List<TraderItem>();
        }
        return false;
    }

    static void Postfix(TraderScript __instance) {
        // only add the tracker 
        __instance.GetOrAddComponent<TrackerTrader>();
        if (Net.IsRunning) {
            __instance.farEnoughToMove = true;
            if (!Net.IsClient) {
                __instance.didMove = false;
                TraderCommit.Publish(__instance);
            }
        }
    }
}

[HarmonyPatch(typeof(TraderScript), nameof(TraderScript.DropInventory))]
static class TraderScript_DropInventory_MultiplayerPatch {
    static bool Prefix(TraderScript __instance) {
        // inventory drops only on the server,  if im client do nothing and wait for server to spawn it
        if (Net.IsRunning && Net.IsClient) {
            //  __instance.items.Clear(); // i think its better not to, i it will not cause less issues this way
            return false;
        }
        return true;
    }
}



[HarmonyPatch(typeof(TraderScript), nameof(TraderScript.OnUse))]
static class TraderScript_OnUse_MultiplayerPatch {
    static bool Prefix(TraderScript __instance) { // the trader script is so shit idk
        PlayerCamera.main.currentTrader = __instance;
        TrackerTrader.currentTrader = __instance;
        TraderPinLog.Sample("use");
        if (Net.IsRunning && Net.IsClient && !Util.IsInTradingMenu()) {
            TraderCommit.Ask(__instance.GetOrAddComponent<TrackerTrader>());
        }
        return true;
    }
}




[HarmonyPatch(typeof(TraderScript), "OnWillRenderObject")]
static class TraderScript_OnWillRender_PinLog {
    static readonly Dictionary<int, int> HostilityStage = new();
    static readonly Dictionary<int, int> RanFrame = new();
    static int _stagePruneAt = StaleIds.FirstThreshold;
    static int _framePruneAt = StaleIds.FirstThreshold;

    // 相机渲染阶段已执行过 OnWillRenderObject 时记录当前帧号，供屏幕外模拟 Tick 判重跳过
    internal static bool RanThisFrame(TraderScript trader) {
        if (trader == null) {
            return false;
        }
        return RanFrame.TryGetValue(trader.GetInstanceID(), out int frame) && (frame == Time.frameCount);
    }

    static int StageOf(float hostility, float reputation) {
        if (hostility >= 100f) {
            return 3;
        }
        if (hostility > 55f) {
            return 2;
        }
        if (hostility > 30f) {
            return 1;
        }
        if (reputation < 30f) {
            return 0;
        }
        return -1;
    }

    static readonly Dictionary<int, int> ClimbedFrame = new();
    static readonly Dictionary<int, float> ClimbedValue = new();

    // 声望低于 30 且 12 格内有存活玩家时每秒递增 5 点敌意；房主镜头不在现场时由此推进怒气与警告台词
    internal static void EnsureClimb(TraderScript trader) {
        if (!Net.IsRunning || !Net.IsServer || (trader == null)) {
            return;
        }
        BuildingEntity build = trader.GetComponent<BuildingEntity>();
        if ((build == null) || (build.GetHealth() <= 200f)) {
            return;
        }
        if (!trader.hostile && (trader.reputation >= 30f)) {
            return;
        }
        Body near = TrackerTrader.ClosestLiving(trader.transform.position);
        if ((near == null) || (Vector2.Distance(trader.transform.position, near.transform.position) >= 12f)) {
            return;
        }
        int id = trader.GetInstanceID();
        float stepped = Mathf.MoveTowards(trader.hostility, 100f, Time.deltaTime * 5f);
        trader.hostility = stepped;
        if ((stepped > 30f) && (trader.hostileLineTime < 1)) {
            trader.hostileLineTime = 1;
            trader.sitTime = Time.time;
            trader.standTarget = 1f;
            if (trader.talker != null) {
                trader.talker.Talk(Locale.GetCharacter("traderwarning", trader.character));
            }
        }
        if ((stepped > 55f) && (trader.hostileLineTime < 2)) {
            trader.hostileLineTime = 2;
            if (trader.talker != null) {
                trader.talker.Talk(Locale.GetCharacter("traderwarning", trader.character));
            }
        }
        if ((stepped >= 100f) && (trader.hostileLineTime < 3)) {
            trader.hostileLineTime = 3;
            if (trader.talker != null) {
                trader.talker.Talk(Locale.GetCharacter("tradercombat", trader.character));
            }
        }
        ClimbedFrame[id] = Time.frameCount;
        ClimbedValue[id] = trader.hostility;
        PublishStage(trader);
    }

    internal static void HoldClimb(TraderScript trader) {
        if ((trader == null) || !ClimbedFrame.TryGetValue(trader.GetInstanceID(), out int frame) || (frame != Time.frameCount)) {
            return;
        }
        if (ClimbedValue.TryGetValue(trader.GetInstanceID(), out float value)) {
            trader.hostility = value;
        }
    }

    internal static void PublishStage(TraderScript trader) {
        if (!Net.IsRunning || !Net.IsServer || (trader == null)) {
            return;
        }
        int key = trader.GetInstanceID();
        StaleIds.Prune<TraderScript, int>(HostilityStage, ref _stagePruneAt);
        int stage = StageOf(trader.hostility, trader.reputation);
        bool had = HostilityStage.TryGetValue(key, out int prev);
        if (!had || (prev != stage)) {
            HostilityStage[key] = stage;
            if ((stage >= 0) && (!had || (stage > prev))) {
                TraderCommit.Publish(trader);
            }
        }
    }

    private static void Prefix(TraderScript __instance, out (float rep, float host) __state) {
        if (!Net.IsRunning) {
            __state = default;
            return;
        }
        if (Net.IsClient) {
            TraderWindup.Before(__instance);
        }
        __state = (__instance == null) ? default : (__instance.reputation, __instance.hostility);
        if (__instance != null) {
            StaleIds.Prune<TraderScript, int>(RanFrame, ref _framePruneAt);
            RanFrame[__instance.GetInstanceID()] = Time.frameCount;
            TrackerTrader guilt = __instance.GetComponent<TrackerTrader>();
            if (guilt != null) {
                guilt.ClaimDeathGuilt();
            }
        }
        // 原版 body getter 固定返回相机角色；联机服务端改为定位摊位最近存活玩家，客户端绑定本地角色
        if ((__instance != null) && (TraderCommit.Actor == null)) {
            TrackerTrader tt = __instance.GetOrAddComponent<TrackerTrader>();
            if (Net.IsServer) {
                Body near = TrackerTrader.ClosestLiving(__instance.transform.position);
                if (near != null) {
                    tt.bgo.body = near;
                }
            } else {
                Body local = Util.GetLocalBody();
                if (local != null) {
                    tt.bgo.body = local;
                }
            }
        }
    }

    static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, ILGenerator generator, MethodBase __originalMethod) {
        return BodyGetterOverrider.TranspileAll(instructions, generator, __originalMethod.DeclaringType);
    }

    private static void Postfix(TraderScript __instance, (float rep, float host) __state) {
        if (!Net.IsRunning) {
            return;
        }
        // 客户端本地敌意涨势上限受控于服务端快照，声望完全以服务端为准
        if (Net.IsClient && (__instance != null)) {
            __instance.reputation = __state.rep;
            TraderWindup.After(__instance);
        }
        if (Net.IsServer && (__instance != null)) {
            // nearest-body retarget can point currentTrader at a remote. keep the host menu on the local body only.
            if ((PlayerCamera.main != null) && (PlayerCamera.main.currentTrader == __instance) && !Util.IsInTradingMenu()) {
                Body local = Util.GetLocalBody();
                if ((local == null) || (Vector2.Distance(__instance.transform.position, local.transform.position) >= 6f)) {
                    PlayerCamera.main.currentTrader = null;
                }
            }
            // 同帧已由 EnsureClimb 推进过敌意时保持该值，避免相机渲染二次累加
            HoldClimb(__instance);
            PublishStage(__instance);
        }
        TraderPinLog.AfterWillRender(__instance);
        TraderPinLog.Hold(PlayerCamera.main);
    }
}

// currentTrader is cleared every LateUpdate, then any nearby trader can write it.
// these lines are which sync id landed, and which null the menu rebuild is about to hit.
static class TraderPinLog {
    static string lastId = "";
    static bool lastMenu;
    static bool haveSample;
    static string lastPainted = "";
    static string lastOpened = "";
    static bool haveMismatch;
    static bool loggedMiss;

    static string SyncText(TraderScript trader) {
        if (trader == null) {
            return "0";
        }
        SyncInfo si;
        if (!NetObjectRegistry.TryGetSyncInfo(trader.gameObject, out si) || (si == null)) {
            TrackerTrader tt = trader.GetComponent<TrackerTrader>();
            if ((tt != null) && (tt.si != null)) {
                si = tt.si;
            }
        }
        if (si == null) {
            return "none";
        }
        return si.syncId.ToString();
    }

    internal static void Hold(PlayerCamera cam) {
        if (!Net.IsRunning || (cam == null) || (cam.tradeMenu == null) || !cam.tradeMenu.activeSelf) {
            return;
        }
        TraderScript opened = TrackerTrader.currentTrader;
        if (opened == null) {
            if (!loggedMiss) {
                loggedMiss = true;
                log.error("[traderpin] hold missed, opened trader is null");
            }
            TrackerTrader.ReleasePinnedTradeMenu(cam);
            return;
        }
        // 商人敌对/重伤或本地角色倒地/被击飞超过 8 格时立即解除钉住并关闭交易面板，防止锁死角色移动
        if (!TrackerTrader.CanKeepTradeMenuOpen(opened)) {
            TrackerTrader.ReleasePinnedTradeMenu(cam);
            return;
        }
        cam.currentTrader = opened;
    }

    internal static void Sample(string site) {
        if (!Net.IsRunning || (PlayerCamera.main == null)) {
            return;
        }
        string id = SyncText(PlayerCamera.main.currentTrader);
        bool menu = Util.IsInTradingMenu();
        if (haveSample && (id == lastId) && (menu == lastMenu)) {
            return;
        }
        haveSample = true;
        lastId = id;
        lastMenu = menu;
        if (log.verbose) log.l($"[traderpin] {site} sync={id} menu={(menu ? 1 : 0)}");
    }

    internal static void AfterWillRender(TraderScript writer) {
        if (!Net.IsRunning || (PlayerCamera.main == null) || (PlayerCamera.main.currentTrader != writer) || !Util.IsInTradingMenu()) {
            return;
        }
        string painted = SyncText(writer);
        string opened = SyncText(TrackerTrader.currentTrader);
        if (painted == opened) {
            haveMismatch = false;
            return;
        }
        if (haveMismatch && (painted == lastPainted) && (opened == lastOpened)) {
            return;
        }
        haveMismatch = true;
        lastPainted = painted;
        lastOpened = opened;
        if (log.verbose) log.l($"[traderpin] willrender painted={painted} opened={opened}");
    }

    internal static void LogRefreshFault(PlayerCamera cam) {
        if ((cam == null) || (cam.tradeMenu == null) || !cam.tradeMenu.activeSelf) {
            return;
        }
        TraderScript trader = cam.currentTrader;
        if (trader == null) {
            log.error("[traderui] refresh currentTrader=null menu=open");
            return;
        }
        string id = SyncText(trader);
        if (trader.items == null) {
            log.error($"[traderui] refresh sync={id} items=null");
            return;
        }
        if (trader.collapsedCategories == null) {
            log.error($"[traderui] refresh sync={id} collapsedCategories=null items={trader.items.Count}");
            return;
        }
        if (cam.traderInventory == null) {
            log.error($"[traderui] refresh sync={id} traderInventory=null items={trader.items.Count}");
            return;
        }
        for (int i = 0; i < trader.items.Count; i++) {
            object boxed = trader.items[i];
            if (boxed == null) {
                log.error($"[traderui] refresh sync={id} items[{i}]=null");
                return;
            }
            TraderItem item = trader.items[i];
            if (string.IsNullOrEmpty(item.id)) {
                log.error($"[traderui] refresh sync={id} items[{i}] id empty");
                return;
            }
            GameObject prefab = Resources.Load(item.id) as GameObject;
            if (prefab == null) {
                log.error($"[traderui] refresh sync={id} items[{i}] id={item.id} prefab=null");
                return;
            }
            SpriteRenderer rend = prefab.GetComponent<SpriteRenderer>();
            if ((rend == null) || (rend.sprite == null)) {
                log.error($"[traderui] refresh sync={id} items[{i}] id={item.id} sprite=null");
                return;
            }
            if (rend.sprite.texture == null) {
                log.error($"[traderui] refresh sync={id} items[{i}] id={item.id} texture=null");
                return;
            }
            if (Item.GetItem(item.id) == null) {
                log.error($"[traderui] refresh sync={id} items[{i}] id={item.id} iteminfo=null");
                return;
            }
        }
    }
}

internal static class TraderSwingHitTracker {
    private static readonly float[] MuscleBefore = new float[16];

    internal static void RememberLimbs(Body body) {
        for (int i = 0; i < MuscleBefore.Length; i++) {
            MuscleBefore[i] = -1f;
        }
        if (body == null || body.limbs == null) {
            return;
        }
        for (int i = 0; i < body.limbs.Length && i < MuscleBefore.Length; i++) {
            if (body.limbs[i] != null) {
                MuscleBefore[i] = body.limbs[i].muscleHealth;
            }
        }
    }

    internal static ushort FreshHurt(Body body) {
        if (body == null || body.limbs == null) {
            return 0;
        }
        for (int i = 0; i < body.limbs.Length && i < MuscleBefore.Length; i++) {
            Limb limb = body.limbs[i];
            if (limb != null && MuscleBefore[i] >= 0f && limb.muscleHealth < MuscleBefore[i] - 0.5f) {
                return (ushort)(1 << i);
            }
        }
        return 0;
    }
}

[HarmonyPatch(typeof(TraderScript), nameof(TraderScript.Swing))]
static class TraderScript_Swing_MultiplayerPatch {
    private static bool Prefix(TraderScript __instance, out bool __state) {
        __state = false;
        if (!Net.IsRunning) {
            __state = true;
            return true;
        }
        if (Net.IsClient) {
            if (__instance == null || !__instance.hostile) {
                return false;
            }
            Body localBody = Util.GetLocalBody();
            if (localBody == null) {
                return false;
            }
            TraderSwingHitTracker.RememberLimbs(localBody);
            __state = true;
            return true;
        }
        TrackerTrader tt = __instance.GetOrAddComponent<TrackerTrader>();
        Body focused = tt.focused_body;
        if (focused != null && focused.TryGetNetBody(out NetBody nb) && nb.IsPlayer && !Util.IsBodyLocal(focused)) {
            return false;
        }
        __state = true;
        return true;
    }
    static void Postfix(TraderScript __instance, bool __state) {
        if (!Net.IsRunning || !__state) {
            return;
        }
        if (Net.IsClient) {
            ushort mask = TraderSwingHitTracker.FreshHurt(Util.GetLocalBody());
            if (mask != 0) {
                TrapClaim.AfterLocalTrader(__instance, mask);
            }
            return;
        }
        TrackerTrader tt = __instance.GetOrAddComponent<TrackerTrader>();
        Body target = tt.focused_body;
        if ((target != null) && target.TryGetNetBody(out NetBody body)) {
            body.OnDamageEvent(new BodyDamageEvent(__instance.build, body, 10));
            // confirm so a later client health upload can't undo the host limb write.
            MedicalSync.ForceHealth(body);
        }
        Vector2 aim = (target != null) ? (Vector2)target.transform.position : (Vector2)__instance.transform.position;
        TraderCommit.RelaySwing(__instance, aim);
        TraderCommit.Publish(__instance);
    }

    public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, ILGenerator generator, MethodBase __originalMethod) {
        return BodyGetterOverrider.TranspileAll(instructions, generator, __originalMethod.DeclaringType);
    }
}

[HarmonyPatch(typeof(TraderScript), nameof(TraderScript.AskToMove))]
public static class TraderScript_AskToMove_MultiplayerPatch {
    static bool Prefix(TraderScript __instance) {
        return TraderCommit.LetStock(__instance, TraderCommit.Op.Move);
    }

    static void Postfix(TraderScript __instance) {
        if (!Net.IsRunning) return;

        if (Net.IsClient) {

        } else {
            var tt = __instance.GetOrAddComponent<TrackerTrader>();

            //netObjectRegistry.Server_QueueSync(tt.si);
        }
    }



    [ServerReceiver((byte)NetmsgId.SERVER_TraderAskToMove)]
    static void Server_TraderAskToMove(knetid terroristid, LiteNetLib.Utils.NetDataReader reader) {
#if DEBUG
        log.l($"TraderAskToMove actually works  {DebugHelp.GetPlayerFullDebugString(terroristid)} ");
#endif

        reader.Get(out knetid targettrader);

        if (TraderSync.Server_TraderInteractionCheck(terroristid, targettrader, "AskToMove", out ScavPlayer plr, out SyncInfo si, out _)) {
            TraderCommit.Submit(TraderCommit.Op.Move, plr.body, si);
            return;
        }
        if (NetObjectRegistry.TryGetSyncInfo(targettrader, out si) && (si.trader != null)) {
            TraderCommit.PublishTo(si.trader, terroristid);
        }
    }


    public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, ILGenerator generator, MethodBase __originalMethod) {
        return BodyGetterOverrider.TranspileAll(instructions, generator, __originalMethod.DeclaringType);
    }
}










[HarmonyPatch(typeof(TraderScript), nameof(TraderScript.Threaten))]
public static class TraderScript_Threaten_MultiplayerPatch {
    public static bool Prefix(TraderScript __instance) {
        return TraderCommit.LetStock(__instance, TraderCommit.Op.Threaten);
    }

    public static void Postfix(TraderScript __instance) {


        if (Net.IsRunning) {
            if (Net.IsClient) {

            } else if (!TraderCommit.Running) {
                // TraderCommit.Pump 执行完毕后已统一广播快照，队列执行期间跳过重复广播
                var tt = __instance.GetOrAddComponent<TrackerTrader>();

                tt.Server_AnnounceTraderReputationState();
            }
        }
    }



    [ServerReceiver((byte)NetmsgId.SERVER_TraderThreaten)]
    static void Server_TraderThreaten(knetid terroristid, LiteNetLib.Utils.NetDataReader reader) {
#if DEBUG
        log.l($"TraderThreaten actually works  {DebugHelp.GetPlayerFullDebugString(terroristid)} ");
#endif

        reader.Get(out knetid targettrader);

        if (TraderSync.Server_TraderInteractionCheck(terroristid, targettrader, "Threaten", out ScavPlayer plr, out SyncInfo si, out _)) {
            TraderCommit.Submit(TraderCommit.Op.Threaten, plr.body, si);
            return;
        }
        if (NetObjectRegistry.TryGetSyncInfo(targettrader, out si) && (si.trader != null)) {
            TraderCommit.PublishTo(si.trader, terroristid);
        }
    }


    public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, ILGenerator generator, MethodBase __originalMethod) {
        return BodyGetterOverrider.TranspileAll(instructions, generator, __originalMethod.DeclaringType);
    }
}





[HarmonyPatch(typeof(TraderScript), nameof(TraderScript.TryHug))]
public static class TraderScript_TryHug_MultiplayerPatch {
    public static bool Prefix(TraderScript __instance, ref float __state) {
        __state = __instance.reputation;
        return TraderCommit.LetStock(__instance, TraderCommit.Op.Hug);
    }

    public static void Postfix(TraderScript __instance, ref float __state) {

        if (Net.IsRunning) {
            if (Net.IsClient) {

            } else {
                var tt = __instance.GetOrAddComponent<TrackerTrader>();

                if (__instance.hostility != 100f && __state != __instance.reputation) {
                    if (__instance.reputation > __state) {

                    } else {

                        if (!Util.IsBodyLocal(tt.focused_body) && tt.focused_body.TryGetNetPlayer(out var plr)) {
                            // im host, remind them of ragdoll
                            plr.Server_RemindPlayersCurrentState(true);
                        }
                    }
                }

                // 避免与外层 TraderCommit.Pump 的收尾快照重复发送全量商品列表
                if (!TraderCommit.Running)
                    tt.Server_AnnounceTraderReputationState();
            }
        }
    }



    [ServerReceiver((byte)NetmsgId.SERVER_TraderTryHug)]
    static void Server_TraderTryHug(knetid terroristid, LiteNetLib.Utils.NetDataReader reader) {
#if DEBUG
        log.l($"TraderTryHug actually works  {DebugHelp.GetPlayerFullDebugString(terroristid)} ");
#endif

        reader.Get(out knetid targettrader);

        if (TraderSync.Server_TraderInteractionCheck(terroristid, targettrader, "Hug", out ScavPlayer plr, out SyncInfo si, out _)) {
            TraderCommit.Submit(TraderCommit.Op.Hug, plr.body, si);
            return;
        }
        if (NetObjectRegistry.TryGetSyncInfo(targettrader, out si) && (si.trader != null)) {
            TraderCommit.PublishTo(si.trader, terroristid);
        }
    }


    public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, ILGenerator generator, MethodBase __originalMethod) {
        return BodyGetterOverrider.TranspileAll(instructions, generator, __originalMethod.DeclaringType);
    }
}




[HarmonyPatch(typeof(TraderScript), nameof(TraderScript.PromptResponse))]
static class TraderScript_PromptResponse_MultiplayerPatch {
    public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, ILGenerator generator, MethodBase __originalMethod) {
        return BodyGetterOverrider.TranspileAll(instructions, generator, __originalMethod.DeclaringType);
    }
}

[HarmonyPatch(typeof(Talker), nameof(Talker.PromptTraderResponse))]
static class Talker_PromptTraderResponse_MultiplayerPatch {
    static bool Prefix(Talker __instance, string textType) {
        if (!Net.IsRunning) return true;

        // 抹除记忆期间拦截商人台词响应，避免原版逻辑触发异常
        if (__instance.body != null && __instance.body.mindWipe != null) {
            return false;
        }

        if (__instance.body != null && __instance.body.alive) {
            var phys_in_radius = Physics2D.OverlapCircleAll(__instance.body.transform.position, 20);
            var only_traders = phys_in_radius.Where(x => x.GetComponent<TraderScript>() != null).Select(x => x.gameObject);

            foreach (var t in only_traders) {
                var track = t.GetOrAddComponent<TrackerTrader>();
                track.focused_body = __instance.body;

                track.og.PromptResponse(textType);
            }
        }
        return false;
    }
}

[HarmonyPatch(typeof(TraderScript), nameof(TraderScript.TryHaggle))]
public static class TraderScript_TryHaggle_MultiplayerPatch {

    static bool Prefix(TraderScript __instance, ref float __state) {
        __state = __instance.reputation;
        return TraderCommit.LetStock(__instance, TraderCommit.Op.Haggle);
    }

    static void Postfix(TraderScript __instance, ref float __state) {
        float num = __state - __instance.reputation;

        if (Net.IsRunning && !TraderCommit.Running) {
            // 仅在非 TraderCommit 串行任务路径下补发快照，消除每次砍价双倍广播 CLIENT_TraderSnapshot
            var tt = __instance.GetOrAddComponent<TrackerTrader>();
            tt.Server_AnnounceTraderReputationState();
        }

    }

    [ServerReceiver((byte)NetmsgId.SERVER_TraderTryHaggle)]
    static void Server_TraderTryHaggle(knetid terroristid, LiteNetLib.Utils.NetDataReader reader) {
#if DEBUG 
        log.l($"TraderTryHaggle actually works  {DebugHelp.GetPlayerFullDebugString(terroristid)} ");
#endif

        reader.Get(out knetid targettrader);

        if (TraderSync.Server_TraderInteractionCheck(terroristid, targettrader, "TryHaggle", out ScavPlayer plr, out SyncInfo si, out _)) {
            TraderCommit.Submit(TraderCommit.Op.Haggle, plr.body, si);
            return;
        }
        if (NetObjectRegistry.TryGetSyncInfo(targettrader, out si) && (si.trader != null)) {
            TraderCommit.PublishTo(si.trader, terroristid);
        }
    }


    public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, ILGenerator generator, MethodBase __originalMethod) {
        return BodyGetterOverrider.TranspileAll(instructions, generator, __originalMethod.DeclaringType);
    }
}










[HarmonyPatch(typeof(TraderScript), nameof(TraderScript.GiveItem))]
public static class TraderScript_GiveItem_MultiplayerPatch {
    public static bool Prefix(TraderScript __instance, Item item) {
        if (!Net.IsRunning || TraderCommit.Running) {
            return true;
        }
        TrackerTrader tt = __instance.GetOrAddComponent<TrackerTrader>();
        if ((tt.si is null) || (tt.si.syncId == 0) || (item == null) || !ItemSync.TryGetSyncInfo(item, out SyncInfo itemsi)) {
            return false;
        }
        if (Net.IsServer) {
            if ((PlayerCamera.main == null) || (PlayerCamera.main.body == null)) {
                return false;
            }
            TraderCommit.SubmitSell(PlayerCamera.main.body, tt.si, itemsi.syncId);
            return false;
        }
        Multiplayer.Client_SendSimpleMessageToServer((byte)NetmsgId.SERVER_TraderSellItem, tt.si.syncId, itemsi.syncId, true);
        return false;
    }

    [ServerReceiver((byte)NetmsgId.SERVER_TraderSellItem)]
    private static void Server_TraderSell(knetid clientId, LiteNetLib.Utils.NetDataReader reader) {
#if DEBUG
        log.l($"TraderSellItem actually works  {DebugHelp.GetPlayerFullDebugString(clientId)} ");
#endif

        reader.Get(out knetid targettrader);
        reader.Get(out knetid solditem);



        if (TraderSync.Server_TraderInteractionCheck(clientId, targettrader, "SellItem", out ScavPlayer plr, out SyncInfo trader_si, out _)) {
            TraderCommit.SubmitSell(plr.body, trader_si, solditem);
            return;
        }
        if (NetObjectRegistry.TryGetSyncInfo(targettrader, out trader_si) && (trader_si.trader != null)) {
            TraderCommit.PublishTo(trader_si.trader, clientId);
        }
    }


    public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, ILGenerator generator, MethodBase __originalMethod) {
        return BodyGetterOverrider.TranspileAll(instructions, generator, __originalMethod.DeclaringType);
    }
}




















[HarmonyPatch(typeof(TraderScript), nameof(TraderScript.body), MethodType.Getter)]
static class TraderScript_get_body_MultiplayerPatch {

#if !RELEASE
    static bool _getter_working_announced = false;
    static void Prefix() {
        if (!_getter_working_announced) {
            _getter_working_announced = true;
            Plugin.log.LogInfo($"MethodType.Getter  is working: {new StackTrace()}");
        }
    }
#endif 

    static void Postfix(TraderScript __instance, ref Body __result) {
        if (!Net.IsRunning) {
            return;
        }
        Body actor = TraderCommit.Actor;
        if (actor != null) {
            __result = actor;
            return;
        }
        TrackerTrader tt = __instance.GetOrAddComponent<TrackerTrader>();
        BodyGetterOverrider bgo = tt.bgo;
        // clients keep the local body for the menu and the warning lines.
        if (Net.IsClient) {
            Body local = Util.GetLocalBody();
            if (local != null) {
                bgo.body = local;
                __result = local;
                return;
            }
        }
        Body near = TrackerTrader.ClosestLiving(__instance.transform.position);
        if (near != null) {
            bgo.body = near;
        } else if (PlayerCamera.main != null) {
            bgo.body = PlayerCamera.main.body;
        }
        __result = bgo.body;
    }
}


// this is called only from PlayerCamera (by clicking on a button)
[HarmonyPatch(typeof(TraderScript), nameof(TraderScript.TryPurchase))]
internal static class TraderScript_TryPurchase_MultiplayerPatch {

    public static Item TryPurchase_rewritten(TraderScript trader, TraderItem titem, Body buyer) {
        var is_local = Util.IsBodyLocal(buyer);

        Item did_buy = null;
        var tracker = trader.GetComponent<TrackerTrader>();
        var build = trader.GetComponent<BuildingEntity>();
        if (build.GetHealth() < 200f) {
            return did_buy;
        }
        if (trader.valueGiven >= trader.ItemPrice(titem)) {
            trader.valueGiven -= trader.ItemPrice(titem);
            if (trader.ItemPrice(titem) > 0) {
                if (titem.preference == TraderItemPreference.WantsTrade) {
                    trader.reputation += 7f;
                } else if (titem.preference == TraderItemPreference.Indifferent) {
                    trader.reputation += 4f;
                }
            }
            if (tracker.og.freeAmount > 0) {
                tracker.og.freeAmount--;
            } else {
                trader.talker.Talk(Locale.GetCharacter("traderbuy", trader.character));
                buyer.happiness += 0.75f;
                SkillSync.HostGrant(buyer, 2, 1f);
            }
            if (titem.info.HasTag("dressing")) {
                tracker.og.freeDressing = false;
            }
            trader.items.Remove(titem);
            GameObject gameObject = Utils.Create(titem.id, trader.transform.position, 0f);
            gameObject.AddComponent<BoughtItem>();
            if (gameObject.TryGetComponent<AmmoScript>(out var component) && component.itemType == AmmoScript.AmmoItemType.Magazine) {
                component.rounds = UnityEngine.Random.Range((int)((float)component.maxRounds * 0.5f), component.maxRounds);
            }
            buyer.AutoPickUpItem(gameObject.GetComponent<Item>());
            if (is_local) {
                PlayerCamera.main.PlayUISound(PlayerCamera.UISoundType.Click);
            } else {
                TraderCommit.RelaySound(trader, buyer, "click", trader.transform.position);
            }
            did_buy = gameObject.GetComponent<Item>();
        } else {
            if (trader.totalValueGiven != MAX_VALUE_GIVEN) {
                trader.talker.Talk(Locale.GetCharacter("traderbuyfail", trader.character));
            } else {
                trader.talker.Talk(Locale.GetCharacter("traderbuyfailmaxvalue", trader.character));
            }
            if (is_local) {
                PlayerCamera.main.PlayUISound(PlayerCamera.UISoundType.Deny);
            } else {
                TraderCommit.RelaySound(trader, buyer, "warning", trader.transform.position);
            }
            trader.reputation -= 2f;
        }
        if ((PlayerCamera.main != null) && (PlayerCamera.main.currentTrader == trader) && Util.IsInTradingMenu()) {
            PlayerCamera.main.RefreshTraderInventories();
            PlayerCamera.main.UpdateTradeTexts();
        }
        return did_buy;
    }



    static bool Prefix(TraderScript __instance, TraderItem item) {
        if (!Net.IsRunning || TraderCommit.Running) {
            return true;
        }
        if ((PlayerCamera.main == null) || (PlayerCamera.main.currentTrader != __instance) || (item == null)) {
            return true;
        }
        TrackerTrader tt = __instance.GetOrAddComponent<TrackerTrader>();
        if ((tt.si == null) || (tt.si.syncId == 0)) {
            return false;
        }
        byte index = (byte)__instance.items.IndexOf(item);
        if (Net.IsServer) {
            TraderCommit.SubmitBuy(PlayerCamera.main.body, tt.si, index, item.id, (ushort)item.value);
            return false;
        }
        var writer = Net.CreateWriter(NetmsgId.SERVER_Trader_TryPurchase);
        writer.Put(tt.si.syncId);
        writer.Put((ushort)item.value);
        writer.Put(index);
        writer.Put(item.id, true);
        Net.Client_Send(DeliveryMethod.ReliableOrdered, writer);
        return false;
    }

    [ServerReceiver((byte)NetmsgId.SERVER_Trader_TryPurchase)]
    static void Server_Trader_TryPurchase(knetid clientId, LiteNetLib.Utils.NetDataReader reader) {
        reader.Get(out knetid trader_syncid);
        reader.Get(out ushort aleged_value);
        reader.Get(out byte aleged_index);
        reader.Get(out string itemId, true);

        if (
            ScavPlayer.TryGetPlayerAndBodyFromClientId(clientId, out ScavPlayer plr, out Body buyer) &&
            buyer != null && buyer.conscious &&
            NetObjectRegistry.TryGetSyncInfoLive(trader_syncid, out SyncInfo isi) && isi.IsTrader() &&
            KM.DistanceCheck(buyer, isi, 20)
        ) {
            TraderCommit.SubmitBuy(buyer, isi, aleged_index, itemId, aleged_value);
            return;
        }
        if (NetObjectRegistry.TryGetSyncInfo(trader_syncid, out isi) && (isi.trader != null)) {
            TraderCommit.PublishTo(isi.trader, clientId);
        }
    }
}


[HarmonyPatch(typeof(TraderScript), nameof(TraderScript.MeetPlayer))]
public static class TraderScript_MeetPlayer_MultiplayerPatch {

    // its the thing that calculates reputation from first impression
    public static (float, float, bool) MeetPlayer_CalculateFirstImpression(Body body) {
        float reputation = 0f;
        float hostility = 0f;
        bool freeDressing = false;

        //OG: TraderScript.MeetPlayer  V5t2 THE ENTIRE FUNCTION I COPIED IT HERE

        reputation = UnityEngine.Random.Range(75f, 135f);
        reputation += body.skills.INTFrom10 * 4f;
        if (WorldGeneration.world != null)
            reputation += WorldGeneration.GetRunSettingFloat("traderrepoffset");
        if (body.talker.impairedSpeech) {
            reputation -= 20f;
        }
        if (body.disfigured) {
            reputation -= 5f;
        }
        if (body.dirtyness > 50f) {
            reputation -= body.dirtyness * 0.25f;
        }
        if (body.HoldingItem(body.handSlot) && body.GetItem(body.handSlot).Stats.HasTag("gun")) {
            hostility += 50f;
            reputation -= 20f;
        }
        if ((bool)body.mindWipe) {
            reputation *= 0.7f;
        }
        reputation -= (100f - body.brainHealth) * 0.5f;
        reputation += body.happiness * 0.5f;
        if (body.hearingLoss > 50f) {
            reputation -= 20f;
        }
        if (body.totalBleedSpeed > 0.001f) {
            freeDressing = true;
        }
        return (reputation, hostility, freeDressing);
    }

    // host Start leaves startedConvo false with placeholder rep=100. the real first impression
    // must run once for everyone. not again when the host later walks up and wipes client trades.
    internal static bool EnsureFirstMeet(TraderScript trader, Body prefer = null) {
        if ((trader == null) || !Net.IsServer || trader.startedConvo)
            return false;
        TrackerTrader tt = trader.GetOrAddComponent<TrackerTrader>();
        float reputation = 0f;
        float hostility = 0f;
        bool freeDressing = false;
        bool any = false;
        var plrs = ScavPlayer.GetPlayerBodiesInRadius(trader.transform.position, 16f);
        foreach (var pb in plrs) {
            if (pb?.body == null) continue;
            any = true;
            var res = MeetPlayer_CalculateFirstImpression(pb.body);
            reputation = Mathf.Max(res.Item1, reputation);
            hostility = Mathf.Max(res.Item2, hostility);
            if (res.Item3) freeDressing = true;
        }
        if (!any && prefer != null) {
            var res = MeetPlayer_CalculateFirstImpression(prefer);
            reputation = res.Item1;
            hostility = res.Item2;
            freeDressing = res.Item3;
            any = true;
        }
        if (!any) {
            // nobody in range yet. keep Start's 100 until a real body shows up
            return false;
        }
        trader.reputation = reputation;
        trader.hostility = hostility;
        tt.og.freeDressing = freeDressing;
        if (freeDressing && trader.items != null && !trader.items.Exists(x => x != null && x.id == "bandage")) {
            trader.items.Add(new TraderItem {
                id = "bandage",
                preference = TraderItemPreference.Indifferent,
                value = Item.GetItem("bandage").value
            });
            trader.items = trader.items.OrderBy(x => (int)x.preference).ToList();
        }
        trader.eyes.sprite = trader.eyeSprites[1];
        Traverse.Create(trader).Field("sitTime").SetValue(Time.time);
        trader.startedConvo = true;
        trader.standTarget = UnityEngine.Random.Range(0.9f, 1f);
        return true;
    }

    public static bool Prefix(TraderScript __instance) {
        if (!Net.IsRunning)
            return true;
        // clients never roll first impression. ask the host; provisional convo stops OnWillRender spam.
        if (Net.IsClient) {
            __instance.startedConvo = true;
            __instance.eyes.sprite = __instance.eyeSprites[1];
            Traverse.Create(__instance).Field("sitTime").SetValue(Time.time);
            // 补齐原版 MeetPlayer 的起身目标值，避免客户端跳过原方法后商人始终坐着不动
            __instance.standTarget = UnityEngine.Random.Range(0.9f, 1f);
            TraderCommit.Ask(__instance.GetOrAddComponent<TrackerTrader>());
            return false;
        }
        // host: one first meet for the room. later approaches must not re-roll over live rep.
        if (__instance.startedConvo)
            return false;
        EnsureFirstMeet(__instance, Util.GetLocalBodyNullable());
        if (__instance.startedConvo) {
            __instance.GetOrAddComponent<TrackerTrader>().Server_AnnounceTraderReputationState();
            return false;
        }
        // no body in range yet. let stock no-op path alone; next render retries
        return false;
    }

    public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, ILGenerator generator, MethodBase __originalMethod) {
        return BodyGetterOverrider.TranspileAll(instructions, generator, __originalMethod.DeclaringType);
    }
}








public class TraderSync : CasualtiesTogetherSingleton {


    // if it returns true it also set the focused body to the guy
    public static bool Server_TraderInteractionCheck(knetid plrid, knetid traderid, in string interaction_name_for_log, out ScavPlayer plr, out SyncInfo trader_si, out TrackerTrader trader_tracker) {

        if (ScavPlayer.TryGetPlayerAndBodyFromClientId(plrid, out plr, out var terrorist) && terrorist.conscious &&
            NetObjectRegistry.TryGetSyncInfoLive(traderid, out trader_si) && trader_si.IsTrader() &&
            //util.AccurateRaycastInteractionCheck(terrorist, si.go.transform.position, false) &&
            KM.DistanceCheck(terrorist, trader_si, 20)
        ) {
            trader_tracker = trader_si.trader.GetOrAddComponent<TrackerTrader>();

            if (DebugHelp._DEV_VISUALISE_NET_EVENTS) DebugHelp.OnNetEvent(trader_tracker.transform.position, $"S: trader {interaction_name_for_log} - {plr.playerName} -> {trader_si}");

            return true;
        }
        trader_si = null;
        trader_tracker = null;


        log.serverdeny($"trader {trader_si} {interaction_name_for_log} for {plr}");

        return false;
    }



























    internal static void SendTraderState(knetid clientId) {
        if (Net.IsClient || (clientId == default)) {
            return;
        }
        Body body;
        if (!ScavPlayer.TryGetPlayerAndBodyFromClientId(clientId, out _, out body) || (body == null)) {
            return;
        }
        Vector2 pos = body.transform.position;
        int sent = 0;
        int skipped = 0;
        foreach (SyncInfo si in NetObjectRegistry.SyncRegistry.Values) {
            if ((si == null) || (si.go == null) || si.IsDestroyed || !si.IsTrader() || (si.trader == null)) {
                continue;
            }
            if (!TraderCommit.InRange(si.trader.transform.position, pos)) {
                skipped++;
                continue;
            }
            sent++;
            TraderCommit.PublishTo(si.trader, clientId);
        }
    }

}

[HarmonyPatch(typeof(TraderScript), nameof(TraderScript.DoRest))]
internal static class TraderScript_DoRest_MultiplayerPatch {
    private static bool Prefix(TraderScript __instance) {
        return TraderCommit.LetStock(__instance, TraderCommit.Op.Rest);
    }
}

// 客户端平滑展示敌意进度条，但上限严格受控于服务端最新快照值
static class TraderWindup {
    static readonly Dictionary<int, float> Shown = new();
    static readonly Dictionary<int, float> Target = new();

    internal static void Note(TraderScript trader, float incoming) {
        if (trader == null) {
            return;
        }
        if (Net.IsClient) {
            int id = trader.GetInstanceID();
            Target[id] = incoming;
            Shown[id] = incoming;
        }
        trader.hostility = incoming;
    }

    internal static void Before(TraderScript trader) {
        if (!Net.IsClient || trader == null) {
            return;
        }
        if (Shown.TryGetValue(trader.GetInstanceID(), out float shown)) {
            trader.hostility = shown;
        }
    }

    internal static void After(TraderScript trader) {
        if (!Net.IsClient || trader == null) {
            return;
        }
        int id = trader.GetInstanceID();
        float shown = trader.hostility;
        if (Target.TryGetValue(id, out float cap) && shown > cap) {
            shown = cap;
        }
        Shown[id] = shown;
        trader.hostility = shown;
    }
}