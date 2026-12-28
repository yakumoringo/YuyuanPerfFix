using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace PerfDoctor
{
    // 资源回调推迟（票 10，0.13.11）。
    //
    // 原版在 ModLoader 加载链末尾对每个 mod 调 ModHook.FireOnModAssetsLoaded
    // （反编译 Assembly-CSharp.decompiled.cs:264061，唯一调用点），
    // 这段发生在启动黑洞内部：回调里有 mod 建 UI、注册物品、读数据，
    // 全部串行跑完才轮到主菜单渲染。
    //
    // 打开后：调用先入队并短路原方法，第一帧渲染之后再逐帧补跑，
    // 每帧最多 4 个 mod，让主菜单能先出来；补跑顺序与原版一致（FIFO）。
    // 硬上界：ModItemDirectory.InitDirectory 之前必须冲干净——
    // tank 这类 mod 在那一步注册物品并立刻激活，缺了回调会出空引用。
    internal static class AssetDefer
    {
        const int PerFrame = 4;

        static readonly Queue<LoadedMod> _queue = new Queue<LoadedMod>();
        // 已经入过队（或已补跑过）的 mod。0.13.11 少了这份去重：Tick 里反射调
        // FireOnModAssetsLoaded 会再次进 Prefix，ShouldDefer 又返回 true，
        // 于是事件永远不触发、队列永远排不空——所有 mod 的 OnModAssetsLoaded 都被吞掉。
        // 实测证据：FastQuit 靠这个事件登记 mod 清单，退出时从「跳过 209 个」变成「跳过 0 个」，
        // 于是逐个跑 OnDisable 卡在退出（Player.log:18632）。
        static readonly HashSet<LoadedMod> _passed = new HashSet<LoadedMod>();
        static int _enqueueFrame = -1;
        static int _total;
        static bool _drainLogged;
        static MethodInfo _fire;
        static bool _fireWarned;

        // 游戏方法 FireOnModAssetsLoaded 是 internal（Assembly-CSharp.decompiled.cs:261683），
        // 跨程序集只能反射调用；参数类型写死 LoadedMod，取不到只告警一次、不静默。
        static MethodInfo FireMethod
        {
            get
            {
                if ((object)_fire == null)
                {
                    _fire = typeof(ModHook).GetMethod("FireOnModAssetsLoaded",
                        BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public,
                        null, new Type[] { typeof(LoadedMod) }, null);
                }
                return _fire;
            }
        }

        internal static void Fire(LoadedMod mod)
        {
            MethodInfo m = FireMethod;
            if ((object)m == null)
            {
                if (!_fireWarned)
                {
                    _fireWarned = true;
                    PerfDoctorMod.Log("asset defer: FireOnModAssetsLoaded 取不到，推迟回退为同步执行");
                }
                return;
            }
            m.Invoke(null, new object[] { mod });
        }

        internal static int Pending { get { return _queue.Count; } }

        internal static bool ShouldDefer(LoadedMod mod)
        {
            if (!Config.AssetDeferOn) return false;
            if (mod == null || mod.Manifest == null) return false;
            // 反射取不到原方法就整条退避：宁可不推迟，也不能把回调弄丢。
            if ((object)FireMethod == null) return false;
            // 补跑时反射调用会再进一次 Prefix：放过，让原方法真正触发事件。
            if (_passed.Contains(mod)) return false;
            if (_enqueueFrame < 0) _enqueueFrame = Time.frameCount;
            return true;
        }

        internal static void Enqueue(LoadedMod mod)
        {
            if (mod == null) return;
            _passed.Add(mod);
            _queue.Enqueue(mod);
        }

        // 每帧调用：入队那一帧不动（主菜单还等着渲染），之后每帧最多补 4 个。
        internal static void Tick()
        {
            if (_queue.Count == 0) return;
            if (!Config.AssetDeferOn)
            {
                FlushAll("setting off");
                return;
            }
            if (_enqueueFrame < 0 || Time.frameCount <= _enqueueFrame) return;
            int n = 0;
            while (_queue.Count > 0 && n < PerFrame)
            {
                LoadedMod m = _queue.Dequeue();
                try { Fire(m); }
                catch (Exception e) { PerfDoctorMod.Log("asset defer tick flush failed: " + e.Message); }
                n++;
            }
            _total += n;
            if (_queue.Count == 0 && _total > 0 && !_drainLogged)
            {
                _drainLogged = true;
                PerfDoctorMod.Log("asset defer: drained " + _total + " callbacks");
            }
        }

        internal static void FlushAll(string why)
        {
            int n = 0;
            while (_queue.Count > 0)
            {
                LoadedMod m = _queue.Dequeue();
                try { Fire(m); }
                catch (Exception e) { PerfDoctorMod.Log("asset defer flush(" + why + ") failed: " + e.Message); }
                n++;
            }
            if (n > 0) PerfDoctorMod.Log("asset defer: flushed " + n + " at " + why);
        }

        internal static void Reset()
        {
            _queue.Clear();
            _passed.Clear();
            _total = 0;
            _drainLogged = false;
            _enqueueFrame = -1;
        }
    }

    // 推迟入口：Prefix 问「要不要推迟」，要推迟就入队并返回 false 短路原方法。
    [HarmonyPatch(typeof(ModHook), "FireOnModAssetsLoaded")]
    internal static class PAssetCallbackDefer
    {
        static bool Prefix(LoadedMod mod)
        {
            if (!AssetDefer.ShouldDefer(mod)) return true;
            AssetDefer.Enqueue(mod);
            return false;
        }
    }

    // 硬上界：物品目录初始化之前把推迟的回调全部补跑完，保证注册顺序不破。
    [HarmonyPatch(typeof(ModItemDirectory), "InitDirectory")]
    internal static class PAssetDeferUpperBound
    {
        static void Prefix()
        {
            // 切换开关后仍须兑现先前排队的回调。
            if (AssetDefer.Pending > 0) AssetDefer.FlushAll("InitDirectory");
        }
    }
}
