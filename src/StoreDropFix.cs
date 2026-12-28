using System;
using System.Collections.Generic;
using System.Runtime.ExceptionServices;
using HarmonyLib;

namespace PerfDoctor
{
    // Scope is only the native post-purchase move, never the purchase transaction.
    [HarmonyPatch(typeof(PlayerStore), "MoveDealItemToInventory", new Type[] { typeof(GameItem) })]
    internal static class StoreDropFix
    {
        internal static bool Prefix(GameItem item)
        {
            if (!Config.StoreDropFixOn || !EmporiumOption.MoveBoughtItemsToInventory)
                return true;
            EmporiumEntry entry = EmporiumEntry.Instance;
            if (entry == null || MapUIManager.Instance == null || item == null)
                return true;

            Trace("move_begin", item);
            GameInventory source = item.parentInventory;
            GridShape originalShape = source?.GetIncompleteItemInventorySlot(item)?.itemGridShape;
            GraphNodeStorage primary = MapUIManager.Instance.isOutside ? entry.afterhourInventory : entry.invElement;
            List<GameItem> detached = new List<GameItem>();
            Exception failure = Move(primary, item, detached);
            Remember(item, detached);
            for (int i = 0; i < detached.Count && i < 40; i++)
            {
                GameItem pending = detached[i];
                Recover(entry.invElement == primary ? null : entry.invElement, pending, detached);
                Recover(entry.backInvinvElement == primary ? null : entry.backInvinvElement, pending, detached);
                Recover(entry.showcaseElement == primary ? null : entry.showcaseElement, pending, detached);
                // The outing ground is hidden and not saved with shop inventories.
                if (MapUIManager.Instance.isOutside)
                    Recover(entry.afterhourInventory == primary ? null : entry.afterhourInventory, pending, detached);
                Recover(source == primary || source == entry.invElement || source == entry.backInvinvElement ||
                    source == entry.showcaseElement || source == entry.afterhourInventory ? null : source, pending, detached);
                RestoreOriginal(source, originalShape, pending, detached);
                if (pending.unitCount > 0 && pending.parentInventory == null)
                    PerfDoctorMod.Log("[StoreDropFix] UNPROTECTED all targets rejected units=" + pending.unitCount);
                PerfDoctorMod.Log("[StoreDropFix] recovery units=" + pending.unitCount +
                    " placed=" + (pending.parentInventory != null));
            }
            for (int i = 40; i < detached.Count; i++)
                PerfDoctorMod.Log("[StoreDropFix] UNPROTECTED queue limit units=" + detached[i].unitCount);
            Trace("move_end", item);
            if (failure != null)
                ExceptionDispatchInfo.Capture(failure).Throw();
            // Never rerun the native move after a partially successful transfer.
            return false;
        }

        private static void Trace(string phase, GameItem item)
        {
            EmporiumEntry entry = EmporiumEntry.Instance;
            GameInventory parent = item.parentInventory;
            string location = parent == null ? "none" :
                parent == entry.invElement ? "inv" :
                parent == entry.backInvinvElement ? "backInv" :
                parent == entry.showcaseElement ? "showcase" :
                parent == entry.afterhourInventory ? "outingGround" : "other";
            PerfDoctorMod.Log("[StoreDropFix] event=" + phase + " uid=" + item.uniqueId +
                " id=" + item.identifier + " units=" + item.unitCount + " parent=" + location +
                " outside=" + MapUIManager.Instance.isOutside);
        }

        private static void RestoreOriginal(GameInventory source, GridShape shape, GameItem item, List<GameItem> detached)
        {
            if (source == null || shape == null || item.unitCount <= 0 || item.parentInventory != null)
                return;
            SlotMarker slot = null;
            try
            {
                // Revalidate the captured location; never force UncheckedAccept.
                slot = source.TryInventorySlot(item, shape);
                if (slot != null && slot.numTransfer > 0)
                    slot.TryAcceptOnce(item.unitCount);
            }
            catch (Exception ex)
            {
                PerfDoctorMod.Log("[StoreDropFix] original placement failed: " + ex);
            }
            if (slot != null)
                Remember(slot.item, detached);
        }

        private static void Remember(GameItem item, List<GameItem> detached)
        {
            if (item != null && item.unitCount > 0 && item.parentInventory == null && !detached.Contains(item))
                detached.Add(item);
        }

        private static void Recover(GraphNodeStorage node, GameItem item, List<GameItem> detached)
        {
            if (item.unitCount > 0 && item.parentInventory == null)
                Move(node, item, detached);
        }

        private static Exception Move(GraphNodeStorage node, GameItem item, List<GameItem> detached)
        {
            if (node == null || item.unitCount <= 0)
                return null;
            int amount = item.unitCount;
            int transferred = 0;
            for (int i = 0; i < 40 && transferred < amount; i++)
            {
                SlotMarker slot = null;
                try
                {
                    slot = node.TryFindOneValidInventorySlot(item);
                    if (slot == null || slot.numTransfer <= 0)
                        break;
                    int accepted = slot.TryAcceptOnce(amount - transferred);
                    Remember(slot.item, detached);
                    if (accepted <= 0)
                        break;
                    transferred += accepted;
                }
                catch (Exception ex)
                {
                    // TryAcceptOnce may have split or expelled before throwing.
                    if (slot != null)
                        Remember(slot.item, detached);
                    PerfDoctorMod.Log("[StoreDropFix] move failed: " + ex);
                    return ex;
                }
            }
            return null;
        }
    }
}
