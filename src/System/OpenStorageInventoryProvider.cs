using System;
using System.Collections.Generic;
using System.Threading;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;

namespace HandbookOpt
{
    /// <summary>
    /// Tracks storage inventories that are genuinely open for the local player.
    /// Discovery is GUI-first (the same lifecycle used by XIT): an open block-entity
    /// dialog exposes its own inventory. The player's OpenedInventories list is then
    /// used as the authoritative client-side permission/session check. A position-based
    /// IBlockEntityContainer lookup is retained only as a fallback for modded dialogs
    /// that do not derive from GuiDialogBlockEntity.
    ///
    /// The provider keeps a stable snapshot and subscribes to IInventory.SlotModified.
    /// Consumers therefore do not need to hash every slot in every open chest on each
    /// picker tick. The revision changes when the open set or any tracked slot changes.
    /// </summary>
    internal static class OpenStorageInventoryProvider
    {
        // Inventory references change infrequently. This is only a low-cost safety
        // reconciliation of the manager/dialog lists; contents are never scanned here.
        const long MembershipRefreshIntervalMs = 100;

        // These are processing/workstation inventories, not general material storage.
        // The filter is deliberately applied to the entity/dialog/inventory identity,
        // not to a hard-coded list of supported chest block codes. New storage mods are
        // accepted automatically when they expose an opened block-entity inventory.
        static readonly string[] excludedNameParts =
        {
            "barrel", "liquidcontainer", "bucket", "itemflow", "hopper", "chute",
            "trough", "firepit", "bloomery", "forge", "quern", "oven", "stove",
            "anvil", "crucible", "mold", "kiln", "press", "mill", "churn", "mixer",
            "extractor", "smelter", "furnace", "beehive", "cooking", "knapping", "clayform", "smith"
        };

        static readonly List<IInventory> openStorages = new List<IInventory>(4);
        static readonly List<IInventory> subscribedInventories = new List<IInventory>(4);
        static readonly List<GuiDialogBlockEntity> activeContainerDialogs = new List<GuiDialogBlockEntity>(4);
        // Reused scratch buffers: membership reconciliation must not allocate new lists
        // every 100 ms while the crafting window is open.
        static readonly List<IInventory> nextStoragesScratch = new List<IInventory>(8);
        static readonly List<GuiDialogBlockEntity> discoveredDialogsScratch = new List<GuiDialogBlockEntity>(8);

        static ICoreClientAPI boundApi;
        static IWorldAccessor boundWorld;
        static IPlayer boundPlayer;
        static long lastMembershipRefreshAt;
        static long changeRevision;
        static int refreshRequested = 1;

        /// <summary>
        /// Returns the cached storage list. The same list instance is reused until the
        /// open-container set changes, avoiding per-call allocations in Available,
        /// inventory counting and the transfer planner.
        /// </summary>
        public static List<IInventory> GetOpenStorages(ICoreClientAPI capi)
        {
            Refresh(capi);
            return openStorages;
        }

        /// <summary>
        /// Cheap cache key for callers that need to invalidate material counts.
        /// It changes on storage open/close and on IInventory.SlotModified.
        /// </summary>
        public static long GetChangeToken(ICoreClientAPI capi)
        {
            Refresh(capi);
            return Interlocked.Read(ref changeRevision);
        }

        /// <summary>Force the next consumer to reconcile open inventory references.</summary>
        public static void RequestRefresh()
        {
            Interlocked.Exchange(ref refreshRequested, 1);
        }

        /// <summary>Detach inventory events when the world or mod session ends.</summary>
        public static void Reset()
        {
            ICoreClientAPI oldApi = boundApi;
            if (oldApi != null)
            {
                try { oldApi.Event.LeaveWorld -= Reset; } catch { }
            }

            DetachAllSubscriptions();
            openStorages.Clear();
            activeContainerDialogs.Clear();
            nextStoragesScratch.Clear();
            discoveredDialogsScratch.Clear();
            boundApi = null;
            boundWorld = null;
            boundPlayer = null;
            lastMembershipRefreshAt = 0;
            Interlocked.Exchange(ref refreshRequested, 1);
            Interlocked.Increment(ref changeRevision);
        }

