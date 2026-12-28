using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using UnityEngine;

namespace PerfDoctor
{
    // P2 悬停估值缓存（0.13.29）
    //
    // 设计参考：agri_hover_value_cache v1.0.4（旁路实现，只读参考，不修改对方）。
    // 目标仅在原版链路生效：
    //   GameItemElement.GetTooltipBasic() 进入时建立当前悬停根；
    //   GameItem.GetCurrentChildValue(bool,bool,bool,bool) 对同一根命中缓存时跳过原计算。
    //
    // 与 0.12.0 删除的旧悬停缓存不同：本实现按物品状态与定价上下文做显式指纹，
    // 每 250ms 复核；指纹变化、异常或超出工具提示范围时回退原版。
    // 指纹覆盖 GetCurrentValue/GetCurrentChildValue 路径（电源标签、特性、事件、容器售价与 IsEmpty）；
    // GetValue 显示路径的 organ/armor/amenities/liquid 数值 helper 不在此缓存路径内。
    // 仍然不是数值改写：缓存保存的是原方法返回值。
    internal static class PHoverValueCache
    {
        internal static bool Installed;
        internal static bool Absent;

        private static readonly long CheckIntervalTicks = Math.Max(1L, Stopwatch.Frequency / 4);
        private static readonly ConditionalWeakTable<GameItem, HoverValueEntry>.CreateValueCallback CreateEntry = CreateCacheEntry;
        private static ConditionalWeakTable<GameItem, HoverValueEntry> _entries =
            new ConditionalWeakTable<GameItem, HoverValueEntry>();
        private static bool _warnedSnapshot;

        private struct TooltipScope
        {
            internal GameItem Root;
            internal HoverValueEntry Entry;
        }

        private struct TooltipState
        {
            internal bool Entered;
            internal TooltipScope Previous;
        }

        private struct EstimateState
        {
            internal HoverValueEntry Entry;
            internal int Key;
        }

        [ThreadStatic]
        private static TooltipScope _scope;

        internal static void InstallIfNeeded(Harmony harmony)
        {
            if (Installed || Absent)
            {
                return;
            }
            if ((object)harmony == null)
            {
                return;
            }
            try
            {
                // 目标类型全部内联字面量，避免扫描器把泛型/参数传入的类型判成 reflection-external。
                MethodInfo tooltipTarget = AccessTools.Method(typeof(GameItemElement), "GetTooltipBasic", new Type[0]);
                MethodInfo estimateTarget = AccessTools.Method(typeof(GameItem), "GetCurrentChildValue",
                    new Type[] { typeof(bool), typeof(bool), typeof(bool), typeof(bool) });
                if ((object)tooltipTarget == null || tooltipTarget.ReturnType != typeof(RichTextBuilder)
                    || (object)estimateTarget == null || estimateTarget.ReturnType != typeof(int))
                {
                    Absent = true;
                    PerfDoctorMod.Log("hover value cache: 目标缺席或签名不符，本项跳过（其余照装）");
                    return;
                }

                MethodInfo begin = AccessTools.Method(typeof(PHoverValueCache), "BeginTooltip");
                MethodInfo end = AccessTools.Method(typeof(PHoverValueCache), "EndTooltip");
                MethodInfo finish = AccessTools.Method(typeof(PHoverValueCache), "FinishTooltipOnException");
                MethodInfo read = AccessTools.Method(typeof(PHoverValueCache), "ReadEstimate");
                MethodInfo save = AccessTools.Method(typeof(PHoverValueCache), "SaveEstimate");
                if ((object)begin == null || (object)end == null || (object)finish == null
                    || (object)read == null || (object)save == null)
                {
                    Absent = true;
                    PerfDoctorMod.Log("hover value cache: 补丁方法缺失，本项跳过");
                    return;
                }

                HarmonyMethod readMethod = new HarmonyMethod(read);
                readMethod.priority = 0;
                HarmonyMethod saveMethod = new HarmonyMethod(save);
                saveMethod.priority = 800;

                bool tooltipAttempted = false;
                bool estimateAttempted = false;
                try
                {
                    tooltipAttempted = true;
                    harmony.Patch(tooltipTarget, prefix: new HarmonyMethod(begin),
                        postfix: new HarmonyMethod(end), finalizer: new HarmonyMethod(finish));
                    estimateAttempted = true;
                    harmony.Patch(estimateTarget, prefix: readMethod, postfix: saveMethod);
                    Installed = true;
                    PerfDoctorMod.Log("hover value cache: installed (interval=250ms, scope=tooltip)");
                }
                catch (Exception e)
                {
                    bool rollbackOk = true;
                    if (estimateAttempted && !TryUnpatch(harmony, estimateTarget))
                    {
                        rollbackOk = false;
                    }
                    if (tooltipAttempted && !TryUnpatch(harmony, tooltipTarget))
                    {
                        rollbackOk = false;
                    }
                    Absent = true;
                    PerfDoctorMod.Log("hover value cache: install failed " + e.Message
                        + (rollbackOk ? " (rolled back)" : " (rollback failed; patches may remain)"));
                }
            }
            catch (Exception e)
            {
                Absent = true;
                PerfDoctorMod.Log("hover value cache: install failed " + e.Message);
            }
        }

