using HarmonyLib;
using System.Reflection;
using UnityEngine;

// =====================================================================
// Filled Map の持ち越し
//   フロア攻略中に Filled Map（Items.Map）を手に入れ、そのフロアを攻略できた場合、
//   次の休憩ラウンジ（Johnny の店）で Filled Map を「購入済み（Sold）」にし、
//   その次のフロアがマップが埋まった状態で始まるようにする。
//   ・手に入れた時点（拾う・買う・Present 等の入手経路を問わない）でフラグを立てる
//   ・フロアをやり直す（MainGameManager.BeginPlay）とフラグは消える＝攻略できた時だけ有効
//   ・アイテム自体は消費しない（そのまま使える）
//   バニラの「購入済み」と同じ状態にする:
//     CoreGameManager.levelMapHasBeenPurchasedFor = nextLevel / saveMapPurchased = true、
//     店の Map の商品を非表示にして値札を "Sold" にする
// =====================================================================
public static class FilledMapCarryOver
{
    static bool obtainedThisFloor;

    static readonly FieldInfo fiPurchasedFor = AccessTools.Field(typeof(CoreGameManager), "levelMapHasBeenPurchasedFor");
    static readonly FieldInfo fiNextLevel = AccessTools.Field(typeof(CoreGameManager), "nextLevel");
    static readonly FieldInfo fiSaveMapPurchased = AccessTools.Field(typeof(CoreGameManager), "saveMapPurchased");
    static readonly FieldInfo fiMapPickup = AccessTools.Field(typeof(StoreRoomFunction), "mapPickup");
    static readonly FieldInfo fiMapTag = AccessTools.Field(typeof(StoreRoomFunction), "mapTag");
    static readonly FieldInfo fiInGameMode = AccessTools.Field(typeof(StoreRoomFunction), "inGameMode");

    public static void Install(Harmony harmony)
    {
        // 入手: ItemManager.AddItem の全オーバーロード（第1引数が ItemObject）
        foreach (MethodInfo m in AccessTools.GetDeclaredMethods(typeof(ItemManager)))
        {
            if (m.Name != "AddItem") continue;
            var ps = m.GetParameters();
            if (ps.Length == 0 || ps[0].ParameterType != typeof(ItemObject)) continue;
            string post = m.ReturnType == typeof(bool) ? nameof(AddItemPostfix) : nameof(AddItemPostfixVoid);
            harmony.Patch(m, postfix: new HarmonyMethod(typeof(FilledMapCarryOver), post));
        }

        MethodInfo mainBegin = AccessTools.Method(typeof(MainGameManager), "BeginPlay");
        if (mainBegin != null)
            harmony.Patch(mainBegin, prefix: new HarmonyMethod(typeof(FilledMapCarryOver), nameof(FloorBeginPrefix)));
        else MyPlugin.Log.LogWarning("[FilledMap] MainGameManager.BeginPlay not found");

        MethodInfo pitBegin = AccessTools.Method(typeof(PitstopGameManager), "BeginPlay");
        if (pitBegin != null)
            harmony.Patch(pitBegin, postfix: new HarmonyMethod(typeof(FilledMapCarryOver), nameof(LoungeBeginPostfix)));
        else MyPlugin.Log.LogWarning("[FilledMap] PitstopGameManager.BeginPlay not found");
    }

    // 通常フロアで Filled Map を手に入れた（AddItem が成功した）
    // bool を返すオーバーロード用（成功した時だけ）
    public static void AddItemPostfix(ItemObject __0, bool __result) { if (__result) MarkObtained(__0); }
    // void のオーバーロード用（Harmony は void から __result を取れないため別メソッド）
    public static void AddItemPostfixVoid(ItemObject __0) { MarkObtained(__0); }

    static void MarkObtained(ItemObject __0)
    {
        try
        {
            if (__0 == null || __0.itemType != Items.Map) return;
            if (!(Singleton<BaseGameManager>.Instance is MainGameManager)) return; // ラウンジでの購入などは対象外
            obtainedThisFloor = true;
            MyPlugin.Log.LogInfo("[FilledMap] Obtained on this floor — will be carried to the next lounge if the floor is cleared.");
        }
        catch { }
    }

    // フロア開始（やり直し含む）でリセット
    public static void FloorBeginPrefix() { obtainedThisFloor = false; }

    // ラウンジ到着: 攻略できていれば Map を購入済みにする
    public static void LoungeBeginPostfix()
    {
        if (!obtainedThisFloor) return;
        obtainedThisFloor = false;
        try
        {
            CoreGameManager cgm = Singleton<CoreGameManager>.Instance;
            if (cgm == null || fiPurchasedFor == null || fiNextLevel == null) return;

            fiPurchasedFor.SetValue(cgm, fiNextLevel.GetValue(cgm));
            if (fiSaveMapPurchased != null) fiSaveMapPurchased.SetValue(cgm, true);

            // 店の Map を購入済み表示に（バニラが「購入済み」の時に Initialize でやることと同じ）
            foreach (StoreRoomFunction store in Object.FindObjectsOfType<StoreRoomFunction>())
            {
                if (store == null) continue;
                if (fiInGameMode != null && (bool)fiInGameMode.GetValue(store)) continue; // 校内の店は対象外
                Pickup pk = fiMapPickup != null ? fiMapPickup.GetValue(store) as Pickup : null;
                PriceTag tag = fiMapTag != null ? fiMapTag.GetValue(store) as PriceTag : null;
                if (pk != null) pk.gameObject.SetActive(false);
                if (tag != null) tag.SetText(Singleton<LocalizationManager>.Instance.GetLocalizedText("TAG_Sold"));
            }
            MyPlugin.Log.LogInfo("[FilledMap] Map marked as purchased for the next floor.");
        }
        catch (System.Exception ex) { MyPlugin.Log.LogError("[FilledMap] Carry-over failed: " + ex.Message); }
    }
}
