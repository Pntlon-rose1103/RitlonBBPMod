using BepInEx.Configuration;
using HarmonyLib;
using MTM101BaldAPI;
using MTM101BaldAPI.OptionsAPI;
using MTM101BaldAPI.Registers; // SceneObject.GetMeta()
using BepInEx.Bootstrap;
using MTM101BaldAPI.UI; // BaldiFonts
using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using TMPro;
using UnityEngine;
using UnityEngine.Events;

// =====================================================================
// Mod の難易度・出現設定
//   ・OPTIONS 画面に「Ritlon」ページを追加（MTM101BaldAPI の OptionsAPI を使用）
//       - Difficulty : Easy / Normal / Hard のプリセット選択、全設定のリセット
//       - Ringo      : 速さ・追跡タイムアウト・Moonstone 1個あたりの鈍化
//       - Moonstone  : フロアごとの Moonstone の個数
//       - Characters : Mod キャラクターごとの出現率（Off / 25 / 50 / 75 / 100%）
//   ・値は BepInEx の Config（.cfg）にも保存される。設定は「選択肢の番号」で保存される
//   ・Normal = 既定値 = 従来の挙動
// 設定値を使う側は ModSettings.RingoSpeedMult などのプロパティを読むだけでよい。
// =====================================================================
public enum ModPreset { Easy, Normal, Hard }

// 1つの設定項目：選択肢（Values / Labels）のうち、どれを選んでいるかを番号で持つ
public class ModSetting
{
    public readonly string Section, Key, Label, Tip;
    public readonly float[] Values;
    public readonly string[] Labels;
    public readonly int Easy, Normal, Hard; // 各プリセットでの選択番号
    public ConfigEntry<int> Entry;

    public ModSetting(string section, string key, string label, string tip, float[] values, string[] labels, int easy, int normal, int hard)
    {
        Section = section; Key = key; Label = label; Tip = tip; Values = values; Labels = labels;
        Easy = easy; Normal = normal; Hard = hard;
    }

    public int Index
    {
        get { return Entry != null ? Mathf.Clamp(Entry.Value, 0, Values.Length - 1) : Normal; }
        set
        {
            if (Entry == null) return;
            Entry.Value = Mathf.Clamp(value, 0, Values.Length - 1);
        }
    }
    // ゲーム中（周回中）に OPTIONS で変えた値は、周回が終わるまで反映しない。
    // LockedIndex >= 0 の間は、周回の開始時の値（ActiveIndex）をゲーム側に返す。Index は OPTIONS の表示・編集用。
    public int LockedIndex = -1;
    public int ActiveIndex { get { ModSettings.SyncLock(); if (ModSettings.StudioLevel) return Normal; return LockedIndex >= 0 ? Mathf.Clamp(LockedIndex, 0, Values.Length - 1) : Index; } }
    public float Value { get { return Values[ActiveIndex]; } }
    public string ValueLabel { get { return Labels[Index]; } }
    public int PresetIndex(ModPreset p) { return p == ModPreset.Easy ? Easy : (p == ModPreset.Hard ? Hard : Normal); }
}

public static class ModSettings
{
    // ---- 選択肢の共通セット ----
    static readonly float[] CHANCE_V = { 0f, 0.25f, 0.5f, 0.75f, 1f };
    static readonly string[] CHANCE_L = { "Off", "25%", "50%", "75%", "100%" };
    static readonly float[] STONE_V = { 1, 2, 3, 4, 5 };
    static readonly string[] STONE_L = { "1", "2", "3", "4", "5" };

    // ---- Ringo ----
    public static readonly ModSetting RingoSpeed = new ModSetting("Ringo", "RingoSpeed", "Ringo Speed", "How fast Ringo walks and chases.",
        new[] { 0.5f, 0.75f, 1f, 1.25f, 1.5f }, new[] { "x0.50", "x0.75", "x1.00", "x1.25", "x1.50" }, 2, 2, 3);
    // 0 = Off（タイムアウトなし）。単位は秒
    public static readonly ModSetting ChaseTimeout = new ModSetting("Ringo", "ChaseTimeout", "Ringo Chase Timeout", "Time before Ringo approaches even while watched. Off = never.",
        new[] { 0f, 30f, 50f, 80f, 120f }, new[] { "Off", "30s", "50s", "80s", "120s" }, 2, 2, 1);
    public static readonly ModSetting RushTime = new ModSetting("Ringo", "RushTime", "Ringo Rush Time", "How long Ringo rushes while watched. If no blackout, she respawns.",
        new[] { 5f, 10f, 15f, 20f }, new[] { "5s", "10s", "15s", "20s" }, 1, 1, 2);
    public static readonly ModSetting StoneSlow = new ModSetting("Ringo", "StoneSlow", "Moonstone Slowdown", "How much each Moonstone you carry slows you down.",
        new[] { 0f, 0.05f, 0.10f, 0.15f, 0.20f, 0.25f }, new[] { "0%", "5%", "10%", "15%", "20%", "25%" }, 3, 3, 4);

    // ---- Moonstone の個数（フロアごと）----
    public static readonly ModSetting StonesF1 = new ModSetting("Moonstone", "StonesFloor1", "Moonstones: Floor 1", "Moonstones needed to restore the power on Floor 1.",
        STONE_V, STONE_L, 0, 0, 1);
    public static readonly ModSetting StonesF2 = new ModSetting("Moonstone", "StonesFloor2", "Moonstones: Floor 2", "Moonstones needed to restore the power on Floor 2.",
        STONE_V, STONE_L, 0, 1, 2);
    public static readonly ModSetting StonesF3 = new ModSetting("Moonstone", "StonesFloor3Plus", "Moonstones: Floor 3+", "Moonstones needed to restore power on Floor 3 and later.",
        STONE_V, STONE_L, 0, 2, 3);

    // ---- キャラクターの出現率（enumName = AddForcedNpcToObj に渡す名前）----
    public static readonly ModSetting[] Characters =
    {
        Chara("MrWhistle",  "Mr. Whistle", 4, 4, 4),
        Chara("Kemoneko",   "Kemoneko",    4, 4, 4),
        Chara("Anubis",     "Anubis",      4, 4, 4),
        Chara("MrKtPlayer", "Mr. Kt",      4, 4, 4),
        Chara("Biten",      "Biten",       4, 4, 4),
        Chara("Minto",      "Minto",       4, 4, 4),
        Chara("Ringo",      "Ringo",       4, 4, 4),
        Chara("Kagutsuchi", "Kagutsuchi",  4, 4, 4),
        Chara("Mogigi",     "Mogigi",      4, 4, 4),
    };

