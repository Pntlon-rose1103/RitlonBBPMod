using BepInEx;
using MTM101BaldAPI.SaveSystem;
using System;
using System.Collections.Generic;
using System.IO;

// =====================================================================
// 周回ごとの設定を、ゲームのセーブデータの中に保存する
//   ・新しい周回を始めるたびに、乱数（周回ID）を作り、その周回の設定と一緒にセーブへ書く
//   ・「Continue Saved Game」で再開したときは、セーブの中の設定を読み戻して、その設定で遊ぶ
//   ・「Start New Game」のときは、セーブの中身を使わず、いま選んでいる設定で遊ぶ
//     （同じシードで始めても、前の周回の設定を引きずらない）
// =====================================================================
public class RunSettingsSave : ModdedSaveGameIOBinary
{
    public override PluginInfo pluginInfo { get { return MyPlugin.Instance.Info; } }

    public override void Save(BinaryWriter writer)
    {
        try
        {
            Dictionary<string, int> cur = ModSettings.CurrentRunSnapshot();
            writer.Write(1);                       // 形式のバージョン
            writer.Write(ModSettings.RunNonce);
            writer.Write(cur.Count);
            foreach (KeyValuePair<string, int> kv in cur) { writer.Write(kv.Key); writer.Write(kv.Value); }
        }
        catch (Exception ex) { MyPlugin.Log.LogWarning("[RunSave] save failed: " + ex.Message); }
    }

    public override void Load(BinaryReader reader)
    {
        try
        {
            int ver = reader.ReadInt32();
            int nonce = reader.ReadInt32();
            int n = reader.ReadInt32();
            Dictionary<string, int> d = new Dictionary<string, int>();
            for (int i = 0; i < n; i++) { string k = reader.ReadString(); d[k] = reader.ReadInt32(); }
            ModSettings.SetLoadedRun(nonce, d);
        }
        catch (Exception ex) { MyPlugin.Log.LogWarning("[RunSave] load failed: " + ex.Message); ModSettings.SetLoadedRun(0, null); }
    }

    public override void Reset() { ModSettings.SetLoadedRun(0, null); }

    // CoreGameManager ができたとき：新しい周回か、セーブからの再開かが分かる
    public override void OnCGMCreated(CoreGameManager instance, bool isFromSavedGame) { ModSettings.OnRunCreated(isFromSavedGame); }
}
