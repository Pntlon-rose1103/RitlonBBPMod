using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using MTM101BaldAPI;
using MTM101BaldAPI.Registers;
using UnityEngine;

// =====================================================================
// Waterbottle
//   グラップリングフックと同じ「残量つき」アイテム（名前に (n) が付く）。
//   - 使用すると: スタミナを最大値の20%回復し、周囲 FIRE_RANGE の炎（FireWall）を消火する。
//                 ドア／エレベーターの炎も FireWall なので同時に消える
//                 （エレベーターは ElevatorFireGuard が消火を検知して元の状態に戻す）。
//   - 水飲み場(WaterFountain)をクリックすると、持っているボトルが 3 回分まで満タンになる。
//   - 休憩ラウンジ(Pitstop)に来た時、プレイヤーがボトルを1本も持っていなければ
//     緑ロッカーの前方 SPAWN_CELLS マスに1本（0.0 の状態で）生成される。
//
//   実装方針:
//     残り回数 0〜3 の4つの ItemObject を作り（同じ itemType）、使用のたびに
//     グラップリングフックと同様に現在のスロットを1段階下の ItemObject に差し替える。
//     0回のボトルは使えず（水飲み場で補充するまで持ち続ける）。
// =====================================================================
public class ITM_Waterbottle : Item
{
    // 残量は 0.0〜3.0 を 0.1 刻みの整数（1/10 単位）で持つ: 0〜30
    public const int MAX_CHARGES = 30;   // 3.0
    const int USE_COST = 10;             // 1回の使用で 1.0 消費
    const int FIRE_COST = 1;             // 炎1個の消火で追加 0.1 消費
    const int ELEVATOR_COST = 8;         // エレベーターの消火で追加 0.8 消費
    const int FILL_STEP = 1;             // 水飲み場1クリックで 0.1 チャージ
    const float STAMINA_RATIO = 0.2f;     // スタミナ最大値の20%
    const float CELL = 10f;
    const float FIRE_RANGE = 1.5f * CELL; // 周囲1.5マス
    const int SPAWN_CELLS = 3;            // 緑ロッカーの前方マス数

    // 残量 0.0..3.0（0.1刻み = 31段階）に対応する ItemObject
    static readonly ItemObject[] Variants = new ItemObject[MAX_CHARGES + 1];
    static Items waterbottleType;

    // ---------------- 使用 ---------------- //
    public override bool Use(PlayerManager pm)
    {
        ItemManager itm = pm.itm;
        int slot = itm.selectedItem;
        int charges = GetCharges(itm.items[slot]);

        if (charges < USE_COST)
        {
            MyPlugin.Log.LogInfo($"[Waterbottle] Not enough water ({charges / 10f:0.0} < 1.0) — refill at a water fountain.");
            Destroy(gameObject);
            return false; // 使えない（消費もしない）
        }

        // 水飲み場と同じ飲む音を鳴らす
        PlaySip();

        // スタミナ回復
        if (pm.plm != null)
            pm.plm.AddStamina(pm.plm.StaminaMax * STAMINA_RATIO, true);

        // 周囲の炎を調べる。消火には追加コストがかかる:
        //   通常の炎: 1個につき 0.1 / エレベーターの炎: 0.8（炎の個数には数えない）
        // 追加コストを払いきれない（残量が足りない）場合は、消火せずスタミナ回復だけ行う。
        List<FireWall> normalFires = new List<FireWall>();
        List<ElevatorFireGuard> elevators = new List<ElevatorFireGuard>();
        CollectFires(pm.transform.position, normalFires, elevators);

        int extra = normalFires.Count * FIRE_COST + elevators.Count * ELEVATOR_COST;
        int remaining = charges - USE_COST;
        int cost = USE_COST;
        int extinguished = 0;
        if (extra > 0 && remaining >= extra)
        {
            foreach (FireWall fw in normalFires) { fw.Extinguish(); extinguished++; }
            foreach (ElevatorFireGuard g in elevators)
            {
                if (g.fire != null && !g.fire.Extinguished) g.fire.Extinguish();
                if (g.fire2 != null && !g.fire2.Extinguished) g.fire2.Extinguish();
                extinguished++;
            }
            cost += extra;
        }
        else if (extra > 0)
            MyPlugin.Log.LogInfo($"[Waterbottle] Not enough water to extinguish (need extra {extra / 10f:0.0}, have {remaining / 10f:0.0}) — stamina only.");

        MyPlugin.Log.LogInfo($"[Waterbottle] Used ({charges / 10f:0.0} -> {(charges - cost) / 10f:0.0}). Extinguished {extinguished}.");

        // 残量を減らす（スロットを差し替え。アイテム自体は消費しない）
        itm.SetItem(Variants[charges - cost], slot);
        Destroy(gameObject);
        return false;
    }

    static SoundObject audSip;
    static bool audSipSearched;

    // WaterFountain の audSip（非公開）を借りて再生する
    static void PlaySip()
    {
        try
        {
            if (audSip == null && !audSipSearched)
            {
                audSipSearched = true;
                FieldInfo fi = AccessTools.Field(typeof(WaterFountain), "audSip");
                foreach (WaterFountain wf in Resources.FindObjectsOfTypeAll<WaterFountain>())
                {
                    SoundObject so = fi != null ? fi.GetValue(wf) as SoundObject : null;
                    if (so != null) { audSip = so; break; }
                }
                if (audSip == null) MyPlugin.Log.LogWarning("[Waterbottle] WaterFountain.audSip not found.");
            }
            if (audSip != null)
                Singleton<CoreGameManager>.Instance.audMan.PlaySingle(audSip);
        }
        catch (System.Exception ex) { MyPlugin.Log.LogWarning("[Waterbottle] Sip sound failed: " + ex.Message); }
    }