    // ---- キャラクターごとの挙動（Easy で緩める項目。Normal = 従来の挙動）----
    static readonly float[] ONOFF_V = { 0f, 1f };
    public static readonly ModSetting RingoStopNear = new ModSetting("Abilities", "RingoStopPosition", "Ringo Stops At", "Where Ringo stops after a blackout: a door, or next to a Moonstone.",
        ONOFF_V, new[] { "Door", "Moonstone" }, 1, 0, 0);
    public static readonly ModSetting BitenDates = new ModSetting("Abilities", "BitenDatesPerFloorV2", "Biten Dates", "Dates Biten can take you on per floor. A Quarter doesn't count.",
        new[] { 1f, 0f }, new[] { "1 / floor", "Unlimited" }, 0, 1, 1); // ゲージ順を逆転（1ゲージ目 = 1 / floor）。キー名を変えて、古い設定値（順番が逆）を引き継がない
    public static readonly ModSetting KagutsuchiElevators = new ModSetting("Abilities", "KagutsuchiElevatorLimitV2", "Kagutsuchi Burns", "Elevators Kagutsuchi can burn per floor. Extra ones go out at once.",
        new[] { 1f, 0f }, new[] { "1 elevator", "Unlimited" }, 0, 1, 1); // ゲージ順を逆転（1ゲージ目 = 1 elevator）。キー名を変えて、古い設定値（順番が逆）を引き継がない
    public static readonly ModSetting MintoFlames = new ModSetting("Abilities", "MintoFlameRate", "Minto Flames", "How often Minto places flames (x1/4 = a quarter as often).",
        new[] { 0.25f, 0.5f, 1f, 2f }, new[] { "x1/4", "x1/2", "x1", "x2" }, 0, 2, 3);
    public static readonly ModSetting MogigiLock = new ModSetting("Abilities", "MogigiLockSeconds", "Mogigi Lock", "How long Mogigi's locked doors stay locked.",
        new[] { 10f, 20f, 25f }, new[] { "10s", "20s", "25s" }, 0, 1, 2);
    public static readonly ModSetting MrktSlots = new ModSetting("Abilities", "MrKtSlotsMode", "Mr. Kt Slots", "Which item slots Mr. Kt swaps for Diet BSODA.",
        new[] { 1f, 0f }, new[] { "Middle only", "Slots 2-4" }, 0, 1, 1); // 1ゲージ目 = Middle only（Easy）。キー名を変えて、古い設定値（順番が逆）を引き継がない
    public static readonly ModSetting KagutsuchiCalm = new ModSetting("Abilities", "KagutsuchiCalmMode", "Kagutsuchi Calm", "Time until Kagutsuchi burns again after you touch her.",
        new[] { 300f, 1800f }, new[] { "5 min", "30 min" }, 1, 1, 0); // ゲージ順を逆転（1ゲージ目 = 5 min）。キー名を変えて、古い設定値（順番が逆）を引き継がない
    public static readonly ModSetting BitenAvoid = new ModSetting("Abilities", "BitenAvoidsThreatsV2", "Biten Dodges Baldi/Anubis", "Biten avoids Baldi and Anubis while carrying you (Off = ignores them).",
        new[] { 1f, 0f }, new[] { "Off", "On" }, 1, 1, 0); // ゲージ順を逆転（1ゲージ目 = Off）。値 1 = 脅威を無視する。キー名を変えて、古い設定値（順番が逆）を引き継がない
    public static readonly ModSetting MogigiCount = new ModSetting("Abilities", "MogigiCount", "Mogigi Count", "How many Mogigi appear on a floor (x2 = twice as many).",
        new[] { 1f, 2f }, new[] { "x1", "x2" }, 0, 0, 1);
    public static readonly ModSetting WhistleCopies = new ModSetting("Abilities", "MrWhistleCopies", "Mr. Whistle Count", "How many Mr. Whistle appear on a floor.",
        new[] { 1f, 2f }, new[] { "1", "2" }, 0, 0, 1);
    public static readonly ModSetting MrktCopies = new ModSetting("Abilities", "MrKtCopies", "Mr. Kt Count", "How many Mr. Kt appear on a floor.",
        new[] { 1f, 2f }, new[] { "1", "2" }, 0, 0, 1);
    public static readonly ModSetting AnubisCopies = new ModSetting("Abilities", "AnubisCopies", "Anubis Count", "How many Anubis appear on a floor.",
        new[] { 1f, 2f }, new[] { "1", "2" }, 0, 0, 1);
    public static readonly ModSetting AnubisSpeed = new ModSetting("Abilities", "AnubisSpeed", "Anubis Speed", "Anubis' walking speed.",
        new[] { 0.8f, 1f, 1.2f }, new[] { "x0.8", "x1.0", "x1.2" }, 0, 1, 1);

    static ModSetting Chara(string enumName, string label, int easy, int normal, int hard)
    {
        return new ModSetting("Characters", enumName, label + " Appears", "Chance that " + label + " appears on a floor (Off = never).", CHANCE_V, CHANCE_L, easy, normal, hard);
    }

    // キャラクター（enumName）の出現率の設定を返す
    public static ModSetting Chance(string enumName)
    {
        foreach (ModSetting s in Characters) if (s.Key == enumName) return s;
        return null;
    }

    static ModSetting[] all;
    public static ModSetting[] All
    {
        get
        {
            if (all == null)
            {
                var l = new List<ModSetting> { RingoSpeed, ChaseTimeout, RushTime, StoneSlow, StonesF1, StonesF2, StonesF3,
                    RingoStopNear, BitenDates, KagutsuchiElevators, MintoFlames, MogigiLock, MrktSlots, AnubisSpeed,
                    KagutsuchiCalm, BitenAvoid, MogigiCount, WhistleCopies, MrktCopies, AnubisCopies };
                l.AddRange(Characters);
                all = l.ToArray();
            }
            return all;
        }
    }

    // ---- 周回中は設定を固定する（ゲームオーバー / クリア / 最初からやり直し＝メニューに戻るまで反映しない）----
    static bool locked;
    static CoreGameManager lockedCgm;

    // ---- 周回の開始方法（ゲームのセーブデータと連携。RunSettingsSave.cs）----
    enum RunStart { Unknown, New, Resume }
    static RunStart pendingStart = RunStart.Unknown;
    static int loadedNonce;
    static Dictionary<string, int> loadedRun;
    public static int RunNonce { get; private set; }    // この周回の ID（周回を始めるたびに乱数で作り、セーブに書く）

    internal static void SetLoadedRun(int nonce, Dictionary<string, int> d) { loadedNonce = nonce; loadedRun = d; }

    // CoreGameManager ができた：新しい周回か、セーブからの再開かを覚えて、固定を作り直す
    internal static void OnRunCreated(bool fromSaved)
    {
        pendingStart = fromSaved ? RunStart.Resume : RunStart.New;
        if (!fromSaved) { loadedRun = null; loadedNonce = 0; }
        locked = false;
        foreach (ModSetting st in All) st.LockedIndex = -1;
        MyPlugin.Log.LogInfo("[ModSettings] Run created (" + (fromSaved ? "resumed from save" : "new game") + ").");
    }

    // いま遊んでいる周回の設定（固定中はその値、そうでなければ OPTIONS の値）
    internal static Dictionary<string, int> CurrentRunSnapshot()
    {
        Dictionary<string, int> d = new Dictionary<string, int>();
        foreach (ModSetting st in All) d[SettingId(st)] = st.LockedIndex >= 0 ? st.LockedIndex : st.Index;
        return d;
    }
    static int lockedSeed;      // いま固定している周回のシード（別の周回が始まったことを見分ける）
    // 周回中か（CoreGameManager は、ゲームを始めてからメニューに戻るまで存在する）
    internal static bool InRun { get { return Singleton<CoreGameManager>.Instance != null; } }
    // ---- Plus Level Studio で作ったレベルは、OPTIONS に関係なく、すべて Normal の動きにする ----
    static SceneObject lastScene;
    static bool lastSceneKnown;
    internal static bool StudioLevel { get; private set; }
    static readonly FieldInfo fiSceneObject = AccessTools.Field(typeof(CoreGameManager), "sceneObject");

