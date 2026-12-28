using System;
using System.Globalization;
using System.Reflection;
using HarmonyLib;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace PerfDoctor
{
    // 票 03：数值配置项在滑条旁加精确输入框。
    //
    // 游戏在 LoadModDll 里对本程序集 PatchAll（Assembly-CSharp.decompiled.cs:235482-235488），
    // 这里只挂 [HarmonyPatch] 特性，绝不自建 Harmony 再装一遍。
    //
    // 原生 BuildEntry（Assembly-CSharp.decompiled.cs:231105-231139）给 HasRange 数值项画
    // 224 宽的滑条；本 Prefix 只接管「本模组 + HasRange + int/float」的条目，重建同一行：
    // 标签（保留原生 info 链接）→ 弹性空白 → 滑条 140 → 输入框 100。
    // 其余模组、其余条目一律 return true 走原逻辑。
    //
    // 滑条 id 必须仍是 entry.Key：面板「应用」仍靠 window.Get(entry.Key) 读回。
    // Commit 通过 ConfigEntry<T>.Set 立即生效并落盘（230902-230908）；反射失败时
    // 降级为只同步滑条，等「应用」按原生路径 ApplyBoxed + config.Save。
    [HarmonyPatch(typeof(ModConfigWindow), "BuildEntry")]
    internal static class ConfigInputs
    {
        static bool Prefix(CustomUIBuilder b, ModConfig config, ConfigEntry entry)
        {
            if (b == null || config == null || entry == null) return true;
            if (PerfDoctorMod.ModId == null || config.ModId != PerfDoctorMod.ModId) return true;
            if (!entry.HasRange) return true;

            Type valueType = entry.ValueType;
            if (valueType != typeof(int) && valueType != typeof(float)) return true;

            bool integer = valueType == typeof(int);
            float initial = Convert.ToSingle(entry.BoxedValue, CultureInfo.InvariantCulture);

            string label = entry.Key;
            try
            {
                string text = entry.Label != null ? entry.Label() : null;
                if (!string.IsNullOrEmpty(text)) label = text;
            }
            catch (Exception e)
            {
                PerfDoctorMod.Log("config label failed: " + e.Message);
            }

            // 与原生相同的 info 链接；CustomLinks 的类型是 Dictionary<string, Func<string>>。
            if (entry.Tooltip != null)
            {
                string linkId = "modcfg:" + config.ModId + ":" + entry.Key;
                TMPIconHover.CustomLinks[linkId] = entry.Tooltip;
                label = label + " <link=\"" + linkId + "\"><sprite name=\"info\" tint=1></link>";
            }

            b.BeginRow(4f, TextAnchor.MiddleLeft);
            b.AddLabel(label, "label_" + entry.Key);
            b.AddFlexibleSpace();

            // 滑条 id 必须是 entry.Key：Apply 靠 window.Get(entry.Key) 读回数值。
            b.AddSlider(entry.Min, entry.Max, initial, null, integer, entry.Key);
            CustomUIElement sliderElement = b.Last;
            if (sliderElement != null)
            {
                sliderElement.SetFixedWidth(140f);
                // 隐藏滑条自带的数值文本，数值只由右侧输入框显示。
                if (sliderElement.text != null) sliderElement.text.gameObject.SetActive(false);
            }

            b.AddInput("", Convert.ToString(entry.BoxedValue, CultureInfo.InvariantCulture),
                null, "perf_number_" + entry.Key, null);
            CustomUIElement inputElement = b.Last;
            if (inputElement != null)
            {
                inputElement.SetFixedWidth(100f);
                if (inputElement.input != null)
                {
                    // 与原版 AddInput 的输入框一致：单行（LineType.SingleLine，见 88252）。
                    inputElement.input.lineType = TMP_InputField.LineType.SingleLine;
                    inputElement.input.characterLimit = 24;
                    if (inputElement.input.textComponent != null)
                    {
                        inputElement.input.textComponent.alignment = TextAlignmentOptions.MidlineRight;
                    }
                }
            }

            if (sliderElement != null && sliderElement.root != null && sliderElement.slider != null
                && inputElement != null && inputElement.input != null)
            {
                PerfDoctorNumericField binding = sliderElement.root.AddComponent<PerfDoctorNumericField>();
                binding.slider = sliderElement.slider;
                binding.input = inputElement.input;
                binding.integer = integer;
                binding.entry = entry;
                binding.key = entry.Key;

                inputElement.SetTooltip("范围 " + binding.Format(entry.Min) + " ~ " + binding.Format(entry.Max)
                    + (integer ? "（整数）" : "") + "；回车或失焦提交，越界自动夹紧");

                // 拖动滑条 → 输入框同步；回车/失焦（onEndEdit）→ 提交并回写。
                sliderElement.OnSlider(_ => binding.Sync());
                inputElement.OnInput(_ => binding.Commit());
                binding.Sync();
            }

            b.End();
            return false;
        }
    }

    // 挂在滑条 root 上的双向绑定：格式统一用 G7 或整数，避免 100 宽显示不全。
    public sealed class PerfDoctorNumericField : MonoBehaviour
    {
        internal Slider slider;
        internal TMP_InputField input;
        internal bool integer;
        internal ConfigEntry entry;
        internal string key;
        private MethodInfo setMethod;
        private bool warnedSet;

        internal string Format(float value)
        {
            if (integer)
            {
                return Mathf.RoundToInt(value).ToString(CultureInfo.InvariantCulture);
            }
            return value.ToString("G7", CultureInfo.InvariantCulture);
        }

        internal void Sync()
        {
            if (slider != null && input != null)
            {
                input.SetTextWithoutNotify(Format(slider.value));
            }
        }

        internal void Commit()
        {
            if (slider == null || input == null) return;

            double v;
            bool ok = double.TryParse(input.text, NumberStyles.Float, CultureInfo.InvariantCulture, out v)
                && !double.IsNaN(v) && !double.IsInfinity(v)
                && (!integer || v == Math.Truncate(v));

            if (ok)
            {
                double clamped = Math.Max(slider.minValue, Math.Min(slider.maxValue, v));
                slider.value = (float)clamped;
                // 票面要求「提交后即时生效并持久化」：走 ConfigEntry<T>.Set(T)（ApplyValue + Save）。
                // 失败只降级为「写入滑条，点应用落盘」，不影响面板其余条目。
                ApplyToConfig(clamped);
            }

            // 成功也回写一次规范化文本；失败则把输入框滚回当前值。
            Sync();
        }

        private void ApplyToConfig(double value)
        {
            if (entry == null) return;

            object boxed = integer ? (object)Mathf.RoundToInt((float)value) : (object)(float)value;
            if (Equals(entry.BoxedValue, boxed)) return;

            try
            {
                if (setMethod == null)
                {
                    setMethod = entry.GetType().GetMethod("Set", BindingFlags.Public | BindingFlags.Instance,
                        null, new[] { entry.ValueType }, null);
                }
                if (setMethod == null)
                {
                    if (!warnedSet)
                    {
                        warnedSet = true;
                        PerfDoctorMod.Log("[配置] " + key + " 反射 Set(" + entry.ValueType.Name + ") 失败，仅写滑条，需点应用落盘");
                    }
                    return;
                }

                setMethod.Invoke(entry, new[] { boxed });
                PerfDoctorMod.Log("[配置] " + key + " = " + Format((float)value));
            }
            catch (Exception e)
            {
                if (!warnedSet)
                {
                    warnedSet = true;
                    PerfDoctorMod.Log("[配置] " + key + " 立即保存失败，仅写滑条: " + e.Message);
                }
            }
        }
    }
}