        private static bool TryUnpatch(Harmony harmony, MethodInfo original)
        {
            try
            {
                harmony.Unpatch(original, HarmonyPatchType.All, harmony.Id);
                return true;
            }
            catch (Exception e)
            {
                PerfDoctorMod.Log("hover value cache: rollback failed " + e.Message);
                return false;
            }
        }

        internal static void Reset()
        {
            ClearCache();
            Installed = false;
            Absent = false;
        }

        internal static void ClearCache()
        {
            _entries = new ConditionalWeakTable<GameItem, HoverValueEntry>();
            _scope = new TooltipScope();
            _warnedSnapshot = false;
        }

        private static HoverValueEntry CreateCacheEntry(GameItem item)
        {
            return new HoverValueEntry();
        }

        private static void BeginTooltip(GameItemElement __instance, out TooltipState __state)
        {
            __state = new TooltipState();
            __state.Entered = true;
            __state.Previous = _scope;

            GameItem root = null;
            if ((object)__instance != null)
            {
                GameItem item = (GameItem)__instance;
                if (item.contentWindow != null || item.identifier == "agri_integrated_farm")
                {
                    root = item;
                }
            }
            _scope = new TooltipScope();
            _scope.Root = root;
            _scope.Entry = null;
        }

        private static void EndTooltip(TooltipState __state)
        {
            if (__state.Entered)
            {
                _scope = __state.Previous;
            }
        }

        private static Exception FinishTooltipOnException(Exception __exception, TooltipState __state)
        {
            // 正常路径由 EndTooltip Postfix 恢复；Finalizer 只在异常路径兜底，避免重复恢复。
            if (__exception != null && __state.Entered)
            {
                _scope = __state.Previous;
            }
            return __exception;
        }

        private static bool ReadEstimate(GameItem __instance, bool __0, bool __1, bool __2, bool __3,
            ref int __result, out EstimateState __state)
        {
            __state = new EstimateState();
            if (!Config.HoverValueCacheOn || __0 || __2 || _scope.Root == null
                || !object.ReferenceEquals(_scope.Root, __instance))
            {
                return true;
            }

            HoverValueEntry entry = _scope.Entry;
            if (entry == null)
            {
                entry = _entries.GetValue(__instance, CreateEntry);
                _scope.Entry = entry;
                CheckFingerprint(__instance, entry);
            }

            int key = (__1 ? 1 : 0) | (__3 ? 2 : 0);
            int cached;
            if (entry.TryRead(key, out cached))
            {
                __result = cached;
                return false;
            }

            __state.Entry = entry;
            __state.Key = key;
            return true;
        }

