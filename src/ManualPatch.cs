using System;
using System.Reflection;
using HarmonyLib;

namespace PerfDoctor
{
    // 运行期手装补丁。
    //
    // 背景：游戏在 LoadModDll 里对整程序集 PatchAll，任何一个特性补丁的目标方法
    // 解析失败，整个模组都会被判 running=False（2026-12-05 的 0.10.0 就这样整包没加载）。
    // 所以最容易被外部变化影响的项改成运行期取目标、逐项安装：缺一项只跳一项，其余照装。
    //
    // 0.13.1：扫描器把「AccessTools.Method 的目标类型来自参数」判为 reflection-external，
    // 因此这里不再用泛型 helper 传类型，全部内联字面量 typeof(...)，一眼可查。
    internal static class ManualPatch
    {
        internal static bool Installed;

        internal static void InstallIfNeeded()
        {
            if (Installed)
            {
                return;
            }
            Harmony h = PerfDoctorMod.H;
            if ((object)h == null)
            {
                return;
            }
            int ok = 0;
            int missing = 0;
            InstallShopCache(h, ref ok, ref missing);
            InstallWaterPurify(h, ref ok, ref missing);
            ScrollHeight.Install(h);
            Installed = true;
            KeyCache.InstallGetters(h);
            if (missing > 0)
            {
                PerfDoctorMod.Log("manual patch: 已装 " + ok + " 项，缺席 " + missing + " 项（缺席项本会话跳过）");
            }
        }

        private static void InstallWaterPurify(Harmony h, ref int ok, ref int missing)
        {
            try
            {
                MethodInfo target = AccessTools.Method(typeof(WaterHelper), "PurifyToBaseWater", new Type[] { typeof(GameItem) });
                MethodInfo postfix = AccessTools.Method(typeof(WaterPurifyFixPatch), "Postfix");
                if ((object)target == null || (object)postfix == null)
                {
                    missing++;
                    PerfDoctorMod.Log("manual patch: 目标缺席 water purify fix（本项跳过，其余照装）");
                    return;
                }
                h.Patch(target, postfix: new HarmonyMethod(postfix));
                ok++;
            }
            catch (Exception e)
            {
                missing++;
                PerfDoctorMod.Log("manual patch: water purify fix 安装失败 " + e.Message);
            }
        }

        private static void InstallShopCache(Harmony h, ref int ok, ref int missing)
        {
            try
            {
                MethodInfo target = AccessTools.Method(typeof(EmporiumEntry), "GetAllItems", new Type[0]);
                MethodInfo prefix = AccessTools.Method(typeof(ShopCachePatch), "Prefix");
                MethodInfo postfix = AccessTools.Method(typeof(ShopCachePatch), "Postfix");
                if ((object)target == null || (object)prefix == null || (object)postfix == null)
                {
                    missing++;
                    PerfDoctorMod.Log("manual patch: 目标缺席 shop cache（本项跳过，其余照装）");
                    return;
                }
                h.Patch(target, prefix: new HarmonyMethod(prefix), postfix: new HarmonyMethod(postfix));
                ok++;
            }
            catch (Exception e)
            {
                missing++;
                PerfDoctorMod.Log("manual patch: shop cache 安装失败 " + e.Message);
            }
        }
    }
}
