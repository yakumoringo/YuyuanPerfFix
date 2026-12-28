using System;
using HarmonyLib;
using UnityEngine;

namespace PerfDoctor
{
    // 本地 mod 先于 workshop mod 加载，OnEnable 那一刻
    // StolenHeatDisplay / ShowItemNames / UpperBlackGlove 的程序集还没进 AppDomain，
    // AccessTools.TypeByName 会静默返回 null（0.0.3~0.0.5 的三个节流补丁因此从未生效）。
    // 这里每秒重试一次，直到两个安装器都报告完成。
    internal sealed class LateInstallHost : MonoBehaviour
    {
        float _next;
        int _tries;

        void Update()
        {
            try
            {
                if (Throttle.Installed && SupplyPool.Done && BayFix.Done) return;
                float now = Time.unscaledTime;
                if (now < _next) return;
                _next = now + 1f;
                _tries++;

                // 补给箱池要用 autostock 缓存，这里提前把它读进内存，
                // 免得第一次开箱才走 EnsureLoaded。
                if (AutoStockCache.Map == null) AutoStockCache.EnsureLoaded();

                if (!Throttle.Installed) Throttle.Install(PerfDoctorMod.H);
                if (!SupplyPool.Done) SupplyPool.Install(PerfDoctorMod.H);
                if (!BayFix.Done) BayFix.Install(PerfDoctorMod.H);

                if (_tries >= 2 && (Throttle.Installed || SupplyPool.Done))
                    PerfDoctorMod.Log("late install: throttle=" + Throttle.Installed + " supply=" + SupplyPool.Done + " after " + _tries + " tries");
            }
            catch (Exception e)
            {
                PerfDoctorMod.Log("late install error: " + e.Message);
            }
        }
    }
}
