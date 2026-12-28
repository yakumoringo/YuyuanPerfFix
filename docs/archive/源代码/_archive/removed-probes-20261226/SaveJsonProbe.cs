using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace PerfDoctor
{
    // 0.13.18：存档坏 JSON 根因取证（0.13.24 起默认关；需要时在设置里手动打开，取证完关掉）。
    // 压缩后的 LOC2 段直接跳过，不把压缩文本当坏 JSON 误报。
    // 现场：DSB NativeSaveIsolation.Begin 用 JsonUtility.FromJson<SaveState> 解析 11 个
    // *InvJSON 字段失败（Invalid value.），但它自己吞异常，看不到是哪个字段、哪段内容。
    // 0.13.19：挂点从 SaveGame 挪到 WriteSlotFile —— DSB 的 NativeSaveIsolation.Begin
    // 实际是在 PlayerStore.WriteSlotFile 的 Prefix 里解析（DSB 反编译 :25332-25341），
    // 而 WriteSlotFile 才会把 *InvJSON 填上文本；SaveGame 阶段这些字段还是空的，
    // 所以 0.13.18 在 SaveGame 上只看得到 ok=0 bad=0。
    // 这里同样在 WriteSlotFile 之前用「同一个 SaveState 类型」复刻 DSB 的解析，
    // 只读不写：失败时记字段名、长度、NaN/Infinity 计数与首个 NaN 的上下文。
    [HarmonyPatch(typeof(PlayerStore), "WriteSlotFile")]
    internal static class SaveJsonProbe
    {
        static FieldInfo[] _fields;
        static readonly HashSet<string> Seen = new HashSet<string>();

        static void Prefix(PlayerStore __instance)
        {
            if (!Config.SaveProbeOn || __instance == null) return;
            try
            {
                if (_fields == null)
                {
                    List<FieldInfo> list = new List<FieldInfo>();
                    foreach (FieldInfo f in typeof(PlayerStore).GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
                    {
                        if (f.FieldType == typeof(string) && f.Name.EndsWith("InvJSON")) list.Add(f);
                    }
                    _fields = list.ToArray();
                }

                int ok = 0, bad = 0, filled = 0, skipped = 0;
                foreach (FieldInfo f in _fields)
                {
                    string text = f.GetValue(__instance) as string;
                    if (string.IsNullOrEmpty(text)) continue;
                    filled++;
                    // 已被存档压缩改写成 LOC2 文本的段不是 JSON，交给 SaveCompact 的读档解码验证，不在这里误报。
                    if (SaveCodec.IsCompact(text))
                    {
                        skipped++;
                        continue;
                    }
                    try
                    {
                        JsonUtility.FromJson<SaveState>(text);
                        ok++;
                    }
                    catch (Exception e)
                    {
                        bad++;
                        if (!Seen.Add(f.Name)) continue;
                        PerfDoctorMod.Log("save json bad: field=" + f.Name + " len=" + text.Length
                            + " ex=" + e.GetType().Name + ": " + e.Message);
                        int nan = CountToken(text, "NaN");
                        int inf = CountToken(text, "Infinity");
                        PerfDoctorMod.Log("save json bad: field=" + f.Name + " NaN=" + nan + " Infinity=" + inf);
                        int at = text.IndexOf("NaN", StringComparison.Ordinal);
                        if (at < 0) at = text.IndexOf("Infinity", StringComparison.Ordinal);
                        if (at >= 0)
                        {
                            int from = Math.Max(0, at - 160);
                            int len = Math.Min(320, text.Length - from);
                            PerfDoctorMod.Log("save json bad ctx: " + text.Substring(from, len));
                        }
                    }
                }
                PerfDoctorMod.Log("save json scan: ok=" + ok + " bad=" + bad + " filled=" + filled + " compact=" + skipped + " fields=" + _fields.Length);
            }
            catch (Exception e)
            {
                PerfDoctorMod.Log("save json probe failed: " + e.Message);
            }
        }

        static int CountToken(string s, string token)
        {
            int n = 0, i = 0;
            while ((i = s.IndexOf(token, i, StringComparison.Ordinal)) >= 0) { n++; i += token.Length; }
            return n;
        }
    }
}