        private static void SaveEstimate(int __result, bool __runOriginal, EstimateState __state)
        {
            if (__runOriginal && __state.Entry != null)
            {
                __state.Entry.Write(__state.Key, __result);
            }
        }

        private static void CheckFingerprint(GameItem root, HoverValueEntry entry)
        {
            if (!entry.BeginCheck(Stopwatch.GetTimestamp(), CheckIntervalTicks))
            {
                return;
            }
            try
            {
                StoreStation station = StoreStation.Instance;
                List<StoreEvent> activeEvents = (station != null && station.storeEventManager != null)
                    ? station.storeEventManager.GetActiveEvents()
                    : null;
                ulong itemFingerprint = HoverItemFingerprint.Compute(root, activeEvents);
                ulong contextFingerprint = HoverPricingFingerprint.Compute(root, activeEvents);
                entry.Accept(itemFingerprint, contextFingerprint);
            }
            catch (Exception e)
            {
                entry.Invalidate();
                if (!_warnedSnapshot)
                {
                    _warnedSnapshot = true;
                    PerfDoctorMod.Log("hover value cache: 快照失败，回退原版估值: " + e.Message);
                }
            }
        }
    }

    internal sealed class HoverValueEntry
    {
        private readonly int[] _values = new int[4];
        private uint _present;
        private ulong _itemFingerprint;
        private ulong _contextFingerprint;
        private long _nextCheck;
        private bool _hasFingerprint;

        internal bool BeginCheck(long now, long interval)
        {
            if (now < _nextCheck)
            {
                return false;
            }
            _nextCheck = now + interval;
            return true;
        }

        internal void Accept(ulong itemFingerprint, ulong contextFingerprint)
        {
            if (!_hasFingerprint || _itemFingerprint != itemFingerprint || _contextFingerprint != contextFingerprint)
            {
                _present = 0u;
            }
            _itemFingerprint = itemFingerprint;
            _contextFingerprint = contextFingerprint;
            _hasFingerprint = true;
        }

        internal void Invalidate()
        {
            _present = 0u;
            _hasFingerprint = false;
        }

        internal bool TryRead(int key, out int value)
        {
            value = _values[key];
            if (_hasFingerprint)
            {
                return (_present & (uint)(1 << key)) != 0;
            }
            return false;
        }

        internal void Write(int key, int value)
        {
            if (_hasFingerprint)
            {
                _values[key] = value;
                _present |= (uint)(1 << key);
            }
        }
    }

    internal static class HoverValueHash
    {
        internal const ulong Start = 14695981039346656037uL;

        internal static ulong Add(ulong hash, long value)
        {
            return (hash ^ (ulong)value) * 1099511628211L;
        }

        internal static ulong Add(ulong hash, bool value)
        {
            return Add(hash, value ? 1 : 0);
        }

        internal static ulong Add(ulong hash, string value)
        {
            return Add(hash, value == null ? -1 : StringComparer.Ordinal.GetHashCode(value));
        }
    }

    internal static class HoverItemFingerprint
    {
        internal static ulong Compute(GameItem root, List<StoreEvent> activeEvents)
        {
            List<GameItem> children = root.FindAllChildItems();
            List<string> eventTags = GetEventTags(activeEvents);
            ulong hash = HoverValueHash.Add(HoverValueHash.Start, children.Count);
            hash = AddItem(hash, root, eventTags);
            foreach (GameItem child in children)
            {
                hash = AddItem(hash, child, eventTags);
            }
            return hash;
        }

        private static List<string> GetEventTags(List<StoreEvent> activeEvents)
        {
            List<string> tags = new List<string>();
            if (activeEvents == null)
            {
                return tags;
            }
            foreach (StoreEvent activeEvent in activeEvents)
            {
                if (activeEvent == null || activeEvent.negociationDatas == null)
                {
                    continue;
                }
                foreach (NegociationData data in activeEvent.negociationDatas)
                {
                    if (data != null && !string.IsNullOrEmpty(data.itemType) && !tags.Contains(data.itemType))
                    {
                        tags.Add(data.itemType);
                    }
                }
            }
            return tags;
        }

