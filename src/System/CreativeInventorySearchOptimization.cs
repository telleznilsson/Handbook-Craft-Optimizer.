using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Reflection;
using HarmonyLib;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Util;

namespace HandbookOpt
{
    /// <summary>
    /// Conservative optimization for the native creative inventory item search.
    /// It keeps vanilla matching/ranking, but narrows successive searches when the
    /// new query extends the previous query. Short and non-ASCII queries use vanilla.
    /// </summary>
    internal static class CreativeInventorySearchOptimization
    {
        private sealed class SearchState
        {
            public object AvailableSlotsReference;
            public object InventoryReference;
            public object SearchCacheReference;
            public object SearchCacheNamesReference;
            public int SearchCacheCount;
            public int SearchCacheNamesCount;
            public List<SlotStamp> SourceSnapshot;
            public List<int> LastMatchedSourceOrder;
            public string LastQuery;

            public void InvalidateQuery()
            {
                LastQuery = null;
                LastMatchedSourceOrder = null;
            }
        }

        private struct SlotStamp
        {
            public int SlotId;
            public ItemSlot Slot;
            public ItemStack Stack;
            public int StackSize;
            public bool HasSearchName;
            public string SearchName;
            public bool HasSearchText;
            public string SearchText;

            public SlotStamp(
                int slotId,
                ItemSlot slot,
                ItemStack stack,
                Dictionary<int, string> searchCache,
                Dictionary<int, string> searchCacheNames)
            {
                SlotId = slotId;
                Slot = slot;
                Stack = stack;
                StackSize = stack?.StackSize ?? 0;
                HasSearchName = searchCacheNames.TryGetValue(slotId, out SearchName);
                HasSearchText = searchCache.TryGetValue(slotId, out SearchText);
            }
        }

        private struct WeightedMatch
        {
            public int SlotId;
            public ItemSlot Slot;
            public float Weight;
            public int SourceOrder;
        }

        private static ConditionalWeakTable<GuiElementItemSlotGridBase, SearchState> states =
            new ConditionalWeakTable<GuiElementItemSlotGridBase, SearchState>();

        private static int exceptionLogged;
        private static bool installed;

        public static void Install(ICoreClientAPI api, Harmony harmony)
        {
            if (installed) return;
            if (harmony == null) throw new ArgumentNullException(nameof(harmony));

            MethodInfo target = AccessTools.Method(
                typeof(GuiElementItemSlotGridBase),
                nameof(GuiElementItemSlotGridBase.FilterItemsBySearchText),
                new[] { typeof(string), typeof(Dictionary<int, string>), typeof(Dictionary<int, string>) });
            MethodInfo prefix = AccessTools.Method(typeof(CreativeInventorySearchOptimization), nameof(Prefix));
            if (target == null || prefix == null)
            {
                api?.Logger?.Warning("[HandbookOpt][CreativeSearch] No se encontró la estructura esperada de la cuadrícula creativa; se conserva el filtro vanilla.");
                return;
            }

            // If another mod already patches this native search method, leave that
            // integration untouched and let vanilla/that mod handle the search.
            if (Harmony.GetPatchInfo(target) != null)
            {
                api?.Logger?.Warning("[HandbookOpt][CreativeSearch] Otro parche modifica el filtro creativo; se conserva esa implementación y no se instala la optimización incremental.");
                return;
            }

            harmony.Patch(target, prefix: new HarmonyMethod(prefix) { priority = Priority.Last });
            installed = true;
            api?.Logger?.Notification("[HandbookOpt][CreativeSearch] Optimización incremental de búsqueda creativa instalada; el filtro vanilla se conserva como respaldo.");
        }

        public static void Reset()
        {
            states = new ConditionalWeakTable<GuiElementItemSlotGridBase, SearchState>();
        }

