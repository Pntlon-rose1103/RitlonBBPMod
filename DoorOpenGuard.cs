using HarmonyLib;
using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;

// =====================================================================
// StandardDoor.OpenTimed の保険（ドアをクリックしたときの NullReferenceException 対策）
//   ・開く前に、OpenTimed が使う部品（当たり判定・ドア板・絵・音など）のどれが null かを調べて、ログに残す（原因の特定用）
//   ・それでも NullReferenceException が出たら握りつぶす（画面にエラーを出さない）
//   ログ: [DoorOpenGuard] Door at x,z has null: <欄の名前>   （1つのドアにつき1回、最大10件）
// =====================================================================
[HarmonyPatch(typeof(StandardDoor), "OpenTimed")]
static class DoorOpenGuard
{
    static readonly string[] Singles = { "triggerLinkObject", "audMan", "audDoorOpen" };
    static readonly string[] Arrays = { "colliders", "doors", "overlayOpen" };
    static readonly HashSet<int> reported = new HashSet<int>();
    static int swallowed = 0;

    static void Prefix(StandardDoor __instance)
    {
        try
        {
            if (__instance == null || reported.Count >= 10) return;
            int id = __instance.GetInstanceID();
            if (reported.Contains(id)) return;
            List<string> bad = new List<string>();
            foreach (string n in Singles)
            {
                FieldInfo f = AccessTools.Field(typeof(StandardDoor), n);
                if (f == null) continue;
                object v = f.GetValue(__instance);
                UnityEngine.Object uo = v as UnityEngine.Object;
                if (v == null || (uo != null && uo == null)) bad.Add(n);
            }
            foreach (string n in Arrays)
            {
                FieldInfo f = AccessTools.Field(typeof(StandardDoor), n);
                if (f == null) continue;
                System.Collections.IEnumerable arr = f.GetValue(__instance) as System.Collections.IEnumerable;
                if (arr == null) { bad.Add(n + "(array)"); continue; }
                int i = 0;
                foreach (object e in arr)
                {
                    UnityEngine.Object uo = e as UnityEngine.Object;
                    if (e == null || (uo != null && uo == null)) bad.Add(n + "[" + i + "]");
                    i++;
                }
            }
            if (__instance.GetComponent<BurntDoor>() != null) bad.Add("(burnt by Kagutsuchi)");
            if (bad.Count == 0) return;
            reported.Add(id);
            Vector3 p = __instance.transform.position;
            MyPlugin.Log.LogWarning($"[DoorOpenGuard] Door '{__instance.name}' at {p.x:0},{p.z:0} has null: {string.Join(", ", bad.ToArray())}");
        }
        catch (Exception ex) { MyPlugin.Log.LogWarning("[DoorOpenGuard] " + ex.GetType().Name + ": " + ex.Message); }
    }

    static Exception Finalizer(Exception __exception)
    {
        if (__exception is NullReferenceException)
        {
            swallowed++;
            if (swallowed <= 5) MyPlugin.Log.LogWarning("[DoorOpenGuard] Swallowed NullReferenceException in StandardDoor.OpenTimed.");
            return null;
        }
        return __exception;
    }
}