        static void Refresh(ICoreClientAPI capi)
        {
            IPlayer player = null;
            IWorldAccessor world = null;
            try
            {
                player = capi?.World?.Player;
                world = capi?.World;
                if (capi == null || world == null || player?.InventoryManager == null)
                {
                    if (boundApi != null) Reset();
                    return;
                }
            }
            catch
            {
                return;
            }

            EnsureSession(capi, world, player);

            long now;
            try { now = capi.ElapsedMilliseconds; }
            catch { now = 0; }

            bool requested = Interlocked.Exchange(ref refreshRequested, 0) != 0;
            if (!requested && now - lastMembershipRefreshAt < MembershipRefreshIntervalMs)
                return;
            lastMembershipRefreshAt = now;

            List<IInventory> managerOpened;
            try { managerOpened = player.InventoryManager.OpenedInventories; }
            catch { managerOpened = null; }
            if (managerOpened == null)
            {
                activeContainerDialogs.Clear();
                nextStoragesScratch.Clear();
                PublishSnapshot(nextStoragesScratch);
                return;
            }

            // Capture currently visible block-entity inventory dialogs. Keep previously
            // observed dialogs while IsOpened() remains true because some UI mods briefly
            // remove HUD dialogs from OpenedGuis without actually closing their session.
            List<GuiDialogBlockEntity> discoveredDialogs = discoveredDialogsScratch;
            discoveredDialogs.Clear();
            try
            {
                var guis = capi.Gui?.OpenedGuis;
                if (guis != null)
                {
                    for (int i = 0; i < guis.Count; i++)
                    {
                        try
                        {
                            if (guis[i] is GuiDialogBlockEntity dialog && IsDialogOpen(dialog)
                                && dialog.Inventory != null && !ContainsDialog(discoveredDialogs, dialog))
                            {
                                discoveredDialogs.Add(dialog);
                            }
                        }
                        catch { /* a single custom dialog must not hide other containers */ }
                    }
                }
            }
            catch { /* continue with the previously tracked open-dialog set */ }

            for (int i = 0; i < activeContainerDialogs.Count; i++)
            {
                GuiDialogBlockEntity dialog = activeContainerDialogs[i];
                try
                {
                    if (dialog != null && IsDialogOpen(dialog) && dialog.Inventory != null
                        && !ContainsDialog(discoveredDialogs, dialog))
                    {
                        discoveredDialogs.Add(dialog);
                    }
                }
                catch { }
            }

            List<IInventory> nextStorages = nextStoragesScratch;
            nextStorages.Clear();
            IInventory backpack = null;
            IInventory hotbar = null;
            IInventory craftingGrid = null;
            try
            {
                backpack = player.InventoryManager.GetOwnInventory("backpack");
                hotbar = player.InventoryManager.GetOwnInventory("hotbar");
                craftingGrid = player.InventoryManager.GetOwnInventory("craftinggrid");
            }
            catch { }

            for (int i = 0; i < managerOpened.Count; i++)
            {
                IInventory inventory = managerOpened[i];
                if (inventory == null
                    || ReferenceEquals(inventory, backpack)
                    || ReferenceEquals(inventory, hotbar)
                    || ReferenceEquals(inventory, craftingGrid))
                {
                    continue;
                }

                bool exposedByOpenDialog = false;
                BlockEntity blockEntity = null;
                for (int d = 0; d < discoveredDialogs.Count; d++)
                {
                    GuiDialogBlockEntity dialog = discoveredDialogs[d];
                    if (!ReferenceEquals(dialog.Inventory, inventory)) continue;
                    exposedByOpenDialog = true;
                    blockEntity = GetBlockEntity(capi, dialog.BlockEntityPosition);
                    break;
                }

                // Fallback for modded inventories opened through a custom non-block-entity
                // dialog: accept only an exact IBlockEntityContainer.Inventory reference.
                if (!exposedByOpenDialog && inventory is InventoryBase inventoryBase && inventoryBase.Pos != null)
                {
                    blockEntity = GetBlockEntity(capi, inventoryBase.Pos);
                    if (blockEntity is IBlockEntityContainer fallbackContainer
                        && ReferenceEquals(fallbackContainer.Inventory, inventory))
                    {
                        exposedByOpenDialog = true;
                    }
                }

                if (!exposedByOpenDialog) continue;

                // The manager list can briefly retain an inventory during GUI teardown.
                // HasOpened is the API's per-player confirmation that it is still active.
                try
                {
                    if (!inventory.HasOpened(player)) continue;
                }
                catch { continue; }

                // If the owning block entity exposes IBlockEntityContainer, its current
                // inventory must be the exact same object. This rejects stale references
                // after a block replacement or an inventory instance rebuild.
                if (blockEntity is IBlockEntityContainer container
                    && !ReferenceEquals(container.Inventory, inventory))
                {
                    continue;
                }

                try
                {
                    if (inventory.TakeLocked) continue;
                }
                catch { continue; }

                IBlockEntityContainer owningContainer = blockEntity as IBlockEntityContainer;
                if (IsExcludedProcessingInventory(blockEntity, owningContainer, inventory, discoveredDialogs))
                    continue;

                if (!ContainsInventory(nextStorages, inventory))
                    nextStorages.Add(inventory);
            }

            // Keep active dialog references in sync separately from inventory references.
            activeContainerDialogs.Clear();
            activeContainerDialogs.AddRange(discoveredDialogs);
            PublishSnapshot(nextStorages);
        }