    // 範囲内の炎を集める。エレベーターの炎（ElevatorFireGuard の fire/fire2）は通常の炎と分ける
    static void CollectFires(Vector3 origin, List<FireWall> normal, List<ElevatorFireGuard> elevators)
    {
        HashSet<FireWall> elevatorFires = new HashSet<FireWall>();
        foreach (ElevatorFireGuard g in Object.FindObjectsOfType<ElevatorFireGuard>())
        {
            if (g == null) continue;
            if (g.fire != null) elevatorFires.Add(g.fire);
            if (g.fire2 != null) elevatorFires.Add(g.fire2);
            if (InRange(g.fire, origin) || InRange(g.fire2, origin)) elevators.Add(g);
        }
        foreach (FireWall fw in Object.FindObjectsOfType<FireWall>())
        {
            if (elevatorFires.Contains(fw)) continue;
            if (InRange(fw, origin)) normal.Add(fw);
        }
    }

    static bool InRange(FireWall fw, Vector3 origin)
    {
        if (fw == null || fw.Extinguished) return false;
        Vector3 d = fw.transform.position - origin; d.y = 0f; // 水平距離（炎の高さは無視）
        return d.magnitude <= FIRE_RANGE;
    }

    static int GetCharges(ItemObject io)
    {
        for (int i = 0; i < Variants.Length; i++)
            if (Variants[i] == io) return i;
        return -1;
    }

    // ---------------- 水飲み場でチャージ ---------------- //
    // WaterFountain.Clicked(int player) の後で、持っている（満タンでない）ボトルを 0.1 チャージする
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
            int now = Mathf.Min(MAX_CHARGES, GetCharges(itm.items[target]) + FILL_STEP);
            itm.SetItem(Variants[now], target);
            MyPlugin.Log.LogInfo($"[Waterbottle] Charged slot {target} to {now / 10f:0.0}.");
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
            // 緑ロッカーにしまってある場合も生成しない
            if (LockerHasBottle())
            {
                MyPlugin.Log.LogInfo("[Waterbottle] A bottle is stored in the locker — not spawning.");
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
            pickup.item = Variants[0]; // 最初は 0.0 から。水飲み場で 0.1 ずつチャージする
            pickup.free = true;
            pickup.gameObject.SetActive(true);
            if (pickup.itemSprite != null) pickup.itemSprite.sprite = Variants[0].itemSpriteLarge;
            pickup.gameObject.name = "Item_Waterbottle";
            MyPlugin.Log.LogInfo("[Waterbottle] Spawned in lounge at " + pos);
        }
        catch (System.Exception ex) { MyPlugin.Log.LogError("[Waterbottle] Spawn failed: " + ex); }
    }

    // 緑ロッカー（StorageLocker）の中身にボトルが入っているか
    static bool LockerHasBottle()
    {
        try
        {
            // CoreGameManager.currentLockerItems（ロッカー内容の保存先）
            FieldInfo fi = AccessTools.Field(typeof(CoreGameManager), "currentLockerItems");
            ItemObject[] stored = fi != null ? fi.GetValue(Singleton<CoreGameManager>.Instance) as ItemObject[] : null;
            if (stored != null)
                foreach (ItemObject io in stored)
                    if (io != null && io.itemType == waterbottleType) return true;

            // ロッカー側の Pickup も確認（生成直後でまだ同期されていない場合の保険）
            FieldInfo fiPickup = AccessTools.Field(typeof(StorageLocker), "pickup"); // 非公開
            foreach (StorageLocker lk in Object.FindObjectsOfType<StorageLocker>())
            {
                Pickup[] pickups = (lk != null && fiPickup != null) ? fiPickup.GetValue(lk) as Pickup[] : null;
                if (pickups == null) continue;
                foreach (Pickup p in pickups)
                    if (p != null && p.item != null && p.item.itemType == waterbottleType) return true;
            }
        }
        catch (System.Exception ex) { MyPlugin.Log.LogWarning("[Waterbottle] Locker check failed: " + ex.Message); }
        return false;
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

        for (int c = 0; c <= MAX_CHARGES; c++)
        {
            ItemObject item = ScriptableObject.CreateInstance<ItemObject>();
            item.name = "Waterbottle" + c;
            item.itemType = waterbottleType;
            item.item = comp;
            item.itemSpriteSmall = spriteSmall;
            item.itemSpriteLarge = spriteLarge;
            item.price = 100;
            item.addToInventory = true;
            item.nameKey = "Waterbottle_" + c;   // "(x.x) Waterbottle" は LocalizationPatch 側
            item.descKey = "Waterbottle_desc";
            Object.DontDestroyOnLoad(item);
            Variants[c] = item;
            // 表示名: "(0.0) Waterbottle" 〜 "(3.0) Waterbottle"
            LocalizationManager_GetLocalizedText_Patch.ModText[item.nameKey] =
                "(" + (c / 10f).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + ") Waterbottle";
        }

        // 同じ itemType の全バージョンを1つのメタにまとめる（itemObjects[0] = 0.0）
        ItemMetaData meta = new ItemMetaData(MyPlugin.Instance.Info, (ItemObject[])Variants.Clone());
        meta.flags = ItemFlags.MultipleUse;
        ItemMetaStorage.Instance.Add(meta);
        MyPlugin.Log.LogInfo("Waterbottle registered (0.0-3.0).");
    }
}
