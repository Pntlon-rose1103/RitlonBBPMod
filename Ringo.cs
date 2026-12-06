using HarmonyLib;
using MTM101BaldAPI;
using MTM101BaldAPI.ObjectCreation;
using MTM101BaldAPI.Registers;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using UnityEngine;

// =====================================================================
// Ringo（リンゴ）
//   ・プレイヤーに見られていない間だけ近づいてくる（見られると止まる）
//   ・接触すると停電: 全部屋の電気とノート系マシーンが止まり、エレベーターも動かなくなる
//       （メンテナンス＝ブレーカー停電とは別管理。メンテナンスの復旧では直らない）
//   ・接触後は 10 秒プレイヤーから離れ（見られていても動く）、最寄りの普通のドアに入り、
//       入ってから 0.5 秒だけ、通常の 1/3 の速さで動いて静止する
//   ・静止した Ringo に、フロア上に生まれた Moonstone を持ってクリックして渡す（分けて渡してもOK）。規定数がそろうと復旧し、Ringo は消滅する
//       （F1=1個 / F2=2個 / F3以降=3個。持っていないと復旧しない）
// =====================================================================
public class Ringo : NPC, IClickable<int>
{
    public const float WANDER_SPEED = 14f;
    public const float SPEED = 28f;           // 近づく／離れる速さ
    public const float TOUCH_DISTANCE = 4f;   // 接触判定
    public const float RETREAT_TIME = 10f;    // 接触後に離れる秒数
    public const float INSIDE_MOVE_TIME = 0.5f; // ドアに入ってから動く秒数
    public const float INSIDE_SPEED_RATE = 1f / 3f; // 静止前のこの間は、動きを遅くする（通常の 1/3）
    public const float SCALE = 3.25f;
    // 速さは OPTIONS の設定（Ringo Speed）で倍率が掛かる
    public static float CurSpeed { get { return SPEED * ModSettings.RingoSpeedMult; } }
    public static float CurWanderSpeed { get { return WANDER_SPEED * ModSettings.RingoSpeedMult; } }

    public bool IsFrozen;
    GameObject clickObj;

    // ---- 見られている間の効果音（The Test = LookAtGuy が見られている時と同じ: audLoop をループ + audSighted を1回）----
    static SoundObject audSighted, audLoop;
    PropagatedAudioManager loopAud, rumbleAud;
    bool seenSoundOn;

    static void FindSeenSounds()
    {
        if (audSighted != null && audLoop != null) return;
        try
        {
            FieldInfo fS = AccessTools.Field(typeof(LookAtGuy), "audSighted");
            FieldInfo fL = AccessTools.Field(typeof(LookAtGuy), "audLoop");
            foreach (LookAtGuy g in Resources.FindObjectsOfTypeAll<LookAtGuy>())
            {
                if (g == null) continue;
                if (audSighted == null && fS != null) audSighted = fS.GetValue(g) as SoundObject;
                if (audLoop == null && fL != null) audLoop = fL.GetValue(g) as SoundObject;
                if (audSighted != null && audLoop != null) break;
            }
            if (audSighted == null || audLoop == null) MyPlugin.Log.LogWarning("[Ringo] The Test sounds not found.");
        }
        catch (System.Exception ex) { MyPlugin.Log.LogWarning("[Ringo] The Test sounds lookup failed: " + ex.Message); }
    }

    // ---- 再スポーン時の効果音（エンドレスモードでノートが再出現する時と同じ: Activity.audRespawn）----
    static SoundObject audRespawn;
    static void FindRespawnSound()
    {
        if (audRespawn != null) return;
        try
        {
            FieldInfo f = AccessTools.Field(typeof(Activity), "audRespawn");
            if (f == null) { MyPlugin.Log.LogWarning("[Ringo] Activity.audRespawn field not found."); return; }
            foreach (Activity act in Resources.FindObjectsOfTypeAll<Activity>())
            {
                if (act == null) continue;
                audRespawn = f.GetValue(act) as SoundObject;
                if (audRespawn != null) break;
            }
            if (audRespawn == null) MyPlugin.Log.LogWarning("[Ringo] Notebook respawn sound not found.");
        }
        catch (System.Exception ex) { MyPlugin.Log.LogWarning("[Ringo] Respawn sound lookup failed: " + ex.Message); }
    }

    // 消える前に、今いる場所で再スポーン音を鳴らす（Ringo 本体は移動するので、置き去りの一時オブジェクトで鳴らす）
    void PlayRespawnSound()
    {
        try
        {
            FindRespawnSound();
            if (audRespawn == null) return;
            GameObject go = new GameObject("RingoRespawnSound");
            go.transform.position = transform.position;
            PropagatedAudioManager a = go.AddComponent<PropagatedAudioManager>();
            a.audioDevice = go.AddComponent<AudioSource>();
            a.PlaySingle(audRespawn);
            Object.Destroy(go, 5f);
        }
        catch (System.Exception ex) { MyPlugin.Log.LogWarning("[Ringo] Respawn sound failed: " + ex.Message); }
    }

    PropagatedAudioManager MakeAud(string name)
    {
        GameObject go = new GameObject(name);
        go.transform.SetParent(transform, false);
        PropagatedAudioManager a = go.AddComponent<PropagatedAudioManager>();
        a.audioDevice = go.AddComponent<AudioSource>();
        return a;
    }

    public void SetSeenSound(bool on)
    {
        if (on == seenSoundOn) return;
        seenSoundOn = on;
        try
        {
            FindSeenSounds();
            if (loopAud == null) loopAud = MakeAud("RingoLoopAud");
            if (rumbleAud == null) rumbleAud = MakeAud("RingoRumbleAud");
            if (on)
            {
                loopAud.SetLoop(true);
                loopAud.maintainLoop = true;
                if (audLoop != null) loopAud.QueueAudio(audLoop);
                if (audSighted != null) rumbleAud.PlaySingle(audSighted);
            }
            else
            {
                loopAud.FlushQueue(true);
            }
        }
        catch (System.Exception ex) { MyPlugin.Log.LogWarning("[Ringo] Seen sound failed: " + ex.Message); }
    }

    public override void Initialize()
    {
        base.Initialize();
        IsFrozen = false;
        RingoDirector.Get(ec);
        SetMoveSpeed(CurWanderSpeed);
        behaviorStateMachine.ChangeState(new RingoState_Wander(this)); // 最初は適当に徘徊し、プレイヤーを見つけたら追跡へ
    }

    public void SetMoveSpeed(float speed)
    {
        navigator.SetSpeed(speed);
        navigator.maxSpeed = speed;
    }

    // 接触：停電を起こして逃走開始
    public bool IsSquished
    {
        get
        {
            Entity ent = GetComponent<Entity>();
            return ent != null && ent.Squished;
        }
    }

    public void OnTouch()
    {
        if (IsSquished) { RespawnRandomly(); return; } // 潰れている間は停電させず、触れると消えてどこかに再スポーンする
        if (RingoDirector.BlackoutActive) return;
        RingoDirector dir = RingoDirector.Get(ec);
        dir.Begin(this);
        behaviorStateMachine.ChangeState(new RingoState_Retreat(this));
    }

