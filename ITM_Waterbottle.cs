using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using MTM101BaldAPI;
using MTM101BaldAPI.Registers;
using UnityEngine;

// =====================================================================
// Waterbottle
//   グラップリングフックと同じ「残量つき」アイテム（名前に (n) が付く）。
//   - 右クリック（アイテム使用）: 飲んでスタミナを最大値の30%回復（1.0消費）
//   - 左クリック（Interact）: 炎／燃えているエレベーターにカーソルを合わせて消火
//       炎 0.3消費 / 燃えているエレベーター 1.0消費（スタミナ回復なし）
//       （エレベーターの炎は ElevatorFireGuard が消火を検知して元の状態に戻す）
//   - 水飲み場(WaterFountain)をクリックすると、持っているボトルが 0.1 ずつチャージされる（上限 2.0）。
//   - 休憩ラウンジ(Pitstop)に来た時、プレイヤーがボトルを1本も持っていなければ
//     緑ロッカーの前方 SPAWN_CELLS マスに1本（0.0 の状態で）生成される。
//
//   実装方針:
//     残量 0.0〜2.0（0.1刻み）の21個の ItemObject を作り（同じ itemType）、使用のたびに
//     グラップリングフックと同様に現在のスロットを残量の違う ItemObject に差し替える。
//     炎には衝突判定が無いため、クリック先の炎はカメラのレイとスプライト範囲の交差で判定する。
// =====================================================================
public class ITM_Waterbottle : Item
{
    // 残量は 0.0〜2.0 を 0.1 刻みの整数（1/10 単位）で持つ: 0〜20
    public const int MAX_CHARGES = 20;   // 2.0
    const int STAMINA_COST = 10;         // スタミナ回復のみ: 1.0 消費
    const int FIRE_COST = 3;             // 炎を消火: 0.3 消費
    const int ELEVATOR_COST = 10;        // 燃えているエレベーターを消火: 1.0 消費
    const int FILL_STEP = 1;             // 水飲み場1クリックで 0.1 チャージ
    const float STAMINA_RATIO = 0.3f;    // スタミナ最大値の30%
    const float CELL = 10f;
    // 炎は触れると弾き飛ばされて狙いにくいので、狙いに猶予を持たせる
    const float AIM_PADDING = 2.5f;      // 炎のスプライト範囲を各方向にこれだけ広げて判定
    const float REACH_MULT = 1.5f;       // 届く距離を 1.5 倍に
    const float GRACE_SECONDS = 0.6f;    // 直前まで狙えていた炎を、この秒数のあいだは覚えておく
    static FireWall lastAimed;
    static float lastAimedTime = -999f;
    static float nextAimCheck;
    const int SPAWN_CELLS = 3;            // 緑ロッカーの前方マス数

    // 残量 0.0..2.0（0.1刻み = 21段階）に対応する ItemObject
    static readonly ItemObject[] Variants = new ItemObject[MAX_CHARGES + 1];
    static Items waterbottleType;

    // ---------------- 使用（右クリック＝アイテム使用）: 飲んでスタミナ回復だけ ----------------
    // 消火は左クリック（Interact）側 → ExtinguishClickPostfix。
    // 残量がコストに足りない時は何も起きず、消費もしない。
    public override bool Use(PlayerManager pm)
    {
        ItemManager itm = pm.itm;
        int slot = itm.selectedItem;
        int charges = GetCharges(itm.items[slot]);
        Destroy(gameObject); // このItem実体は使い捨て（残量はスロットのItemObjectで管理）

        if (charges < 0) return false;

        int cost = STAMINA_COST;
        if (charges < cost)
        {
            MyPlugin.Log.LogInfo($"[Waterbottle] Not enough water ({charges / 10f:0.0} < 1.0) — refill at a water fountain.");
            return false;
        }
        if (pm.plm != null)
            pm.plm.AddStamina(pm.plm.StaminaMax * STAMINA_RATIO, true);
        MyPlugin.Log.LogInfo("[Waterbottle] Restored stamina.");

        PlaySip();
        MyPlugin.Log.LogInfo($"[Waterbottle] Used ({charges / 10f:0.0} -> {(charges - cost) / 10f:0.0}).");

        // 残量を減らす（スロットを差し替え。アイテム自体は消費しない）
        itm.SetItem(Variants[charges - cost], slot);
        return false;
    }