    static void UpdateStudioFlag(CoreGameManager cgm)
    {
        SceneObject so = null;
        try { so = fiSceneObject != null ? fiSceneObject.GetValue(cgm) as SceneObject : null; } catch { }
        if (lastSceneKnown && so == lastScene) return;
        lastScene = so; lastSceneKnown = true;
        bool studio = IsStudioScene(so);
        if (studio != StudioLevel)
            MyPlugin.Log.LogInfo("[ModSettings] " + (studio ? "Level Studio level detected: every setting uses Normal." : "Regular level: settings apply.") + (so != null ? " (" + so.name + ")" : ""));
        StudioLevel = studio;
    }

    // Studio / Loader が作ったレベルか。API に登録されていない SceneObject、または Studio / Loader が登録したものを Studio 製とみなす。
    // （Studio / Loader が入っていない環境では、常に「通常のレベル」として扱う）
    static bool IsStudioScene(SceneObject so)
    {
        if (so == null) return false;
        try
        {
            bool studioInstalled = Chainloader.PluginInfos.ContainsKey(StudioLink.EditorGuid) || Chainloader.PluginInfos.ContainsKey(StudioLink.LoaderGuid);
            if (!studioInstalled) return false;
            SceneObjectMetadata meta = so.GetMeta();
            if (meta == null) return true;
            string guid = meta.info != null && meta.info.Metadata != null ? meta.info.Metadata.GUID : null;
            return guid == StudioLink.EditorGuid || guid == StudioLink.LoaderGuid;
        }
        catch (Exception ex) { MyPlugin.Log.LogWarning("[ModSettings] Studio level check failed: " + ex.Message); return false; }
    }

    internal static void SyncLock()
    {
        CoreGameManager cgm = Singleton<CoreGameManager>.Instance;
        bool run = cgm != null;
        if (run) UpdateStudioFlag(cgm);
        else if (lastSceneKnown) { lastSceneKnown = false; lastScene = null; StudioLevel = false; }
        if (run)
        {
            int seed = cgm.Seed();
            // 前の周回の固定が残ったまま新しい周回が始まった（メニューに戻った瞬間を見逃した）場合は、固定を解いて作り直す
            if (locked && (seed != lockedSeed || cgm != lockedCgm))
            {
                locked = false;
                foreach (ModSetting st in All) st.LockedIndex = -1;
                MyPlugin.Log.LogInfo("[ModSettings] New run detected (seed " + lockedSeed + " -> " + seed + "): re-locking settings.");
            }
            if (!locked)
            {
                if (seed == 0) return; // シード未設定（周回の準備中）。まだ固定しない
                locked = true;
                lockedSeed = seed;
                lockedCgm = cgm;
                LockForRun(seed);
            }
        }
        else if (!run && locked)
        {
            locked = false;
            lockedCgm = null;
            foreach (ModSetting st in All) st.LockedIndex = -1;
        }
    }

    // ---- 周回ごとの設定を外部ファイルに保存する（やめて再開した時も、始めた時の設定で続けるため）----
    //   ファイル: <persistentDataPath>/RitlonBBPMod_RunSettings.txt   形式: [シード] の下に  Section.Key=選択番号
    //   周回のシード（CoreGameManager.Seed）は、その周回の間ずっと同じ。新しい周回は別のシードになる。
    const string RUN_FILE = "RitlonBBPMod_RunSettings.txt";
    const int RUN_KEEP = 1; // 保存しておく周回の数（直近の1周回だけ。新しい周回を始めると、前のものは消える）
    static string RunFilePath { get { return System.IO.Path.Combine(Application.persistentDataPath, RUN_FILE); } }
    static string SettingId(ModSetting st) { return st.Section + "." + st.Key; }

    static void LockForRun(int seed)
    {
        RunStart mode = pendingStart;
        pendingStart = RunStart.Unknown;
        if (mode == RunStart.Resume && loadedRun != null)
        {
            // セーブからの再開：セーブに入っていた設定で遊ぶ
            foreach (ModSetting st in All)
            {
                int v;
                st.LockedIndex = loadedRun.TryGetValue(SettingId(st), out v) ? Mathf.Clamp(v, 0, st.Values.Length - 1) : st.Index;
            }
            RunNonce = loadedNonce;
            MyPlugin.Log.LogInfo("[ModSettings] Resumed run #" + RunNonce + ": restored the settings saved with this run.");
            return;
        }
        if (mode == RunStart.New)
        {
            RunNonce = UnityEngine.Random.Range(1, int.MaxValue);
            MyPlugin.Log.LogInfo("[ModSettings] New run #" + RunNonce + " (seed " + seed + "): using the current settings.");
        }
        var runs = new List<KeyValuePair<int, Dictionary<string, int>>>();
        try
        {
            if (System.IO.File.Exists(RunFilePath))
            {
                Dictionary<string, int> cur = null;
                foreach (string line in System.IO.File.ReadAllLines(RunFilePath))
                {
                    if (line.Length > 2 && line[0] == '[' && line[line.Length - 1] == ']')
                    {
                        int sd;
                        if (int.TryParse(line.Substring(1, line.Length - 2), out sd)) { cur = new Dictionary<string, int>(); runs.Add(new KeyValuePair<int, Dictionary<string, int>>(sd, cur)); }
                        else cur = null;
                    }
                    else if (cur != null)
                    {
                        int eq = line.IndexOf('='); int v;
                        if (eq > 0 && int.TryParse(line.Substring(eq + 1), out v)) cur[line.Substring(0, eq)] = v;
                    }
                }
            }
        }
        catch (Exception ex) { MyPlugin.Log.LogWarning("[ModSettings] run file read failed: " + ex.Message); }

        Dictionary<string, int> saved = null;
        if (mode != RunStart.New) foreach (var kv in runs) if (kv.Key == seed) saved = kv.Value; // 新しい周回では、同じシードの古い記録を使わない

        if (saved != null)
        {
            // 同じ周回の再開：始めた時の設定に戻す
            foreach (ModSetting st in All)
            {
                int v;
                st.LockedIndex = saved.TryGetValue(SettingId(st), out v) ? Mathf.Clamp(v, 0, st.Values.Length - 1) : st.Index;
            }
            MyPlugin.Log.LogInfo("[ModSettings] Resumed run: using the settings this run started with.");
            return;
        }

        // 新しい周回：いまの設定で固定して、保存する
        var snap = new Dictionary<string, int>();
        foreach (ModSetting st in All) { st.LockedIndex = st.Index; snap[SettingId(st)] = st.Index; }
        runs.Add(new KeyValuePair<int, Dictionary<string, int>>(seed, snap));
        while (runs.Count > RUN_KEEP) runs.RemoveAt(0);
        try
        {
            var sb = new System.Text.StringBuilder();
            foreach (var kv in runs)
            {
                sb.AppendLine("[" + kv.Key + "]");
                foreach (var e in kv.Value) sb.AppendLine(e.Key + "=" + e.Value);
            }
            System.IO.File.WriteAllText(RunFilePath, sb.ToString());
        }
        catch (Exception ex) { MyPlugin.Log.LogWarning("[ModSettings] run file write failed: " + ex.Message); }
    }

    static bool bound;
    static void EnsureBound()
    {
        if (bound) return;
        bound = true;
        try
        {
            ConfigFile cfg = MyPlugin.Instance.Config;
            foreach (ModSetting s in All)
            {
                string desc = s.Tip + "  Choices (0-" + (s.Values.Length - 1) + "): " + string.Join(" / ", s.Labels) + "  [default " + s.Labels[s.Normal] + "]";
                s.Entry = cfg.Bind("Difficulty." + s.Section, s.Key, s.Normal, new ConfigDescription(desc, new AcceptableValueRange<int>(0, s.Values.Length - 1)));
            }
        }
        catch (Exception ex) { MyPlugin.Log.LogWarning("[ModSettings] Config bind failed: " + ex.Message); }
    }

