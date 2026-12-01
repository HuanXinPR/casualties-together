using HarmonyLib;

namespace Together.UI.TeammateList;

[HarmonyPatch(typeof(NetBody), nameof(NetBody.SetUnchipped))]
internal static class ChipCachePatch {
    private static void Postfix(NetBody __instance, [HarmonyArgument(0)] bool unchipped) {
        if (__instance == null) {
            return;
        }
        TeammateListHost.NoteUnchipped(__instance.plr, unchipped);
    }
}

[HarmonyPatch(typeof(WorldGeneration), nameof(WorldGeneration.SetUnchipped))]
internal static class WorldUnchippedChipCachePatch {
    private static void Postfix() {
        TeammateListHost.RefreshViewerChip();
        TeammateListHost.Roster?.ResampleChipFlags();
    }
}