        static void EnsureSession(ICoreClientAPI capi, IWorldAccessor world, IPlayer player)
        {
            if (ReferenceEquals(boundApi, capi)
                && ReferenceEquals(boundWorld, world)
                && ReferenceEquals(boundPlayer, player)) return;

            if (boundApi != null)
            {
                try { boundApi.Event.LeaveWorld -= Reset; } catch { }
            }
            DetachAllSubscriptions();
            openStorages.Clear();
            activeContainerDialogs.Clear();
            nextStoragesScratch.Clear();
            discoveredDialogsScratch.Clear();

            boundApi = capi;
            boundWorld = world;
            boundPlayer = player;
            lastMembershipRefreshAt = 0;
            Interlocked.Exchange(ref refreshRequested, 1);
            Interlocked.Increment(ref changeRevision);
            try { boundApi.Event.LeaveWorld += Reset; } catch { }
        }

        static void PublishSnapshot(List<IInventory> nextStorages)
        {
            bool changed = openStorages.Count != nextStorages.Count;
            if (!changed)
            {
                for (int i = 0; i < openStorages.Count; i++)
                {
                    if (!ReferenceEquals(openStorages[i], nextStorages[i]))
                    {
                        changed = true;
                        break;
                    }
                }
            }

            // Detach removed inventories and attach new ones. SlotModified is the API's
            // event for content changes; this replaces repeated full-inventory hashing.
            for (int i = subscribedInventories.Count - 1; i >= 0; i--)
            {
                IInventory inventory = subscribedInventories[i];
                if (ContainsInventory(nextStorages, inventory)) continue;
                Unsubscribe(inventory);
                subscribedInventories.RemoveAt(i);
            }
            for (int i = 0; i < nextStorages.Count; i++)
            {
                IInventory inventory = nextStorages[i];
                if (ContainsInventory(subscribedInventories, inventory)) continue;
                Subscribe(inventory);
                subscribedInventories.Add(inventory);
            }

            if (changed)
            {
                openStorages.Clear();
                openStorages.AddRange(nextStorages);
                Interlocked.Increment(ref changeRevision);
            }
        }