    // ---- ゲーム側から読む値（未初期化でも既定値を返す）----
    public static float RingoSpeedMult { get { EnsureBound(); return RingoSpeed.Value; } }
    public static float ChaseTimeoutSeconds { get { EnsureBound(); float v = ChaseTimeout.Value; return v <= 0f ? float.PositiveInfinity : v; } }
    public static float RushSeconds { get { EnsureBound(); return RushTime.Value; } }
    public static float SlowPerStone { get { EnsureBound(); return StoneSlow.Value; } }

    // ---- キャラクターごとの挙動 ----
    public static bool RingoStopNearStone { get { EnsureBound(); return RingoStopNear.Value >= 0.5f; } }
    public static int BitenDateLimit { get { EnsureBound(); return BitenDates.Value >= 0.5f ? 1 : 0; } }      // 0 = 無制限
    public static int KagutsuchiElevatorLimit { get { EnsureBound(); return KagutsuchiElevators.Value >= 0.5f ? 1 : 0; } } // 0 = 無制限
    public static float MintoFlameRate { get { EnsureBound(); return MintoFlames.Value; } }
    public static float MogigiLockSeconds { get { EnsureBound(); return MogigiLock.Value; } }
    public static bool MrktMiddleOnly { get { EnsureBound(); return MrktSlots.Value >= 0.5f; } }
    public static float KagutsuchiCalmSeconds { get { EnsureBound(); return KagutsuchiCalm.Value; } }
    public static bool BitenIgnoresThreats { get { EnsureBound(); return BitenAvoid.Value >= 0.5f; } }
    public static int MogigiCountMult { get { EnsureBound(); return Mathf.Max(1, Mathf.RoundToInt(MogigiCount.Value)); } }
    // フロアに出す体数（Mr. Whistle / Mr. Kt / Anubis のみ設定可。それ以外は 1）
    public static int NpcCopies(string enumName)
    {
        EnsureBound();
        ModSetting s = enumName == "MrWhistle" ? WhistleCopies : (enumName == "MrKtPlayer" ? MrktCopies : (enumName == "Anubis" ? AnubisCopies : null));
        return s == null ? 1 : Mathf.Max(1, Mathf.RoundToInt(s.Value));
    }
    // 1体目のあとに、追加で出す体数（Mr. Whistle / Mr. Kt / Anubis は「体数」の設定 -1、Mogigi は「数」の倍率 -1）
    public static int ExtraCopies(string enumName)
    {
        if (enumName == "Mogigi") return MogigiCountMult - 1;
        return NpcCopies(enumName) - 1;
    }
    public static float AnubisSpeedMult { get { EnsureBound(); return AnubisSpeed.Value; } }

    // levelNo: 0 = Floor 1, 1 = Floor 2, 2以降 = Floor 3+
    public static int StonesForLevel(int levelNo)
    {
        EnsureBound();
        ModSetting s = levelNo <= 0 ? StonesF1 : (levelNo == 1 ? StonesF2 : StonesF3);
        return Mathf.Max(1, Mathf.RoundToInt(s.Value));
    }

    public static float NpcChance(string enumName)
    {
        EnsureBound();
        foreach (ModSetting s in Characters) if (s.Key == enumName) return s.Value;
        return 1f;
    }

    // このフロアに出すかどうかの抽選（100% は常に true、Off は常に false）
    public static bool RollNpc(string enumName)
    {
        float c = NpcChance(enumName);
        if (c >= 1f) return true;
        if (c <= 0f) return false;
        return UnityEngine.Random.value < c;
    }

    // ---- プリセット ----
    public static void ApplyPreset(ModPreset p)
    {
        EnsureBound();
        foreach (ModSetting s in All) s.Index = s.PresetIndex(p);
        Save();
        RefreshWidgets();
    }

    public static void ResetToDefault() { ApplyPreset(ModPreset.Normal); }

    // いまの設定がどのプリセットと一致するか（どれとも違えば Custom）
    public static string CurrentPresetName()
    {
        EnsureBound();
        foreach (ModPreset p in new[] { ModPreset.Easy, ModPreset.Normal, ModPreset.Hard })
        {
            bool match = true;
            foreach (ModSetting s in All) if (s.Index != s.PresetIndex(p)) { match = false; break; }
            if (match) return p.ToString();
        }
        return "Custom";
    }

    internal static void Save()
    {
        try { MyPlugin.Instance.Config.Save(); } catch { }
    }

    // =================================================================
    // OPTIONS 画面
    // =================================================================
    // ---- レイアウト（実機で見ながら調整する用）----
    internal const float TOP_Y = 78f;       // 最初の行の高さ（ページ名の下）
    internal const float ROW_STEP = 20f;    // 行の間隔
    internal const float LABEL_X = -68f;    // ラベル（中心）。左端が -163 になり、赤い枠にかからない
    internal const float LABEL_W = 190f;
    internal const float BARS_X = 45f;      // バー
    internal const float BAR_SCALE = 0.65f; // バーの縮小率（行間に収めるため）
    internal const float VALUE_X = 142f;    // 現在値の文字（折り返さず1行で出す）
    internal const float VALUE_W = 92f;
    internal const float RESET_Y = -148f;   // 「Reset」ボタンの高さ

    internal class Widget
    {
        public ModSetting S;
        public AdjustmentBars Bars;
        public TextMeshProUGUI ValueText;
    }
    internal static readonly List<Widget> widgets = new List<Widget>();
    internal static readonly List<TextMeshProUGUI> presetLabels = new List<TextMeshProUGUI>();
    internal static readonly FieldInfo fiVal = AccessTools.Field(typeof(AdjustmentBars), "val");
    internal static readonly MethodInfo miUpdateBars = AccessTools.Method(typeof(AdjustmentBars), "UpdateBars");

    public static void Install()
    {
        EnsureBound();
        CustomOptionsCore.OnMenuInitialize += (menu, handler) =>
        {
            try
            {
                widgets.Clear();
                presetLabels.Clear();
                handler.AddCategory<ModSettingsPageDifficulty>("Difficulty"); // プリセット + Ringo + Moonstone
                handler.AddCategory<ModSettingsPageCastA>("Cast A");           // Biten / Kagutsuchi / Minto / Kemoneko
                handler.AddCategory<ModSettingsPageCastB>("Cast B");           // Mr. Whistle / Mogigi / Mr. Kt / Anubis
            }
            catch (Exception ex) { MyPlugin.Log.LogWarning("[ModSettings] AddCategory failed: " + ex); }
        };
        CustomOptionsCore.OnMenuClose += (menu, handler) => Save();
        // 周回の開始時に、その時点の設定を固定する（読み取りが遅れても、途中の変更が混ざらないように）
        try
        {
            MethodInfo spawn = AccessTools.Method(typeof(CoreGameManager), "SpawnPlayers");
            if (spawn != null) new Harmony("com.ritlon.bbpmod.settingslock").Patch(spawn, prefix: new HarmonyMethod(typeof(ModSettings), nameof(LockPrefix)));
        }
        catch (Exception ex) { MyPlugin.Log.LogWarning("[ModSettings] lock patch failed: " + ex.Message); }
        // Hide-and-Seek の開始画面：Play Style の右に、現在の難易度（Easy / Normal / Hard / Custom）を出す
        try
        {
            MethodInfo en = AccessTools.Method(typeof(HideSeekMenu), "OnEnable");
            if (en != null) new Harmony("com.ritlon.bbpmod.hideseekdifficulty").Patch(en, postfix: new HarmonyMethod(typeof(ModSettings), nameof(HideSeekMenuPostfix)));
        }
        catch (Exception ex) { MyPlugin.Log.LogWarning("[ModSettings] HideSeekMenu patch failed: " + ex.Message); }
        MyPlugin.Log.LogInfo("[ModSettings] Options pages registered. Preset=" + CurrentPresetName());
    }