    // 潰れた Ringo に触れた時：潰れを解除して、プレイヤーから離れたランダムな場所へ移し、徘徊からやり直す
    const float RESPAWN_MIN_DISTANCE = 60f;
    public void RespawnRandomly()
    {
        Entity ent = GetComponent<Entity>();
        if (ent == null) return;
        PlayRespawnSound(); // 消える前に鳴らす
        Vector3 playerPos = Singleton<CoreGameManager>.Instance != null ? Singleton<CoreGameManager>.Instance.GetPlayer(0).transform.position : Vector3.zero;
        Cell cell = null;
        for (int i = 0; i < 40; i++)
        {
            Cell c = ec.RandomCell(false, false, true);
            if (c == null) continue;
            cell = c;
            if ((c.CenterWorldPosition - playerPos).magnitude >= RESPAWN_MIN_DISTANCE) break; // なるべく離れた場所
        }
        if (cell == null) return;
        try { if (ent.Squished) ent.Unsquish(); } catch (System.Exception ex) { MyPlugin.Log.LogWarning("[Ringo] Unsquish failed: " + ex.Message); }
        ent.Teleport(cell.CenterWorldPosition);
        behaviorStateMachine.ChangeState(new RingoState_Wander(this));
        MyPlugin.Log.LogInfo($"[Ringo] Touched while squished. Respawned at {cell.CenterWorldPosition}.");
    }

    // 静止中だけクリックできるコライダーを付ける
    public void SetClickable(bool on)
    {
        IsFrozen = on;
        if (clickObj == null)
        {
            clickObj = new GameObject("RingoClick");
            clickObj.transform.SetParent(transform, false);
            int layer = LoungeGirl.PickClickLayer();
            if (layer >= 0) clickObj.layer = layer;
            CapsuleCollider cap = clickObj.AddComponent<CapsuleCollider>();
            cap.radius = 3f; cap.height = 10f; cap.isTrigger = true;
            clickObj.AddComponent<RingoClickRelay>().ringo = this;
        }
        clickObj.SetActive(on);
    }

    // ---- クリックで Moonstone を渡す ----
    public void Clicked(int player)
    {
        if (!IsFrozen) return;
        PlayerManager pm = Singleton<CoreGameManager>.Instance.GetPlayer(player);
        RingoDirector dir = RingoDirector.Instance;
        if (pm == null || dir == null || !dir.Blackout) return;

        int held = ITM_Moonstone.CountHeld(pm);
        if (held <= 0)
        {
            MyPlugin.Log.LogInfo($"[Ringo] No Moonstones held ({dir.Delivered}/{dir.StoneTotal} delivered).");
            return;
        }
        // 持っている分だけ渡せる（何回かに分けてもOK）。規定数に達したら復旧
        ITM_Moonstone.RemoveAll(pm);
        dir.Delivered += held;
        MyPlugin.Log.LogInfo($"[Ringo] Received {held} Moonstone(s) ({dir.Delivered}/{dir.StoneTotal}).");
        if (dir.Delivered < dir.StoneTotal) return;
        dir.Restore();
        // 復旧したら Ringo は消滅する
        IsFrozen = false;
        if (clickObj != null) clickObj.SetActive(false);
        MyPlugin.Log.LogInfo("[Ringo] Returned all Moonstones. Ringo vanishes.");
        if (ec != null && ec.Npcs != null) ec.Npcs.Remove(this);
        Destroy(gameObject);
    }
    public void ClickableSighted(int player) { }
    public void ClickableInSight(int player) { }
    public void ClickableUnsighted(int player) { }
    public bool ClickableHidden() { return false; }
    public bool ClickableRequiresNormalHeight() { return false; }

    // 0 = フロア数で自動（F1=1 / F2=2 / F3以降=3）。1〜5 = Level Studio 用に Moonstone の数を固定
    public int FixedStones = 0;
    public const int STUDIO_MAX = 5;

    public static void Register()
    {
        Texture2D poster = SpriteHelper.LoadTexture("ringo_poster.png")
                           ?? SpriteHelper.LoadTexture("Ringo_256.png");
        Sprite sprite = SpriteHelper.LoadSprite("Ringo_256.png");

        // 通常プレイ用（Moonstone の数はフロアで決まる）
        Build(poster, sprite, "Ringo", 0);
        // Level Studio 用: Moonstone が 1〜5 個の Ringo（5 枠）
        for (int n = 1; n <= STUDIO_MAX; n++)
            Build(poster, sprite, "Ringo" + n, n);

        MyPlugin.Log.LogInfo("Ringo registered (normal + Studio 1-5).");
    }

    // ポスター（キャラ図鑑）の表示名: 通常は "Ringo"、Studio 用は "Ringo (One Stone)" など
    static string PosterName(int stones)
    {
        if (stones <= 0) return "Ringo";
        string[] w = { "", "One", "Two", "Three", "Four", "Five" };
        return "Ringo (" + w[stones] + (stones == 1 ? " Stone)" : " Stones)");
    }

    static void Build(Texture2D poster, Sprite sprite, string enumName, int stones)
    {
        Ringo npc = new NPCBuilder<Ringo>(MyPlugin.Instance.Info)
            .SetName(enumName)
            .SetEnum(enumName)
            .SetMetaName(enumName)
            .SetPoster(
                poster,
                PosterName(stones),
                "She creeps closer whenever you look away.\nTouch her and the lights go out...\nFind the Moonstones and bring them to her.")
            .AddTrigger()
            .AddLooker()
            .AddSpawnableRoomCategories(RoomCategory.Hall)
            .Build();
        npc.FixedStones = stones;

        npc.spriteRenderer[0].sprite = sprite;
        EditorSprites.Register(enumName, sprite);
        npc.spriteRenderer[0].transform.localScale = new Vector3(SCALE, SCALE, SCALE);
    }
}

public class RingoClickRelay : MonoBehaviour, IClickable<int>
{
    public Ringo ringo;
    public void Clicked(int player) { if (ringo != null) ringo.Clicked(player); }
    public void ClickableSighted(int player) { }
    public void ClickableInSight(int player) { }
    public void ClickableUnsighted(int player) { }
    public bool ClickableHidden() { return false; }
    public bool ClickableRequiresNormalHeight() { return false; }
}

// =====================================================================
// 近づく — 見られていない間だけ動く
// =====================================================================
// =====================================================================
// 初期状態 — 適当に徘徊。プレイヤーを見つけたら追跡（Approach）へ
// =====================================================================
public class RingoState_Wander : NpcState, IEntityTrigger
{
    Ringo ringo;
    public RingoState_Wander(Ringo npc) : base(npc) { ringo = npc; }

    public override void Enter()
    {
        base.Enter();
        ringo.SetMoveSpeed(Ringo.CurWanderSpeed);
        ChangeNavigationState(new NavigationState_WanderRandom(npc, 0));
    }

    public override void Update()
    {
        base.Update();
        if (npc.looker.PlayerInSight()) // NPC がプレイヤーを見つけた
            npc.behaviorStateMachine.ChangeState(new RingoState_Approach(ringo));
    }

