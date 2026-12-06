using System;
using System.Collections.Generic;
using System.Reflection;
using MTM101BaldAPI;
using MTM101BaldAPI.Registers;
using UnityEngine;

/// <summary>
/// Safety Builder。使うと、プレイヤーがいるセル1マスが SafeRoom（Level Studio の "saferoom" と同じ
/// 見た目・同じ部屋の機能）に上書きされ、その中にポータルポスター（アイテム）が出る。
/// 4方向すべて壁で囲まれるので、出るにはポータルポスターを使う。
/// ただし廊下で使った場合は、最も近い「何もない場所」に SafeRoom を作り、面している廊下・部屋とドアでつなぐ（ポータルポスターは出ない）。
/// SafeRoom の定義（Level Loader の "saferoom"）:
///   category = Buffer, type = Room, 床=HallFloor / 壁=ElevatorBack / 天井=ElevatorCeiling,
///   ドア=SafeRoomDoorSet, 部屋の機能=SafeRoomRoomFunction。
/// </summary>
public class ITM_SafetyBuilder : Item
{
    const string FLOOR_TEX = "HallFloor";
    const string WALL_TEX = "ElevatorBack";
    const string CEIL_TEX = "ElevatorCeiling";
    const string DOORSET_NAME = "SafeRoomDoorSet";
    const string FUNCTION_NAME = "SafeRoomRoomFunction";

    static SoundObject useSound = null;