        private static bool Prefix(
            GuiElementItemSlotGridBase __instance,
            string text,
            Dictionary<int, string> searchCache,
            Dictionary<int, string> searchCacheNames,
            ref string ___searchText,
            ref int ___rows,
            int ___cols,
            IInventory ___inventory)
        {
            SearchState state = null;
            try
            {
                if (__instance == null) return true;

                state = states.GetValue(__instance, _ => new SearchState());

                // Only accelerate the creative-mode grids. Every other inventory keeps
                // the exact native implementation and its own search behavior.
                if (HandbookOptMod.Capi?.World?.Player?.WorldData?.CurrentGameMode != EnumGameMode.Creative)
                {
                    state.InvalidateQuery();
                    return true;
                }

                if (string.IsNullOrEmpty(text) || searchCache == null || searchCacheNames == null
                    || ___inventory == null || ___cols <= 0)
                {
                    state.InvalidateQuery();
                    return true;
                }

                string query = text.ToSearchFriendly().ToLowerInvariant();
                if (query == null || query.Length < 3 || !IsAsciiQuery(query))
                {
                    state.InvalidateQuery();
                    return true;
                }

                var available = __instance.availableSlots;
                var rendered = __instance.renderedSlots;
                if (available == null || rendered == null || available.Count == 0)
                {
                    state.InvalidateQuery();
                    return true;
                }

                bool sameSource = IsSameSource(
                    state, __instance, available, ___inventory, searchCache, searchCacheNames);

                bool canNarrow = sameSource
                    && state.LastQuery != null
                    && query.Length > state.LastQuery.Length
                    && query.StartsWith(state.LastQuery, StringComparison.Ordinal);

                List<int> candidateIds;
                if (canNarrow)
                {
                    candidateIds = state.LastMatchedSourceOrder;
                    if (candidateIds == null)
                    {
                        state.InvalidateQuery();
                        canNarrow = false;
                    }
                }
                else
                {
                    candidateIds = null;
                }

                var nextMatchedSourceOrder = new List<int>(candidateIds?.Count ?? available.Count);
                var weighted = new List<WeightedMatch>(candidateIds?.Count ?? Math.Min(available.Count, 256));
                int sourceOrder = 0;

                if (candidateIds != null)
                {
                    for (int i = 0; i < candidateIds.Count; i++)
                    {
                        int slotId = candidateIds[i];
                        ItemSlot slot = ___inventory[slotId];
                        if (slot?.Itemstack == null) continue;

                        if (!TryEvaluate(slotId, query, searchCache, searchCacheNames, out float weight))
                        {
                            state.InvalidateQuery();
                            return true;
                        }

                        if (weight >= 0)
                        {
                            nextMatchedSourceOrder.Add(slotId);
                            weighted.Add(new WeightedMatch { SlotId = slotId, Slot = slot, Weight = weight, SourceOrder = sourceOrder });
                        }
                        sourceOrder++;
                    }
                }
                else
                {
                    List<SlotStamp> newSnapshot = sameSource ? null : new List<SlotStamp>(available.Count);
                    foreach (var entry in available)
                    {
                        ItemSlot slot = ___inventory[entry.Key];
                        ItemStack stack = slot?.Itemstack;
                        if (newSnapshot != null) newSnapshot.Add(new SlotStamp(entry.Key, slot, stack, searchCache, searchCacheNames));
                        if (stack == null) continue;

                        if (!TryEvaluate(entry.Key, query, searchCache, searchCacheNames, out float weight))
                        {
                            state.InvalidateQuery();
                            return true;
                        }

                        if (weight >= 0)
                        {
                            nextMatchedSourceOrder.Add(entry.Key);
                            weighted.Add(new WeightedMatch { SlotId = entry.Key, Slot = slot, Weight = weight, SourceOrder = sourceOrder });
                        }
                        sourceOrder++;
                    }

                    if (newSnapshot != null)
                    {
                        state.SourceSnapshot = newSnapshot;
                        state.AvailableSlotsReference = available;
                        state.InventoryReference = ___inventory;
                        state.SearchCacheReference = searchCache;
                        state.SearchCacheNamesReference = searchCacheNames;
                        state.SearchCacheCount = searchCache.Count;
                        state.SearchCacheNamesCount = searchCacheNames.Count;
                    }
                }

                // Preserve vanilla priority order. The explicit source-order tie-breaker
                // reproduces OrderBy's stable ordering for items with equal priority.
                weighted.Sort((left, right) =>
                {
                    int compare = left.Weight.CompareTo(right.Weight);
                    return compare != 0 ? compare : left.SourceOrder.CompareTo(right.SourceOrder);
                });

                ___searchText = query;
                rendered.Clear();
                for (int i = 0; i < weighted.Count; i++)
                {
                    WeightedMatch match = weighted[i];
                    rendered.Add(match.SlotId, match.Slot);
                }

                ___rows = (int)Math.Ceiling(1f * rendered.Count / ___cols);
                // Keep the native composition lifecycle unchanged. The optimization
                // targets search evaluation only; vanilla still rebuilds its slot UI.
                __instance.ComposeElements(null, null);

                state.LastQuery = query;
                state.LastMatchedSourceOrder = nextMatchedSourceOrder;
                return false;
            }
            catch (Exception e)
            {
                state?.InvalidateQuery();
                if (System.Threading.Interlocked.Exchange(ref exceptionLogged, 1) == 0)
                {
                    try { HandbookOptMod.Capi?.Logger?.Warning("[HandbookOpt][CreativeSearch] Se usa el filtro vanilla después de un error en la ruta optimizada: {0}", e.GetBaseException().Message); }
                    catch { }
                }
                return true;
            }
        }