    public void EntityTriggerEnter(Entity otherEntity, Collider other, bool validCollision)
    {
        if (!validCollision) return;
        PlayerManager pm = otherEntity != null ? otherEntity.GetComponent<PlayerManager>() : null;
        if (pm == null && other != null) pm = other.GetComponentInParent<PlayerManager>();
        if (pm != null) ringo.OnTouch();
    }
    public void EntityTriggerStay(Entity otherEntity, Collider other, bool validCollision) { EntityTriggerEnter(otherEntity, other, validCollision); }
    public void EntityTriggerExit(Entity otherEntity, Collider other, bool validCollision) { }
}

public class RingoState_Approach : NpcState, IEntityTrigger
{
    Ringo ringo;
    float elapsed; // プレイヤーを見つけて追跡を始めてからの秒数
    public RingoState_Approach(Ringo npc) : base(npc) { ringo = npc; }

    public override void Enter()
    {
        base.Enter();
        elapsed = 0f;
        PlayerManager pm = (npc.ec.Players != null && npc.ec.Players.Length > 0) ? npc.ec.Players[0] : null;
        Vector3 t = pm != null ? pm.transform.position : npc.transform.position;
        ChangeNavigationState(new NavigationState_TargetPlayer(npc, 63, t));
    }

    public override void Update()
    {
        base.Update();
        if (npc.ec.Players == null || npc.ec.Players.Length == 0) return;
        PlayerManager pm = npc.ec.Players[0];
        if (pm == null) return;

        Vector3 diff = pm.transform.position - npc.transform.position; diff.y = 0f;
        if (diff.magnitude <= Ringo.TOUCH_DISTANCE) { ringo.OnTouch(); return; }

        // プレイヤーに見られている間は止まる。
        // ※ PlayerInSight() は「NPC がプレイヤーを見つけたか」なので逆。
        //   「プレイヤーの画面に自分が映っているか」は Looker.IsVisible（LookAtGuy などと同じ）
        elapsed += Time.deltaTime;
        // 発見から chaseTimeout 秒以内に触れなかった → rushTime 秒間だけ、見られていても近づく（時間は OPTIONS の設定。Off なら無効）
        float chaseTimeout = ModSettings.ChaseTimeoutSeconds;
        bool rush = elapsed >= chaseTimeout;
        // その rushTime 秒でも停電を起こせなかった → 潰れている時と同じ再スポーン処理へ
        if (elapsed >= chaseTimeout + ModSettings.RushSeconds && !RingoDirector.BlackoutActive)
        {
            MyPlugin.Log.LogInfo("[Ringo] Chase timed out without a blackout. Respawning.");
            ringo.RespawnRandomly();
            return;
        }
        bool seen = !rush && npc.looker.IsVisible;
        ringo.SetSeenSound(seen);
        ringo.SetMoveSpeed(seen ? 0f : Ringo.CurSpeed);
        npc.behaviorStateMachine.CurrentNavigationState.UpdatePosition(pm.transform.position);
    }

    public override void Exit()
    {
        base.Exit();
        ringo.SetSeenSound(false); // 接触などで状態が変わったら、見られている間の音を止める
    }

    public void EntityTriggerEnter(Entity otherEntity, Collider other, bool validCollision)
    {
        if (!validCollision) return;
        PlayerManager pm = otherEntity != null ? otherEntity.GetComponent<PlayerManager>() : null;
        if (pm == null && other != null) pm = other.GetComponentInParent<PlayerManager>();
        if (pm != null) ringo.OnTouch();
    }
    public void EntityTriggerStay(Entity otherEntity, Collider other, bool validCollision) { EntityTriggerEnter(otherEntity, other, validCollision); }
    public void EntityTriggerExit(Entity otherEntity, Collider other, bool validCollision) { }
}

// =====================================================================
// 接触後 — 10秒離れる → 最寄りの普通のドアへ → 中で0.5秒（通常の1/3の速さで）動く → 静止
//   （この間は見られていても止まらない）
// =====================================================================
public class RingoState_Retreat : NpcState
{
    enum Phase { Flee, ToDoor, Inside }
    Ringo ringo;
    Phase phase = Phase.Flee;
    float timer;
    Vector3 target;
    float stuck, lastRemain = float.MaxValue, checkTimer;
    float stopDistance = 5f; // 目標にこの距離まで近づいたら、中での動き（0.5秒）に移る

    static readonly PropertyInfo piA = AccessTools.Property(typeof(Door), "aTile");
    static readonly PropertyInfo piB = AccessTools.Property(typeof(Door), "bTile");

    public RingoState_Retreat(Ringo npc) : base(npc) { ringo = npc; }

    public override void Enter()
    {
        base.Enter();
        ringo.SetMoveSpeed(Ringo.CurSpeed);
        timer = Ringo.RETREAT_TIME;
        PlayerManager pm = (npc.ec.Players != null && npc.ec.Players.Length > 0) ? npc.ec.Players[0] : null;
        if (pm != null && pm.DijkstraMap != null)
            ChangeNavigationState(new NavigationState_WanderFlee(npc, 63, pm.DijkstraMap));
        else
            ChangeNavigationState(new NavigationState_WanderRandom(npc, 0));
    }

    public override void Update()
    {
        base.Update();
        float dt = Time.deltaTime * npc.TimeScale;

        if (phase == Phase.Flee)
        {
            timer -= dt;
            if (timer <= 0f) StartToDoor();
        }
        else if (phase == Phase.ToDoor)
        {
            Vector3 d = target - npc.transform.position; d.y = 0f;
            float remain = d.magnitude;
            checkTimer += dt;
            if (checkTimer >= 0.3f)
            {
                checkTimer = 0f;
                if (remain < lastRemain - 1f) { lastRemain = remain; stuck = 0f; } else stuck += 0.3f;
            }
            if (remain < stopDistance || stuck >= 8f)
            {
                phase = Phase.Inside;
                timer = Ringo.INSIDE_MOVE_TIME;
                ringo.SetMoveSpeed(Ringo.CurSpeed * Ringo.INSIDE_SPEED_RATE); // 静止前の動きは遅く
                ChangeNavigationState(new NavigationState_WanderRandom(npc, 0));
            }
        }
        else // Inside
        {
            timer -= dt;
            if (timer <= 0f) Freeze();
        }
    }

    // OPTIONS の設定（Ringo Stop Position = Near Moonstone）: ドアではなく、いちばん近い Moonstone の近くで止まる。
    // 見つからなければ（持ち去られた等）、従来どおりドアへ向かう
    bool TryStartToStone()
    {
        Pickup bestPk = null; float bestD = float.MaxValue;
        foreach (Pickup pk in Object.FindObjectsOfType<Pickup>())
        {
            if (pk == null || !pk.gameObject.activeInHierarchy || !RingoDirector.IsMoonstonePickup(pk)) continue;
            float dist = (pk.transform.position - npc.transform.position).sqrMagnitude;
            if (dist < bestD) { bestD = dist; bestPk = pk; }
        }
        if (bestPk == null) return false;

        target = bestPk.transform.position;
        target.y = npc.transform.position.y;
        stopDistance = 10f; // Moonstone に重ならない程度に手前で止まる（拾う邪魔をしない）
        phase = Phase.ToDoor;
        lastRemain = float.MaxValue; stuck = 0f; checkTimer = 0f;
        ringo.SetMoveSpeed(Ringo.CurSpeed);
        ChangeNavigationState(new NavigationState_TargetPosition(npc, 63, target));
        MyPlugin.Log.LogInfo("[Ringo] Heading to the nearest Moonstone.");
        return true;
    }