    // ---------------- 消火（左クリック＝Interact）----------------
    // Waterbottle を選択中に、炎／燃えているエレベーターへカーソルを合わせて左クリックすると消火する。
    //   炎: 0.3消費 / 燃えているエレベーター: 1.0消費（スタミナ回復なし）。残量不足なら何も起きない。
    static FieldInfo fiClickPm = AccessTools.Field(typeof(PlayerClick), "pm");

    public static void ExtinguishClickPostfix(PlayerClick __instance)
    {
        try
        {
            if (Time.timeScale == 0f) return;
            PlayerManager pm = fiClickPm != null ? fiClickPm.GetValue(__instance) as PlayerManager : null;
            if (pm == null || pm.itm == null || pm.itm.items == null) return;

            ItemManager itm = pm.itm;
            int slot = itm.selectedItem;
            if (slot < 0 || slot >= itm.items.Length) return;
            int charges = GetCharges(itm.items[slot]);
            if (charges < 0) return; // Waterbottle を持っていない

            // 狙っている炎を 0.1 秒ごとに覚えておく（弾かれて外れた直後でも、少しの間は狙えていたことにする）
            if (Time.unscaledTime >= nextAimCheck)
            {
                nextAimCheck = Time.unscaledTime + 0.1f;
                FireWall aimed = FindClickedFire(pm);
                if (aimed != null) { lastAimed = aimed; lastAimedTime = Time.unscaledTime; }
            }

            if (!Singleton<InputManager>.Instance.GetDigitalInput("Interact", true)) return;

            FireWall target = FindClickedFire(pm);
            if (target == null && lastAimed != null && !lastAimed.Extinguished
                && Time.unscaledTime - lastAimedTime <= GRACE_SECONDS)
                target = lastAimed;
            if (target == null) return;

            ElevatorFireGuard guard = FindElevatorGuard(target);
            int cost = guard != null ? ELEVATOR_COST : FIRE_COST;
            if (charges < cost)
            {
                MyPlugin.Log.LogInfo($"[Waterbottle] Not enough water to extinguish ({charges / 10f:0.0} < {cost / 10f:0.0}).");
                return;
            }
            if (guard != null)
            {
                if (guard.fire != null && !guard.fire.Extinguished) guard.fire.Extinguish();
                if (guard.fire2 != null && !guard.fire2.Extinguished) guard.fire2.Extinguish();
                MyPlugin.Log.LogInfo("[Waterbottle] Extinguished an elevator fire.");
            }
            else
            {
                target.Extinguish();
                MyPlugin.Log.LogInfo("[Waterbottle] Extinguished a fire.");
            }

            lastAimed = null;
            PlaySip();
            itm.SetItem(Variants[charges - cost], slot);
        }
        catch (System.Exception ex) { MyPlugin.Log.LogWarning("[Waterbottle] Extinguish click failed: " + ex.Message); }
    }

    // ---------------- 消火できる炎を狙っている間は、カーソルを手にする ----------------
    // PlayerClick.PostCameraUpdate はクリック可能な物を見ている時だけ HudManager.UpdateReticle(true)（手のカーソル）を呼ぶ。
    // 炎にはコライダーが無くクリック可能物として扱われないので、その後ろで手を出す。
    static FieldInfo fiSeesClickable = AccessTools.Field(typeof(PlayerClick), "seesClickable");

