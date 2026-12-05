using HarmonyLib;
using MTM101BaldAPI.Registers;
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using UnityEngine;

// =====================================================================
// MODアイテムの外部セーブ（バックアップ）
//   「Save & Quit → 再開」で、持ち物とロッカー(緑)の中の、このMODのアイテムが消える問題の対策。
//
//   ・保存: CoreGameManager.Save() の直後に、持ち物 / ロッカーの中の「このMODのアイテム」を、
//           外部のテキストファイルに書き出す（スロット位置つき）。
//   ・復元: セーブから再開した時（CoreGameManager.RestorePlayers）に、ファイルを読んで、
//           「いま空いているスロット」にだけ戻す。すでにアイテムが入っているスロットは触らない
//           ＝ MTM101BaldAPI 側の復元が成功していれば、何も起きない。
//   ・シード（フロアの乱数の種）が一致する時だけ復元する＝別のセーブ/新規ゲームには混ざらない。
//   ・復元は、CoreGameManager 1個につき1回だけ（ライフ消費でのフロアやり直し時には、働かない）。
//
//   ファイル: <Application.persistentDataPath>/RitlonBBPMod_SavedItems.txt
//     v1
//     seed=12345
//     inv0=Moonstone|-|PartyHat|-|-|-     （- は空き / 他MODやバニラのアイテム）
//     lock=Present|-|-
// =====================================================================
public static class ExternalItemSave
{
    const string FILE_NAME = "RitlonBBPMod_SavedItems.txt";
    const string EMPTY = "-";

    static readonly FieldInfo fiPlayers = AccessTools.Field(typeof(CoreGameManager), "players");
    static readonly FieldInfo fiLocker = AccessTools.Field(typeof(CoreGameManager), "currentLockerItems");

    static int appliedForInstanceId = 0;   // 復元済みの CoreGameManager（1個につき1回）

    static string FilePath { get { return Path.Combine(Application.persistentDataPath, FILE_NAME); } }

    public static void Install(Harmony harmony)
    {
        MethodInfo save = AccessTools.Method(typeof(CoreGameManager), "Save");
        MethodInfo restore = AccessTools.Method(typeof(CoreGameManager), "RestorePlayers");
        if (save == null || restore == null)
        {
            MyPlugin.Log.LogWarning("[ItemSave] CoreGameManager.Save / RestorePlayers not found. External item save disabled.");
            return;
        }
        harmony.Patch(save, postfix: new HarmonyMethod(typeof(ExternalItemSave), nameof(SavePostfix)));
        harmony.Patch(restore, postfix: new HarmonyMethod(typeof(ExternalItemSave), nameof(RestorePostfix)));
        MyPlugin.Log.LogInfo("[ItemSave] Installed. File: " + FilePath);
    }

    // ---------------------------------------------------------------
    // このMODのアイテム（ItemObject.name -> ItemObject）
    // ---------------------------------------------------------------
    static Dictionary<string, ItemObject> BuildModItemTable()
    {
        var table = new Dictionary<string, ItemObject>();
        try
        {
            ItemMetaData[] metas = ItemMetaStorage.Instance.GetAllFromMod(MyPlugin.Instance.Info);
            foreach (ItemMetaData m in metas)
            {
                if (m.itemObjects == null) continue;
                foreach (ItemObject o in m.itemObjects)
                    if (o != null && !table.ContainsKey(o.name)) table[o.name] = o;
            }
        }
        catch (Exception ex) { MyPlugin.Log.LogWarning("[ItemSave] Item table failed: " + ex.Message); }
        return table;
    }

    static string Encode(ItemObject[] items, Dictionary<string, ItemObject> table)
    {
        if (items == null) return "";
        var sb = new StringBuilder();
        for (int i = 0; i < items.Length; i++)
        {
            if (i > 0) sb.Append('|');
            ItemObject it = items[i];
            ItemObject known;
            if (it != null && table.TryGetValue(it.name, out known) && known == it) sb.Append(it.name);
            else sb.Append(EMPTY);
        }
        return sb.ToString();
    }

    static bool IsEmptySlot(ItemObject it)
    {
        return it == null || it.itemType == Items.None;
    }

    // ---------------------------------------------------------------
    // 保存
    // ---------------------------------------------------------------
    static void SavePostfix(CoreGameManager __instance)
    {
        try
        {
            Dictionary<string, ItemObject> table = BuildModItemTable();
            var sb = new StringBuilder();
            sb.AppendLine("v1");
            sb.AppendLine("seed=" + __instance.Seed());

            PlayerManager[] players = fiPlayers != null ? fiPlayers.GetValue(__instance) as PlayerManager[] : null;
            if (players != null)
            {
                for (int p = 0; p < players.Length; p++)
                {
                    if (players[p] == null || players[p].itm == null) continue;
                    sb.AppendLine("inv" + p + "=" + Encode(players[p].itm.items, table));
                }
            }
            ItemObject[] locker = fiLocker != null ? fiLocker.GetValue(__instance) as ItemObject[] : null;
            if (locker != null) sb.AppendLine("lock=" + Encode(locker, table));

            File.WriteAllText(FilePath, sb.ToString());
            MyPlugin.Log.LogInfo("[ItemSave] Saved mod items -> " + FilePath + "\n" + sb.ToString().TrimEnd());
        }
        catch (Exception ex) { MyPlugin.Log.LogWarning("[ItemSave] Save failed: " + ex.Message); }
    }