    void StartToDoor()
    {
        if (ModSettings.RingoStopNearStone && TryStartToStone()) return;
        Door best = null; Vector3 bestCenter = Vector3.zero; float bestD = float.MaxValue;
        foreach (StandardDoor d in Object.FindObjectsOfType<StandardDoor>())
        {
            if (d == null) continue;
            Vector3 c;
            if (!DoorBurner.TryGetCenter(d, out c)) c = d.transform.position;
            float dist = (c - npc.transform.position).sqrMagnitude;
            if (dist < bestD) { bestD = dist; best = d; bestCenter = c; }
        }
        if (best == null) { Freeze(); return; }

        // ドアの両側のマスのうち、いま居る側から遠い方（＝部屋の中）を目標にして、ドアをくぐらせる
        Vector3 inside = bestCenter;
        try
        {
            Cell a = piA != null ? piA.GetValue(best, null) as Cell : null;
            Cell b = piB != null ? piB.GetValue(best, null) as Cell : null;
            if (a != null && b != null)
            {
                float da = (a.FloorWorldPosition - npc.transform.position).sqrMagnitude;
                float db = (b.FloorWorldPosition - npc.transform.position).sqrMagnitude;
                inside = da > db ? a.FloorWorldPosition : b.FloorWorldPosition;
            }
        }
        catch { }

        target = inside;
        phase = Phase.ToDoor;
        lastRemain = float.MaxValue; stuck = 0f; checkTimer = 0f;
        ringo.SetMoveSpeed(Ringo.CurSpeed);
        ChangeNavigationState(new NavigationState_TargetPosition(npc, 63, target));
        MyPlugin.Log.LogInfo("[Ringo] Heading into the nearest door.");
    }

    bool frozen;
    void Freeze()
    {
        if (frozen) return;
        frozen = true;
        ringo.SetMoveSpeed(0f);
        ChangeNavigationState(new NavigationState_DoNothing(npc, 0));
        ringo.SetClickable(true);
        MyPlugin.Log.LogInfo("[Ringo] Frozen. Waiting for the Moonstones.");
    }
}

// =====================================================================
// 停電・エレベーター停止・Moonstone・移動速度ダウンの管理（フロアに1つ）
// =====================================================================
public class RingoDirector : MonoBehaviour
{
    public static RingoDirector Instance;
    public static bool BlackoutActive { get { return Instance != null && Instance.blackout; } }
    public bool Blackout { get { return blackout; } }

    // ---- 炎側（Kagutsuchi）との連携 ----
    // Ringo が保留（Acquire）したエレベーター。復旧時は、これだけ解除する（炎の保留を横取りしない）
    readonly HashSet<Elevator> acquired = new HashSet<Elevator>();

    void Hold(Elevator el, int state)
    {
        int cur;
        if (!locked.TryGetValue(el, out cur) || (cur == (int)ElevatorState.OutOfOrder && state != (int)ElevatorState.OutOfOrder))
            locked[el] = state;
        if (acquired.Add(el)) ElevatorHold.Acquire(el);
    }

    // 停電中に、Ringo が管理しているエレベーターか（その場合の「本来の状態」を返す）
    public static bool TryGetHeld(Elevator el, out int state)
    {
        state = (int)ElevatorState.OutOfOrder;
        RingoDirector d = Instance;
        return d != null && d.blackout && el != null && d.locked.TryGetValue(el, out state);
    }

    // 炎側（ElevatorFireGuard）から：停電中に炎が消えても、炎だけが消えて、エレベーターは停電が終わるまで
    // 閉じたままにする。Ringo の次の更新を待たず、先に停電の保留に加える。停電中でなければ何もしない。
    public static bool AdoptElevator(Elevator el, int pending)
    {
        RingoDirector d = Instance;
        if (d == null || !d.blackout || el == null) return false;
        d.Hold(el, pending);
        return true;
    }
    public int StoneTotal { get { return total; } }
    public int Delivered;               // Ringo に渡した Moonstone の数

    const float SHIFT_STEP = 0.5f;      // 重なっていた時に、x と z を交互にずらす量
    const int SHIFT_STEPS = 40;         // 最大でずらす回数（x・z 合わせて。各軸で最大 10）
    const float ITEM_CLEARANCE = 3f;    // 他のアイテムとの最小距離（水平方向）
    const float STONE_CLEARANCE = 3f;   // Moonstone の生成位置の周囲に、この半径内にコライダーがあれば別の場所を選ぶ

    EnvironmentController ec;
    bool blackout;
    int total;
    readonly HashSet<RoomController> darkened = new HashSet<RoomController>();
    readonly Dictionary<Elevator, int> locked = new Dictionary<Elevator, int>();
    readonly List<Pickup> stones = new List<Pickup>();
    readonly List<MapIcon> icons = new List<MapIcon>();
    MapIcon ringoIcon; Ringo ringoObj;
    MovementModifier burden;
    PlayerManager player;
    bool restoring;
    static Sprite mapSprite;
    static Sprite ringoArrowSprite;

    // ---- 効果音: メンテナンス（BreakerController）の電源断／電源復旧の音を借りる ----
    static AudioClip clipPowerOff, clipPowerOn;
    AudioSource sfx;

    // BreakerController の音は SoundObject（中の soundClip が AudioClip）。
    //   停電: audMotorStop（モーターが止まる）+ audMotorStopAmbient（環境音の停止音）
    //   復旧: audLightsOn（照明が戻る）
    const float SFX_VOLUME = 0.25f; // 停電・復旧音の音量（1.0 が元の大きさ。うるさければ下げる）
    static AudioClip clipMotorStop;
    static AudioClip ClipOf(object soundObject)
    {
        if (soundObject == null) return null;
        if (soundObject is AudioClip) return (AudioClip)soundObject;
        FieldInfo f = AccessTools.Field(soundObject.GetType(), "soundClip");
        return f != null ? f.GetValue(soundObject) as AudioClip : null;
    }

    static void CacheClips()
    {
        if (clipPowerOff != null && clipPowerOn != null && clipMotorStop != null) return;
        try
        {
            FieldInfo fOff = AccessTools.Field(typeof(BreakerController), "audMotorStopAmbient");
            FieldInfo fMotor = AccessTools.Field(typeof(BreakerController), "audMotorStop");
            FieldInfo fOn = AccessTools.Field(typeof(BreakerController), "audLightsOn");
            BreakerController[] all = Resources.FindObjectsOfTypeAll<BreakerController>();
            foreach (BreakerController b in all)
            {
                if (b == null) continue;
                if (clipPowerOff == null && fOff != null) clipPowerOff = ClipOf(fOff.GetValue(b));
                if (clipMotorStop == null && fMotor != null) clipMotorStop = ClipOf(fMotor.GetValue(b));
                if (clipPowerOn == null && fOn != null) clipPowerOn = ClipOf(fOn.GetValue(b));
                if (clipPowerOff != null && clipPowerOn != null && clipMotorStop != null) break;
            }
            if (!loggedClipLookup)
            {
                loggedClipLookup = true;
                MyPlugin.Log.LogInfo($"[Ringo] Breaker sounds: controllers={all.Length}, off={(clipPowerOff != null)}, motorStop={(clipMotorStop != null)}, on={(clipPowerOn != null)}");
            }
        }
        catch (System.Exception ex) { MyPlugin.Log.LogWarning("[Ringo] Breaker sounds lookup failed: " + ex.Message); }
    }
    static bool loggedClipLookup;

