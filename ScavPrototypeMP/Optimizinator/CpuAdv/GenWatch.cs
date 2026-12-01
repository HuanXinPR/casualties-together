using System;
using HarmonyLib;
using UnityEngine;

namespace Together;

// The skiplayer layer stays in generatingWorld when a spawn throws. Record the id and the exception.
// 声明为 public 防止跨程序集 Harmony DMD 访问异常
[HarmonyPatch(typeof(Utils), nameof(Utils.Create), typeof(string), typeof(Vector2), typeof(float))]
public static class GenWatchCreate
{
	public static void Postfix(string id, GameObject __result)
	{
		if (!Net.IsRunning)
			return;
		if (__result != null || Plugin.Logger == null)
			return;
		WorldGeneration world = WorldGeneration.world;
		if (world == null || !world.generatingWorld)
			return;
		UnityEngine.Object loaded = Resources.Load(id);
		string kind = loaded == null ? "null" : loaded.GetType().Name;
		string active = "-";
		GameObject go = loaded as GameObject;
		if (go != null)
			active = go.activeSelf ? "1" : "0";
		Plugin.Logger.LogError("gen create null id=" + id
			+ " loaded=" + kind
			+ " active=" + active
			+ " depth=" + world.biomeDepth);
	}
}

[HarmonyPatch(typeof(WorldGeneration), "GenerateCollapsedPods")]
public static class GenWatchPods
{
	public static void Finalizer(Exception __exception, float amt)
	{
		if (!Net.IsRunning)
			return;
		if (__exception == null || Plugin.Logger == null)
			return;
		WorldGeneration world = WorldGeneration.world;
		int depth = world != null ? world.biomeDepth : -1;
		Plugin.Logger.LogError("gen pods threw " + __exception.GetType().Name
			+ " depth=" + depth
			+ " amt=" + amt.ToString("0.000")
			+ " " + __exception.Message);
	}
}