        static void Subscribe(IInventory inventory)
        {
            // Subscribe independently so a custom inventory with one unusual event does
            // not prevent the other invalidation signals from being attached.
            try { inventory.SlotModified += OnTrackedStorageSlotModified; } catch { }
            if (inventory is InventoryBase inventoryBase)
            {
                try { inventoryBase.OnInventoryOpened += OnTrackedInventoryOpened; } catch { }
                try { inventoryBase.OnInventoryClosed += OnTrackedInventoryClosed; } catch { }
            }
        }

        static void Unsubscribe(IInventory inventory)
        {
            try { inventory.SlotModified -= OnTrackedStorageSlotModified; } catch { }
            if (inventory is InventoryBase inventoryBase)
            {
                try { inventoryBase.OnInventoryOpened -= OnTrackedInventoryOpened; } catch { }
                try { inventoryBase.OnInventoryClosed -= OnTrackedInventoryClosed; } catch { }
            }
        }

        static void DetachAllSubscriptions()
        {
            for (int i = 0; i < subscribedInventories.Count; i++)
                Unsubscribe(subscribedInventories[i]);
            subscribedInventories.Clear();
        }

        static void OnTrackedStorageSlotModified(int slotId)
        {
            Interlocked.Increment(ref changeRevision);
        }

        static void OnTrackedInventoryOpened(IPlayer player)
        {
            if (ReferenceEquals(player, boundPlayer)) RequestRefresh();
        }

        static void OnTrackedInventoryClosed(IPlayer player)
        {
            if (!ReferenceEquals(player, boundPlayer)) return;
            Interlocked.Increment(ref changeRevision);
            RequestRefresh();
        }

        static bool IsDialogOpen(GuiDialogBlockEntity dialog)
        {
            try { return dialog != null && dialog.IsOpened(); }
            catch { return false; }
        }

        static BlockEntity GetBlockEntity(ICoreClientAPI capi, BlockPos pos)
        {
            if (capi?.World?.BlockAccessor == null || pos == null) return null;
            try { return capi.World.BlockAccessor.GetBlockEntity(pos); }
            catch { return null; }
        }

        static bool ContainsDialog(List<GuiDialogBlockEntity> dialogs, GuiDialogBlockEntity candidate)
        {
            for (int i = 0; i < dialogs.Count; i++)
                if (ReferenceEquals(dialogs[i], candidate)) return true;
            return false;
        }

        static bool ContainsInventory(List<IInventory> inventories, IInventory candidate)
        {
            for (int i = 0; i < inventories.Count; i++)
                if (ReferenceEquals(inventories[i], candidate)) return true;
            return false;
        }

        static bool IsExcludedProcessingInventory(
            BlockEntity blockEntity,
            IBlockEntityContainer container,
            IInventory inventory,
            List<GuiDialogBlockEntity> dialogs)
        {
            string entityType = blockEntity?.GetType().Name ?? string.Empty;
            string blockCode = blockEntity?.Block?.Code?.Path ?? string.Empty;
            string containerClassName = container?.InventoryClassName ?? string.Empty;
            string className = inventory?.ClassName ?? string.Empty;
            string inventoryId = inventory?.InventoryID ?? string.Empty;
            string dialogType = string.Empty;

            for (int i = 0; i < dialogs.Count; i++)
            {
                try
                {
                    if (ReferenceEquals(dialogs[i].Inventory, inventory))
                    {
                        dialogType = dialogs[i].GetType().Name;
                        break;
                    }
                }
                catch { }
            }

            return ContainsExcludedPart(entityType)
                || ContainsExcludedPart(blockCode)
                || ContainsExcludedPart(containerClassName)
                || ContainsExcludedPart(className)
                || ContainsExcludedPart(inventoryId)
                || ContainsExcludedPart(dialogType);
        }

        static bool ContainsExcludedPart(string value)
        {
            if (string.IsNullOrEmpty(value)) return false;
            for (int i = 0; i < excludedNameParts.Length; i++)
            {
                if (value.IndexOf(excludedNameParts[i], StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;
            }
            return false;
        }
    }
}