        private static ulong AddItem(ulong hash, GameItem item, List<string> eventTags)
        {
            hash = HoverValueHash.Add(hash, item.uniqueId);
            hash = HoverValueHash.Add(hash, item.identifier);
            hash = HoverValueHash.Add(hash, item.unitCount);
            hash = HoverValueHash.Add(hash, item.unitBaseValue);
            hash = HoverValueHash.Add(hash, item.unitValue);
            hash = HoverValueHash.Add(hash, item.lateUnitValue);
            TagSystem modifiedState = item.modifiedState;
            Dictionary<string, TagState> tags = modifiedState == null ? null : modifiedState.dict;
            hash = HoverValueHash.Add(hash, IsEnabled(FindTag(tags, "ITEM_BEHIND_LOCK_TAG")));
            hash = HoverValueHash.Add(hash, IsEnabled(FindTag(tags, "IGNORE_CHILD_VALUE")));
            bool powerSource = IsEnabled(FindTag(tags, "power_source_item"));
            hash = HoverValueHash.Add(hash, powerSource);
            if (powerSource)
            {
                hash = HoverValueHash.Add(hash, IntValue(FindTag(tags, "power_source_item_energy")));
                TagState percent = FindTag(tags, "POWER_SOURCE_ITEM_VALUE_PERCENT_INT");
                hash = HoverValueHash.Add(hash, IsEnabled(percent));
                hash = HoverValueHash.Add(hash, IntValue(percent));
            }
            bool liquid = IsEnabled(FindTag(tags, "LIQUID_CONTAINER_TAG"));
            hash = HoverValueHash.Add(hash, liquid);
            if (liquid)
            {
                hash = HoverValueHash.Add(hash, IntValue(FindTag(tags, "LIQUID_CONTAINER_BASE_PRICE_TAG")));
                hash = HoverValueHash.Add(hash, WaterHelper.IsEmpty(item));
            }
            foreach (string eventTag in eventTags)
            {
                hash = HoverValueHash.Add(hash, IsEnabled(FindTag(tags, eventTag)));
            }
            List<ItemFeature> features = item.itemFeatures;
            hash = HoverValueHash.Add(hash, features == null ? 0 : features.Count);
            if (features != null)
            {
                foreach (ItemFeature feature in features)
                {
                    bool active = feature != null && !feature.isDisabled;
                    hash = HoverValueHash.Add(hash, active);
                    if (active)
                    {
                        hash = HoverValueHash.Add(hash, feature.identifier);
                        if (liquid)
                        {
                            hash = HoverValueHash.Add(hash, feature.category);
                        }
                        hash = HoverValueHash.Add(hash, (long)feature.featureType);
                        hash = HoverValueHash.Add(hash, (long)feature.GetValueStage());
                        hash = HoverValueHash.Add(hash, feature.GetCurrentValueMod());
                    }
                }
            }
            return hash;
        }

        private static TagState FindTag(Dictionary<string, TagState> tags, string id)
        {
            if (tags == null)
            {
                return null;
            }
            TagState value;
            if (!tags.TryGetValue(id, out value))
            {
                return null;
            }
            return value;
        }

        private static bool IsEnabled(TagState tag)
        {
            return tag != null && tag.valueEnabled;
        }

        private static int IntValue(TagState tag)
        {
            return tag == null ? 0 : tag.valueInt;
        }
    }

    internal static class HoverPricingFingerprint
    {
        private const string PerfumeTradeKey = "agri_expansion.perfume.visit.trade";

