using System.Reflection;
using HarmonyLib;
using MTM101BaldAPI;
using MTM101BaldAPI.Registers;
using UnityEngine;

// =====================================================================
// Waterbottle
//   グラップリングフックと同じ「残り回数つき」アイテム（名前に (n) が付く）。
//   - 使用すると: スタミナを最大値の20%回復し、周囲 FIRE_RANGE の炎（FireWall）を消火する。
//                 ドア／エレベーターの炎も FireWall なので同時に消える
//                 （エレベーターは ElevatorFireGuard が消火を検知して元の状態に戻す）。
//   - 水飲み場(WaterFountain)をクリックすると、持っているボトルが 3 回分まで満タンになる。
//   - 休憩ラウンジ(Pitstop)に来た時、プレイヤーがボトルを1本も持っていなければ
//     緑ロッカーの前方 SPAWN_CELLS マスに1本（残り0回の状態で）生成される。
//
//   実装方針:
//     残り回数 0〜3 の4つの ItemObject を作り（同じ itemType）、使用のたびに
//     グラップリングフックと同様に現在のスロットを1段階下の ItemObject に差し替える。
//     0回のボトルは使えず（水飲み場で補充するまで持ち続ける）。
// =====================================================================
public class ITM_Waterbottle : Item
{
    public const int MAX_CHARGES = 3;
    const float STAMINA_RATIO = 0.2f;     // スタミナ最大値の20%
    const float CELL = 10f;
    const float FIRE_RANGE = 1.5f * CELL; // 周囲1.5マス
    const int SPAWN_CELLS = 8;            // 緑ロッカーの前方マス数

    // 残り回数 0..3 に対応する ItemObject
    static readonly ItemObject[] Variants = new ItemObject[MAX_CHARGES + 1];
    static Items waterbottleType;

    // ---------------- 使用 ---------------- //
    public override bool Use(PlayerManager pm)
    {
        ItemManager itm = pm.itm;
        int slot = itm.selectedItem;
        int charges = GetCharges(itm.items[slot]);

        if (charges <= 0)
        {
            MyPlugin.Log.LogInfo("[Waterbottle] Empty — refill at a water fountain.");
            Destroy(gameObject);
            return false; // 使えない（消費もしない）
        }

        // スタミナ回復
        if (pm.plm != null)
            pm.plm.AddStamina(pm.plm.StaminaMax * STAMINA_RATIO, true);

        // 周囲の炎を消火
        int extinguished = ExtinguishAround(pm.transform.position);
        MyPlugin.Log.LogInfo($"[Waterbottle] Used ({charges} -> {charges - 1}). Extinguished {extinguished} fires.");

        // 残り回数を1つ減らす（スロットを差し替え。アイテム自体は消費しない）
        itm.SetItem(Variants[charges - 1], slot);
        Destroy(gameObject);
        return false;
    }

    static int ExtinguishAround(Vector3 origin)
    {
        int count = 0;
        foreach (FireWall fw in Object.FindObjectsOfType<FireWall>())
        {
            if (fw == null || fw.Extinguished) continue;
            Vector3 d = fw.transform.position - origin; d.y = 0f; // 水平距離（炎の高さは無視）
            if (d.magnitude > FIRE_RANGE) continue;
            fw.Extinguish();
            count++;
        }
        return count;
    }

    static int GetCharges(ItemObject io)
    {
        for (int i = 0; i < Variants.Length; i++)
            if (Variants[i] == io) return i;
        return -1;
    }

    // ---------------- 水飲み場でチャージ ---------------- //
    // WaterFountain.Clicked(int player) の後で、持っている（満タンでない）ボトルを満タンにする
    public static void FountainPostfix(int playerNumber)
    {
        try
        {
            PlayerManager pm = Singleton<CoreGameManager>.Instance.GetPlayer(playerNumber);
            if (pm == null || pm.itm == null) return;
            ItemManager itm = pm.itm;
            // 選択中のスロットを優先し、なければ満タンでない最初のボトル
            int target = -1;
            int sel = GetCharges(itm.items[itm.selectedItem]);
            if (sel >= 0 && sel < MAX_CHARGES) target = itm.selectedItem;
            else
            {
                for (int i = 0; i <= itm.maxItem; i++)
                {
                    int c = GetCharges(itm.items[i]);
                    if (c >= 0 && c < MAX_CHARGES) { target = i; break; }
                }
            }
            if (target < 0) return;
            itm.SetItem(Variants[MAX_CHARGES], target);
            MyPlugin.Log.LogInfo($"[Waterbottle] Refilled slot {target} to {MAX_CHARGES}.");
        }
        catch (System.Exception ex) { MyPlugin.Log.LogWarning("[Waterbottle] Fountain refill failed: " + ex.Message); }
    }