    public static void ReticlePostfix(PlayerClick __instance)
    {
        try
        {
            if (Time.timeScale == 0f) return;
            PlayerManager pm = fiClickPm != null ? fiClickPm.GetValue(__instance) as PlayerManager : null;
            if (pm == null || pm.itm == null || pm.itm.items == null) return;
            if (pm.plm != null && pm.plm.Entity != null && pm.plm.Entity.InteractionDisabled) return;

            ItemManager itm = pm.itm;
            int slot = itm.selectedItem;
            if (slot < 0 || slot >= itm.items.Length) return;
            int charges = GetCharges(itm.items[slot]);
            if (charges < 0) return; // Waterbottle を持っていない

            FireWall target = FindClickedFire(pm);
            if (target == null && lastAimed != null && !lastAimed.Extinguished
                && Time.unscaledTime - lastAimedTime <= GRACE_SECONDS)
                target = lastAimed;
            if (target == null) return;

            int cost = FindElevatorGuard(target) != null ? ELEVATOR_COST : FIRE_COST;
            if (charges < cost) return; // 水が足りない時は、手にしない（押しても消せないため）

            HudManager hud = Singleton<CoreGameManager>.Instance.GetHud(pm.playerNumber);
            if (hud != null) hud.UpdateReticle(true);
            if (fiSeesClickable != null) fiSeesClickable.SetValue(__instance, true);
        }
        catch (System.Exception ex) { MyPlugin.Log.LogWarning("[Waterbottle] Reticle update failed: " + ex.Message); }
    }

    // 視線の先（クリック位置）にある炎を探す。炎にはコライダーが無いので、
    // カメラのレイと炎のスプライト範囲(Bounds)の交差で判定する（到達距離はプレイヤーのクリック距離）。
    static FireWall FindClickedFire(PlayerManager pm)
    {
        try
        {
            Transform cam = Singleton<CoreGameManager>.Instance.GetCamera(pm.playerNumber).transform;
            Ray ray = new Ray(cam.position, cam.forward);
            float reach = (pm.pc != null ? pm.pc.Reach : 10f) * REACH_MULT;

            FireWall best = null; float bestDist = float.MaxValue;
            foreach (FireWall fw in Object.FindObjectsOfType<FireWall>())
            {
                if (fw == null || fw.Extinguished) continue;
                SpriteRenderer sr = fw.GetComponentInChildren<SpriteRenderer>();
                if (sr == null || !sr.enabled) continue;
                Bounds b = sr.bounds;
                b.Expand(AIM_PADDING * 2f); // 各方向に AIM_PADDING ずつ広げる
                float d;
                if (!b.IntersectRay(ray, out d)) continue;
                if (d > reach) continue;
                if (d < bestDist) { bestDist = d; best = fw; }
            }
            return best;
        }
        catch (System.Exception ex) { MyPlugin.Log.LogWarning("[Waterbottle] Click target lookup failed: " + ex.Message); }
        return null;
    }

    // その炎が燃えているエレベーター（ElevatorFireGuard）の炎なら、そのガードを返す
    static ElevatorFireGuard FindElevatorGuard(FireWall fw)
    {
        foreach (ElevatorFireGuard g in Object.FindObjectsOfType<ElevatorFireGuard>())
            if (g != null && (g.fire == fw || g.fire2 == fw)) return g;
        return null;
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

        MethodInfo click = AccessTools.Method(typeof(PlayerClick), "Update");
        if (click != null)
            harmony.Patch(click, postfix: new HarmonyMethod(typeof(ITM_Waterbottle), nameof(ExtinguishClickPostfix)));
        else MyPlugin.Log.LogWarning("[Waterbottle] PlayerClick.Update not found");

        MethodInfo cam = AccessTools.Method(typeof(PlayerClick), "PostCameraUpdate");
        if (cam != null)
            harmony.Patch(cam, postfix: new HarmonyMethod(typeof(ITM_Waterbottle), nameof(ReticlePostfix)));
        else MyPlugin.Log.LogWarning("[Waterbottle] PlayerClick.PostCameraUpdate not found");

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
            // 表示名: "(0.0) Waterbottle" 〜 "(2.0) Waterbottle"
            LocalizationManager_GetLocalizedText_Patch.ModText[item.nameKey] =
                "(" + (c / 10f).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + ") Waterbottle";
        }

        // 同じ itemType の全バージョンを1つのメタにまとめる（itemObjects[0] = 0.0）
        ItemMetaData meta = new ItemMetaData(MyPlugin.Instance.Info, (ItemObject[])Variants.Clone());
        meta.flags = ItemFlags.MultipleUse;
        ItemMetaStorage.Instance.Add(meta);
        MyPlugin.Log.LogInfo("Waterbottle registered (0.0-2.0).");
    }
}
