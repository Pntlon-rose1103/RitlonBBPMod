using HarmonyLib;
using System;
using System.Collections.Generic;
using UnityEngine;

// =====================================================================
// Chunk.Render の保険
//   破棄済み(null)の Renderer が、チャンク／マスの描画リストに残っていると、
//   Chunk.Render が NullReferenceException を出す（ベントから出てそのチャンクが
//   初めて描画されたときなどに発生）。
//   ・描画の直前に、null の Renderer をリストから取り除く
//   ・それでも例外が出たら握りつぶす（画面にエラーを出さない）
//   どれだけ取り除いたかをログに残す（原因の特定用）。
// =====================================================================
[HarmonyPatch(typeof(Chunk), "Render")]
static class ChunkRenderGuard
{
    static int removedTotal = 0;
    static int swallowed = 0;

    static void Prefix(Chunk __instance)
    {
        try
        {
            if (__instance == null) return;
            int n = 0;
            if (__instance.renderers != null) n += __instance.renderers.RemoveAll(r => r == null);
            if (__instance.cells != null)
                foreach (Cell c in __instance.cells)
                    if (c != null && c.renderers != null) n += c.renderers.RemoveAll(r => r == null);
            if (n > 0)
            {
                removedTotal += n;
                if (removedTotal - n < 20)
                    MyPlugin.Log.LogInfo($"[ChunkRenderGuard] Removed {n} destroyed renderer reference(s) from chunk {__instance.Id} (total {removedTotal}).");
            }
        }
        catch (Exception ex) { MyPlugin.Log.LogWarning($"[ChunkRenderGuard] {ex.GetType().Name}: {ex.Message}"); }
    }

    // それでも NullReferenceException が出たら握りつぶす
    static Exception Finalizer(Exception __exception, Chunk __instance)
    {
        if (__exception is NullReferenceException)
        {
            swallowed++;
            if (swallowed <= 5)
                MyPlugin.Log.LogWarning($"[ChunkRenderGuard] Swallowed NullReferenceException in Chunk.Render (chunk {(__instance != null ? __instance.Id : -1)}). Cause may be a destroyed Tile.");
            return null;
        }
        return __exception;
    }
}
