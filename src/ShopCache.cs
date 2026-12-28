using System;
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;

namespace PerfDoctor
{
    // 全店物品清单同帧缓存（0.8.0，M6）
    //
    // 反编译：反编译/decomp/asm/Assembly-CSharp.decompiled.cs:221434
    //   public List<GameItem> GetAllItems()
    //     List<GameItem> list = new List<GameItem>();
    //     list.AddRange(GraphUtils.FindChildrenType<GameItem>(...)) x10 段容器
    // 每调一次就新分配一个列表、并把十段容器各扫一遍；全仓 40+ 处调用点，
    // 进商店/补货/结账这类流程里会在同一帧内被反复索要同一份清单。
    //
    // 做法：同一帧、同一个 EmporiumEntry 的第二次及以后调用，直接返回上一份结果的副本。
    //   - 返回值仍是独立 List，调用方随便改都不会污染缓存（与原版语义一致）；
    //   - 跨帧一律失效重扫，所以帧与帧之间的增删物品照原版立刻可见；
    //   - 读档/解码期间（LoadPhase.Active）完全不走缓存：那时容器正在被逐条填充，
    //     同一帧里前面拿到的清单可能缺条，宁可多扫一次也不给错数据。
    //   - 关掉 perf_shop_cache 即完全回到原版逐次重扫。
    // 0.12.0：按「补丁里不留探针」整份删掉计数与计时输出，只保留缓存本身。
    internal static class ShopCache
    {
        static int _frame = -1;
        static EmporiumEntry _owner;
        static List<GameItem> _snap;
        static bool _warned;

        internal static bool TryServe(EmporiumEntry entry, ref List<GameItem> result)
        {
            if (!Config.ShopCacheOn) return false;
            if (LoadPhase.Active) return false;
            if (_snap == null || _frame != Time.frameCount || !ReferenceEquals(_owner, entry)) return false;
            result = new List<GameItem>(_snap);   // 拷贝构造一步到位，省掉 AddRange 的扩容判断
            return true;
        }

        internal static void Capture(EmporiumEntry entry, List<GameItem> result)
        {
            if (!Config.ShopCacheOn) return;
            if (LoadPhase.Active) return;
            if (result == null) return;
            // C2：超过配置上限的清单不建快照（超大商店的整表复制会长期占内存），
            // 旧快照一并不用，避免下一帧拿旧清单当新结果。本次调用仍返回原版结果。
            if (result.Count > Config.ShopCacheLimit)
            {
                _snap = null;
                _owner = null;
                _frame = -1;
                if (!_warned)
                {
                    _warned = true;
                    PerfDoctorMod.Log("shop cache: 清单超过上限 " + Config.ShopCacheLimit + " 件，超大清单不再缓存");
                }
                return;
            }
            // Postfix 在 Prefix 跳过原版后仍会执行，这里避开「刚服务过」的那一次。
            if (_snap != null && _frame == Time.frameCount && ReferenceEquals(_owner, entry)) return;
            _snap = new List<GameItem>(result);
            _owner = entry;
            _frame = Time.frameCount;
        }

        // P1-4：结算/批量类变动之后主动作废旧快照。
        // 缓存原本只按「帧号 + owner」失效，同一帧里「取清单 → 卖出一批 → 再取清单」
        // 会拿到变动前的旧清单；结算处显式调用这里把那个窗口关掉。
        internal static void Invalidate()
        {
            _snap = null;
            _owner = null;
            _frame = -1;
        }

        internal static void Reset()
        {
            _snap = null;
            _owner = null;
            _frame = -1;
        }
    }

    // 只挂无参重载（H7：按名字找方法必须给参数类型，避免多重重载取错）。
    // 0.11.0 起改由 ManualPatch 手装：目标缺席只跳过本项，不让整包 PatchAll 失败。
    internal static class ShopCachePatch
    {
        static bool Prefix(EmporiumEntry __instance, ref List<GameItem> __result)
        {
            try
            {
                if (__instance == null) return true;
                return !ShopCache.TryServe(__instance, ref __result);
            }
            catch (Exception e)
            {
                PerfDoctorMod.Log("shop cache: 缓存查询失败，走原版 " + e.Message);
                return true;
            }
        }

        static void Postfix(EmporiumEntry __instance, List<GameItem> __result)
        {
            try
            {
                if (__instance == null) return;
                ShopCache.Capture(__instance, __result);
            }
            catch (Exception e)
            {
                PerfDoctorMod.Log("shop cache: 快照失败，忽略 " + e.Message);
            }
        }
    }
}