    void PlaySfx(AudioClip clip)
    {
        if (clip == null) return;
        if (sfx == null)
        {
            sfx = gameObject.AddComponent<AudioSource>();
            sfx.spatialBlend = 0f; // 2D（どこにいても聞こえる）
            sfx.playOnAwake = false;
        }
        sfx.PlayOneShot(clip, SFX_VOLUME);
    }

    public static RingoDirector Get(EnvironmentController ec)
    {
        if (Instance == null)
        {
            GameObject go = new GameObject("RingoDirector");
            Instance = go.AddComponent<RingoDirector>();
            Instance.ec = ec;
            CacheClips();
            // 前のフロアから持ち越した Moonstone は消す
            PlayerManager p0 = Singleton<CoreGameManager>.Instance != null ? Singleton<CoreGameManager>.Instance.GetPlayer(0) : null;
            ITM_Moonstone.RemoveAll(p0);
        }
        return Instance;
    }

    // ---- 停電開始 ----
    public void Begin(Ringo owner)
    {
        if (blackout || ec == null) return;
        blackout = true;
        Delivered = 0;
        darkened.Clear();
        // タイムオーバー時と同じ照明のチカチカ（The Test と同じ EnvironmentController.FlickerLights）。消灯前の明るいセルを対象にする
        try { ec.FlickerLights(true); } catch (System.Exception ex) { MyPlugin.Log.LogWarning("[Ringo] FlickerLights failed: " + ex.Message); }
        foreach (RoomController rc in ec.rooms)
        {
            if (rc == null || !rc.Powered) continue;
            if (IsSafeRoom(rc)) continue; // Safety Builder の SafeRoom の明かりは、停電中も消えない
            darkened.Add(rc);
            rc.SetPower(false);
        }
        KeepSafeRoomLightsOn();
        GrayOutMachineRooms();
        CacheClips();
        PlaySfx(clipMotorStop);  // メンテナンスの停電と同じ「モーターが止まる音」
        PlaySfx(clipPowerOff);   // ＋「電源が落ちる環境音」
        total = (owner != null && owner.FixedStones > 0) ? owner.FixedStones : StoneCountForFloor();
        SpawnStones(total);
        if (owner != null) { ringoIcon = AddRingoArrow(owner); ringoObj = owner; } // 停電後は Ringo の位置を、カグツチと同じ回転する矢印（絵は Ringo 専用の RingoArrow.png）で表示
        MyPlugin.Log.LogInfo($"[Ringo] Blackout! rooms={darkened.Count}, moonstones={total}");
    }

    // ---- Safety Builder の SafeRoom は、停電しても明かりが点いたまま ----
    internal static bool IsSafeRoom(RoomController rc)
    {
        return rc != null && rc.name == "SafetyRoom";
    }

    static readonly FieldInfo fiLightsToFlicker = AccessTools.Field(typeof(EnvironmentController), "lightsToFlicker");

    // 照明のチカチカ（FlickerLights）の対象から、SafeRoom のマスを外す
    void KeepSafeRoomLightsOn()
    {
        try
        {
            List<Cell> list = fiLightsToFlicker != null ? fiLightsToFlicker.GetValue(ec) as List<Cell> : null;
            if (list != null) list.RemoveAll(c => c != null && c.room != null && IsSafeRoom(c.room));
        }
        catch (System.Exception ex) { MyPlugin.Log.LogWarning("[Ringo] KeepSafeRoomLightsOn failed: " + ex.Message); }
    }

    // ---- 復旧 ----
    public void Restore()
    {
        if (!blackout) return;
        blackout = false;
        CacheClips();
        PlaySfx(clipPowerOn); // メンテナンスの復旧と同じ「電源が戻る音」
        try { ec.FlickerLights(false); } catch (System.Exception ex) { MyPlugin.Log.LogWarning("[Ringo] FlickerLights stop failed: " + ex.Message); }
        RestoreMachineRooms();
        restoring = true;
        // メンテナンス（ブレーカー）の停電中なら、そちらの復旧に任せる
        if (!AnyFuseBlown())
            foreach (RoomController rc in darkened) if (rc != null) rc.SetPower(true);
        darkened.Clear();
        restoring = false;

        foreach (Elevator el in acquired)
        {
            int st; if (!locked.TryGetValue(el, out st)) st = (int)ElevatorState.OutOfOrder;
            ElevatorHold.Release(el, st); // 炎上中など他の保留が残っていれば、炎が消えるまで閉じたまま（一瞬も開かない）
        }
        acquired.Clear();
        locked.Clear();

        // 持ち替え（スロットいっぱいで拾う）をすると、この Pickup は入れ替わった別アイテムの入れ物になる。
        // それを消すとアイテムが消えるので、まだ Moonstone が入っているものだけ消す
        foreach (Pickup p in stones)
            if (p != null && IsMoonstonePickup(p)) Destroy(p.gameObject);
        stones.Clear();
        // マップの icons リストから外してから消す（残すと Map.Update が破棄済みアイコンで NullReference になる）
        try
        {
            FieldInfo fiIcons = AccessTools.Field(typeof(Map), "icons");
            List<MapIcon> mapIcons = (ec != null && ec.map != null && fiIcons != null) ? fiIcons.GetValue(ec.map) as List<MapIcon> : null;
            if (ringoIcon != null)
            {
                FieldInfo fiArrows = AccessTools.Field(typeof(Map), "arrows");
                FieldInfo fiTargets = AccessTools.Field(typeof(Map), "arrowTargets");
                List<MapIcon> arrows = (ec != null && ec.map != null && fiArrows != null) ? fiArrows.GetValue(ec.map) as List<MapIcon> : null;
                System.Collections.IList targets = (ec != null && ec.map != null && fiTargets != null) ? fiTargets.GetValue(ec.map) as System.Collections.IList : null;
                int idx = arrows != null ? arrows.IndexOf(ringoIcon) : -1;
                if (idx >= 0) { arrows.RemoveAt(idx); if (targets != null && idx < targets.Count) targets.RemoveAt(idx); }
                Destroy(ringoIcon.gameObject);
            }
            foreach (MapIcon i in icons)
            {
                if (mapIcons != null) mapIcons.Remove(i);
                if (i != null) Destroy(i.gameObject);
            }
            ringoIcon = null; ringoObj = null;
            pendingStones = 0;
        }
        catch (System.Exception ex) { MyPlugin.Log.LogError("[Ringo] Icon cleanup failed: " + ex.Message); }
        icons.Clear();
        total = 0;
        MyPlugin.Log.LogInfo("[Ringo] Power restored.");
    }