        private static bool IsSameSource(
            SearchState state,
            GuiElementItemSlotGridBase grid,
            object availableReference,
            IInventory inventory,
            Dictionary<int, string> searchCache,
            Dictionary<int, string> searchCacheNames)
        {
            if (state.SourceSnapshot == null
                || !ReferenceEquals(state.AvailableSlotsReference, availableReference)
                || !ReferenceEquals(state.InventoryReference, inventory)
                || !ReferenceEquals(state.SearchCacheReference, searchCache)
                || !ReferenceEquals(state.SearchCacheNamesReference, searchCacheNames)
                || state.SearchCacheCount != searchCache.Count
                || state.SearchCacheNamesCount != searchCacheNames.Count
                || state.SourceSnapshot.Count != grid.availableSlots.Count)
                return false;

            // Verify the visible source contents by slot and ItemStack identity. This is
            // intentionally much cheaper than repeating the full name/description matching.
            int index = 0;
            foreach (var entry in grid.availableSlots)
            {
                ItemSlot slot = inventory[entry.Key];
                ItemStack stack = slot?.Itemstack;
                SlotStamp stamp = state.SourceSnapshot[index++];
                if (stamp.SlotId != entry.Key
                    || !ReferenceEquals(stamp.Slot, slot)
                    || !ReferenceEquals(stamp.Stack, stack)
                    || stamp.StackSize != (stack?.StackSize ?? 0))
                    return false;

                bool hasSearchName = searchCacheNames.TryGetValue(entry.Key, out string searchName);
                bool hasSearchText = searchCache.TryGetValue(entry.Key, out string searchText);
                if (stamp.HasSearchName != hasSearchName
                    || stamp.HasSearchText != hasSearchText
                    || !string.Equals(stamp.SearchName, searchName, StringComparison.Ordinal)
                    || !string.Equals(stamp.SearchText, searchText, StringComparison.Ordinal))
                    return false;
            }

            return index == state.SourceSnapshot.Count;
        }

        private static bool TryEvaluate(
            int slotId,
            string query,
            Dictionary<int, string> searchCache,
            Dictionary<int, string> searchCacheNames,
            out float weight)
        {
            weight = -1;
            if (!searchCacheNames.TryGetValue(slotId, out string name) || name == null
                || !searchCache.TryGetValue(slotId, out string cachedText) || cachedText == null)
                return false;

            int index = name.IndexOf(query, StringComparison.InvariantCultureIgnoreCase);

            if (index == 0 && name.Length == query.Length) weight = 0f;
            else if (index == 0 && name.Length > query.Length && name[query.Length] == ' ') weight = 0.125f;
            else if (index > 0 && name[index - 1] == ' ' && index + query.Length == name.Length) weight = 0.25f;
            else if (index > 0 && name[index - 1] == ' ') weight = 0.5f;
            else if (index == 0) weight = 0.75f;
            else if (index > 0) weight = 1f;
            else if (cachedText.StartsWith(query, StringComparison.InvariantCultureIgnoreCase)) weight = 2f;
            else if (cachedText.CaseInsensitiveContains(query, StringComparison.InvariantCultureIgnoreCase)) weight = 3f;

            return true;
        }

        private static bool IsAsciiQuery(string query)
        {
            for (int i = 0; i < query.Length; i++)
            {
                char c = query[i];
                if (c < 0x20 || c > 0x7e) return false;
            }
            return true;
        }
    }
}
