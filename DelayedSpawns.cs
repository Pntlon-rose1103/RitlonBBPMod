using HarmonyLib;
using MTM101BaldAPI;
using System;
using System.Collections;
using System.Reflection;
using UnityEngine;

// =====================================================================
// 複数体のキャラを、時間をずらして出す
//   Hard では、Mr. Whistle / Mr. Kt / Anubis（各エリア2体）と Mogigi（2倍）が複数体になる。
//   全員が同時に出ると厳しいので、1体目が出てから 36 秒後に、2体目を出す（3体以上なら、さらに 36 秒おき）。
//
//   ・フロアの生成では、これらのキャラは「1体ぶん」だけ登録する（Plugin.cs）。
//   ・EnvironmentController.SpawnNPC（NPCが実際に出る時）の直後に、追加ぶんの出現を予約する。
//   ・追加ぶんの出現場所は、バニラの NPC 出現タイルから、プレイヤーから離れたものを、ランダムに選ぶ。
//   ・Studio のレベルでは、設定が常に Normal（1体）なので、追加は起きない。
// =====================================================================
public static class DelayedSpawns
{
    public const float DELAY = 36f; // 秒（1体目が出てから、次の1体が出るまで）

    static readonly string[] Names = { "MrWhistle", "MrKtPlayer", "Anubis", "Mogigi" };
    static bool spawningExtra; // 自分で出した NPC に反応して、さらに予約しないための印
    // npcSpawnTiles は、NPC が出るたびに使った分が減って、出現が終わると空になる。元のリスト npcSpawnTile を使う。
    static readonly FieldInfo fiTiles = AccessTools.Field(typeof(EnvironmentController), "npcSpawnTile");
    static readonly FieldInfo fiTilesLeft = AccessTools.Field(typeof(EnvironmentController), "npcSpawnTiles");
    static readonly FieldInfo fiBuffer = AccessTools.Field(typeof(EnvironmentController), "npcSpawnBufferRadius");

    public static void Install(Harmony harmony)
    {
        MethodInfo spawn = AccessTools.Method(typeof(EnvironmentController), "SpawnNPC", new Type[] { typeof(NPC), typeof(IntVector2) });
        if (spawn == null) { MyPlugin.Log.LogWarning("[DelayedSpawns] EnvironmentController.SpawnNPC not found. Disabled."); return; }
        harmony.Patch(spawn, postfix: new HarmonyMethod(typeof(DelayedSpawns), nameof(SpawnPostfix)));
        MyPlugin.Log.LogInfo("[DelayedSpawns] Installed (delay " + DELAY + "s).");
    }

    static void SpawnPostfix(EnvironmentController __instance, NPC npc)
    {
        if (spawningExtra || npc == null) return;
        try
        {
            foreach (string name in Names)
            {
                if (npc.Character != EnumExtensions.GetFromExtendedName<Character>(name)) continue;
                int extra = ModSettings.ExtraCopies(name);
                if (extra <= 0)
                {
                    MyPlugin.Log.LogInfo("[DelayedSpawns] " + name + " spawned. No extra copies (extra=" + extra + ", studioLevel=" + ModSettings.StudioLevel + ", preset=" + ModSettings.CurrentPresetName() + ").");
                    return;
                }
                MyPlugin.Instance.StartCoroutine(SpawnExtras(__instance, npc, name, extra));
                MyPlugin.Log.LogInfo("[DelayedSpawns] " + name + " spawned. " + extra + " more in " + DELAY + "s each.");
                return;
            }
        }
        catch (Exception ex) { MyPlugin.Log.LogWarning("[DelayedSpawns] " + ex.Message); }
    }