    internal static bool IsMoonstonePickup(Pickup p)
    {
        return p != null && p.item != null && p.item.itemType == ITM_Moonstone.MoonstoneType;
    }

    // ---- マシンが未起動の部屋の地図色: ブレーカーダウン（PowerLeverController の OFF）と同じく、緑 → 灰色 ----
    // このフロアにブレーカー/レバーが無くても効くよう、レバーには頼らず部屋の地図色を直接変える
    // （PowerLeverController.ButtonPressed と同じく room.color を Color.gray にして Map.UpdateTile で再描画）
    readonly Dictionary<RoomController, Color> grayedRooms = new Dictionary<RoomController, Color>();
    static readonly MethodInfo miUpdateTile = AccessTools.Method(typeof(Map), "UpdateTile");

    void RepaintRoom(RoomController room)
    {
        if (ec == null || ec.map == null || miUpdateTile == null || room.cells == null) return;
        int pc = miUpdateTile.GetParameters().Length;
        if (pc != 4) return;
        foreach (Cell c in room.cells)
            if (c != null) miUpdateTile.Invoke(ec.map, new object[] { c.position.x, c.position.z, c.ConstBin, room });
    }

    static readonly FieldInfo fiHasActivity = AccessTools.Field(typeof(RoomController), "hasActivity");
    static bool HasMachine(RoomController rc)
    {
        try { if (fiHasActivity != null) return (bool)fiHasActivity.GetValue(rc); } catch { }
        return rc.HasIncompleteActivity;
    }

    void GrayOutMachineRooms()
    {
        grayedRooms.Clear();
        try
        {
            foreach (RoomController rc in darkened)
            {
                if (rc == null || !HasMachine(rc)) continue; // マシンのある部屋（ノート取得済みでも緑なので対象）
                grayedRooms[rc] = rc.color;
                rc.color = Color.gray;
                RepaintRoom(rc);
            }
        }
        catch (System.Exception ex) { MyPlugin.Log.LogWarning("[Ringo] Gray-out failed: " + ex.Message); }
        MyPlugin.Log.LogInfo($"[Ringo] Grayed out {grayedRooms.Count} machine room(s) on the map.");
    }

    void RestoreMachineRooms()
    {
        try
        {
            foreach (var kv in grayedRooms)
            {
                if (kv.Key == null) continue;
                kv.Key.color = kv.Value;
                RepaintRoom(kv.Key);
            }
        }
        catch (System.Exception ex) { MyPlugin.Log.LogWarning("[Ringo] Gray restore failed: " + ex.Message); }
        grayedRooms.Clear();
    }

    static bool AnyFuseBlown()
    {
        try
        {
            FieldInfo fi = AccessTools.Field(typeof(BreakerController), "fuseBlown");
            foreach (BreakerController b in Object.FindObjectsOfType<BreakerController>())
                if (b != null && fi != null && (bool)fi.GetValue(b)) return true;
        }
        catch { }
        return false;
    }

    static int StoneCountForFloor()
    {
        int level = 0;
        try
        {
            object so = AccessTools.Field(typeof(CoreGameManager), "sceneObject").GetValue(Singleton<CoreGameManager>.Instance);
            SceneObject sc = so as SceneObject;
            if (sc != null) level = sc.levelNo;
        }
        catch { }
        return ModSettings.StonesForLevel(level);
    }

    // ---- Moonstone をフロアに生成（マップに矢印アイコン） ----
    void SpawnStones(int count)
    {
        Pickup template = ITM_PartyHat.GetPickupTemplate();
        if (template == null || ITM_Moonstone.Obj == null) { MyPlugin.Log.LogWarning("[Ringo] Cannot spawn Moonstones."); return; }

        // ミステリールーム以外の全部屋・廊下から、セルを持つ部屋だけを候補にする
        // 全セルから一様ランダム（広い廊下が不利にならないよう、部屋ではなくセル単位で抽選）
        var all = new List<KeyValuePair<RoomController, Cell>>();
        foreach (RoomController r in ec.rooms)
        {
            if (r == null) continue;
            bool wormhole = IsWormholeRoom(r);
            if (r.category == RoomCategory.Mystery || r.category == RoomCategory.EventSpawner || wormhole)
            {
                MyPlugin.Log.LogInfo($"[Ringo] Moonstone: excluded room category={r.category}, wormhole={wormhole}, cells={(r.cells != null ? r.cells.Count : 0)}");
                continue;
            }
            foreach (Cell c in r.AllEntitySafeCellsNoGarbage())
                if (c != null && !c.offLimits) all.Add(new KeyValuePair<RoomController, Cell>(r, c));
        }
        if (all.Count == 0) return;

        // 既にフロアにあるアイテム（Moonstone 同士も含む）。トリガーのコライダーは Physics の判定で無視されるので、距離で別に見る
        var pickups = new List<Pickup>();
        foreach (Pickup other in Object.FindObjectsOfType<Pickup>())
            if (other != null && other.gameObject.activeInHierarchy) pickups.Add(other);

        var used = new HashSet<RoomController>();
        int placed = 0;

        // 1) 通常の抽選：全セルから一様ランダム。重なっていたらずらし、空かなければ別のセルを選び直す
        int attempts = 0;
        while (placed < count && attempts < 150)
        {
            attempts++;
            var pick = all[Random.Range(0, all.Count)];
            if (used.Contains(pick.Key) && attempts < 100) continue; // なるべく別の部屋へ
            Vector3 p;
            if (!TryFreePosition(pick, pickups, out p)) continue;
            used.Add(pick.Key);
            PlaceStone(template, p, pickups);
            placed++;
        }

        // 2) 生成に失敗した分：どこかの教室 → 廊下 → どこかの教室 → 廊下 … と交互に探し直す
        if (placed < count)
        {
            var classCells = all.FindAll(kv => kv.Key.category == RoomCategory.Class);
            var hallCells = all.FindAll(kv => kv.Key.category == RoomCategory.Hall);
            MyPlugin.Log.LogInfo($"[Ringo] Moonstone fallback: placed={placed}/{count}. Alternating class/hall (class={classCells.Count}, hall={hallCells.Count}).");
            bool useClass = true;
            int tries = 0;
            while (placed < count && tries < 120)
            {
                tries++;
                List<KeyValuePair<RoomController, Cell>> group = useClass ? classCells : hallCells;
                useClass = !useClass;
                if (group.Count == 0) continue;
                var pick = group[Random.Range(0, group.Count)];
                Vector3 p;
                if (!TryFreePosition(pick, pickups, out p)) continue;
                PlaceStone(template, p, pickups);
                placed++;
            }
        }

        // 3) それでも置けなかった分は、Ringo が歩きながら 2 秒おきに 1 個ずつ設置する（UpdatePendingStones）
        if (placed < count)
        {
            pendingStones += count - placed;
            MyPlugin.Log.LogWarning($"[Ringo] Moonstone spawn failed for {count - placed}. Ringo will place them (pending={pendingStones}).");
        }
    }

