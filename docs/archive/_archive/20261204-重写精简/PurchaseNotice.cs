using System;
using System.Reflection;
using HarmonyLib;

namespace PerfDoctor
{
    // Installation-wide acknowledgement, deliberately independent of save slots and fix toggles.
    [HarmonyPatch(typeof(PlayerStore), "LoadGame", new Type[] { })]
    [HarmonyPatch(typeof(PlayerStore), "StartNewGame", new Type[] { })]
    internal static class PurchaseNotice
    {
        private const string Marker = "purchase-workaround-notice.txt";
        private static bool _ready;
        private static bool _checked;
        internal static bool Shown;
        private static readonly FieldInfo CancelAction = AccessTools.Field(typeof(OverlayHandler), "currentCancelAction");

        internal static void Postfix() { Ready(); }
        internal static void Ready() { _ready = true; }

        internal static void TryShow()
        {
            if (Shown || !_ready || string.IsNullOrEmpty(PerfDoctorMod.ModId)) return;
            try
            {
                if (!_checked)
                {
                    Shown = ModHelper.ReadModDataFileText(PerfDoctorMod.ModId, Marker) == "shown";
                    _checked = true;
                    if (Shown) return;
                }
                if (!PlayerStore.HasInstance || EmporiumEntry.Instance == null ||
                    MapUIManager.Instance == null || MapUIManager.Instance.isOutside) return;
                OverlayHandler overlay = OverlayHandler.current;
                if (overlay == null || (CancelAction != null && CancelAction.GetValue(overlay) != null)) return;
                overlay.ShowConfirmation("购买物品暂时不见时的处理方法",
                    new RichTextBuilder().Add("如果购买后物品暂时没有出现在背包里，请先点击店内的记账本，再检查背包。\n\n玩家实测：点击记账本后，暂时不见的物品会重新回到背包。这是临时处理方式，不代表吞物品的根因已经修复。\n\n本提示仅显示一次，之后进入商店或重启游戏不再显示。").Build(),
                    null, null, showYes: false, no: "知道了");
                Shown = true;
                ModHelper.WriteModDataFileText(PerfDoctorMod.ModId, Marker, "shown");
                PerfDoctorMod.Log("purchase workaround notice: shown");
            }
            catch (Exception ex)
            {
                PerfDoctorMod.Log("purchase workaround notice failed: " + ex);
                // Do not spam a broken UI or storage API every second.
                Shown = true;
            }
        }
    }
}