    public override bool Use(PlayerManager pm)
    {
        EnvironmentController ec = pm.ec;
        if (ec == null) return false;

        Cell cell = ec.CellFromPosition(pm.transform.position);
        if (cell == null || cell.Null) return false;

        // 廊下で使った場合は、近くの何もない場所に SafeRoom とドアを作る（ポータルポスターは出ない）
        if (cell.room != null && cell.room.type == RoomType.Hall)
            return UseInHall(pm, ec, cell);

        // ドアのあるマスは、囲うとドアだけが浮くので使えない
        if (cell.doorHere)
        {
            MyPlugin.Log.LogInfo("[SafetyBuilder] Cell has a door — cannot build here.");
            return false;
        }
        // すでに SafeRoom 系の部屋（Buffer）のマスには作らない
        if (cell.room != null && cell.room.category == RoomCategory.Buffer)
        {
            MyPlugin.Log.LogInfo("[SafetyBuilder] Already a buffer/safe room — cannot build here.");
            return false;
        }

        RoomController room;
        try { room = CreateRoom(ec, cell.position); }
        catch (Exception ex)
        {
            MyPlugin.Log.LogError($"[SafetyBuilder] CreateRoom failed: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
        if (room == null) return false;

        try
        {
            IntVector2 pos = cell.position;
            // 4方向すべて壁（bin 15）にして、SafetyRoom に所属させる
            CallM(ec, "SwapCell", pos, room, 15);
            // 隣のマスの、こちら側の壁も閉じる
            CallM(ec, "CloseSurroundingCells", pos);
        }
        catch (Exception ex)
        {
            MyPlugin.Log.LogError($"[SafetyBuilder] Swap/close failed: {ex.GetType().Name}: {ex.Message}");
        }

        try { CallM(ec, "RecalculateNavigation"); } catch { }

        SpawnPortalPoster(pm, cell);

        PlayUseSound();
        Destroy(gameObject);
        return true;
    }

    // ------------------------------------------------------------------ //
    //  廊下で使った場合: 最も近い「何もない場所」に SafeRoom を作り、面している廊下・部屋とドアでつなぐ
    // ------------------------------------------------------------------ //
    static bool UseInHall(PlayerManager pm, EnvironmentController ec, Cell playerCell)
    {
        object sizeObj = DoorBurner.GetRaw(ec, "levelSize");
        if (!(sizeObj is IntVector2))
        {
            MyPlugin.Log.LogWarning("[SafetyBuilder] levelSize not found.");
            return false;
        }
        IntVector2 size = (IntVector2)sizeObj;
        const float CELL = 10f;

        Direction[] dirs = { Direction.North, Direction.East, Direction.South, Direction.West };
        Vector3 here = pm.transform.position;

        bool found = false;
        IntVector2 bestPos = new IntVector2(0, 0);
        Direction bestDir = Direction.North; // 新しいマスから、つなぐ相手のマスへの向き
        float bestDist = float.MaxValue;

        for (int x = 0; x < size.x; x++)
        {
            for (int z = 0; z < size.z; z++)
            {
                IntVector2 p = new IntVector2(x, z);
                Cell c = ec.CellFromPosition(p);
                if (c == null || !c.Null) continue; // すでに何かある

                foreach (Direction d in dirs)
                {
                    IntVector2 q = p + d.ToIntVector2();
                    if (!ec.ContainsCoordinates(q)) continue;
                    Cell n = ec.CellFromPosition(q);
                    if (n == null || n.Null || n.room == null) continue;
                    if (n.room.category == RoomCategory.Buffer) continue; // エレベーター前など

                    Vector3 center = n.CenterWorldPosition;
                    center.x += (p.x - q.x) * CELL;
                    center.z += (p.z - q.z) * CELL;
                    float dist = (new Vector3(center.x, here.y, center.z) - here).sqrMagnitude;
                    if (dist < bestDist)
                    {
                        bestDist = dist; bestPos = p; bestDir = d; found = true;
                    }
                }
            }
        }

        if (!found)
        {
            MyPlugin.Log.LogInfo("[SafetyBuilder] No empty spot next to a hall/room found.");
            return false;
        }

        RoomController room;
        try { room = CreateRoom(ec, bestPos); }
        catch (Exception ex)
        {
            MyPlugin.Log.LogError($"[SafetyBuilder] CreateRoom failed: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
        if (room == null) return false;

        try
        {
            // 4方向すべて壁のマスを作る
            CallM(ec, "CreateCell", 15, room.transform, bestPos, room);

            // つなぐ方向以外の隣（あれば）の、こちら側の壁を閉じる
            foreach (Direction d in dirs)
            {
                if (d == bestDir) continue;
                IntVector2 q = bestPos + d.ToIntVector2();
                if (!ec.ContainsCoordinates(q)) continue;
                Cell n = ec.CellFromPosition(q);
                if (n == null || n.Null) continue;
                CallM(ec, "CloseCell", q, Opposite(d));
            }

            // つなぐ側の壁を開けて、ドアを付ける
            CallM(ec, "ConnectCells", bestPos, bestDir);
            BuildDoor(ec, bestPos, bestDir);

            // 明かり（自分のいる廊下のマスと同じ色・強さ）
            try
            {
                Cell nc = ec.CellFromPosition(bestPos);
                Color col = Color.white;
                int strength = 6;
                object lc = DoorBurner.GetRaw(playerCell, "lightColor");
                object ls = DoorBurner.GetRaw(playerCell, "lightStrength");
                if (lc is Color) col = (Color)lc;
                if (ls is int && (int)ls > 0) strength = (int)ls;
                CallM(ec, "GenerateLight", nc, col, strength);
            }
            catch (Exception ex) { MyPlugin.Log.LogWarning($"[SafetyBuilder] Light: {ex.GetType().Name}: {ex.Message}"); }
        }
        catch (Exception ex)
        {
            MyPlugin.Log.LogError($"[SafetyBuilder] Build in hall failed: {ex.GetType().Name}: {ex.Message}");
        }

        try { CallM(ec, "RecalculateNavigation"); } catch { }

        MyPlugin.Log.LogInfo($"[SafetyBuilder] Hall mode: SafeRoom at {bestPos.x},{bestPos.z}, door toward {bestDir}. No Portal Poster.");
        PlayUseSound();
        Destroy(gameObject);
        return true;
    }

    static Direction Opposite(Direction d)
    {
        return (Direction)(((int)d + 2) % 4);
    }

    /// <summary>新しい SafeRoom のマスから dir 方向の壁に、普通のドアを付ける（LevelBuilder.BuildDoorPlacement と同じ手順）。</summary>
    static void BuildDoor(EnvironmentController ec, IntVector2 pos, Direction dir)
    {
        StandardDoor pre = null;
        foreach (StandardDoor d in Resources.FindObjectsOfTypeAll<StandardDoor>())
        {
            if (d == null) continue;
            if (!d.gameObject.scene.IsValid()) { pre = d; break; } // アセット側（シーン外のプレハブ）を優先
            if (pre == null) pre = d;
        }
        if (pre == null)
        {
            MyPlugin.Log.LogWarning("[SafetyBuilder] StandardDoor prefab not found — no door built.");
            return;
        }

        StandardDoor door = UnityEngine.Object.Instantiate(pre);
        door.gameObject.SetActive(true);
        Cell cell = ec.CellFromPosition(pos);
        CallM(ec, "SetupDoor", door, cell, dir);
        door.Initialize();
    }

    // ------------------------------------------------------------------ //
    //  SafetyRoom（RoomController）を作る
    // ------------------------------------------------------------------ //
    static RoomController CreateRoom(EnvironmentController ec, IntVector2 at)
    {
        Texture2D flor = FindTexture(FLOOR_TEX);
        Texture2D wall = FindTexture(WALL_TEX);
        Texture2D ceil = FindTexture(CEIL_TEX);
        if (flor == null || wall == null || ceil == null)
        {
            MyPlugin.Log.LogWarning($"[SafetyBuilder] SafeRoom textures not found (floor={flor != null}, wall={wall != null}, ceiling={ceil != null}).");
            return null;
        }

        bool fromPrefab;
        RoomController pre = FindRoomPrefab(out fromPrefab);
        if (pre == null)
        {
            MyPlugin.Log.LogWarning("[SafetyBuilder] RoomController template not found.");
            return null;
        }

        RoomController room = UnityEngine.Object.Instantiate(pre, ec.transform);
        room.name = "SafetyRoom";
        room.transform.position = ec.transform.position;
        if (!fromPrefab)
        {
            // シーン上の部屋を複製した場合、子オブジェクト（部屋の機能など）は要らない
            for (int i = room.transform.childCount - 1; i >= 0; i--)
                UnityEngine.Object.Destroy(room.transform.GetChild(i).gameObject);
        }

        // 一覧に登録
        if (!ec.rooms.Contains(room)) ec.rooms.Add(room);

        DoorBurner.SetRaw(room, "ec", ec);
        DoorBurner.SetRaw(room, "category", RoomCategory.Buffer);
        DoorBurner.SetRaw(room, "type", RoomType.Room);
        DoorBurner.SetRaw(room, "color", Color.white);
        DoorBurner.SetRaw(room, "offLimits", true);
        DoorBurner.SetRaw(room, "florTex", flor);
        DoorBurner.SetRaw(room, "wallTex", wall);
        DoorBurner.SetRaw(room, "ceilTex", ceil);
        DoorBurner.SetRaw(room, "position", at);
        DoorBurner.SetRaw(room, "size", new IntVector2(1, 1));
        DoorBurner.SetRaw(room, "maxSize", new IntVector2(1, 1));

        // マップのタイル素材（Loader の saferoom は null。落ちないよう、あれば同じ素材を使う）
        if (DoorBurner.GetRaw(room, "mapMaterial") == null)
        {
            foreach (RoomController r in ec.rooms)
            {
                if (r == null || r == room) continue;
                object mm = DoorBurner.GetRaw(r, "mapMaterial");
                if (mm != null) { DoorBurner.SetRaw(room, "mapMaterial", mm); break; }
            }
        }

        // ドア素材（SafeRoomDoorSet）
        StandardDoorMats mats = FindDoorMats();
        if (mats != null) DoorBurner.SetRaw(room, "doorMats", mats);

        // 床・壁・天井のテクスチャを焼く。ドア素材があれば、ドア用テクスチャも作る
        if (mats != null)
            CallM(room, "GenerateTextureAtlas");
        else
        {
            CallM(room, "GenerateTextureAtlas", 256);
            // ドア素材が見つからないときは、他の部屋の生成済みドア素材を借りる
            foreach (RoomController r in ec.rooms)
            {
                if (r == null || r == room) continue;
                object shut = DoorBurner.GetRaw(r, "generatedDoorShutMaterial");
                object open = DoorBurner.GetRaw(r, "generatedDoorOpenMaterial");
                if (shut == null || open == null) continue;
                DoorBurner.SetRaw(room, "generatedDoorShutMaterial", shut);
                DoorBurner.SetRaw(room, "generatedDoorOpenMaterial", open);
                break;
            }
        }

        AttachFunctionContainer(room);

        MyPlugin.Log.LogInfo($"[SafetyBuilder] SafetyRoom created at {at.x},{at.z} (prefab={fromPrefab}, doorMats={(mats != null)}).");
        return room;
    }

    /// <summary>SafeRoom の部屋の機能（SafeRoomRoomFunction）を付ける。無ければ空のコンテナを付ける（NPC/プレイヤー側が参照するため）。</summary>
    static void AttachFunctionContainer(RoomController room)
    {
        RoomFunctionContainer pre = null;
        foreach (RoomFunctionContainer c in Resources.FindObjectsOfTypeAll<RoomFunctionContainer>())
        {
            if (c == null || c.name != FUNCTION_NAME) continue;
            if (pre == null || !c.gameObject.scene.IsValid()) pre = c; // アセット側（シーン外）を優先
            if (!c.gameObject.scene.IsValid()) break;
        }

        RoomFunctionContainer inst;
        if (pre != null)
        {
            inst = UnityEngine.Object.Instantiate(pre, room.transform);
            inst.name = FUNCTION_NAME;
        }
        else
        {
            MyPlugin.Log.LogWarning("[SafetyBuilder] SafeRoomRoomFunction not found — using an empty function container.");
            GameObject go = new GameObject("SafetyRoomFunctions");
            go.transform.SetParent(room.transform, false);
            inst = go.AddComponent<RoomFunctionContainer>();
        }
        if (DoorBurner.GetRaw(inst, "functions") == null)
            DoorBurner.SetRaw(inst, "functions", new List<RoomFunction>());

        try { inst.Initialize(room); }
        catch (Exception ex) { MyPlugin.Log.LogWarning($"[SafetyBuilder] Container Initialize: {ex.GetType().Name}: {ex.Message}"); }

        DoorBurner.SetRaw(room, "functionObject", inst.gameObject);
        DoorBurner.SetRaw(room, "functions", inst);
    }

    // ------------------------------------------------------------------ //
    //  ポータルポスターを部屋の中に出す
    // ------------------------------------------------------------------ //
    static void SpawnPortalPoster(PlayerManager pm, Cell cell)
    {
        ItemObject poster = null;
        ItemMetaData meta = ItemMetaStorage.Instance.FindByEnum(Items.PortalPoster);
        if (meta != null && meta.itemObjects != null && meta.itemObjects.Length > 0) poster = meta.itemObjects[0];
        if (poster == null)
            foreach (ItemObject io in Resources.FindObjectsOfTypeAll<ItemObject>())
                if (io != null && io.itemType == Items.PortalPoster) { poster = io; break; }
        if (poster == null)
        {
            MyPlugin.Log.LogWarning("[SafetyBuilder] Portal Poster item not found.");
            return;
        }

        Pickup template = ITM_PartyHat.GetPickupTemplate();
        if (template == null)
        {
            MyPlugin.Log.LogWarning("[SafetyBuilder] No Pickup template found — cannot spawn Portal Poster.");
            return;
        }

        Vector3 c = cell.CenterWorldPosition;
        Vector3 spawnPos = new Vector3(c.x, pm.transform.position.y, c.z);
        Pickup pickup = UnityEngine.Object.Instantiate(template, spawnPos, Quaternion.identity);
        pickup.item = poster;
        pickup.free = true;
        pickup.gameObject.SetActive(true);
        if (pickup.itemSprite != null)
            pickup.itemSprite.sprite = poster.itemSpriteLarge;
        pickup.gameObject.name = "Item_" + poster.itemType;
        MyPlugin.Log.LogInfo($"[SafetyBuilder] Portal Poster spawned at {spawnPos}.");
    }

    static void PlayUseSound()
    {
        try
        {
            if (useSound == null)
            {
                foreach (ItemObject io in Resources.FindObjectsOfTypeAll<ItemObject>())
                {
                    if (io.itemType != Items.PortalPoster || io.item == null) continue;
                    ITM_PortalPoster pp = io.item as ITM_PortalPoster;
                    if (pp == null) break;
                    FieldInfo f = typeof(ITM_PortalPoster).GetField("audYes", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance);
                    if (f != null) useSound = f.GetValue(pp) as SoundObject;
                    break;
                }
            }
            if (useSound != null)
                Singleton<CoreGameManager>.Instance.audMan.PlaySingle(useSound);
        }
        catch { }
    }

    // ------------------------------------------------------------------ //
    //  検索・反射ヘルパー
    // ------------------------------------------------------------------ //
    static Texture2D FindTexture(string name)
    {
        Texture2D fallback = null;
        foreach (Texture2D t in Resources.FindObjectsOfTypeAll<Texture2D>())
        {
            if (t == null || t.name != name) continue;
            if (t.isReadable) return t;
            if (fallback == null) fallback = t;
        }
        return fallback;
    }

    static StandardDoorMats FindDoorMats()
    {
        foreach (StandardDoorMats m in Resources.FindObjectsOfTypeAll<StandardDoorMats>())
            if (m != null && m.name == DOORSET_NAME) return m;
        return null;
    }

    /// <summary>RoomController の元にするもの。アセット（シーン外のプレハブ）を優先し、無ければシーン上の部屋。</summary>
    static RoomController FindRoomPrefab(out bool fromPrefab)
    {
        RoomController any = null;
        foreach (RoomController rc in Resources.FindObjectsOfTypeAll<RoomController>())
        {
            if (rc == null) continue;
            if (!rc.gameObject.scene.IsValid()) { fromPrefab = true; return rc; }
            if (any == null) any = rc;
        }
        fromPrefab = false;
        return any;
    }

    static object CallM(object o, string name, params object[] args)
    {
        for (Type t = o.GetType(); t != null; t = t.BaseType)
        {
            foreach (MethodInfo m in t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            {
                if (m.Name != name || m.GetParameters().Length != args.Length) continue;
                try { return m.Invoke(o, args); }
                catch (TargetInvocationException e) { throw e.InnerException ?? e; }
            }
        }
        throw new MissingMethodException(o.GetType().Name, name);
    }

    // ------------------------------------------------------------------ //
    //  登録
    // ------------------------------------------------------------------ //
    public static void Register()
    {
        Sprite spriteSmall = SpriteHelper.LoadSprite("SafetyBuilder_Small.png");
        Sprite spriteLarge = SpriteHelper.LoadSprite("SafetyBuilder_Larger.png");

        GameObject prefabGo = new GameObject("SafetyBuilder_Item");
        DontDestroyOnLoad(prefabGo);
        ITM_SafetyBuilder itemComp = prefabGo.AddComponent<ITM_SafetyBuilder>();

        ItemObject item = ScriptableObject.CreateInstance<ItemObject>();
        item.name = "SafetyBuilder";
        item.itemType = EnumExtensions.ExtendEnum<Items>("SafetyBuilder");
        item.item = itemComp;
        item.itemSpriteSmall = spriteSmall;
        item.itemSpriteLarge = spriteLarge;
        item.price = 450;
        item.addToInventory = true;
        item.nameKey = "SafetyBuilder";
        item.descKey = "SafetyBuilder_desc";

        ItemMetaData meta = new ItemMetaData(MyPlugin.Instance.Info, item);
        meta.flags = ItemFlags.None;
        ItemMetaStorage.Instance.Add(meta);

        MyPlugin.Log.LogInfo("SafetyBuilder registered.");
    }
}