    // ---- 生成に失敗した Moonstone を、Ringo が 2 秒おきに自分の足元へ設置する（ワームホールの部屋の中を除く） ----
    const float PENDING_INTERVAL = 2f;
    int pendingStones;
    float pendingTimer;
    void UpdatePendingStones()
    {
        if (pendingStones <= 0) return;
        if (ringoObj == null) return; // Ringo がいない間は待つ
        pendingTimer -= Time.deltaTime;
        if (pendingTimer > 0f) return;

        // ワームホールの部屋の中（プレイヤーが入れない）では設置しない。出るまで待つ
        Cell here = ec.CellFromPosition(ringoObj.transform.position);
        if (here == null || here.room == null || IsWormholeRoom(here.room)) return;
        pendingTimer = PENDING_INTERVAL;

        Pickup template = ITM_PartyHat.GetPickupTemplate();
        if (template == null || ITM_Moonstone.Obj == null) return;
        Vector3 p = ringoObj.transform.position;
        p.y = 5f;
        PlaceStone(template, p, new List<Pickup>());
        pendingStones--;
        MyPlugin.Log.LogInfo($"[Ringo] Ringo placed a Moonstone at {p} (remaining pending={pendingStones}).");
    }

    // セルの中心が他のものと重なっていれば、x +0.5 → チェック → z +0.5 → チェック … と交互にずらして空きを探す
    bool TryFreePosition(KeyValuePair<RoomController, Cell> pick, List<Pickup> pickups, out Vector3 p)
    {
        p = pick.Value.FloorWorldPosition;
        p.y = 5f;
        if (!IsBlocked(p, pickups)) return true;
        for (int s = 1; s <= SHIFT_STEPS; s++)
        {
            if (s % 2 == 1) p.x += SHIFT_STEP; else p.z += SHIFT_STEP;
            // ずらした先が、同じ部屋のセルでなければ（壁の向こう・マップの外など）そこで打ち切る
            Cell shifted = ec.CellFromPosition(p);
            if (shifted == null || shifted.room != pick.Key) return false;
            if (!IsBlocked(p, pickups)) return true;
        }
        return false;
    }

    void PlaceStone(Pickup template, Vector3 p, List<Pickup> pickups)
    {
        Pickup pk = Instantiate(template, p, Quaternion.identity);
        pk.item = ITM_Moonstone.Obj;
        pk.free = true;
        pk.gameObject.SetActive(true);
        if (pk.itemSprite != null) pk.itemSprite.sprite = ITM_Moonstone.Obj.itemSpriteLarge;
        pk.gameObject.name = "Item_Moonstone";
        stones.Add(pk);
        pickups.Add(pk);
        MapIcon mi = AddMapIcon(pk.transform);
        if (mi != null) icons.Add(mi);
    }

    // ワームホールの部屋か（WormholeRoomFunction を持つ部屋。ノートを集めるまで封鎖され、プレイヤーは入れない）
    static bool IsWormholeRoom(RoomController r)
    {
        try { return r.functionObject != null && r.functionObject.GetComponentInChildren<WormholeRoomFunction>(true) != null; }
        catch (System.Exception ex) { MyPlugin.Log.LogWarning("[Ringo] IsWormholeRoom failed: " + ex.Message); return false; }
    }

    // 他のオブジェクトやアイテムと重なる位置か
    static bool IsBlocked(Vector3 p, List<Pickup> pickups)
    {
        if (Physics.CheckSphere(p, STONE_CLEARANCE, ~0, QueryTriggerInteraction.Ignore)) return true;
        foreach (Pickup o in pickups)
        {
            if (o == null || !o.gameObject.activeInHierarchy) continue;
            Vector3 d = o.transform.position - p; d.y = 0f;
            if (d.sqrMagnitude < ITEM_CLEARANCE * ITEM_CLEARANCE) return true;
        }
        return false;
    }

    MapIcon AddMapIcon(Transform target)
    {
        try
        {
            if (ec == null || ec.map == null) return null;
            FieldInfo fiPre = AccessTools.Field(typeof(Map), "arrowPre");
            MapIcon pre = fiPre != null ? fiPre.GetValue(ec.map) as MapIcon : null;
            if (pre == null) return null;

            MethodInfo mi = AccessTools.Method(typeof(Map), "AddIcon");
            MapIcon icon = mi.Invoke(ec.map, new object[] { pre, target, Color.white }) as MapIcon;
            if (icon == null) return null;

            if (mapSprite == null)
            {
                Texture2D tex = SpriteHelper.LoadTexture("MoonStoneArrow.png");
                if (tex != null)
                {
                    tex.filterMode = FilterMode.Point;
                    float ppu = (pre.spriteRenderer != null && pre.spriteRenderer.sprite != null) ? pre.spriteRenderer.sprite.pixelsPerUnit : 16f;
                    mapSprite = Sprite.Create(tex, new Rect(0, 0, tex.width, tex.height), new Vector2(0.5f, 0.5f), ppu);
                }
            }
            if (mapSprite != null && icon.spriteRenderer != null) icon.spriteRenderer.sprite = mapSprite;
            // AddIcon はアイコンを「最寄りのマップタイル」の子にする。未探索タイルは非表示なので、アイコンごと隠れてしまう。
            // マップ直下に付け替えて、未探索エリアでも表示されるようにする（位置は維持）
            icon.transform.SetParent(ec.map.transform, true);
            RaiseAboveMap(icon);
            return icon;
        }
        catch (System.Exception ex) { MyPlugin.Log.LogError("[Ringo] Map icon failed: " + ex.Message); return null; }
    }

    // カグツチと同じ Map.AddArrow（動く対象を追従し、向きに合わせて回る矢印）。絵だけムーンストーンのアイコンにする
    MapIcon AddRingoArrow(Ringo owner)
    {
        try
        {
            if (ec == null || ec.map == null) return null;
            Entity ent = (owner.Navigator != null) ? owner.Navigator.Entity : owner.GetComponent<Entity>();
            if (ent == null) return null;
            ec.map.AddArrow(ent, Color.white);
            List<MapIcon> arrows = AccessTools.Field(typeof(Map), "arrows").GetValue(ec.map) as List<MapIcon>;
            if (arrows == null || arrows.Count == 0) return null;
            MapIcon icon = arrows[arrows.Count - 1];
            // Ringo 専用の矢印（RingoArrow.png）。無ければ MoonStoneArrow.png で代用
            if (ringoArrowSprite == null)
            {
                Texture2D tex = SpriteHelper.LoadTexture("RingoArrow.png");
                if (tex != null)
                {
                    tex.filterMode = FilterMode.Point;
                    float ppu = (icon != null && icon.spriteRenderer != null && icon.spriteRenderer.sprite != null) ? icon.spriteRenderer.sprite.pixelsPerUnit : 16f;
                    ringoArrowSprite = Sprite.Create(tex, new Rect(0, 0, tex.width, tex.height), new Vector2(0.5f, 0.5f), ppu);
                }
                else MyPlugin.Log.LogWarning("[Ringo] RingoArrow.png not found. Using MoonStoneArrow.png.");
            }
            if (ringoArrowSprite == null) { EnsureMapSprite(icon); }
            Sprite s = ringoArrowSprite != null ? ringoArrowSprite : mapSprite;
            if (s != null && icon != null && icon.spriteRenderer != null) icon.spriteRenderer.sprite = s;
            return icon;
        }
        catch (System.Exception ex) { MyPlugin.Log.LogError("[Ringo] Map arrow failed: " + ex.Message); return null; }
    }

