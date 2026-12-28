using System;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace PerfDoctor
{
    public class PerfDoctorMod : IMod
    {
        internal static ModManifest Man;
        internal static Harmony H;
        internal static string ModId;

        public void Init(ModManifest manifest)
        {
            Man = manifest;
            ModId = manifest != null ? manifest.ID : null;
        }

        // 游戏在 LoadModDll 里已经 new Harmony("mod."+ID) 并 PatchAll 过我们的程序集
        // （Assembly-CSharp.decompiled.cs:235482-235488），而且发生在 mod.OnEnable() 之前。
        // 所以这里绝不能再自建 Harmony 再 PatchAll 一遍——那会让每个 Prefix/Postfix
        // 各跑两次，日志整片双打。
        // 运行期还要挂的补丁复用游戏那一个实例，但拿到它必须等 OnEnable 之后
        // （LoadedMod 是在 OnEnable 返回后才 mods.Add 的），因此交给 LateInstallHost 在第一帧解析。
        public void OnEnable()
        {
            try
            {
                Config.Init();
                Log("version: " + Version());
                Log("config file: " + ModConfig.RootFolder + "\\" + ModId + ".json");
                GcTune.Apply();
                FpsUncap.Apply();

                // 晚安装重试需要一个常驻宿主（游戏在第一帧之后才把自己加进 ModLoader.Mods）。
                GameObject host = new GameObject("YuyuanPerfFixInstall");
                UnityEngine.Object.DontDestroyOnLoad(host);
                host.hideFlags = HideFlags.HideAndDontSave;
                host.AddComponent<LateInstallHost>();

                // 0.13.40：读档进度条常驻组件，不随 LateInstallHost 销毁；读档由 LoadPhasePatch 触发。
                LoadProgressOverlay.Install();
            }
            catch (Exception e)
            {
                Debug.LogError("[芋圆性能] enable failed: " + e);
            }
        }

        public void OnDisable()
        {
            // 先把还在累积里的陈化天数落盘，再卸补丁，避免丢天数。
            try { AgerBatchAgePatch.Flush(); }
            catch (Exception e) { Log("ager batch flush failed: " + e); }
            try { ShopCache.Reset(); }
            catch (Exception e) { Log("shop cache reset failed: " + e); }
            try { PHoverValueCache.Reset(); }
            catch (Exception e) { Log("hover value cache reset failed: " + e); }
            // 若停用瞬间正处在批量操作作用域里，先把暂存的形状校验/库存刷新收尾，
            // 直接 Reset 会把还没 Flush 的作用域丢在半路。
            try { BatchOps.End(); }
            catch (Exception e) { Log("batch ops end on disable failed: " + e); }
            try { BatchOps.Reset(); }
            catch (Exception e) { Log("batch ops reset failed: " + e); }
            try { FpsUncap.Restore(); }
            catch (Exception e) { Log("fps uncap restore failed: " + e); }
            try { DirectoryRefix.Uninstall(); }
            catch (Exception e) { Log("directory refix uninstall failed: " + e); }
            // 资源回调推迟：关模组前先把已排队但还没补跑的回调补发完（P0-4），
            // 否则这些模组的 Loaded 回调永远不跑，物品/UI 注册缺失；补发失败才丢弃。
            try
            {
                AssetDefer.FlushAll("disable");
                AssetDefer.Reset();
            }
            catch (Exception e) { Log("asset defer flush-on-disable failed: " + e); }
            // 0.13.40：进度条常驻组件随模组停用一并清理，重新启用后由 OnEnable 重新安装。
            try { LoadProgressOverlay.Reset(); }
            catch (Exception e) { Log("load progress overlay reset failed: " + e); }
            // P1-3：销毁晚安装宿主并清掉一次性状态，重新启用后才会重新安装。
            try { LateInstallHost.Reset(); }
            catch (Exception e) { Log("late install host reset failed: " + e); }
            try { TextureCompress.Reset(); }
            catch (Exception e) { Log("texture compress reset failed: " + e); }
            // H 是游戏为本模组建的实例；票 01 整改：必须带 id，
            // 无参 UnpatchAll() 会被扫描器判 Hard("unpatch-all")。
            try { if (H != null) H.UnpatchAll(H.Id); }
            catch (Exception e) { Log("unpatch all failed: " + e); }
            H = null;
            ManualPatch.Installed = false;
        }

        // 从 ModLoader.Mods 取本模组那条的 Harmony 实例（游戏已用它 PatchAll 过）。
        internal static Harmony ResolveHarmony()
        {
            try
            {
                System.Collections.Generic.List<LoadedMod> mods = ModLoader.Mods;
                if (mods == null) return null;
                for (int i = 0; i < mods.Count; i++)
                {
                    LoadedMod m = mods[i];
                    if (m == null || m.Manifest == null) continue;
                    if (m.Manifest.ID != ModId) continue;
                    return m.HarmonyInstance;
                }
            }
            catch (Exception e)
            {
                Log("resolve harmony failed: " + e.Message);
            }
            return null;
        }

        // 实机日志自证：打印程序集自带的版本（csproj 从 manifest.xml 的 ModVersion 注入），
        // 这样确认「跑的是哪份 dll」只需看日志首行，不必事后比对 sha。
        internal static string Version()
        {
            try
            {
                AssemblyInformationalVersionAttribute a = (AssemblyInformationalVersionAttribute)
                    Attribute.GetCustomAttribute(typeof(PerfDoctorMod).Assembly, typeof(AssemblyInformationalVersionAttribute));
                return a != null ? a.InformationalVersion : "unknown";
            }
            catch (Exception e)
            {
                return "unknown (" + e.Message + ")";
            }
        }

        internal static void Log(string s) { Debug.Log("[芋圆性能] " + s); }
    }
}
