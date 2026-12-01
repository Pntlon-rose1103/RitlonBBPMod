using MTM101BaldAPI;
using MTM101BaldAPI.Registers;
using UnityEngine;

// =====================================================================
// Moonstone（ムーンストーン）
//   ・Ringo が起こした停電を直すための鍵アイテム。使うことはできない（Use は false で残る）
//   ・Ringo の接触時にフロア上へ生成される（F1=1個 / F2=2個 / F3以降=3個）。マップに位置が出る
//   ・持っている間、1個につき移動速度が 15% 下がる（RingoDirector が毎フレーム反映）
//   ・Present には出ない（ExcludedNameKeys）。ジョニーの店には 999999 YTP で並ぶ（ほぼ買えない）
// =====================================================================
public class ITM_Moonstone : Item
{
    public static Items MoonstoneType;
    public static ItemObject Obj;

    public override bool Use(PlayerManager pm) { return false; }

    public static int CountHeld(PlayerManager pm)
    {
        if (pm == null || pm.itm == null || pm.itm.items == null) return 0;
        int n = 0;
        foreach (ItemObject io in pm.itm.items)
            if (io != null && io.itemType == MoonstoneType) n++;
        return n;
    }

    public static void RemoveAll(PlayerManager pm)
    {
        if (pm == null || pm.itm == null) return;
        int guard = 0;
        while (pm.itm.Has(MoonstoneType) && guard++ < 20) pm.itm.Remove(MoonstoneType);
    }

    public static void Register()
    {
        Sprite sprite = SpriteHelper.LoadSprite("MoonStone_256.png");

        GameObject prefabGo = new GameObject("Moonstone_Item");
        Object.DontDestroyOnLoad(prefabGo);
        ITM_Moonstone comp = prefabGo.AddComponent<ITM_Moonstone>();

        MoonstoneType = EnumExtensions.ExtendEnum<Items>("Moonstone");

        ItemObject item = ScriptableObject.CreateInstance<ItemObject>();
        item.name = "Moonstone";
        item.itemType = MoonstoneType;
        item.item = comp;
        item.itemSpriteSmall = sprite;
        item.itemSpriteLarge = sprite;
        item.price = 999999;        // ジョニーの店に並ぶが、ほぼ買えない値段
        item.addToInventory = true;
        item.nameKey = "Moonstone";
        item.descKey = "Moonstone_desc";
        Object.DontDestroyOnLoad(item);
        Obj = item;

        ItemMetaData meta = new ItemMetaData(MyPlugin.Instance.Info, item);
        meta.flags = ItemFlags.None;
        ItemMetaStorage.Instance.Add(meta);
        MyPlugin.Log.LogInfo("Moonstone registered.");
    }
}