    // ---- Hide-and-Seek 開始画面：Play Style を左にずらし、右に難易度ボタン（Easy / Normal / Hard / Custom）を置く ----
    const string DIFF_LABEL_NAME = "RitlonDifficultyLabel";
    const float PS_SHIFT_X = -70f;       // Play Style の文字・矢印を左へずらす量
    const float DIFF_COL_DX = 205f;      // ずらしたあとの Normal の文字から、難易度の列までの右への距離
    const float DIFF_BTN_FONT = 1.0f;    // ボタンの文字の大きさ（Play Style の文字に対する割合）
    const float DIFF_BTN_W = 100f, DIFF_BTN_H = 26f; // ボタンの当たり判定の大きさ
    static readonly string[] DIFF_NAMES = { "Easy", "Normal", "Hard", "Custom" };
    static readonly float[] DIFF_DY = { 32f, 2f, -26f, -54f, -82f }; // 見出し + 4ボタンの高さ（Normal の文字からの差）
    static readonly List<TMP_Text> diffButtonTexts = new List<TMP_Text>();
    static readonly List<GameObject> diffButtonObjects = new List<GameObject>();
    // ボタン（タグ "Button" が付く）が、画面の切り替えの途中で非表示のままになることがあるため、表示し直す
    static void EnsureDiffButtonsActive()
    {
        foreach (GameObject g in diffButtonObjects) if (g != null && !g.activeSelf) g.SetActive(true);
    }

    static void HideSeekMenuPostfix(HideSeekMenu __instance)
    {
        try
        {
            FieldInfo fi = AccessTools.Field(typeof(HideSeekMenu), "playStyleText");
            Component src = fi != null ? fi.GetValue(__instance) as Component : null;
            TMP_Text ps = src != null ? src.GetComponent<TMP_Text>() : null;
            if (ps == null) { MyPlugin.Log.LogWarning("[ModSettings] playStyleText not found."); return; }
            Transform parent = ps.transform.parent;
            if (parent == null) return;
            if (parent.Find(DIFF_LABEL_NAME) == null) BuildDifficultyColumn(__instance, ps, parent);
            RefreshDifficultyButtons();
            // 画面を開く処理の途中でボタンが非表示にされることがあるため、数フレームあとにも表示し直し、状態をログに出す
            MyPlugin.Instance.StartCoroutine(KeepDiffButtonsVisible());
            StartCursorGuard();
        }
        catch (Exception ex) { MyPlugin.Log.LogWarning("[ModSettings] difficulty UI failed: " + ex); }
    }

    static IEnumerator KeepDiffButtonsVisible()
    {
        for (int i = 0; i < 6; i++)
        {
            yield return null;
            foreach (GameObject g in diffButtonObjects)
            {
                if (g == null) continue;
                if (!g.activeSelf) g.SetActive(true);
                TMP_Text t = g.GetComponent<TMP_Text>();
                if (t != null)
                {
                    t.enabled = true; Color c = t.color; if (c.a < 1f) { c.a = 1f; t.color = c; }
                }
            }
        }
        string st = "";
        foreach (GameObject g in diffButtonObjects)
        {
            if (g == null) { st += " [destroyed]"; continue; }
            TMP_Text t = g.GetComponent<TMP_Text>();
            RectTransform r = g.GetComponent<RectTransform>();
            st += " [" + g.name + " active=" + g.activeInHierarchy + " pos=" + (r != null ? r.anchoredPosition.ToString() : "?") + " text='" + (t != null ? t.text : "?") + "' color=" + (t != null ? t.color.ToString() : "?") + " world=" + g.transform.position + " lossy=" + g.transform.lossyScale + " size=" + (r != null ? r.sizeDelta.ToString() : "?") + " sibling=" + g.transform.GetSiblingIndex() + "/" + (g.transform.parent != null ? g.transform.parent.childCount : 0) + " layer=" + g.layer + " parentActive=" + (g.transform.parent != null && g.transform.parent.gameObject.activeInHierarchy) + "]";
        }
        if (diffHead != null) st += " || HEAD world=" + diffHead.transform.position + " lossy=" + diffHead.transform.lossyScale + " sibling=" + diffHead.transform.GetSiblingIndex() + " layer=" + diffHead.gameObject.layer;
        MyPlugin.Log.LogInfo("[ModSettings] Difficulty buttons state:" + st);
    }