        internal static ulong Compute(GameItem root, List<StoreEvent> activeEvents)
        {
            ulong hash = HoverValueHash.Add(HoverValueHash.Start, StoreStation.GetDayCounter());
            hash = HoverValueHash.Add(hash, root.GetInheritableClientMarketMod());
            hash = AddPlayerState(hash);
            return AddMarketEvents(hash, activeEvents);
        }

        private static ulong AddPlayerState(ulong hash)
        {
            PlayerStore store = PlayerStore.HasInstance ? PlayerStore.Instance : null;
            if (store == null)
            {
                return HoverValueHash.Add(hash, false);
            }
            hash = HoverValueHash.Add(hash, true);
            hash = HoverValueHash.Add(hash, store.saveSlotId);
            hash = HoverValueHash.Add(hash, store.runID);
            hash = HoverValueHash.Add(hash, store.retailMarkup);
            hash = HoverValueHash.Add(hash, store.dealMakerActivatedThisCustomer);
            hash = HoverValueHash.Add(hash, store.dealMakerBargainBonus);
            hash = HoverValueHash.Add(hash, StartingPerk.IsAwfulNegotiator());
            HealthData health = store.healthData;
            if (health != null)
            {
                hash = HoverValueHash.Add(hash, HealthData.HasAnyAddiction());
                hash = HoverValueHash.Add(hash, health.HasNicotineDebuff());
                hash = HoverValueHash.Add(hash, health.HasAlcoholDebuff());
                hash = HoverValueHash.Add(hash, health.HasNarcoticDebuff());
                hash = HoverValueHash.Add(hash, health.GetTotalAddictionPenalty());
                hash = HoverValueHash.Add(hash, health.liquidLuckDaysLeft > 0);
            }
            string perfume = null;
            if (store.modData != null)
            {
                store.modData.TryGetValue(PerfumeTradeKey, out perfume);
            }
            hash = HoverValueHash.Add(hash, perfume);
            StoreClientInstance clientInstance = store.currentClientInstance;
            hash = HoverValueHash.Add(hash, clientInstance != null);
            if (clientInstance != null)
            {
                hash = HoverValueHash.Add(hash, RuntimeHelpers.GetHashCode(clientInstance));
                StoreClient blueprint = clientInstance.GetClientBlueprint();
                if (blueprint != null)
                {
                    hash = HoverValueHash.Add(hash, blueprint.identifier);
                    hash = HoverValueHash.Add(hash, (long)blueprint.clientIntent);
                    hash = HoverValueHash.Add(hash, blueprint.clientFaction);
                    hash = HoverValueHash.Add(hash, blueprint.perfumeInfluence);
                    hash = HoverValueHash.Add(hash, blueprint.buyPriceModifier);
                    hash = HoverValueHash.Add(hash, store.IsCurrentClientAcceptMarkup());
                }
            }
            OverlayHandler overlay = OverlayHandler.current;
            GameCharacterItem barter = overlay != null ? overlay.currentBarterCharacter : null;
            return HoverValueHash.Add(hash, barter != null ? RuntimeHelpers.GetHashCode(barter) : 0);
        }

        private static ulong AddMarketEvents(ulong hash, List<StoreEvent> events)
        {
            if (events == null)
            {
                return hash;
            }
            foreach (StoreEvent storeEvent in events)
            {
                if (storeEvent == null || storeEvent.negociationDatas == null || storeEvent.negociationDatas.Count == 0)
                {
                    continue;
                }
                hash = HoverValueHash.Add(hash, storeEvent.identifier);
                hash = HoverValueHash.Add(hash, storeEvent.negociationDatas.Count);
                foreach (NegociationData data in storeEvent.negociationDatas)
                {
                    hash = HoverValueHash.Add(hash, data != null);
                    if (data != null)
                    {
                        hash = HoverValueHash.Add(hash, data.itemType);
                        hash = HoverValueHash.Add(hash, data.value);
                    }
                }
            }
            return hash;
        }
    }
}
