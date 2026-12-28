using System;
using HarmonyLib;
using UnityEngine;

namespace PerfDoctor
{
    // 游戏在 OnEnable 期间还没把本模组加进 ModLoader.Mods，
    // 所以游戏的 Harmony 实例要等第一帧再解析。
    // 这里每秒重试一次，直到所有安装器都报告完成（装上或判定目标缺席）。
    //
    // 0.12.0：按「补丁里不留探针」删除 Diag 帧统计与拖拽预热宿主；
    // 本宿主只剩 GC 切片值守、陈化跨帧落盘与四个运行期安装器。
    internal sealed class LateInstallHost : MonoBehaviour
    {
        float _next;
        int _tries;
        bool _announced;
        // 安装器全部到位（装上，或目标缺席已退避，或开关关着）后置位，之后每帧不再重试。
        static bool _done;

        // P1-3：宿主自己的 GameObject 引用。OnDisable 时整体销毁，
        // 否则重新启用会再 new 一个宿主，两个 Update 同时跑安装与补跑。
        static GameObject _host;

        void Awake()
        {
            _host = gameObject;
            // 0.13.40：即便 OnEnable 时安装失败/会话中途重载，这里也兜底补装一次进度条常驻组件。
            try { LoadProgressOverlay.Install(); }
            catch (Exception e) { PerfDoctorMod.Log("load progress overlay install failed: " + e.Message); }
        }

        void OnDestroy()
        {
            if (ReferenceEquals(_host, gameObject)) _host = null;
        }

        // P1-3：模组被禁用/卸载时清掉一次性状态与宿主。
        // 不清 _done 的话，重新启用后再也不会重试安装器。
        internal static void Reset()
        {
            _done = false;
            if ((object)_host != null)
            {
                UnityEngine.Object.Destroy(_host);
                _host = null;
            }
        }

        void Update()
        {
            // GC 切片按设置里的毫秒值：内部只在值变化时写一次，这里每帧只做一次整数比较。
            // 放在最前面，安装器全部到位、下面提前 return 之后它仍然要继续跑。
            try { GcTune.Tick(); }
            catch (Exception e) { PerfDoctorMod.Log("gc auto tick failed " + e.Message); }

            // 陈化累积若跨帧就落盘（帧末尾兜底，避免单次调用滞留）。
            try { AgerBatchAgePatch.FlushIfStale(); }
            catch (Exception e) { PerfDoctorMod.Log("ager batch: stale flush failed " + e.Message); }

            // 资源回调推迟（票 10）：第一帧渲染之后逐帧补跑，每帧最多 4 个。
            // 放在提前 return 之前，安装器全部到位后仍要继续跑。
            try { AssetDefer.Tick(); }
            catch (Exception e) { PerfDoctorMod.Log("asset defer tick failed " + e.Message); }

            // 纹理压缩（0.13.37）：每帧推进一小段，放提前 return 之前，
            // 安装器全部到位后剩余纹理仍能压完。
            try { TextureCompress.Tick(); }
            catch (Exception e) { PerfDoctorMod.Log("texture compress tick failed " + e.Message); }

            // 安装器全部到位后直接返回；BargainRefresh 开关关着不算到位，
            // 用户运行期重新打开时仍要能装上，所以这里带上一次开关判断。
            if (_done && (PBargainRefresh.Installed || !Config.BargainRefreshOn)
                && (PHoverValueCache.Installed || PHoverValueCache.Absent || !Config.HoverValueCacheOn)
               ) return;

            try
            {
                // 全部到位（装上，或目标缺席已退避，或开关关着）就不再重试。
                if ((PBargainRefresh.Installed || !Config.BargainRefreshOn)
                    && (PHoverValueCache.Installed || PHoverValueCache.Absent || !Config.HoverValueCacheOn)
                    && (SoldGuard.Installed || SoldGuard.Absent)
                    && (WaterInitGuard.Installed || WaterInitGuard.Absent)
                    && (SaveCompact.Installed || SaveCompact.Absent)
                    && (DirectoryRefix.Installed || DirectoryRefix.Absent)
                    && ManualPatch.Installed
                   )
                {
                    _done = true;
                    return;
                }

                float now = Time.unscaledTime;
                if (now < _next) return;
                _next = now + 1f;
                _tries++;

                // 第一帧开始才解析：游戏在 OnEnable 返回后才把自己加进 ModLoader.Mods。
                if ((object)PerfDoctorMod.H == null)
                {
                    PerfDoctorMod.H = PerfDoctorMod.ResolveHarmony();
                }
                if ((object)PerfDoctorMod.H == null) return;

                // 手装补丁：逐项取目标，缺一项只跳一项，不让整包加载失败。
                try { ManualPatch.InstallIfNeeded(); }
                catch (Exception e) { PerfDoctorMod.Log("manual patch error: " + e.Message); }

                // 议价面板空闲刷新降频（原版 BargainUIManager.Update 显示轮询）。
                if (!PBargainRefresh.Installed && Config.BargainRefreshOn) PBargainRefresh.Install(PerfDoctorMod.H);
                // 悬停估值缓存：目标缺席只跳本项；开关运行时重新打开时仍会重试安装。
                if (!PHoverValueCache.Installed && !PHoverValueCache.Absent && Config.HoverValueCacheOn)
                    PHoverValueCache.InstallIfNeeded(PerfDoctorMod.H);
                // 营业按钮锁死修复。无开关，始终装（Prefix 剔 null + Finalizer 吞异常）。
                if (!SoldGuard.Installed && !SoldGuard.Absent) SoldGuard.Install(PerfDoctorMod.H);
                // 水容器初始化补 ItemMouseDragHandler.current，无开关，始终装。
                if (!WaterInitGuard.Installed && !WaterInitGuard.Absent) WaterInitGuard.Install(PerfDoctorMod.H);
                // 存档压缩：无开关也要装（读旧压缩档靠它），写档是否打包由 Config.SaveCompressOn 决定。
                if (!SaveCompact.Installed && !SaveCompact.Absent) SaveCompact.Install(PerfDoctorMod.H);
                // DSB 存档 NaN 兜底：第三方类型，反射安装，开关关着就不装。
                // 回主菜单目录重注册（原版 DirectoryMaster 只增不减）。
                if (!DirectoryRefix.Installed && !DirectoryRefix.Absent) DirectoryRefix.InstallIfNeeded();

                if (_tries >= 2 && !_announced)
                {
                    _announced = true;
                    PerfDoctorMod.Log("late install: 安装器已就绪");
                }
            }
            catch (Exception e)
            {
                PerfDoctorMod.Log("late install error: " + e.Message);
            }
        }
    }
}