    void EnsureMapSprite(MapIcon pre)
    {
        if (mapSprite != null) return;
        Texture2D tex = SpriteHelper.LoadTexture("MoonStoneArrow.png");
        if (tex == null) return;
        tex.filterMode = FilterMode.Point;
        float ppu = (pre != null && pre.spriteRenderer != null && pre.spriteRenderer.sprite != null) ? pre.spriteRenderer.sprite.pixelsPerUnit : 16f;
        mapSprite = Sprite.Create(tex, new Rect(0, 0, tex.width, tex.height), new Vector2(0.5f, 0.5f), ppu);
    }

    // 未探索エリア（タイルが描かれず背景が見える場所）でもアイコンが隠れないよう、
    // マップ内の全スプライトより手前（描画順）に出す。同じソートレイヤー・マップ用レイヤーに揃える
    void RaiseAboveMap(MapIcon icon)
    {
        try
        {
            SpriteRenderer mine = icon.spriteRenderer;
            if (mine == null || ec == null || ec.map == null) return;
            int top = mine.sortingOrder, layerId = mine.sortingLayerID;
            foreach (SpriteRenderer sr in ec.map.GetComponentsInChildren<SpriteRenderer>(true))
            {
                if (sr == null || sr == mine) continue;
                if (sr.sortingOrder >= top) { top = sr.sortingOrder + 1; layerId = sr.sortingLayerID; }
            }
            mine.sortingLayerID = layerId;
            mine.sortingOrder = top;
            if (!loggedIconOrder)
            {
                loggedIconOrder = true;
                MyPlugin.Log.LogInfo($"[Ringo] Map icon: layer={icon.gameObject.layer} sortingOrder={top} sortingLayer={layerId}");
            }
        }
        catch (System.Exception ex) { MyPlugin.Log.LogWarning("[Ringo] RaiseAboveMap failed: " + ex.Message); }
    }
    static bool loggedIconOrder;

    // ---- 毎フレーム ----
    void Update()
    {
        if (player == null && Singleton<CoreGameManager>.Instance != null)
            player = Singleton<CoreGameManager>.Instance.GetPlayer(0);
        UpdateBurden();

        // 取られた（非アクティブになった）Moonstone のアイコンは隠す
        for (int i = 0; i < stones.Count && i < icons.Count; i++)
            if (icons[i] != null) icons[i].gameObject.SetActive(stones[i] != null && stones[i].gameObject.activeInHierarchy && IsMoonstonePickup(stones[i]));

        if (ringoIcon != null) ringoIcon.gameObject.SetActive(ringoObj != null);

        if (blackout) { UpdateElevators(); CheckStoneShortage(); UpdatePendingStones(); }
    }

    // ---- Moonstone の救済 ----
    // Mrkt の入れ替え・Bully の持ち去りなどで Moonstone が足りなくなったら、不足分を追加で生成する
    float shortageTimer;
    void CheckStoneShortage()
    {
        shortageTimer -= Time.deltaTime;
        if (shortageTimer > 0f) return;
        shortageTimer = 1f;
        if (player == null || ITM_Moonstone.Obj == null) return;

        int need = total - Delivered;
        if (need <= 0) return;
        int present = ITM_Moonstone.CountHeld(player) + pendingStones; // Ringo が設置予定の分も数える
        foreach (Pickup pk in Object.FindObjectsOfType<Pickup>())
            if (IsMoonstonePickup(pk) && pk.gameObject.activeInHierarchy) present++;
        if (present >= need) return;

        int lack = need - present;
        MyPlugin.Log.LogInfo($"[Ringo] Moonstone shortage: need={need}, present={present}. Spawning {lack} more.");
        SpawnStones(lack);
    }

    // 持っている Moonstone 1個につき移動速度 -15%
    void UpdateBurden()
    {
        if (player == null || player.Am == null) return;
        int n = ITM_Moonstone.CountHeld(player);
        if (n <= 0)
        {
            if (burden != null) { player.Am.moveMods.Remove(burden); burden = null; }
            return;
        }
        float mult = Mathf.Max(0.1f, 1f - ModSettings.SlowPerStone * n);
        if (burden == null)
        {
            burden = new MovementModifier(Vector3.zero, mult);
            player.Am.moveMods.Add(burden);
        }
        else burden.movementMultiplier = mult;
    }

    // エレベーターを動かせない状態に固定（中にプレイヤーがいる間と、レベル終了中は触らない）
    void UpdateElevators()
    {
        foreach (Elevator el in Object.FindObjectsOfType<Elevator>())
        {
            if (el == null) continue;
            int cur = ElevatorBurner.GetState(el);
            if (cur == (int)ElevatorState.FinishingLevel) continue;
            // Kagutsuchi に燃やされている最中のエレベーターも、停電の保留に加える（プレイヤーが中の判定に触れていても）。
            // 加えないと、炎が消えた一瞬だけ元の状態に戻り、体をこすりつけていると、停電中なのに通れてしまう。
            // 停電の復旧（Restore）で保留がなくなった時に、本来の状態に戻る。
            if (el.GetComponent<ElevatorFireGuard>() != null)
            {
                Hold(el, (int)ElevatorState.OutOfOrder);
                continue;
            }
            if (el.ColliderGroup != null && el.ColliderGroup.HasPlayer) continue;
            if (cur == (int)ElevatorState.OutOfOrder)
            {
                if (!locked.ContainsKey(el)) locked[el] = (int)ElevatorState.OutOfOrder;
                continue;
            }
            Hold(el, cur);
            ElevatorBurner.SetState(el, (int)ElevatorState.OutOfOrder);
        }
    }

    void OnDestroy()
    {
        try { if (burden != null && player != null && player.Am != null) player.Am.moveMods.Remove(burden); } catch { }
        if (Instance == this) Instance = null;
    }

    // ---- RoomController.SetPower(true) の横取り（停電中にメンテナンス等が電気を戻そうとしたら止める） ----
    public static bool SetPowerPrefix(RoomController __instance, bool __0)
    {
        RingoDirector d = Instance;
        if (d == null || !d.blackout || d.restoring) return true;
        if (!__0) return !IsSafeRoom(__instance); // 停電中でも、SafeRoom は消灯させない
        if (IsSafeRoom(__instance)) return true;
        d.darkened.Add(__instance); // 復旧時にまとめて戻す
        return false;
    }

    public static void Install(Harmony harmony)
    {
        MethodInfo target = AccessTools.Method(typeof(RoomController), "SetPower");
        if (target == null) { MyPlugin.Log.LogWarning("[Ringo] RoomController.SetPower not found."); return; }
        harmony.Patch(target, prefix: new HarmonyMethod(typeof(RingoDirector), nameof(SetPowerPrefix)));
    }
}
