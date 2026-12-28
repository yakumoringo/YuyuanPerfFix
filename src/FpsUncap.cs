using System;
using UnityEngine;

namespace PerfDoctor
{
    // 0.13.4：把「不限帧」做成显式开关，默认关。
    // 背景：游戏启动时 QualitySettings.vSyncCount = 1（反编译 Assembly-CSharp.decompiled.cs:92971-92972），
    // 帧率被锁在显示器刷新率。主线程本来就慢时，vSync 会把「刚好超过 16.7ms」的帧压成 30 帧；
    // 关掉 vSync 后出帧节奏按真实帧时间走，帧数才如实反映主线程能力。
    // 代价：可能撕裂；第三方模组的逐帧逻辑会按更高频率执行。
    internal static class FpsUncap
    {
        const int UncappedTarget = 240;

        internal static bool Applied;
        static bool _saved;
        static int _vsync;
        static int _target;

        internal static void Apply()
        {
            try
            {
                if (!Config.UncapFpsOn)
                {
                    Restore();
                    return;
                }
                if (Applied)
                {
                    return;
                }
                if (!_saved)
                {
                    _vsync = QualitySettings.vSyncCount;
                    _target = Application.targetFrameRate;
                    _saved = true;
                }
                QualitySettings.vSyncCount = 0;
                Application.targetFrameRate = UncappedTarget;
                Applied = true;
                PerfDoctorMod.Log("fps uncap: vSync " + _vsync + " -> 0, targetFrameRate " + _target + " -> " + UncappedTarget);
            }
            catch (Exception e)
            {
                PerfDoctorMod.Log("fps uncap failed: " + e.Message);
            }
        }

        internal static void Restore()
        {
            if (!Applied)
            {
                return;
            }
            try
            {
                QualitySettings.vSyncCount = _vsync;
                Application.targetFrameRate = _target;
                Applied = false;
                PerfDoctorMod.Log("fps uncap: 已恢复 vSync " + _vsync + "、targetFrameRate " + _target);
            }
            catch (Exception e)
            {
                PerfDoctorMod.Log("fps uncap restore failed: " + e.Message);
            }
        }
    }
}