    // ---------------------------------------------------------------
    // 復元
    // ---------------------------------------------------------------
    static void RestorePostfix(CoreGameManager __instance)
    {
        try { TryRestore(__instance); }
        catch (Exception ex) { MyPlugin.Log.LogWarning("[ItemSave] Restore failed: " + ex.Message); }
        // 復元の成否に関わらず、フロア内のロッカーの表示を、持ち物データ（currentLockerItems）に合わせる
        try { RefreshLockers(__instance); }
        catch (Exception ex) { MyPlugin.Log.LogWarning("[ItemSave] Locker refresh failed: " + ex.Message); }
    }

    // StorageLocker は、フロアの開始時（Start）に currentLockerItems を読んで、中身を決める。
    // セーブから再開した時は、ロッカーの Start のほうが、アイテムの復元（RestorePlayers）より先に動くため、
    // 復元されたアイテムが、そのフロアのロッカーには出ない（次のラウンジに戻ると出る）。
    // → 復元の直後に、フロアにあるロッカーの中身を、データに合わせて入れ直す。
    static readonly FieldInfo fiLockerPickups = AccessTools.Field(typeof(StorageLocker), "pickup");
    static readonly FieldInfo fiPickupItem = AccessTools.Field(typeof(Pickup), "item");

    static void RefreshLockers(CoreGameManager cgm)
    {
        ItemObject[] cur = fiLocker != null ? fiLocker.GetValue(cgm) as ItemObject[] : null;
        if (cur == null || fiLockerPickups == null) return;
        int changed = 0;
        foreach (StorageLocker lk in UnityEngine.Object.FindObjectsOfType<StorageLocker>())
        {
            Pickup[] pk = fiLockerPickups.GetValue(lk) as Pickup[];
            if (pk == null) continue;
            for (int i = 0; i < pk.Length && i < cur.Length; i++)
            {
                if (pk[i] == null || cur[i] == null) continue;
                ItemObject shown = fiPickupItem != null ? fiPickupItem.GetValue(pk[i]) as ItemObject : null;
                if (shown == cur[i]) continue;
                pk[i].AssignItem(cur[i]);
                changed++;
            }
        }
        if (changed > 0) MyPlugin.Log.LogInfo("[ItemSave] Refreshed " + changed + " locker slot(s) in the current floor.");
    }

    static void TryRestore(CoreGameManager __instance)
    {
        {
            int id = __instance.GetInstanceID();
            if (appliedForInstanceId == id) return;   // 1個の CoreGameManager につき1回だけ
            appliedForInstanceId = id;

            string path = FilePath;
            if (!File.Exists(path)) { MyPlugin.Log.LogInfo("[ItemSave] No external file yet. Nothing restored."); return; }

            Dictionary<string, string> kv = new Dictionary<string, string>();
            foreach (string line in File.ReadAllLines(path))
            {
                int eq = line.IndexOf('=');
                if (eq > 0) kv[line.Substring(0, eq)] = line.Substring(eq + 1);
            }
            int seed;
            if (!kv.ContainsKey("seed") || !int.TryParse(kv["seed"], out seed) || seed != __instance.Seed())
            {
                MyPlugin.Log.LogInfo("[ItemSave] Seed mismatch (file=" + (kv.ContainsKey("seed") ? kv["seed"] : "none") + ", game=" + __instance.Seed() + "). Nothing restored.");
                return;
            }

            Dictionary<string, ItemObject> table = BuildModItemTable();
            int restored = 0;
            string curLocker = "(none)";
            { ItemObject[] cl = fiLocker != null ? fiLocker.GetValue(__instance) as ItemObject[] : null; if (cl != null) curLocker = Encode(cl, table); }
            MyPlugin.Log.LogInfo("[ItemSave] Restoring. Locker now: " + curLocker + " / file: " + (kv.ContainsKey("lock") ? kv["lock"] : "(none)"));

            PlayerManager[] players = fiPlayers != null ? fiPlayers.GetValue(__instance) as PlayerManager[] : null;
            if (players != null)
            {
                for (int p = 0; p < players.Length; p++)
                {
                    string v;
                    if (players[p] == null || players[p].itm == null || !kv.TryGetValue("inv" + p, out v)) continue;
                    int n = Fill(players[p].itm.items, v, table);
                    if (n > 0)
                    {
                        restored += n;
                        players[p].itm.UpdateItems();
                        players[p].itm.UpdateSelect();
                    }
                }
            }
            string lv;
            ItemObject[] locker = fiLocker != null ? fiLocker.GetValue(__instance) as ItemObject[] : null;
            if (locker != null && kv.TryGetValue("lock", out lv)) restored += Fill(locker, lv, table);

            MyPlugin.Log.LogInfo("[ItemSave] Restored " + restored + " mod item(s) from external file.");
        }
    }

    // 空きスロットにだけ戻す。戻した個数を返す
    static int Fill(ItemObject[] slots, string encoded, Dictionary<string, ItemObject> table)
    {
        if (slots == null || string.IsNullOrEmpty(encoded)) return 0;
        string[] names = encoded.Split('|');
        int count = 0;
        for (int i = 0; i < names.Length && i < slots.Length; i++)
        {
            if (names[i] == EMPTY || names[i].Length == 0) continue;
            ItemObject obj;
            if (!table.TryGetValue(names[i], out obj)) continue;
            if (!IsEmptySlot(slots[i])) continue;   // すでに何か入っている（API側の復元が成功している）なら触らない
            slots[i] = obj;
            count++;
        }
        return count;
    }
}
