using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using UnityEngine;

namespace PerfDoctor
{
    // 议价面板的每帧显示轮询（BargainUIManager.Update）在空闲时隔帧执行。
    // 原版这个 Update 里没有任何状态推进，只把当前客户的价格写进面板文字；
    // 所以「输入、鼠标移动、客户切换、面板刚打开、交易后」立即放行，
    // 其余帧每 2 帧跑一次即可，代价是空闲数字最多迟一帧。
    //
    // 0.2.0：NegociationUIManager.RefreshClientHeader 那一项（nego_header）已删除——
    // 它同时写头像框矩形 SetRect，窗口缩放/重排后会留旧矩形，属已知副作用，不再保留。
    internal static class PBargainRefresh
    {
        internal static bool Installed;

        internal static void Install(Harmony h)
        {
            if (Installed || h == null) return;
            try
            {
                MethodInfo target = AccessTools.Method(typeof(BargainUIManager), "Update", Type.EmptyTypes);
                FieldInfo client = typeof(BargainUIManager).GetField("trackedClient", BindingFlags.Instance | BindingFlags.NonPublic);
                if (target == null || client == null || client.FieldType != typeof(StoreClient))
                {
                    Installed = true;
                    PerfDoctorMod.Log("bargain refresh throttle: unsupported layout, left unchanged");
                    return;
                }
                h.Patch(target, new HarmonyMethod(AccessTools.Method(typeof(PBargainRefresh), "Prefix")), null);
                Installed = true;
                PerfDoctorMod.Log("bargain refresh throttle installed: idle every 2 frames; open/client/input bypass");
            }
            catch (Exception e)
            {
                PerfDoctorMod.Log("bargain refresh throttle install failed: " + e.Message);
            }
        }

        sealed class State
        {
            internal BargainUIManager Owner;
            internal bool WasOpen;
            internal int LastFrame;
            internal Vector3 LastMouse;
            public State() { }
        }

        static readonly ConditionalWeakTable<BargainUIManager, State> States =
            new ConditionalWeakTable<BargainUIManager, State>();

        // 面板通常只有一个实例：命中后把 State 直接缓存在这里，之后每帧不再查表。
        // 实例变了（重建面板）才回 ConditionalWeakTable 取一次；表仍负责生命周期，
        // 静态缓存最多强引用到最近一个实例为止。
        static State _cached;

        static bool Prefix(BargainUIManager __instance, StoreClient ___trackedClient)
        {
            if (!Config.BargainRefreshOn) return true;
            State state = _cached;
            if ((object)state == null || !ReferenceEquals(state.Owner, __instance))
            {
                state = States.GetOrCreateValue(__instance);
                state.Owner = __instance;
                _cached = state;
            }
            if (!__instance.IsOpen)
            {
                state.WasOpen = false;
                return true;
            }
            StoreClient client = null;
            if (PlayerStore.Instance != null && PlayerStore.Instance.currentClientInstance != null)
                client = PlayerStore.Instance.currentClientInstance.GetClientBlueprint();
            // 由廉到贵短路：鼠标位移先判，其次滚轮，最后才碰 Input.anyKey（全键盘扫描，最贵）。
            Vector3 mouse = Input.mousePosition;
            bool input = mouse != state.LastMouse || Input.mouseScrollDelta.sqrMagnitude > 0f || Input.anyKey;
            bool run = !state.WasOpen || input || !ReferenceEquals(client, ___trackedClient)
                || Time.frameCount - state.LastFrame >= 2;
            state.WasOpen = true;
            state.LastMouse = mouse;
            if (run) state.LastFrame = Time.frameCount;
            return run;
        }
    }
}
