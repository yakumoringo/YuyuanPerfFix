using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using TMPro;
using UnityEngine;

namespace PerfDoctor
{
    // 第 9 轮 P1：把日切晨报的逐条 UI 创建分帧，避免一次性创建几百行造成单帧长停顿。
    // 只在晨报行数较多时接管；行数少时原版直接跑，风险面最小。
    // 程序顺序保持：清空旧行、清空日志、展示柜提示、租金提示、晨间动作全部同步跑完，
    // 只有「建行」这一步挪到后续帧，行内容与字号规则不变。
    internal static class DayStartBatch
    {
        internal static bool On => Config.DayStartBatchOn;

        internal const int Threshold = 40;

        internal const int PerFrame = 6;

        internal static bool ShouldTake(int count)
        {
            return On && count >= Threshold;
        }
    }

    [HarmonyPatch(typeof(StartOfDayUIManager), "InitPanel", new Type[0])]
    internal static class DayStartBatchPatch
    {
        private static bool Prefix(StartOfDayUIManager __instance)
        {
            try
            {
                if (__instance == null || PlayerStore.Instance == null)
                {
                    return true;
                }
                List<string> logs = PlayerStore.Instance.nightLogs;
                if (logs == null || !DayStartBatch.ShouldTake(logs.Count))
                {
                    return true;
                }
                Transform parent = __instance.contentGroupObject == null ? null : __instance.contentGroupObject.transform;
                if (parent == null)
                {
                    return true;
                }
                for (int i = parent.childCount - 1; i >= 0; i--)
                {
                    UnityEngine.Object.Destroy(parent.GetChild(i).gameObject);
                }
                List<string> copy = new List<string>(logs);
                logs.Clear();
                FinishSync(__instance);
                try
                {
                    __instance.StartCoroutine(RunRows(__instance, parent, copy));
                }
                catch (Exception coroutineError)
                {
                    // 协程起不来（例如物体未激活）时同步补建，绝不丢晨报行。
                    PerfDoctorMod.Log("daystart: coroutine failed, building rows synchronously " + coroutineError.Message);
                    List<TextMeshProUGUI> lines = new List<TextMeshProUGUI>(copy.Count);
                    for (int i = 0; i < copy.Count; i++)
                    {
                        BuildOne(parent, __instance.startOfDayTMPPrefab, copy[i], lines);
                    }
                    Uniformize(__instance, lines);
                }
                return false;
            }
            catch (Exception e)
            {
                PerfDoctorMod.Log("daystart: take over failed " + e.Message);
                return true;
            }
        }

        private static IEnumerator RunRows(StartOfDayUIManager mgr, Transform parent, List<string> logs)
        {
            List<TextMeshProUGUI> lines = new List<TextMeshProUGUI>(logs.Count);
            int built = 0;
            for (int i = 0; i < logs.Count; i++)
            {
                if (BuildOne(parent, mgr.startOfDayTMPPrefab, logs[i], lines))
                {
                    built++;
                }
                if (built > 0 && built % DayStartBatch.PerFrame == 0)
                {
                    yield return null;
                }
            }
            Uniformize(mgr, lines);
        }

        private static bool BuildOne(Transform parent, GameObject prefab, string log, List<TextMeshProUGUI> lines)
        {
            try
            {
                GameObject go = UnityEngine.Object.Instantiate(prefab, parent);
                TextMeshProUGUI text = go.GetComponent<TextMeshProUGUI>();
                if (text == null)
                {
                    return false;
                }
                text.fontSizeMin = 11f;
                text.text = "-" + log;
                lines.Add(text);
                return true;
            }
            catch (Exception e)
            {
                PerfDoctorMod.Log("daystart: build row failed " + e.Message);
                return false;
            }
        }

        private static void Uniformize(StartOfDayUIManager mgr, List<TextMeshProUGUI> lines)
        {
            if (lines.Count == 0)
            {
                return;
            }
            try
            {
                MethodInfo method = AccessTools.Method(typeof(StartOfDayUIManager), "UniformizeLogLineSizes", new Type[] { typeof(List<TextMeshProUGUI>) });
                if (method == null)
                {
                    return;
                }
                IEnumerator routine = (IEnumerator)method.Invoke(mgr, new object[] { lines });
                if (routine != null)
                {
                    mgr.StartCoroutine(routine);
                }
            }
            catch (Exception e)
            {
                PerfDoctorMod.Log("daystart: uniformize failed " + e.Message);
            }
        }

        private static void FinishSync(StartOfDayUIManager mgr)
        {
            try
            {
                mgr.displayCaseReminder.SetActive(PlayerStore.Instance.isDisplayCaseIntroduced);
                Rent(mgr);
                List<Action> actions = PlayerStore.Instance.nightlyAction;
                if (actions == null)
                {
                    return;
                }
                for (int i = 0; i < actions.Count; i++)
                {
                    Action action = actions[i];
                    if (action == null)
                    {
                        continue;
                    }
                    try
                    {
                        action();
                    }
                    catch (Exception e)
                    {
                        PerfDoctorMod.Log("daystart: nightly action failed " + e.Message);
                    }
                }
                actions.Clear();
            }
            catch (Exception e)
            {
                PerfDoctorMod.Log("daystart: finish failed " + e.Message);
            }
        }

        private static void Rent(StartOfDayUIManager mgr)
        {
            PlayerStore store = PlayerStore.Instance;
            if (store.GetRentDayCounter() <= 2 && !store.IsPropertyPaid)
            {
                string text = store.isPayingMortgage
                    ? LocHelper.GetLocalizedUI("ui_startofday_mortgage_keyword")
                    : LocHelper.GetLocalizedUI("ui_startofday_rent_keyword");
                int amount = store.isPayingMortgage ? store.mortgageWeeklyPayment : store.rentValue;
                int counter = store.GetRentDayCounter();
                if (counter == 0)
                {
                    mgr.rentReminderTMP.text = LocHelper.GetLocalizedUI("ui_startofday_due_today", amount, text);
                }
                else if (counter == 1)
                {
                    mgr.rentReminderTMP.text = LocHelper.GetLocalizedUI("ui_startofday_due_tomorrow", amount, text);
                }
                else
                {
                    mgr.rentReminderTMP.text = LocHelper.GetLocalizedUI("ui_startofday_due_in_days", amount, text, counter);
                }
                mgr.rentReminder.SetActive(true);
            }
            else
            {
                mgr.rentReminder.SetActive(false);
            }
        }
    }
}