    static void BuildDifficultyColumn(HideSeekMenu menu, TMP_Text ps, Transform parent)
    {
        RectTransform psRt = ps.GetComponent<RectTransform>();
        float psY = psRt.anchoredPosition.y;

        // 1. Play Style の見出し・文字・矢印（Normal の文字と同じ高さか、その少し上にあるもの）と、Challenges の見出しを左へずらす
        int moved = 0;
        foreach (Transform c in parent)
        {
            RectTransform r = c as RectTransform;
            if (r == null || !c.gameObject.activeSelf) continue;
            float dy = r.anchoredPosition.y - psY;
            bool psRow = dy > -12f && dy < 45f;
            if (psRow) { r.anchoredPosition += new Vector2(PS_SHIFT_X, 0f); moved++; }
        }
        // 「Challenges」の見出し（Play Style の列にそろえる）。位置ではなく文字・キーで探す（階層が違っても見つかるように）
        Transform root = parent.parent != null ? parent.parent : parent;
        foreach (TMP_Text t in root.GetComponentsInChildren<TMP_Text>(true))
        {
            if (t == null || t == ps) continue;
            TextLocalizer tl = t.GetComponent<TextLocalizer>();
            string key = tl != null ? tl.key : null;
            bool hit = (t.text != null && t.text.Trim().Equals("Challenges", StringComparison.OrdinalIgnoreCase))
                    || (key != null && key.EndsWith("Challenges", StringComparison.OrdinalIgnoreCase));
            if (!hit) continue;
            RectTransform r = t.GetComponent<RectTransform>();
            if (r != null) { r.anchoredPosition += new Vector2(PS_SHIFT_X, 0f); moved++; MyPlugin.Log.LogInfo("[ModSettings] Challenges label shifted: '" + t.gameObject.name + "'"); }
        }
        MyPlugin.Log.LogInfo("[ModSettings] Play Style row shifted: " + moved + " object(s).");

        // 2. 見出し「Difficulty」（Play Style の文字を複製）
        GameObject hg = UnityEngine.Object.Instantiate(ps.gameObject, parent, false);
        hg.name = DIFF_LABEL_NAME;
        TMP_Text head = hg.GetComponent<TMP_Text>();
        diffHead = head;
        RectTransform hrt = hg.GetComponent<RectTransform>();
        hrt.anchoredPosition = psRt.anchoredPosition + new Vector2(DIFF_COL_DX, DIFF_DY[0]);
        head.fontSize = ps.fontSize; // Play Style の見出しと同じ大きさ
        head.enableWordWrapping = false;
        head.overflowMode = TextOverflowModes.Overflow;
        head.alignment = TextAlignmentOptions.Center;
        head.text = "Difficulty";

        // 3. 文字兼ボタン（Play Style の文字を複製し、ボタンにする。カーソルを合わせると下線が出る）
        diffButtonTexts.Clear();
        diffButtonObjects.Clear();
        for (int i = 0; i < DIFF_NAMES.Length; i++)
        {
            string name = DIFF_NAMES[i];
            GameObject go = UnityEngine.Object.Instantiate(ps.gameObject, parent, false);
            go.name = "RitlonDiff_" + name;
            foreach (TextLocalizer tl in go.GetComponentsInChildren<TextLocalizer>(true)) UnityEngine.Object.DestroyImmediate(tl);
            TMP_Text tmp = go.GetComponent<TMP_Text>();
            tmp.fontSize = ps.fontSize * DIFF_BTN_FONT;
            tmp.enableWordWrapping = false;
            tmp.overflowMode = TextOverflowModes.Overflow;
            tmp.alignment = TextAlignmentOptions.Center;
            tmp.raycastTarget = true;
            tmp.text = name;
            RectTransform rt = go.GetComponent<RectTransform>();
            rt.sizeDelta = new Vector2(DIFF_BTN_W, DIFF_BTN_H);
            rt.anchoredPosition = psRt.anchoredPosition + new Vector2(DIFF_COL_DX, DIFF_DY[i + 1]);
            Vector3 lp = rt.localPosition; lp.z -= DIFF_BTN_Z; rt.localPosition = lp; // 手前に出す（1 Minute Limit など、下のボタンより先にカーソルに反応させる）
            go.transform.SetAsLastSibling();
            StandardMenuButton btn = go.ConvertToButton<StandardMenuButton>(true);
            btn.underlineOnHigh = true;
            if (go.GetComponent<Collider>() == null)
            {
                BoxCollider bc = go.AddComponent<BoxCollider>();
                bc.size = new Vector3(DIFF_BTN_W, DIFF_BTN_H, 1f);
            }
            string captured = name;
            btn.OnPress.AddListener(() => OnDifficultyButton(captured, menu));
            btn.eventOnHigh = true;
            btn.OnHighlight.AddListener(() => ShowDiffTip(captured));
            btn.OffHighlight.AddListener(HideDiffTip);
            diffButtonTexts.Add(tmp);
            diffButtonObjects.Add(go);
            go.SetActive(true);
        }

        // 4. 説明文（カーソルを合わせたボタンの説明を、ボタンの下に出す）
        GameObject tg = UnityEngine.Object.Instantiate(ps.gameObject, parent, false);
        tg.name = "RitlonDiffTip";
        foreach (TextLocalizer tl in tg.GetComponentsInChildren<TextLocalizer>(true)) UnityEngine.Object.DestroyImmediate(tl);
        diffTip = tg.GetComponent<TMP_Text>();
        diffTip.fontSize = ps.fontSize * 0.55f;
        diffTip.enableWordWrapping = true;
        diffTip.overflowMode = TextOverflowModes.Overflow;
        diffTip.alignment = TextAlignmentOptions.Top;
        diffTip.raycastTarget = false;
        diffTip.text = "";
        RectTransform trt = tg.GetComponent<RectTransform>();
        trt.sizeDelta = new Vector2(DIFF_TIP_W, 70f);
        trt.anchoredPosition = psRt.anchoredPosition + new Vector2(DIFF_COL_DX, DIFF_DY[4] - 22f - 35f);
        tg.SetActive(false);
    }

    static TMP_Text diffTip, diffHead;
    const float DIFF_BTN_Z = 0f;     // ボタンを手前へ出す量
    const float DIFF_TIP_W = 170f;   // 説明文の幅
    static void ShowDiffTip(string name)
    {
        if (diffTip == null) return;
        string tip = name == "Easy" ? "Gentler Ringo and cast abilities."
                   : name == "Hard" ? "Faster Ringo, more Moonstones, more enemies, and tougher abilities."
                   : name == "Custom" ? "Open the Ritlon settings in OPTIONS."
                   : "The standard settings.";
        diffTip.text = tip;
        diffTip.gameObject.SetActive(true);
    }
    static void HideDiffTip() { if (diffTip != null) diffTip.gameObject.SetActive(false); }

    static void OnDifficultyButton(string name, HideSeekMenu menu)
    {
        try
        {
            if (name == "Custom") { OpenOptionsScreen(menu); return; }
            ModPreset p = name == "Easy" ? ModPreset.Easy : (name == "Hard" ? ModPreset.Hard : ModPreset.Normal);
            ApplyPreset(p);
            RefreshDifficultyButtons();
            MyPlugin.Log.LogInfo("[ModSettings] Difficulty set from Hide-and-Seek screen: " + name);
        }
        catch (Exception ex) { MyPlugin.Log.LogWarning("[ModSettings] difficulty button failed: " + ex.Message); }
    }

    // 現在の難易度のボタンを「[Hard]」のように括弧つきにする
    static void RefreshDifficultyButtons()
    {
        HideDiffTip();
        EnsureDiffButtonsActive();
        string cur = CurrentPresetName();
        for (int i = 0; i < diffButtonTexts.Count && i < DIFF_NAMES.Length; i++)
        {
            TMP_Text t = diffButtonTexts[i];
            if (t == null) continue;
            t.text = DIFF_NAMES[i] == cur ? "[" + DIFF_NAMES[i] + "]" : DIFF_NAMES[i];
        }
    }

    // Custom：メインメニューの OPTIONS ボタンを押したのと同じ動作をする（この画面は閉じる）
    static void OpenOptionsScreen(HideSeekMenu menu)
    {
        StandardMenuButton opt = null;
        foreach (StandardMenuButton b in Resources.FindObjectsOfTypeAll<StandardMenuButton>())
        {
            if (b == null || !b.gameObject.scene.IsValid()) continue;
            string n = b.gameObject.name ?? "";
            TextLocalizer tl = b.GetComponentInChildren<TextLocalizer>(true);
            string key = tl != null ? tl.key : "";
            if (n.IndexOf("option", StringComparison.OrdinalIgnoreCase) >= 0 || (key != null && key.IndexOf("option", StringComparison.OrdinalIgnoreCase) >= 0)) { opt = b; break; }
        }
        if (opt == null) { MyPlugin.Log.LogWarning("[ModSettings] Options button not found."); return; }
        // いまの画面の状態を覚えておく（OPTIONS の「戻る」で、Hide-and-Seek の画面に戻すため）
        List<KeyValuePair<GameObject, bool>> snap = new List<KeyValuePair<GameObject, bool>>();
        HashSet<Transform> parents = new HashSet<Transform>();
        if (menu.transform.parent != null) parents.Add(menu.transform.parent);
        if (opt.transform.root != null) parents.Add(opt.transform.root);
        OptionsMenu om0 = UnityEngine.Object.FindObjectOfType<OptionsMenu>(true);
        if (om0 != null && om0.transform.parent != null) parents.Add(om0.transform.parent);
        foreach (Transform par in parents)
            foreach (Transform ch in par) snap.Add(new KeyValuePair<GameObject, bool>(ch.gameObject, ch.gameObject.activeSelf));
        snap.Add(new KeyValuePair<GameObject, bool>(menu.gameObject, true));
        opt.Press(); // OnPress を直接呼ぶのではなく、ボタンを押した扱いにする（ボクセルのトランジションも入る）
        menu.gameObject.SetActive(false);
        MyPlugin.Log.LogInfo("[ModSettings] Opened OPTIONS from Hide-and-Seek screen via '" + opt.gameObject.name + "'.");
        MyPlugin.Instance.StartCoroutine(JumpToDifficultyPage());
        MyPlugin.Instance.StartCoroutine(ReturnToHideSeekWhenClosed(snap));
        StartCursorGuard();
    }