    // ---------------- ラウンジに生成 ---------------- //
    public static void PitstopPostfix(PitstopGameManager __instance)
    {
        try
        {
            PlayerManager pm = Singleton<CoreGameManager>.Instance.GetPlayer(0);
            if (pm == null || pm.itm == null) return;
            // すでにボトル（残り回数に関わらず）を持っているなら生成しない
            if (pm.itm.Has(waterbottleType))
            {
                MyPlugin.Log.LogInfo("[Waterbottle] Player already has a bottle — not spawning.");
                return;
            }

            EnvironmentController ec = Singleton<BaseGameManager>.Instance.Ec;
            StorageLocker locker = Object.FindObjectOfType<StorageLocker>();
            if (ec == null || locker == null) { MyPlugin.Log.LogWarning("[Waterbottle] Locker/EC not found."); return; }

            Vector3 pos;
            if (!FindSpawnPos(ec, locker, out pos)) { MyPlugin.Log.LogWarning("[Waterbottle] No valid spawn cell."); return; }

            Pickup template = ITM_PartyHat.GetPickupTemplate();
            if (template == null) return;
            Pickup pickup = Object.Instantiate(template, pos, Quaternion.identity);
            pickup.item = Variants[0]; // 最初は空(0)から。水飲み場で補充する
            pickup.free = true;
            pickup.gameObject.SetActive(true);
            if (pickup.itemSprite != null) pickup.itemSprite.sprite = Variants[0].itemSpriteLarge;
            pickup.gameObject.name = "Item_Waterbottle";
            MyPlugin.Log.LogInfo("[Waterbottle] Spawned in lounge at " + pos);
        }
        catch (System.Exception ex) { MyPlugin.Log.LogError("[Waterbottle] Spawn failed: " + ex); }
    }

    // ロッカー前方 SPAWN_CELLS マス（床が無ければ手前に詰める。前方がダメなら反対側も試す）
    static bool FindSpawnPos(EnvironmentController ec, StorageLocker locker, out Vector3 pos)
    {
        pos = Vector3.zero;
        Vector3 fwd = locker.transform.forward; fwd.y = 0f; fwd.Normalize();
        Vector3[] dirs = { fwd, -fwd };
        foreach (Vector3 dir in dirs)
        {
            for (int n = SPAWN_CELLS; n >= 1; n--)
            {
                Vector3 p = locker.transform.position + dir * CELL * n; p.y = 5f;
                Cell cell = ec.CellFromPosition(p);
                if (cell != null && !cell.Null) { pos = p; return true; }
            }
        }
        return false;
    }

    // ---------------- 登録 ---------------- //
    public static void Install(Harmony harmony)
    {
        MethodInfo fountain = AccessTools.Method(typeof(WaterFountain), "Clicked");
        if (fountain != null)
            harmony.Patch(fountain, postfix: new HarmonyMethod(typeof(ITM_Waterbottle), nameof(FountainPostfix)));
        else MyPlugin.Log.LogWarning("[Waterbottle] WaterFountain.Clicked not found");

        MethodInfo pit = AccessTools.Method(typeof(PitstopGameManager), "BeginPlay");
        if (pit != null)
            harmony.Patch(pit, postfix: new HarmonyMethod(typeof(ITM_Waterbottle), nameof(PitstopPostfix)));
        else MyPlugin.Log.LogWarning("[Waterbottle] PitstopGameManager.BeginPlay not found");
    }

    public static void Register()
    {
        Sprite spriteSmall = SpriteHelper.LoadSprite("waterbottle_64.png");
        Sprite spriteLarge = SpriteHelper.LoadSprite("waterbottle_128.png");

        GameObject prefabGo = new GameObject("Waterbottle_Item");
        Object.DontDestroyOnLoad(prefabGo);
        ITM_Waterbottle comp = prefabGo.AddComponent<ITM_Waterbottle>();

        waterbottleType = EnumExtensions.ExtendEnum<Items>("Waterbottle");

        for (int c = MAX_CHARGES; c >= 0; c--)
        {
            ItemObject item = ScriptableObject.CreateInstance<ItemObject>();
            item.name = "Waterbottle" + c;
            item.itemType = waterbottleType;
            item.item = comp;
            item.itemSpriteSmall = spriteSmall;
            item.itemSpriteLarge = spriteLarge;
            item.price = 100;
            item.addToInventory = true;
            item.nameKey = "Waterbottle_" + c;   // "(n) Waterbottle" は LocalizationPatch 側
            item.descKey = "Waterbottle_desc";
            Object.DontDestroyOnLoad(item);
            Variants[c] = item;
        }

        // 同じ itemType の4バージョンを1つのメタにまとめる（itemObjects[0] = 満タン）
        ItemMetaData meta = new ItemMetaData(MyPlugin.Instance.Info,
            new ItemObject[] { Variants[3], Variants[2], Variants[1], Variants[0] });
        meta.flags = ItemFlags.MultipleUse;
        ItemMetaStorage.Instance.Add(meta);
        MyPlugin.Log.LogInfo("Waterbottle registered (charges 0-" + MAX_CHARGES + ").");
    }
}