    static IEnumerator SpawnExtras(EnvironmentController ec, NPC prefab, string name, int extra)
    {
        for (int k = 1; k <= extra; k++)
        {
            yield return new WaitForSeconds(DELAY); // ゲーム内の時間（ポーズ中は進まない）
            // フロアが終わっていたら（環境が壊れていたら）やめる
            if (ec == null || prefab == null || Singleton<CoreGameManager>.Instance == null) yield break;
            try
            {
                IntVector2 pos;
                if (!PickTile(ec, out pos)) { MyPlugin.Log.LogWarning("[DelayedSpawns] No spawn tile for " + name + "."); yield break; }
                spawningExtra = true;
                NPC spawned = null;
                try { spawned = ec.SpawnNPC(prefab, pos); }
                finally { spawningExtra = false; }
                if (spawned != null) PlaySpawnSound(spawned.transform.position); // Ringo の再スポーン時と同じ音
                MyPlugin.Log.LogInfo("[DelayedSpawns] Extra " + name + " #" + k + " spawned.");
            }
            catch (Exception ex) { MyPlugin.Log.LogWarning("[DelayedSpawns] Extra spawn failed: " + ex.Message); yield break; }
        }
    }

    // Ringo が再スポーンする時と同じ音（エンドレスモードでノートが再出現する時の Activity.audRespawn）を、出現場所で鳴らす
    static SoundObject audRespawn;
    static void PlaySpawnSound(Vector3 position)
    {
        try
        {
            if (audRespawn == null)
            {
                FieldInfo f = AccessTools.Field(typeof(Activity), "audRespawn");
                if (f != null)
                    foreach (Activity act in Resources.FindObjectsOfTypeAll<Activity>())
                    {
                        audRespawn = f.GetValue(act) as SoundObject;
                        if (audRespawn != null) break;
                    }
            }
            if (audRespawn == null) { MyPlugin.Log.LogWarning("[DelayedSpawns] Respawn sound not found."); return; }
            GameObject go = new GameObject("DelayedSpawnSound");
            go.transform.position = position;
            PropagatedAudioManager a = go.AddComponent<PropagatedAudioManager>();
            a.audioDevice = go.AddComponent<AudioSource>();
            a.PlaySingle(audRespawn);
            UnityEngine.Object.Destroy(go, 5f);
        }
        catch (Exception ex) { MyPlugin.Log.LogWarning("[DelayedSpawns] Spawn sound failed: " + ex.Message); }
    }

    // バニラの NPC 出現タイルから、プレイヤーから離れたものをランダムに選ぶ（なければ、どれかを選ぶ）
    static bool PickTile(EnvironmentController ec, out IntVector2 pos)
    {
        pos = default(IntVector2);
        IList tiles = fiTiles != null ? fiTiles.GetValue(ec) as IList : null;
        if (tiles == null || tiles.Count == 0) tiles = fiTilesLeft != null ? fiTilesLeft.GetValue(ec) as IList : null;
        if (tiles == null || tiles.Count == 0)
        {
            // 出現タイルが取れなければ、廊下のマスから選ぶ
            System.Collections.Generic.List<Cell> halls = new System.Collections.Generic.List<Cell>();
            for (int x = 0; x < ec.levelSize.x; x++)
                for (int z = 0; z < ec.levelSize.z; z++)
                {
                    Cell c0 = ec.cells[x, z];
                    if (c0 != null && !c0.Null && c0.room != null && c0.room.type == RoomType.Hall) halls.Add(c0);
                }
            tiles = halls;
            if (tiles.Count == 0) return false;
        }
        float buffer = fiBuffer != null ? (float)fiBuffer.GetValue(ec) : 0f;
        Vector3 player = Vector3.zero; bool hasPlayer = false;
        PlayerManager pm = Singleton<CoreGameManager>.Instance.GetPlayer(0);
        if (pm != null) { player = pm.transform.position; hasPlayer = true; }

        Cell chosen = null;
        for (int i = 0; i < 60; i++)
        {
            Cell c = tiles[UnityEngine.Random.Range(0, tiles.Count)] as Cell;
            if (c == null) continue;
            chosen = c;
            if (!hasPlayer || Vector3.Distance(player, c.FloorWorldPosition) > buffer) break;
        }
        if (chosen == null) return false;
        pos = chosen.position;
        return true;
    }
}