    // OPTIONS が閉じられたら（左上の戻る）、メインメニューではなく Hide-and-Seek の画面に戻す
    static IEnumerator ReturnToHideSeekWhenClosed(List<KeyValuePair<GameObject, bool>> snap)
    {
        bool opened = false;
        for (int frame = 0; frame < 600; frame++) // 開くのを最大10秒ほど待つ
        {
            yield return null;
            if (FindActiveOptions()) { opened = true; break; }
        }
        if (!opened) yield break;
        while (FindActiveOptions()) yield return null; // 閉じるまで待つ
        yield return null; // 戻る操作の処理が終わってから
        foreach (KeyValuePair<GameObject, bool> kv in snap)
            if (kv.Key != null) kv.Key.SetActive(kv.Value);
        for (int i = 0; i < 5; i++) { EnsureDiffButtonsActive(); yield return null; }
        MyPlugin.Log.LogInfo("[ModSettings] OPTIONS closed: back to the Hide-and-Seek screen. Buttons active=" + diffButtonObjects.FindAll(g => g != null && g.activeInHierarchy).Count + "/" + diffButtonObjects.Count);
    }

    static bool FindActiveOptions()
    {
        foreach (OptionsMenu o in Resources.FindObjectsOfTypeAll<OptionsMenu>())
            if (o != null && o.gameObject.scene.IsValid() && o.gameObject.activeInHierarchy) return true;
        return false;
    }

    // OPTIONS が開いたら、Ritlon の「Difficulty」ページへ一度で移動する
    static IEnumerator JumpToDifficultyPage()
    {
        FieldInfo fiCats = AccessTools.Field(typeof(OptionsMenu), "categories");
        FieldInfo fiCur = AccessTools.Field(typeof(OptionsMenu), "currentCategory");
        MethodInfo miChange = AccessTools.Method(typeof(OptionsMenu), "ChangeCategory");
        for (int frame = 0; frame < 180; frame++) // 最大3秒ほど待つ
        {
            yield return null;
            OptionsMenu om = UnityEngine.Object.FindObjectOfType<OptionsMenu>(); // 有効なものだけ見つかる
            if (om == null || fiCats == null || fiCur == null || miChange == null) continue;
            IEnumerable cats = fiCats.GetValue(om) as IEnumerable;
            if (cats == null) continue;
            int idx = 0, target = -1;
            foreach (object o in cats)
            {
                GameObject go = o as GameObject;
                if (go != null && go.GetComponentInChildren<ModSettingsPageDifficulty>(true) != null) { target = idx; break; }
                idx++;
            }
            if (target < 0) continue;
            int cur = (int)fiCur.GetValue(om);
            if (target != cur) miChange.Invoke(om, new object[] { target - cur });
            MyPlugin.Log.LogInfo("[ModSettings] Jumped to the Difficulty page (" + cur + " -> " + target + ").");
            yield break;
        }
        MyPlugin.Log.LogWarning("[ModSettings] Could not jump to the Difficulty page.");
    }

    // ---- カーソル消失の防止 ----
    // タイトル画面のカーソル（CursorController）は、画面（CursorInitiator）が有効になるたびに作り直され、古いものは消える。
    // Custom → OPTIONS → 戻る、で画面の表示を直接切り替えると、カーソルが消えたまま（または隠れたまま）になることがある。
    // タイトル画面にいる間だけ見張り、トランジション中でないのにカーソルが無い／使えない／隠れている状態が続いたら、作り直す・表示し直す。
    static bool cursorGuardRunning;

    static void StartCursorGuard()
    {
        if (cursorGuardRunning || MyPlugin.Instance == null) return;
        cursorGuardRunning = true;
        MyPlugin.Instance.StartCoroutine(CursorGuard());
    }

    static IEnumerator CursorGuard()
    {
        PropertyInfo piCursor = AccessTools.Property(typeof(CursorController), "Instance");
        MethodInfo miHide = AccessTools.Method(typeof(CursorController), "Hide");
        MethodInfo miInit = AccessTools.Method(typeof(CursorInitiator), "Inititate");
        PropertyInfo piTrans = AccessTools.Property(typeof(GlobalCam), "TransitionActive");
        int noMenu = 0, bad = 0, hiddenCount = 0;
        while (true)
        {
            yield return new WaitForSecondsRealtime(0.2f);
            try
            {
                if (UnityEngine.Object.FindObjectOfType<MainMenu>() == null)
                {
                    if (++noMenu >= 10) break; // タイトル画面を離れた（約2秒）ので、見張りを終える
                    continue;
                }
                noMenu = 0;

                GlobalCam gc = UnityEngine.Object.FindObjectOfType<GlobalCam>();
                if (gc != null && piTrans != null && (bool)piTrans.GetValue(gc, null)) { bad = 0; hiddenCount = 0; continue; } // トランジション中は触らない

                CursorController cc = piCursor != null ? piCursor.GetValue(null, null) as CursorController : null;
                Behaviour rc = cc != null ? DoorBurner.GetRaw(cc, "graphicRaycaster") as Behaviour : null;
                bool valid = cc != null && cc.gameObject.activeInHierarchy && rc != null && rc.isActiveAndEnabled;

                if (!valid)
                {
                    hiddenCount = 0;
                    if (++bad < 2) continue; // 0.4秒以上続いたら直す
                    CursorInitiator best = null;
                    foreach (CursorInitiator ci in UnityEngine.Object.FindObjectsOfType<CursorInitiator>()) // 有効なものだけ
                        if (ci != null) best = ci; // 複数あれば、最後に見つかったもの
                    if (best != null && miInit != null)
                    {
                        miInit.Invoke(best, null);
                        MyPlugin.Log.LogInfo("[ModSettings] Cursor was missing: recreated it on '" + best.gameObject.name + "'.");
                    }
                    bad = 0;
                    continue;
                }

                bad = 0;
                object hid = DoorBurner.GetRaw(cc, "hidden");
                if (hid is bool && (bool)hid)
                {
                    if (++hiddenCount >= 3 && miHide != null) // 0.6秒以上隠れたままなら、表示し直す
                    {
                        miHide.Invoke(cc, new object[] { false });
                        MyPlugin.Log.LogInfo("[ModSettings] Cursor was hidden: showed it again.");
                        hiddenCount = 0;
                    }
                }
                else hiddenCount = 0;
            }
            catch (Exception ex) { MyPlugin.Log.LogWarning("[ModSettings] Cursor guard failed: " + ex.Message); }
        }
        cursorGuardRunning = false;
    }

    static void LockPrefix() { SyncLock(); }

    // 画面上のバー・数値・プリセット名を、いまの設定値に合わせる
    internal static void RefreshWidgets()
    {
        foreach (Widget w in widgets)
        {
            if (w == null || w.Bars == null) continue;
            try
            {
                fiVal.SetValue(w.Bars, w.S.Index + 1); // バーは「選択番号 + 1」本（いちばん低い値でも緑が1本は見える）
                miUpdateBars.Invoke(w.Bars, null);
                if (w.ValueText != null) w.ValueText.text = w.S.ValueLabel;
            }
            catch { }
        }
        RefreshPresetLabels();
    }

    internal static void RefreshPresetLabels()
    {
        string name = "Preset: " + CurrentPresetName();
        foreach (TextMeshProUGUI t in presetLabels) if (t != null) t.text = name;
    }
}

