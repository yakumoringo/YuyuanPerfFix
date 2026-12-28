using System.Collections.Generic;
using HarmonyLib;

namespace PerfDoctor
{
    // 原生 GetTag = InitTagString(tag)[ContainsKey + 可能 Add] 再 dict[tag][第二次哈希]。
    // 命中时 InitTagString 是纯 no-op，故直接 TryGetValue 命中可省掉一次哈希；
    // 未命中一律交还原生，保留"首次访问建条目"的副作用。
    // 原生 IsTag 已经是单次 GetValueOrDefault(内部即 TryGetValue)，无需也无法加速，故不挂。
    // 注意：不能用反射取 <dict>k__BackingField —— ModScanner 会把 Type.GetField 判为
    // reflection-external 并拒绝加载（已实测）。TagSystem.dict 的 getter 是 public，直接用。
    [HarmonyPatch(typeof(TagSystem), "GetTag", new System.Type[] { typeof(string) })]
    internal static class PTagSystemGetTag
    {
        static bool Prefix(TagSystem __instance, string tag, ref TagState __result)
        {
            if (!Config.TagFastOn) return true;
            if ((object)__instance == null || tag == null) return true;
            Dictionary<string, TagState> d = __instance.dict;
            if (d == null) return true;
            TagState st;
            if (d.TryGetValue(tag, out st)) { __result = st; return false; }
            return true;
        }
    }
}
