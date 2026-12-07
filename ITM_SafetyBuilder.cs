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
/// ただし廊下で使った場合は、最も近い「何もない場所」に 3×3 の SafeRoom を作り、面している廊下・部屋とドアでつなぐ（ポータルポスターは出ない）。
/// SafeRoom の定義（Level Loader の "saferoom"）:
///   category = Buffer, type = Room, 床=HallFloor / 壁=ElevatorBack / 天井=ElevatorCeiling,
///   ドア=SafeRoomDoorSet, 部屋の機能=SafeRoomRoomFunction。
/// </summary>
public class ITM_SafetyBuilder : Item
{
    // Level Loader の別名 "HallFloor" / "ElevatorBack" / "ElevatorCeiling" の、実際のテクスチャ名
    const string FLOOR_TEX = "TileFloor";
    const string WALL_TEX = "ElBack";
    const string CEIL_TEX = "ElCeiling";
    const string DOORSET_NAME = "SafeRoomDoorSet";
    const string FUNCTION_NAME = "SafeRoomRoomFunction";

    static SoundObject useSound = null;

    public override bool Use(PlayerManager pm)
    {
        bool ok = UseCore(pm);
        // ポータルポスターと同じ: 成功なら audYes、失敗なら audNo
        PlaySound(ok);
        return ok;
    }

    bool UseCore(PlayerManager pm)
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

        List<IntVector2> foot1 = new List<IntVector2>();
        foot1.Add(cell.position);
        bool elev1;
        List<Door> overlap1 = DoorsTouching(foot1, out elev1);
        if (elev1)
        {
            MyPlugin.Log.LogInfo("[SafetyBuilder] Elevator door next to this cell — cannot build here.");
            return false;
        }

        RoomController room;
        try { room = CreateRoom(ec, cell.position); }
        catch (Exception ex)
        {
            MyPlugin.Log.LogError("[SafetyBuilder] CreateRoom failed: " + ex);
            return false;
        }
        if (room == null) return false;

        IntVector2 pos = cell.position;
        Direction[] ds = { Direction.North, Direction.East, Direction.South, Direction.West };

        // 失敗したときに元へ戻せるよう、触るマス（自分と4方向の隣）の状態を控えておく
        List<CellSnap> snaps = new List<CellSnap>();
        Snap(ec, pos, snaps);
        foreach (Direction d0 in ds) Snap(ec, pos + d0.ToIntVector2(), snaps);

        bool ok = false;
        int doors = 0;
        IntVector2 exitPos = pos;
        try
        {
            RemoveDoors(ec, foot1, overlap1); // 重なる窓・ドアは先に取り除く
            // 4方向すべて壁（bin 15）にして、SafetyRoom に所属させる
            CallM(ec, "SwapCell", pos, room, 15);
            // 元の部屋が「開けた部屋」だと、マスが元の開放グループ（open / openTileGroup）に残り、
            // 入った途端に元の部屋全体が地図に出てしまう。グループから外す
            DetachFromOpenGroup(ec.CellFromPosition(pos));
            // 隣のマスの、こちら側の壁も閉じる
            CallM(ec, "CloseSurroundingCells", pos);

            // 隣に廊下・部屋があるところには、ドアを付ける（中に閉じ込められないように）
            // 通行できるマス（廊下・部屋）に面した側には、必ずドアを付ける（真ん中で使えば4方向すべて）
            foreach (Direction d in ds)
            {
                IntVector2 q = pos + d.ToIntVector2();
                if (!ec.ContainsCoordinates(q)) continue;
                Cell n = ec.CellFromPosition(q);
                if (n == null || n.Null || n.room == null) continue;
                if (n.room.category == RoomCategory.Buffer) continue; // エレベーター前など
                // 失敗しても、もう1回だけやり直す（確実にドアを付けるため）
                for (int attempt = 0; attempt < 2; attempt++)
                {
                    try
                    {
                        CallM(ec, "ConnectCells", pos, d);
                        if (BuildDoor(ec, pos, d)) { if (doors == 0) exitPos = q; doors++; break; }
                    }
                    catch (Exception ex) { MyPlugin.Log.LogWarning($"[SafetyBuilder] Door {d} (try {attempt + 1}): {ex.GetType().Name}: {ex.Message}"); }
                }
            }
            MyPlugin.Log.LogInfo($"[SafetyBuilder] Single cell SafeRoom at {pos.x},{pos.z}: {doors} door(s).");
            ok = doors > 0; // ドアが1つも付かないと閉じ込められるので、失敗扱い
        }
        catch (Exception ex)
        {
            MyPlugin.Log.LogError($"[SafetyBuilder] Swap/close failed: {ex.GetType().Name}: {ex.Message}\n{ex.StackTrace}");
        }

        if (!ok)
        {
            MyPlugin.Log.LogWarning("[SafetyBuilder] Single cell build failed — rolling back (item is kept).");
            Rollback(ec, room, null, snaps);
            return false;
        }

        try
        {
            // 他のキャラクターが入れないようにする（SafeRoom の部屋の機能を、生成の完了時と同じように呼ぶ）
            FinishRoomFunctions(room);

            // 壁・ドアが変わったので、描画の最適化（カリング）の区画を更新
            Cell nc0 = ec.CellFromPosition(pos);
            if (nc0 != null && nc0.HasChunk) UpdateCulling(ec, nc0.Chunk);
        }
        catch (Exception ex)
        {
            MyPlugin.Log.LogWarning($"[SafetyBuilder] Finish (single): {ex.GetType().Name}: {ex.Message}");
        }

        try { CallM(ec, "RecalculateNavigation"); } catch { }
        RefreshMap(ec, room, snaps);
        ClearFurniture(ec, foot1, room);
        AttachGuard(ec, room, exitPos);
        AddSafeLight(ec, ec.CellFromPosition(pos), 4); // 1マスの真ん中に Caged Light（色 E9E900）

        // 1マスのときも、ポータルポスターは出さない（ドアで出入りできる）