// ---- ページの共通部分（OptionsAPI の作成用関数は protected なので、派生クラスの中から呼ぶ）----
public abstract class ModSettingsPageBase : CustomOptionsCategory
{
    // 文字を折り返さず、1行で表示する（単語の途中で改行されるのを防ぐ）
    protected static void NoWrap(TextMeshProUGUI t)
    {
        if (t == null) return;
        try { t.enableWordWrapping = false; t.overflowMode = TextOverflowModes.Overflow; } catch { }
    }

    // 1行（ラベル + バー + 現在値）を作る
    protected void BuildRow(ModSetting s, int row)
    {
        float y = ModSettings.TOP_Y - ModSettings.ROW_STEP * row;
        NoWrap(CreateText("Lbl_" + s.Key, s.Label, new Vector3(ModSettings.LABEL_X, y, 0f), BaldiFonts.BoldComicSans12, TextAlignmentOptions.Left, new Vector2(ModSettings.LABEL_W, 18f), Color.black, false));
        TextMeshProUGUI valText = CreateText("Val_" + s.Key, s.ValueLabel, new Vector3(ModSettings.VALUE_X, y, 0f), BaldiFonts.BoldComicSans12, TextAlignmentOptions.Center, new Vector2(ModSettings.VALUE_W, 18f), Color.black, false);

        NoWrap(valText);
        ModSettings.Widget w = new ModSettings.Widget { S = s, ValueText = valText };
        AdjustmentBars bars = null;
        bars = CreateBars(() =>
        {
            try
            {
                int v = (int)ModSettings.fiVal.GetValue(bars);
                if (v < 1) // 0本にはしない（最低でも緑が1本）
                {
                    v = 1;
                    ModSettings.fiVal.SetValue(bars, v);
                    ModSettings.miUpdateBars.Invoke(bars, null);
                }
                s.Index = v - 1;
                valText.text = s.ValueLabel;
                ModSettings.Save();
                ModSettings.RefreshPresetLabels();
            }
            catch (Exception ex) { MyPlugin.Log.LogWarning("[ModSettings] bar changed failed: " + ex.Message); }
        }, "Bars_" + s.Key, new Vector3(ModSettings.BARS_X, y, 0f), s.Values.Length); // 本数 = 選択肢の数（バー n 本 = n 番目の選択肢）
        w.Bars = bars;
        try { bars.transform.localScale = bars.transform.localScale * ModSettings.BAR_SCALE; } catch { }
        try
        {
            ModSettings.fiVal.SetValue(bars, s.Index + 1);
            ModSettings.miUpdateBars.Invoke(bars, null);
        }
        catch { }
        ModSettings.widgets.Add(w);
        try { AddTooltip(bars, s.Tip); } catch (Exception ex) { MyPlugin.Log.LogWarning("[ModSettings] tooltip failed: " + ex.Message); }
    }

    protected void BuildResetButton()
    {
        StandardMenuButton b = CreateTextButton(() => ModSettings.ResetToDefault(), "ResetButton", "Reset to Default",
            new Vector3(0f, ModSettings.RESET_Y, 0f), BaldiFonts.ComicSans18, TextAlignmentOptions.Center, new Vector2(220f, 24f), Color.black);
        try { AddTooltip(b, "Restore every Ritlon setting to the default (Normal)."); } catch { }
    }

    // ページの先頭の1行：「Preset: Normal」の表示 + Easy / Normal / Hard ボタン
    protected void BuildPresetHeader(float y)
    {
        TextMeshProUGUI t = CreateText("PresetLabel", "Preset: " + ModSettings.CurrentPresetName(), new Vector3(-108f, y, 0f), BaldiFonts.BoldComicSans12, TextAlignmentOptions.Left, new Vector2(110f, 18f), Color.black, false);
        ModSettings.presetLabels.Add(t);
        BuildPresetButton(ModPreset.Easy, -30f, y);
        BuildPresetButton(ModPreset.Normal, 45f, y);
        BuildPresetButton(ModPreset.Hard, 120f, y);
    }

    void BuildPresetButton(ModPreset p, float x, float y)
    {
        StandardMenuButton b = CreateTextButton(() => ModSettings.ApplyPreset(p), "Preset_" + p, p.ToString(),
            new Vector3(x, y, 0f), BaldiFonts.ComicSans18, TextAlignmentOptions.Center, new Vector2(72f, 22f), Color.black);
        string tip = p == ModPreset.Easy ? "Gentler Ringo and cast abilities."
                   : p == ModPreset.Hard ? "Faster Ringo, more Moonstones, more enemies, and tougher abilities."
                   : "The default settings.";
        try { AddTooltip(b, tip); } catch { }
    }

    protected void BuildPage(ModSetting[] rows, int firstRow = 0)
    {
        try
        {
            for (int i = 0; i < rows.Length; i++) BuildRow(rows[i], firstRow + i);
            BuildResetButton();
            if (ModSettings.InRun)
                CreateText("RunNote", ModSettings.StudioLevel ? "Level Studio levels always use Normal." : "Changes apply from the next run.", new Vector3(0f, ModSettings.RESET_Y - 24f, 0f), BaldiFonts.ComicSans12, TextAlignmentOptions.Center, new Vector2(260f, 16f), Color.black, false);
        }
        catch (Exception ex) { MyPlugin.Log.LogWarning("[ModSettings] page build failed: " + ex); }
    }
}

// ---- 各ページ（左右の移動を減らすため、3ページにまとめている。1ページ最大 11 行）----
// 1ページ目: プリセット + Ringo の設定 + Moonstone の個数
public class ModSettingsPageDifficulty : ModSettingsPageBase
{
    public override void Build()
    {
        try { BuildPresetHeader(ModSettings.TOP_Y); }
        catch (Exception ex) { MyPlugin.Log.LogWarning("[ModSettings] preset header failed: " + ex); }
        BuildPage(new[]
        {
            ModSettings.RingoSpeed, ModSettings.ChaseTimeout, ModSettings.RushTime, ModSettings.StoneSlow, ModSettings.RingoStopNear, ModSettings.Chance("Ringo"),
            ModSettings.StonesF1, ModSettings.StonesF2, ModSettings.StonesF3,
        }, 1);
    }
}

// 2ページ目: Biten / Kagutsuchi / Minto / Kemoneko
public class ModSettingsPageCastA : ModSettingsPageBase
{
    public override void Build()
    {
        BuildPage(new[]
        {
            ModSettings.Chance("Biten"), ModSettings.BitenDates, ModSettings.BitenAvoid,
            ModSettings.Chance("Kagutsuchi"), ModSettings.KagutsuchiElevators, ModSettings.KagutsuchiCalm,
            ModSettings.Chance("Minto"), ModSettings.MintoFlames,
            ModSettings.Chance("Kemoneko"),
        });
    }
}

// 3ページ目: Mr. Whistle / Mogigi / Mr. Kt / Anubis
public class ModSettingsPageCastB : ModSettingsPageBase
{
    public override void Build()
    {
        BuildPage(new[]
        {
            ModSettings.Chance("MrWhistle"), ModSettings.WhistleCopies,
            ModSettings.Chance("Mogigi"), ModSettings.MogigiLock, ModSettings.MogigiCount,
            ModSettings.Chance("MrKtPlayer"), ModSettings.MrktSlots, ModSettings.MrktCopies,
            ModSettings.Chance("Anubis"), ModSettings.AnubisSpeed, ModSettings.AnubisCopies,
        });
    }
}
