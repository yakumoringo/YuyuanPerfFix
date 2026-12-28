using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using UnityEngine;

namespace PerfDoctor
{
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
            internal bool WasOpen;
            internal int LastFrame;
            internal Vector3 LastMouse;
            public State() { }
        }

        static readonly ConditionalWeakTable<BargainUIManager, State> States =
            new ConditionalWeakTable<BargainUIManager, State>();
        internal static long Runs;
        internal static long Skips;

        static bool Prefix(BargainUIManager __instance, StoreClient ___trackedClient)
        {
            if (!Config.BargainRefreshOn) return true;
            State state = States.GetOrCreateValue(__instance);
            if (!__instance.IsOpen)
            {
                state.WasOpen = false;
                return true;
            }
            StoreClient client = null;
            if (PlayerStore.Instance != null && PlayerStore.Instance.currentClientInstance != null)
                client = PlayerStore.Instance.currentClientInstance.GetClientBlueprint();
            Vector3 mouse = Input.mousePosition;
            bool input = Input.anyKey || Input.mouseScrollDelta.sqrMagnitude > 0f || mouse != state.LastMouse;
            bool run = !state.WasOpen || input || !ReferenceEquals(client, ___trackedClient)
                || Time.frameCount - state.LastFrame >= 2;
            state.WasOpen = true;
            state.LastMouse = mouse;
            if (run)
            {
                state.LastFrame = Time.frameCount;
                Runs++;
            }
            else Skips++;
            return run;
        }
    }

    // 议价/交易面板的客户头像栏（NegociationUIManager.RefreshClientHeader）。
    // RefreshNow 每帧都跑，而且它在 BuildSignature 指纹比对之前 —— 签名短路只挡
    // Rebuild，挡不住头像栏。这里按「客户引用 + 三个显示字段」拼 key，key 不变就跳过。
    // 原方法体写 displayName / 吸引原因 / 副标题显隐，并调 WildNetworkUI.SetRect 重排头像框
    // （反编译 :173334，面板缩放/重排后会变）。key 覆盖不到布局，所以在窗口缩放后需自行
    // 关开关验证；默认关。
    internal static class PNegoHeader
    {
        internal static bool Installed;
        internal static long Runs;
        internal static long Skips;

        internal static void Install(Harmony h)
        {
            if (Installed) return;
            try
            {
                MethodInfo target = AccessTools.Method(typeof(NegociationUIManager), "RefreshClientHeader", new Type[] { typeof(StoreClient) });
                if ((object)target == null)
                {
                    Installed = true;
                    PerfDoctorMod.Log("nego header throttle: target missing, left unchanged");
                    return;
                }
                MethodInfo prefix = AccessTools.Method(typeof(PNegoHeader), "Prefix");
                if ((object)prefix == null)
                {
                    Installed = true;
                    PerfDoctorMod.Log("nego header throttle: prefix entry missing, left unchanged");
                    return;
                }
                h.Patch(target, prefix: new HarmonyMethod(prefix));
                Installed = true;
                PerfDoctorMod.Log("nego header throttle installed: skip when client and fields unchanged");
            }
            catch (Exception e)
            {
                Installed = true;
                PerfDoctorMod.Log("nego header throttle install error: " + e.Message);
            }
        }

        sealed class State
        {
            internal bool Seen;
            internal StoreClient Client;
            internal string Name;
            internal string AttractedItemId;
            internal string AttractedType;
        }

        static readonly ConditionalWeakTable<NegociationUIManager, State> States =
            new ConditionalWeakTable<NegociationUIManager, State>();

        static bool Prefix(NegociationUIManager __instance, StoreClient storeClient)
        {
            if (!Config.NegoHeaderOn) return true;
            State state = States.GetOrCreateValue(__instance);
            string name = (object)storeClient == null ? null : storeClient.displayName;
            string itemId = (object)storeClient == null ? null : storeClient.attractedItemId;
            string type = (object)storeClient == null ? null : storeClient.attractedType;
            if (state.Seen && ReferenceEquals(state.Client, storeClient)
                && state.Name == name && state.AttractedItemId == itemId && state.AttractedType == type)
            {
                Skips++;
                return false;
            }
            state.Seen = true;
            state.Client = storeClient;
            state.Name = name;
            state.AttractedItemId = itemId;
            state.AttractedType = type;
            Runs++;
            return true;
        }
    }
}