        Destroy(gameObject);
        return true;
    }

    // ------------------------------------------------------------------ //
    //  廊下で使った場合: 最も近い「何もない場所」に 3×3 の SafeRoom を作り、面している廊下・部屋とドアでつなぐ
    // ------------------------------------------------------------------ //
    const float MID_PENALTY = 600f; // 辺の真ん中以外にドアを付ける候補に足す距離（二乗）のペナルティ
    const int HALL_SIZE = 3; // 廊下で使った場合の SafeRoom の大きさ（3×3）

    bool UseInHall(PlayerManager pm, EnvironmentController ec, Cell playerCell)
    {
        object sizeObj = DoorBurner.GetRaw(ec, "levelSize");
        if (!(sizeObj is IntVector2))
        {
            MyPlugin.Log.LogWarning("[SafetyBuilder] levelSize not found.");
            return false;
        }
        IntVector2 size = (IntVector2)sizeObj;
        const float CELL = 10f;
        int N = HALL_SIZE;

        Direction[] dirs = { Direction.North, Direction.East, Direction.South, Direction.West };
        Vector3 here = pm.transform.position;

        // 何もないマス（Null）の地図を先に作る
        bool[,] empty = new bool[size.x, size.z];
        for (int x = 0; x < size.x; x++)
            for (int z = 0; z < size.z; z++)
            {
                Cell c = ec.CellFromPosition(new IntVector2(x, z));
                empty[x, z] = c != null && c.Null;
            }

        // エレベーターのドアに触れるマスを、先に1回だけ集める（候補ごとに全ドアを探すと、とても重い）
        HashSet<long> elevCells = new HashSet<long>();
        foreach (ElevatorDoor ed in UnityEngine.Object.FindObjectsOfType<ElevatorDoor>())
        {
            if (ed == null || !ed.gameObject.scene.IsValid()) continue;
            IntVector2 ea = ed.position;
            IntVector2 eb = ea + ed.direction.ToIntVector2();
            elevCells.Add(((long)ea.x << 32) | (uint)ea.z);
            elevCells.Add(((long)eb.x << 32) | (uint)eb.z);
        }

        bool found = false;
        IntVector2 bestMin = new IntVector2(0, 0); // 3×3 の最小座標のマス
        IntVector2 bestDoorCell = new IntVector2(0, 0); // ドアを付ける、3×3 側のマス
        Direction bestDir = Direction.North; // そのマスから、つなぐ相手のマスへの向き
        float bestDist = float.MaxValue;

        for (int x0 = 0; x0 + N <= size.x; x0++)
        {
            for (int z0 = 0; z0 + N <= size.z; z0++)
            {
                bool allEmpty = true;
                for (int i = 0; i < N && allEmpty; i++)
                    for (int j = 0; j < N; j++)
                        if (!empty[x0 + i, z0 + j]) { allEmpty = false; break; }
                if (!allEmpty) continue;

                // エレベーターのドアに触れる場所は避ける
                bool elevC = false;
                for (int i = 0; i < N && !elevC; i++)
                    for (int j = 0; j < N; j++)
                        if (elevCells.Contains(((long)(x0 + i) << 32) | (uint)(z0 + j))) { elevC = true; break; }
                if (elevC) continue;

                for (int i = 0; i < N; i++)
                {
                    for (int j = 0; j < N; j++)
                    {
                        IntVector2 b = new IntVector2(x0 + i, z0 + j);
                        foreach (Direction d in dirs)
                        {
                            IntVector2 q = b + d.ToIntVector2();
                            if (q.x >= x0 && q.x < x0 + N && q.z >= z0 && q.z < z0 + N) continue; // 3×3 の内側
                            if (!ec.ContainsCoordinates(q)) continue;
                            Cell n = ec.CellFromPosition(q);
                            if (n == null || n.Null || n.room == null) continue;
                            if (n.room.category == RoomCategory.Buffer) continue; // エレベーター前など

                            Vector3 nc = n.CenterWorldPosition;
                            float dist = (new Vector3(nc.x, here.y, nc.z) - here).sqrMagnitude;
                            // ドアはなるべく、辺の真ん中のマスに付ける（真ん中の軸）。無理なら端でもよい
                            bool mid = (d == Direction.North || d == Direction.South) ? (i == N / 2) : (j == N / 2);
                            if (!mid) dist += MID_PENALTY;
                            if (dist >= bestDist) continue; // すでに負けている候補は、重い判定（Crowded）をしない
                            if (Crowded(n)) dist += MID_PENALTY * 2; // ロッカー・マシーンでふさがれた側は避ける
                            if (dist < bestDist)
                            {
                                bestDist = dist; bestMin = new IntVector2(x0, z0);
                                bestDoorCell = b; bestDir = d; found = true;
                            }
                        }
                    }
                }
            }
        }

        if (!found)
        {
            MyPlugin.Log.LogInfo("[SafetyBuilder] No empty 3x3 spot next to a hall/room found.");
            return false;
        }

        RoomController room;
        try { room = CreateRoom(ec, bestMin); }
        catch (Exception ex)
        {
            MyPlugin.Log.LogError("[SafetyBuilder] CreateRoom failed: " + ex);
            return false;
        }
        if (room == null) return false;
        DoorBurner.SetRaw(room, "size", new IntVector2(N, N));
        DoorBurner.SetRaw(room, "maxSize", new IntVector2(N, N));

        int rx0 = bestMin.x, rz0 = bestMin.z;
        List<IntVector2> created = new List<IntVector2>();
        List<CellSnap> snaps = new List<CellSnap>();
        for (int i = 0; i < N; i++)
            for (int j = 0; j < N; j++)
                foreach (Direction d in dirs)
                {
                    IntVector2 q = new IntVector2(rx0 + i, rz0 + j) + d.ToIntVector2();
                    if (q.x >= rx0 && q.x < rx0 + N && q.z >= rz0 && q.z < rz0 + N) continue;
                    bool dup = false;
                    foreach (CellSnap sn in snaps) if (sn.pos.x == q.x && sn.pos.z == q.z) { dup = true; break; }
                    if (!dup) Snap(ec, q, snaps);
                }

        bool built = false;
        try
        {
            List<IntVector2> footH = new List<IntVector2>();
            for (int i = 0; i < N; i++) for (int j = 0; j < N; j++) footH.Add(new IntVector2(rx0 + i, rz0 + j));
            bool elevH;
            RemoveDoors(ec, footH, DoorsTouching(footH, out elevH)); // 重なる窓・ドアは先に取り除く
            // 3×3 のマスを作る。外周の側だけ壁（内側の境目は壁なし）
            for (int i = 0; i < N; i++)
            {
                for (int j = 0; j < N; j++)
                {
                    IntVector2 b = new IntVector2(rx0 + i, rz0 + j);
                    int bin = 0;
                    foreach (Direction d in dirs)
                    {
                        IntVector2 q = b + d.ToIntVector2();
                        bool inside = q.x >= rx0 && q.x < rx0 + N && q.z >= rz0 && q.z < rz0 + N;
                        if (!inside) bin |= 1 << (int)d;
                    }
                    CallM(ec, "CreateCell", bin, room.transform, b, room);
                    created.Add(b);
                    EnsureTile(ec, b, room);
                }
            }

            // 外周の外側にあるマス（あれば）の、こちら側の壁を閉じる（ドアにする所は除く）
            for (int i = 0; i < N; i++)
            {
                for (int j = 0; j < N; j++)
                {
                    IntVector2 b = new IntVector2(rx0 + i, rz0 + j);
                    foreach (Direction d in dirs)
                    {
                        IntVector2 q = b + d.ToIntVector2();
                        if (q.x >= rx0 && q.x < rx0 + N && q.z >= rz0 && q.z < rz0 + N) continue;
                        if (b.x == bestDoorCell.x && b.z == bestDoorCell.z && d == bestDir) continue;
                        if (!ec.ContainsCoordinates(q)) continue;
                        Cell n = ec.CellFromPosition(q);
                        if (n == null || n.Null) continue;
                        CallM(ec, "CloseCell", q, Opposite(d));
                    }
                }
            }

            // つなぐ側の壁を開けて、ドアを付ける
            CallM(ec, "ConnectCells", bestDoorCell, bestDir);
            if (!BuildDoor(ec, bestDoorCell, bestDir)) throw new InvalidOperationException("door not built");
            built = true; // ここまで成功すれば、出入りできる部屋ができている

            // 新しいマスは区画（チャンク）に属していない。属さないと、カリングが NullReference を起こすので、
            // つないだ相手のマスの区画に入れる
            try
            {
                Chunk refChunk = null;
                Cell nb = ec.CellFromPosition(bestDoorCell + bestDir.ToIntVector2());
                if (nb != null && nb.HasChunk) refChunk = nb.Chunk;
                if (refChunk == null)
                    foreach (Direction d in dirs)
                    {
                        IntVector2 q = bestDoorCell + d.ToIntVector2();
                        if (!ec.ContainsCoordinates(q)) continue;
                        Cell c2 = ec.CellFromPosition(q);
                        if (c2 != null && !c2.Null && c2.HasChunk) { refChunk = c2.Chunk; break; }
                    }
                if (refChunk != null)
                {
                    for (int i = 0; i < N; i++)
                        for (int j = 0; j < N; j++)
                        {
                            Cell nc = ec.CellFromPosition(new IntVector2(rx0 + i, rz0 + j));
                            if (nc != null && !nc.Null && !nc.HasChunk) refChunk.AddCell(nc);
                        }
                    UpdateCulling(ec, refChunk);
                }
                else MyPlugin.Log.LogWarning("[SafetyBuilder] No chunk found to attach the new cells to.");
            }
            catch (Exception ex) { MyPlugin.Log.LogWarning("[SafetyBuilder] Chunk attach: " + ex); }

            // 他のキャラクターが入れないようにする（SafeRoom の部屋の機能を、生成の完了時と同じように呼ぶ）
            FinishRoomFunctions(room);

            // 診断：各マスの状態（壁が見えない原因調べ）
            try
            {
                for (int i = 0; i < N; i++)
                    for (int j = 0; j < N; j++)
                    {
                        Cell dc = ec.CellFromPosition(new IntVector2(rx0 + i, rz0 + j));
                        if (dc == null) continue;
                        object rend = DoorBurner.GetRaw(dc, "renderers");
                        int rc = (rend is System.Collections.ICollection) ? ((System.Collections.ICollection)rend).Count : -1;
                        object tile = DoorBurner.GetRaw(dc, "tile");
                        string ts = "null";
                        if (tile is Component)
                        {
                            Renderer r0 = ((Component)tile).GetComponentInChildren<Renderer>(true);
                            ts = r0 == null ? "noRenderer" : $"enabled={r0.enabled},active={r0.gameObject.activeInHierarchy},mat={(r0.sharedMaterial != null ? r0.sharedMaterial.name : "null")}";
                        }
                        MyPlugin.Log.LogInfo($"[SafetyBuilder] diag cell {rx0 + i},{rz0 + j}: null={dc.Null}, constBin={dc.ConstBin}, hasChunk={dc.HasChunk}, tileLoaded={DoorBurner.GetRaw(dc, "tileLoaded")}, renderers={rc}, tile[{ts}]");
                    }
            }
            catch (Exception ex) { MyPlugin.Log.LogWarning("[SafetyBuilder] diag: " + ex.Message); }

            // 明かり: 3×3 の真ん中に Caged Light を置く（色 E9E900）
            AddSafeLight(ec, ec.CellFromPosition(new IntVector2(rx0 + N / 2, rz0 + N / 2)), 6);
        }
        catch (Exception ex)
        {
            MyPlugin.Log.LogError($"[SafetyBuilder] Build in hall failed: {ex.GetType().Name}: {ex.Message}\n{ex.StackTrace}");
        }

        if (!built)
        {
            MyPlugin.Log.LogWarning("[SafetyBuilder] Hall build failed — rolling back (item is kept).");
            Rollback(ec, room, created, snaps);
            return false;
        }

        try { CallM(ec, "RecalculateNavigation"); } catch { }
        RefreshMap(ec, room, snaps);
        List<IntVector2> footAfter = new List<IntVector2>();
        for (int i = 0; i < N; i++) for (int j = 0; j < N; j++) footAfter.Add(new IntVector2(rx0 + i, rz0 + j));
        ClearFurniture(ec, footAfter, room);
        AttachGuard(ec, room, bestDoorCell + bestDir.ToIntVector2());

        MyPlugin.Log.LogInfo($"[SafetyBuilder] Hall mode: 3x3 SafeRoom at {bestMin.x},{bestMin.z}, door at {bestDoorCell.x},{bestDoorCell.z} toward {bestDir}. No Portal Poster.");
        Destroy(gameObject);
        return true;
    }

    /// <summary>マスの見た目（タイル）が読み込まれていなければ、読み込んで部屋の素材を当てる（EnvironmentController が読み込みを止めている場合の備え）。</summary>
    static void EnsureTile(EnvironmentController ec, IntVector2 pos, RoomController room)
    {
        try
        {
            Cell c = ec.CellFromPosition(pos);
            if (c == null || c.Null) return;
            object loaded = DoorBurner.GetRaw(c, "tileLoaded");
            if (loaded is bool && (bool)loaded) return;
            CallM(c, "LoadTile");
            object bm = DoorBurner.GetRaw(room, "baseMat");
            if (bm != null) CallM(c, "SetBase", bm);
            MyPlugin.Log.LogInfo($"[SafetyBuilder] Loaded tile manually at {pos.x},{pos.z}.");
        }
        catch (Exception ex) { MyPlugin.Log.LogWarning("[SafetyBuilder] EnsureTile: " + ex.Message); }
    }

    /// <summary>部屋の機能（SafeRoomRoomFunction）の OnGenerationFinished を呼ぶ。
    /// 中身は「外の部屋のマスからこの部屋への移動を塞ぐ」「境目に、他のキャラクターだけ止める壁を置く」など。</summary>
    static void FinishRoomFunctions(RoomController room)
    {
        try
        {
            object fn = DoorBurner.GetRaw(room, "functions");
            if (fn == null) { MyPlugin.Log.LogWarning("[SafetyBuilder] room.functions is null — NPCs may enter."); return; }
            CallM(fn, "OnGenerationFinished");
            MyPlugin.Log.LogInfo("[SafetyBuilder] Room functions finished (NPC blocking applied).");
        }
        catch (Exception ex) { MyPlugin.Log.LogWarning("[SafetyBuilder] OnGenerationFinished: " + ex); }
    }

    static void UpdateCulling(EnvironmentController ec, Chunk chunk)
    {
        try
        {
            object cm = DoorBurner.GetRaw(ec, "cullingManager");
            if (cm != null && chunk != null) CallM(cm, "UpdateChunk", chunk.Id);
        }
        catch (Exception ex) { MyPlugin.Log.LogWarning("[SafetyBuilder] UpdateChunk: " + ex.Message); }
    }

    /// <summary>マスを「開けた部屋」の開放グループから外す（SwapCell は open / openTileGroup を消さない）。</summary>
    static void DetachFromOpenGroup(Cell c)
    {
        try
        {
            if (c == null) return;
            object grp = DoorBurner.GetRaw(c, "openTileGroup");
            if (grp != null)
            {
                object list = DoorBurner.GetRaw(grp, "cells");
                if (list != null) { try { CallM(list, "Remove", c); } catch { } }
            }
            DoorBurner.SetRaw(c, "openTileGroup", null);
            DoorBurner.SetRaw(c, "open", false);
            DoorBurner.SetRaw(c, "excludeFromOpen", true);
        }
        catch (Exception ex) { MyPlugin.Log.LogWarning("[SafetyBuilder] DetachFromOpenGroup: " + ex.Message); }
    }

    /// <summary>地図を更新する。新しい部屋のマスはその場で描画し（入ってから出るのを待たない）、
    /// 壁が変わった隣のマス・元のマスは、すでに地図に出ているものだけ描き直す。</summary>
    static void RefreshMap(EnvironmentController ec, RoomController room, List<CellSnap> snaps)
    {
        try
        {
            object map = ec.map;
            if (map == null) return;
            if (room.cells != null)
                foreach (Cell c in new List<Cell>(room.cells))
                    if (c != null && !c.Null) CallM(map, "Find", c.position.x, c.position.z, c.ConstBin, room);
            foreach (CellSnap sn in snaps)
            {
                Cell c = ec.CellFromPosition(sn.pos);
                if (c == null || c.Null || c.room == null) continue;
                CallM(map, "UpdateTile", c.position.x, c.position.z, c.ConstBin, c.room);
            }
        }
        catch (Exception ex) { MyPlugin.Log.LogWarning("[SafetyBuilder] RefreshMap: " + ex.GetType().Name + ": " + ex.Message); }
    }

    /// <summary>NPC が SafeRoom の中に入ったら、ドアの外へ戻す見張り（部屋の機能だけでは防ぎきれない場合の保険）。</summary>
    static void AttachGuard(EnvironmentController ec, RoomController room, IntVector2 exitPos)
    {
        try
        {
            SafeRoomGuard g = room.gameObject.AddComponent<SafeRoomGuard>();
            g.ec = ec; g.room = room; g.exitPos = exitPos;
            // Destroy した物は、フレームの終わりまで null にならないので、数フレーム後に
            // 区画（Chunk）・マスの renderers 一覧から、消えた Renderer をまとめて外す（Chunk.Render の NullReference 対策）
            RendererSweep sw = room.gameObject.AddComponent<RendererSweep>();
            sw.ec = ec;
        }
        catch (Exception ex) { MyPlugin.Log.LogWarning("[SafetyBuilder] AttachGuard: " + ex.Message); }
    }

    // Caged Light の色（E9E900）
    static readonly Color LIGHT_COLOR = new Color(233f / 255f, 233f / 255f, 0f);

    /// <summary>マスに Caged Light（見た目の器具）を置き、色 E9E900 の光を出す。</summary>
    static void AddSafeLight(EnvironmentController ec, Cell cell, int strength)
    {
        try
        {
            if (cell == null || cell.Null) return;
            // 元の部屋の照明として登録されたままだと、その部屋の停電・消灯に巻き込まれる。外す
            foreach (RoomController r in ec.rooms)
            {
                if (r == null || r == cell.room) continue;
                object ll = DoorBurner.GetRaw(r, "lights");
                if (ll != null) { try { CallM(ll, "Remove", cell); } catch { } }
            }
            // 元の照明の器具が残っていたら取り除く（器具が二重にならないように）
            object oldCtl = DoorBurner.GetRaw(cell, "lightController");
            if (oldCtl is Component && (Component)oldCtl != null)
            {
                GameObject oldGo = ((Component)oldCtl).gameObject;
                // 消す前に、描画の一覧から外す（外さないと、その部屋で Chunk.Render が NullReferenceException になる）
                HashSet<Renderer> doomedR = new HashSet<Renderer>(oldGo.GetComponentsInChildren<Renderer>(true));
                List<IntVector2> one = new List<IntVector2>(); one.Add(cell.position);
                PurgeRenderers(ec, one, doomedR);
                UnityEngine.Object.Destroy(oldGo);
            }
            CallM(ec, "GenerateLight", cell, LIGHT_COLOR, strength);
        }
        catch (Exception ex) { MyPlugin.Log.LogWarning($"[SafetyBuilder] Light: {ex.GetType().Name}: {ex.Message}"); return; }

        try
        {
            LightController pre = null, any = null;
            List<string> names = new List<string>();
            foreach (LightController lc in Resources.FindObjectsOfTypeAll<LightController>())
            {
                if (lc == null || lc.gameObject.scene.IsValid()) continue; // アセット側（プレハブ）だけ
                if (any == null) any = lc;
                names.Add(lc.gameObject.name);
                // Caged Light は存在しない（ログで確認済み）。見た目が気に入っているので、LightBulbTestLight を使う
                if (pre == null && lc.gameObject.name == "LightBulbTestLight") pre = lc;
            }
            if (pre == null)
            {
                MyPlugin.Log.LogWarning("[SafetyBuilder] LightBulbTestLight prefab not found. LightController prefabs: " + string.Join(", ", names.ToArray()));
                pre = any;
            }
            if (pre == null) return;
            Transform t = UnityEngine.Object.Instantiate(pre.transform, cell.ObjectBase);
            t.gameObject.SetActive(true);
            cell.AssignLightController(t);
            MyPlugin.Log.LogInfo($"[SafetyBuilder] Light fixture '{pre.gameObject.name}' placed at {cell.position.x},{cell.position.z}.");
        }
        catch (Exception ex) { MyPlugin.Log.LogWarning($"[SafetyBuilder] Light fixture: {ex.GetType().Name}: {ex.Message}"); }
    }

    struct CellSnap { public IntVector2 pos; public int bin; public RoomController room; }

    static void Snap(EnvironmentController ec, IntVector2 p, List<CellSnap> list)
    {
        if (!ec.ContainsCoordinates(p)) return;
        Cell c = ec.CellFromPosition(p);
        if (c == null || c.Null || c.room == null) return;
        CellSnap s; s.pos = p; s.bin = c.ConstBin; s.room = c.room;
        list.Add(s);
    }

    /// <summary>作りかけの SafeRoom を取り消す。作ったマスは消し、触った既存マスは控えの状態（壁・所属）に戻す。</summary>
    static void Rollback(EnvironmentController ec, RoomController room, List<IntVector2> created, List<CellSnap> snaps)
    {
        try
        {
            if (created != null)
                foreach (IntVector2 p in created)
                {
                    Cell c = ec.CellFromPosition(p);
                    if (c != null && !c.Null && c.room == room) CallM(ec, "DestroyCell", c);
                }
            foreach (CellSnap s in snaps)
            {
                Cell c = ec.CellFromPosition(s.pos);
                if (c == null || c.Null) continue;
                if (c.room != s.room) CallM(ec, "SwapCell", s.pos, s.room, s.bin);
                else if (c.ConstBin != s.bin) CallM(ec, "CreateCell", s.bin, s.room.transform, s.pos, s.room);
            }
        }
        catch (Exception ex) { MyPlugin.Log.LogWarning("[SafetyBuilder] Rollback cells: " + ex.GetType().Name + ": " + ex.Message); }
        try { ec.rooms.Remove(room); if (room != null) UnityEngine.Object.Destroy(room.gameObject); }
        catch (Exception ex) { MyPlugin.Log.LogWarning("[SafetyBuilder] Rollback room: " + ex.Message); }
        try { CallM(ec, "RecalculateNavigation"); } catch { }
    }

    // ------------------------------------------------------------------ //
    //  既存のドア・窓・エレベーターとの重なり対策
    // ------------------------------------------------------------------ //
    static bool InFoot(List<IntVector2> foot, IntVector2 p)
    {
        foreach (IntVector2 f in foot) if (f.x == p.x && f.z == p.z) return true;
        return false;
    }

    /// <summary>範囲の辺にかかるドア類を集める。エレベーターのドアがあれば blocked = true。</summary>
    static List<Door> DoorsTouching(List<IntVector2> foot, out bool blocked)
    {
        blocked = false;
        List<Door> hit = new List<Door>();
        foreach (Door dr in UnityEngine.Object.FindObjectsOfType<Door>())
        {
            if (dr == null || !dr.gameObject.scene.IsValid()) continue;
            IntVector2 a = dr.position;
            IntVector2 b = a + dr.direction.ToIntVector2();
            if (!InFoot(foot, a) && !InFoot(foot, b)) continue;
            if (dr is ElevatorDoor) { blocked = true; continue; }
            hit.Add(dr);
        }
        return hit;
    }

    static void RemoveDoors(EnvironmentController ec, List<IntVector2> foot, List<Door> doors)
    {
        // 消す前に、描画の一覧から外す（残すと Chunk.Render で NullReferenceException になる）
        HashSet<Renderer> doomed = new HashSet<Renderer>();
        foreach (Door dr in doors)
            if (dr != null) foreach (Renderer r in dr.GetComponentsInChildren<Renderer>(true)) doomed.Add(r);
        if (doomed.Count > 0) PurgeRenderers(ec, foot, doomed);
        foreach (Door dr in doors)
        {
            if (dr == null) continue;
            MyPlugin.Log.LogInfo($"[SafetyBuilder] Removed {dr.GetType().Name} at {dr.position.x},{dr.position.z} {dr.direction} (overlap).");
            UnityEngine.Object.Destroy(dr.gameObject);
        }
    }

    /// <summary>ロッカー・ノートマシーンなど、物でふさがっているマスか。</summary>
    static bool Crowded(Cell n)
    {
        if (n == null) return false;
        try { if (n.HasAnyAllCoverage) return true; } catch { }
        try { object f = DoorBurner.GetRaw(n, "fullCoverage"); if (f is bool && (bool)f) return true; } catch { }
        return false;
    }

    // ------------------------------------------------------------------ //
    //  SafeRoom の周りの椅子・机・ロッカーを消す
    // ------------------------------------------------------------------ //
    const float FURNITURE_MARGIN_CELLS = 1f; // 部屋の外へ、このセル数ぶん広げた範囲を対象にする
    static readonly string[] FURNITURE_NAMES = { "chair", "desk", "locker" };

    static bool IsFurniture(Transform t)
    {
        string n = t.name.ToLowerInvariant();
        foreach (string k in FURNITURE_NAMES) if (n.Contains(k)) return true;
        return t.GetComponent<HideableLocker>() != null || t.GetComponent<StorageLocker>() != null;
    }

    /// <summary>部屋（foot）+ 1セルの範囲にある、椅子・机・赤青ロッカーを消す。</summary>
    static void ClearFurniture(EnvironmentController ec, List<IntVector2> foot, RoomController room)
    {
        try
        {
            // 範囲は、部屋のマスの「実際のワールド座標」から求める（セル番号×10 と決め打ちしない）
            const float HALF = 5f; // マスの半分の大きさ
            float x0 = float.MaxValue, z0 = float.MaxValue, x1 = float.MinValue, z1 = float.MinValue;
            foreach (IntVector2 f in foot)
            {
                Cell c = ec.CellFromPosition(f);
                if (c == null || c.Null) continue;
                Vector3 w = c.CenterWorldPosition;
                if (w.x - HALF < x0) x0 = w.x - HALF; if (w.x + HALF > x1) x1 = w.x + HALF;
                if (w.z - HALF < z0) z0 = w.z - HALF; if (w.z + HALF > z1) z1 = w.z + HALF;
            }
            if (x0 > x1 || z0 > z1) { MyPlugin.Log.LogWarning("[SafetyBuilder] ClearFurniture: room cells not found."); return; }
            float m = FURNITURE_MARGIN_CELLS * HALF * 2f;
            x0 -= m; x1 += m; z0 -= m; z1 += m;
            MyPlugin.Log.LogInfo($"[SafetyBuilder] Clearing chairs/desks/lockers in x {x0:0}..{x1:0}, z {z0:0}..{z1:0}.");

            List<Transform> targets = new List<Transform>();
            foreach (Transform t in UnityEngine.Object.FindObjectsOfType<Transform>())
            {
                if (t == null) continue;
                Vector3 p = t.position; // 先に、範囲外を安く捨てる（名前の取得は文字列を作るので重い）
                if (p.x < x0 || p.x > x1 || p.z < z0 || p.z > z1 || p.y < -2f || p.y > 12f) continue;
                if (!t.gameObject.scene.IsValid()) continue;
                if (!IsFurniture(t)) continue;
                if (room != null && t.IsChildOf(room.transform)) continue; // 作った SafeRoom 自身は消さない
                if (t.GetComponentInParent<RectTransform>() != null) continue; // UI（Canvas 型は UIModule 参照が要るので RectTransform で判定）
                if (t.GetComponentInParent<NPC>() != null || t.GetComponentInParent<PlayerManager>() != null) continue;
                targets.Add(t);
            }

            int removed = 0;
            HashSet<Transform> doomed = new HashSet<Transform>(targets);
            // 消す物の Renderer を、描画の区画（Chunk）とマスの一覧から先に外す。
            // 外さないと、消えた Renderer が一覧に残り、Chunk.Render で NullReferenceException になる
            HashSet<Renderer> doomedRenderers = new HashSet<Renderer>();
            foreach (Transform t in targets)
                foreach (Renderer r in t.GetComponentsInChildren<Renderer>(true)) doomedRenderers.Add(r);
            PurgeRenderers(ec, foot, doomedRenderers);
            foreach (Transform t in targets)
            {
                // 親も対象なら、親ごと消えるので、ここでは消さない
                bool parentDoomed = false;
                for (Transform a = t.parent; a != null; a = a.parent) if (doomed.Contains(a)) { parentDoomed = true; break; }
                if (parentDoomed) continue;
                MyPlugin.Log.LogInfo($"[SafetyBuilder] Removed '{t.name}' near the Safe Room at {t.position.x:0},{t.position.z:0}.");
                UnityEngine.Object.Destroy(t.gameObject);
                removed++;
            }
            if (removed > 0) MyPlugin.Log.LogInfo($"[SafetyBuilder] Removed {removed} chair/desk/locker object(s) around the Safe Room.");
        }
        catch (Exception ex) { MyPlugin.Log.LogWarning("[SafetyBuilder] ClearFurniture failed: " + ex.Message); }
    }

    /// <summary>消す Renderer（と、すでに消えた Renderer）を、部屋の周りのマスと、そのマスの Chunk の renderers 一覧から外す。
    /// 全マス・全区画を調べると重いので、範囲（foot の外側 2 マス）に絞る。</summary>
    static void PurgeRenderers(EnvironmentController ec, List<IntVector2> foot, HashSet<Renderer> doomed)
    {
        int purged = 0;
        try
        {
            int minX = int.MaxValue, minZ = int.MaxValue, maxX = int.MinValue, maxZ = int.MinValue;
            foreach (IntVector2 f in foot)
            {
                if (f.x < minX) minX = f.x; if (f.x > maxX) maxX = f.x;
                if (f.z < minZ) minZ = f.z; if (f.z > maxZ) maxZ = f.z;
            }
            const int PAD = 2;
            List<object> chunks = new List<object>();
            for (int x = minX - PAD; x <= maxX + PAD; x++)
                for (int z = minZ - PAD; z <= maxZ + PAD; z++)
                {
                    IntVector2 p = new IntVector2(x, z);
                    if (!ec.ContainsCoordinates(p)) continue;
                    Cell c = ec.CellFromPosition(p);
                    if (c == null || c.Null) continue;
                    purged += PurgeList(DoorBurner.GetRaw(c, "renderers"), doomed);
                    if (c.HasChunk && c.Chunk != null && !chunks.Contains(c.Chunk)) chunks.Add(c.Chunk);
                }
            foreach (object ch in chunks)
                purged += PurgeList(DoorBurner.GetRaw(ch, "renderers"), doomed);
        }
        catch (Exception ex) { MyPlugin.Log.LogWarning("[SafetyBuilder] PurgeRenderers: " + ex.Message); }
        MyPlugin.Log.LogInfo($"[SafetyBuilder] Purged {purged} renderer reference(s) from culling lists.");
    }

    static int PurgeList(object listObj, HashSet<Renderer> doomed)
    {
        List<Renderer> list = listObj as List<Renderer>;
        if (list == null) return 0;
        return list.RemoveAll(r => r == null || doomed.Contains(r));
    }

    static Direction Opposite(Direction d)
    {
        return (Direction)(((int)d + 2) % 4);
    }

    /// <summary>新しい SafeRoom のマスから dir 方向の壁に、普通のドアを付ける（LevelBuilder.BuildDoorPlacement と同じ手順）。</summary>
    static bool BuildDoor(EnvironmentController ec, IntVector2 pos, Direction dir)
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
            return false;
        }

        StandardDoor door = UnityEngine.Object.Instantiate(pre);
        door.gameObject.SetActive(true);
        Cell cell = ec.CellFromPosition(pos);
        CallM(ec, "SetupDoor", door, cell, dir);
        door.Initialize();
        return true;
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
        room.gameObject.SetActive(true); // 元のプレハブが非表示だと、複製も非表示になり、中のマス（壁・床）が全部出ない・当たり判定も無くなる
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

        // 診断：ec・テクスチャ一覧が入っているか（NullReference の原因調べ）
        try
        {
            object ecBack = DoorBurner.GetRaw(room, "ec");
            object atl = DoorBurner.GetRaw(ec, "generatedTextureAtlases");
            if (ecBack == null || atl == null)
                MyPlugin.Log.LogWarning($"[SafetyBuilder] diag: room.ec set={ecBack != null}, ec.generatedTextureAtlases present={atl != null}");
        }
        catch { }

        // マップのタイル素材（Loader の saferoom は null。落ちないよう、あれば同じ素材を使う）
        if (DoorBurner.GetRaw(room, "mapMaterial") == null)
        {
            foreach (RoomController r in ec.rooms)
            {
                if (r == null || r == room) continue;
                object mm = DoorBurner.GetRaw(r, "mapMaterial");
                if (mm != null) { DoorBurner.SetRaw(room, "mapMaterial", (mm is Material) ? new Material((Material)mm) : mm); break; }
            }
        }

        // 床テクスチャ焼きが使う Material（defaultAlphaMat / defaultAlphaPosterMap など）が空だと NullReference になる。
        // 他の部屋から、空の Material 項目を埋める
        FillMaterialFields(room, ec);

        // ドア素材（SafeRoomDoorSet）
        StandardDoorMats mats = FindDoorMats();
        if (mats != null) DoorBurner.SetRaw(room, "doorMats", mats);

        // 床・壁・天井のテクスチャを焼く。ドア素材があれば、ドア用テクスチャも作る
        bool atlasOk = false;
        if (mats != null)
        {
            try { CallM(room, "GenerateTextureAtlas"); atlasOk = true; }
            catch (Exception ex) { MyPlugin.Log.LogWarning("[SafetyBuilder] GenerateTextureAtlas(+door) failed, falling back: " + ex); }
        }
        if (!atlasOk)
        {
            CallM(room, "GenerateTextureAtlas", 256);
            // ドア素材が作れなかったときは、他の部屋の生成済みドア素材を借りる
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

        try { AttachFunctionContainer(room); }
        catch (Exception ex) { MyPlugin.Log.LogWarning("[SafetyBuilder] AttachFunctionContainer failed: " + ex); }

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

    static SoundObject noSound = null;
    static bool soundsLoaded = false;

    static void PlaySound(bool success)
    {
        try
        {
            if (!soundsLoaded)
            {
                foreach (ItemObject io in Resources.FindObjectsOfTypeAll<ItemObject>())
                {
                    if (io.itemType != Items.PortalPoster || io.item == null) continue;
                    ITM_PortalPoster pp = io.item as ITM_PortalPoster;
                    if (pp == null) break;
                    BindingFlags bf = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance;
                    FieldInfo fy = typeof(ITM_PortalPoster).GetField("audYes", bf);
                    FieldInfo fn = typeof(ITM_PortalPoster).GetField("audNo", bf);
                    if (fy != null) useSound = fy.GetValue(pp) as SoundObject;
                    if (fn != null) noSound = fn.GetValue(pp) as SoundObject;
                    soundsLoaded = true;
                    break;
                }
            }
            SoundObject snd = success ? useSound : noSound;
            if (snd != null)
                Singleton<CoreGameManager>.Instance.audMan.PlaySingle(snd);
        }
        catch { }
    }

    // ------------------------------------------------------------------ //
    //  検索・反射ヘルパー
    // ------------------------------------------------------------------ //
    static readonly Dictionary<string, Texture2D> texCache = new Dictionary<string, Texture2D>();

    static Texture2D FindTexture(string name)
    {
        Texture2D cached;
        if (texCache.TryGetValue(name, out cached) && cached != null) return cached; // 2回目以降は、全テクスチャの検索をしない
        Texture2D found = FindTextureSlow(name);
        if (found != null) texCache[name] = found;
        return found;
    }

    static Texture2D FindTextureSlow(string name)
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

    static void FillMaterialFields(RoomController room, EnvironmentController ec)
    {
        try
        {
            foreach (FieldInfo f in typeof(RoomController).GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            {
                if (f.FieldType != typeof(Material)) continue;
                if ((Material)f.GetValue(room) != null) continue;
                foreach (RoomController r in ec.rooms)
                {
                    if (r == null || r == room) continue;
                    Material m = (Material)f.GetValue(r);
                    if (m == null) continue;
                    f.SetValue(room, new Material(m)); // 共有すると、元の部屋の見た目まで変わるので、複製する
                    MyPlugin.Log.LogInfo("[SafetyBuilder] Filled empty Material field: " + f.Name);
                    break;
                }
            }
        }
        catch (Exception ex) { MyPlugin.Log.LogWarning("[SafetyBuilder] FillMaterialFields: " + ex.Message); }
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
                catch (TargetInvocationException e)
                {
                    if (e.InnerException == null) throw;
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e.InnerException).Throw(); // 元のスタックトレースを残す
                    throw;
                }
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

/// <summary>Safety Builder の SafeRoom の見張り。NPC が部屋に近づく（部屋の外周から一定の幅の中に入る）と、外へ押し戻す。
/// 部屋の中まで入ってしまった場合も、同じく外へ出す。</summary>
public class SafeRoomGuard : MonoBehaviour
{
    public EnvironmentController ec;
    public RoomController room;
    public IntVector2 exitPos;
    const float MARGIN = 1.5f; // 部屋の外周からこの幅までは、NPC を近づけない
    const float HALF = 5f;     // マスの半分の大きさ
    static int logged;

    void Update()
    {
        if (ec == null || room == null) { Destroy(this); return; }
        try
        {
            float minX = float.MaxValue, maxX = float.MinValue, minZ = float.MaxValue, maxZ = float.MinValue;
            foreach (Cell c in room.cells)
            {
                if (c == null || c.Null) continue;
                Vector3 p = c.CenterWorldPosition;
                if (p.x - HALF < minX) minX = p.x - HALF;
                if (p.x + HALF > maxX) maxX = p.x + HALF;
                if (p.z - HALF < minZ) minZ = p.z - HALF;
                if (p.z + HALF > maxZ) maxZ = p.z + HALF;
            }
            if (minX > maxX) return;
            minX -= MARGIN; maxX += MARGIN; minZ -= MARGIN; maxZ += MARGIN;

            foreach (NPC n in ec.Npcs.ToArray())
            {
                if (n == null) continue;
                Entity e = n.Navigator != null ? n.Navigator.Entity : n.GetComponent<Entity>();
                if (e == null) continue;
                Vector3 p = e.transform.position;
                if (p.x <= minX || p.x >= maxX || p.z <= minZ || p.z >= maxZ) continue;

                // いちばん近い外周の面の、すこし外へ出す
                float dl = p.x - minX, dr = maxX - p.x, db = p.z - minZ, dt = maxZ - p.z;
                float m = Mathf.Min(Mathf.Min(dl, dr), Mathf.Min(db, dt));
                Vector3 np = p;
                if (m == dl) np.x = minX - 0.2f;
                else if (m == dr) np.x = maxX + 0.2f;
                else if (m == db) np.z = minZ - 0.2f;
                else np.z = maxZ + 0.2f;

                // 部屋の中に入っていた場合は、押し出し先が壁の外とは限らないので、ドアの外のマスへ移す
                Cell inCell = ec.CellFromPosition(p);
                if (inCell != null && !inCell.Null && inCell.room == room)
                {
                    Cell dest = ec.CellFromPosition(exitPos);
                    if (dest != null && !dest.Null) np = dest.CenterWorldPosition;
                }
                e.Teleport(np);
                if (logged < 5) { logged++; MyPlugin.Log.LogInfo("[SafetyBuilder] NPC " + n.name + " kept away from the Safe Room."); }
            }
        }
        catch (Exception ex) { MyPlugin.Log.LogWarning("[SafetyBuilder] Guard: " + ex.Message); enabled = false; }
    }
}


/// <summary>
/// SafeRoom を作った数フレーム後と、少し後にもう一度、すべての Chunk とマスの renderers 一覧から
/// 消えた（null になった）Renderer を取り除く。
/// 椅子・机・窓・元の照明器具などを Destroy すると、一覧に null が残り、Chunk.Render で例外が出るため。
/// </summary>
public class RendererSweep : MonoBehaviour
{
    public EnvironmentController ec;
    static readonly FieldInfo fiCellRend = typeof(Cell).GetField("renderers", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
    static readonly FieldInfo fiChunkRend = typeof(Chunk).GetField("renderers", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
    static readonly FieldInfo fiChunks = typeof(CullingManager).GetField("allChunks", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
    int frames = 0;
    int pass = 0;
    float timer = 0f;

    void Update()
    {
        frames++;
        timer += Time.deltaTime;
        if (pass == 0 && frames >= 3) { Sweep(); pass = 1; }
        else if (pass == 1 && timer >= 2f) { Sweep(); Destroy(this); }
    }

    void Sweep()
    {
        int removed = 0;
        try
        {
            if (ec == null) return;
            if (fiCellRend != null)
                foreach (Cell c in ec.AllCells())
                {
                    if (c == null) continue;
                    List<Renderer> l = fiCellRend.GetValue(c) as List<Renderer>;
                    if (l != null) removed += l.RemoveAll(r => r == null);
                }
            object cmObj = DoorBurner.GetRaw(ec, "cullingManager");
            if (cmObj != null && fiChunks != null && fiChunkRend != null)
            {
                // allChunks（部屋の区画を含む）と、廊下の区画（hallChunk の配列）の両方
                System.Collections.IEnumerable[] sources = {
                    fiChunks.GetValue(cmObj) as System.Collections.IEnumerable,
                    DoorBurner.GetRaw(cmObj, "hallChunk") as System.Collections.IEnumerable };
                foreach (System.Collections.IEnumerable en in sources)
                {
                    if (en == null) continue;
                    foreach (object o in en)
                    {
                        Chunk ch = o as Chunk;
                        if (ch == null) continue;
                        List<Renderer> l = fiChunkRend.GetValue(ch) as List<Renderer>;
                        if (l != null) removed += l.RemoveAll(r => r == null);
                    }
                }
            }
        }
        catch (Exception ex) { MyPlugin.Log.LogWarning("[SafetyBuilder] RendererSweep: " + ex.Message); }
        if (removed > 0) MyPlugin.Log.LogInfo($"[SafetyBuilder] Swept {removed} destroyed renderer reference(s).");
    }
}
