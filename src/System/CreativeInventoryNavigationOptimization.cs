using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Reflection;
using HarmonyLib;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Datastructures;

namespace HandbookOpt
{
    /// <summary>
    /// Reduces work in large native creative-inventory grids without replacing their
    /// rendering or input logic. It virtualizes the already-composed visible range,
    /// and keeps a small per-grid LRU of composed category views.
    /// </summary>
    internal static class CreativeInventoryNavigationOptimization
    {
        private const int MinimumCreativeSlots = 512;
        private const int CachedViewsPerGrid = 2;
        private const int MaxCachedSlotsPerView = 40000;
        private const int MaxCachedSlotsPerGrid = 65000;
        private const int ExtraRowsAroundViewport = 1;

        private static readonly FieldInfo ScissorBoundsField =
            AccessTools.Field(typeof(GuiElementItemSlotGridBase), "scissorBounds");
        private static readonly FieldInfo RowsField =
            AccessTools.Field(typeof(GuiElementItemSlotGridBase), "rows");
        // textComposer is exposed by some Vintage Story API builds but not all.
        // Access it reflectively so the optimization remains build-compatible
        // across API variants; when absent, the cached view simply has no composer to restore.
        private static readonly FieldInfo TextComposerField =
            AccessTools.Field(typeof(GuiElementItemSlotGridBase), "textComposer");
        private static readonly FieldInfo LeftDragField =
            AccessTools.Field(typeof(GuiElementItemSlotGridBase), "isLeftMouseDownStartedInsideElem");
        private static readonly FieldInfo RightDragField =
            AccessTools.Field(typeof(GuiElementItemSlotGridBase), "isRightMouseDownStartedInsideElem");

        private static ConditionalWeakTable<GuiElementItemSlotGridBase, GridState> states =
            new ConditionalWeakTable<GuiElementItemSlotGridBase, GridState>();
        private static readonly object StateLock = new object();
        private sealed class LoadedTextureReferenceComparer : IEqualityComparer<LoadedTexture>
        {
            public bool Equals(LoadedTexture x, LoadedTexture y) => ReferenceEquals(x, y);
            public int GetHashCode(LoadedTexture obj) => RuntimeHelpers.GetHashCode(obj);
        }
        private static readonly IEqualityComparer<LoadedTexture> TextureReferenceComparer =
            new LoadedTextureReferenceComparer();
        private static readonly List<WeakReference<GuiElementItemSlotGridBase>> TrackedGrids =
            new List<WeakReference<GuiElementItemSlotGridBase>>();
        private static bool installed;
        private static int exceptionLogged;

        private sealed class GridState
        {
            public ViewSnapshot ActiveView;
            public readonly List<ViewSnapshot> CachedViews = new List<ViewSnapshot>(CachedViewsPerGrid);
            public GridWorkspace Workspace = new GridWorkspace();
            public ElementBounds[] PositionedBounds;
            public double SlotBoundsOriginX = double.NaN;
            public double SlotBoundsOriginY = double.NaN;
            public double SlotBoundsOriginH = double.NaN;
            public ViewSignature PendingSignature;
            public bool ComposeInProgress;

            public void DisposeCachedViews()
            {
                for (int i = 0; i < CachedViews.Count; i++) DisposeView(CachedViews[i]);
                CachedViews.Clear();
            }
        }

        private sealed class GridWorkspace
        {
            public readonly Vintagestory.API.Datastructures.OrderedDictionary<int, ItemSlot> RenderedSlots =
                new Vintagestory.API.Datastructures.OrderedDictionary<int, ItemSlot>();
            public ElementBounds[] SlotBounds;
            public ElementBounds[] ScissorBounds;
            public LoadedTexture[] QuantityTextures;
            public bool InUse;

            public void EnsureCapacity(int required)
            {
                if (required <= 0) return;
                if (SlotBounds != null && SlotBounds.Length >= required) return;

                int capacity = SlotBounds == null ? 128 : SlotBounds.Length;
                while (capacity < required) capacity = checked(capacity * 2);
                SlotBounds = new ElementBounds[capacity];
                ScissorBounds = new ElementBounds[capacity];
                QuantityTextures = new LoadedTexture[capacity];
            }
        }

        private sealed class SliceState
        {
            public GuiElementItemSlotGridBase Grid;
            public GridWorkspace Workspace;
            public Vintagestory.API.Datastructures.OrderedDictionary<int, ItemSlot> OriginalRenderedSlots;
            public ElementBounds[] OriginalSlotBounds;
            public ElementBounds[] OriginalScissorBounds;
            public LoadedTexture[] OriginalQuantityTextures;
            public bool Active;
        }

        private sealed class ViewSnapshot
        {
            public ViewSignature Signature;
            public ElementBounds[] SlotBounds;
            public ElementBounds[] ScissorBounds;
            public LoadedTexture[] QuantityTextures;
            public LoadedTexture SlotTexture;
            public LoadedTexture HighlightSlotTexture;
            public LoadedTexture CrossedOutTexture;
            public object TextComposer;
            public int Rows;
        }

        private sealed class ViewSignature
        {
            public SlotStamp[] Slots;
            public int Cols;
            public ElementBounds Bounds;
            public ElementBounds ParentBounds;
            public double Scale;
            public double Width;
            public double Height;
            public double ParentWidth;
            public double ParentHeight;
            public double SlotSize;
            public double SlotPadding;
            public int RenderedCount;
            public long RenderedHash;
        }

        private struct SlotStamp
        {
            public int SlotId;
            public ItemSlot Slot;
            public ItemStack Stack;
            public int StackSize;
            public bool ShowsDamage;
            public int RemainingDurability;
            public int MaxDurability;
            public int DamageColor;
        }

        public static void Install(ICoreClientAPI api, Harmony harmony)
        {
            if (installed) return;
            if (api == null || harmony == null) return;

            MethodInfo compose = AccessTools.Method(
                typeof(GuiElementItemSlotGridBase), "ComposeInteractiveElements", Type.EmptyTypes);
            MethodInfo render = AccessTools.Method(
                typeof(GuiElementItemSlotGridBase), nameof(GuiElementItemSlotGridBase.RenderInteractiveElements),
                new[] { typeof(float) });
            MethodInfo mouseMove = AccessTools.Method(
                typeof(GuiElementItemSlotGridBase), nameof(GuiElementItemSlotGridBase.OnMouseMove),
                new[] { typeof(ICoreClientAPI), typeof(MouseEvent) });
            MethodInfo mouseWheel = AccessTools.Method(
                typeof(GuiElementItemSlotGridBase), nameof(GuiElementItemSlotGridBase.OnMouseWheel),
                new[] { typeof(ICoreClientAPI), typeof(MouseWheelEventArgs) });
            MethodInfo dispose = AccessTools.Method(
                typeof(GuiElementItemSlotGridBase), nameof(GuiElementItemSlotGridBase.Dispose), Type.EmptyTypes);
            MethodInfo composeOverlays = AccessTools.Method(
                typeof(GuiElementItemSlotGridBase), "ComposeSlotOverlays",
                new[] { typeof(ItemSlot), typeof(int), typeof(int) });

            MethodInfo composePrefix = AccessTools.Method(typeof(CreativeInventoryNavigationOptimization), nameof(ComposePrefix));
            MethodInfo composePostfix = AccessTools.Method(typeof(CreativeInventoryNavigationOptimization), nameof(ComposePostfix));
            MethodInfo composeFinalizer = AccessTools.Method(typeof(CreativeInventoryNavigationOptimization), nameof(ComposeFinalizer));
            MethodInfo renderPrefix = AccessTools.Method(typeof(CreativeInventoryNavigationOptimization), nameof(RenderPrefix));
            MethodInfo renderPostfix = AccessTools.Method(typeof(CreativeInventoryNavigationOptimization), nameof(RenderPostfix));
            MethodInfo renderFinalizer = AccessTools.Method(typeof(CreativeInventoryNavigationOptimization), nameof(RenderFinalizer));
            MethodInfo mousePrefix = AccessTools.Method(typeof(CreativeInventoryNavigationOptimization), nameof(MouseMovePrefix));
            MethodInfo mousePostfix = AccessTools.Method(typeof(CreativeInventoryNavigationOptimization), nameof(MouseMovePostfix));
            MethodInfo mouseFinalizer = AccessTools.Method(typeof(CreativeInventoryNavigationOptimization), nameof(MouseMoveFinalizer));
            MethodInfo wheelPrefix = AccessTools.Method(typeof(CreativeInventoryNavigationOptimization), nameof(MouseWheelPrefix));
            MethodInfo wheelPostfix = AccessTools.Method(typeof(CreativeInventoryNavigationOptimization), nameof(MouseWheelPostfix));
            MethodInfo wheelFinalizer = AccessTools.Method(typeof(CreativeInventoryNavigationOptimization), nameof(MouseWheelFinalizer));
            MethodInfo disposePrefix = AccessTools.Method(typeof(CreativeInventoryNavigationOptimization), nameof(DisposePrefix));
            MethodInfo overlaysPrefix = AccessTools.Method(typeof(CreativeInventoryNavigationOptimization), nameof(ComposeSlotOverlaysPrefix));

            bool composeReady = compose != null && composePrefix != null && composePostfix != null && composeFinalizer != null
                && ScissorBoundsField != null && RowsField != null;
            bool renderReady = render != null && renderPrefix != null && renderPostfix != null && renderFinalizer != null
                && ScissorBoundsField != null;
            bool mouseReady = mouseMove != null && mousePrefix != null && mousePostfix != null && mouseFinalizer != null
                && ScissorBoundsField != null && LeftDragField != null && RightDragField != null;
            bool wheelReady = mouseWheel != null && wheelPrefix != null && wheelPostfix != null && wheelFinalizer != null
                && ScissorBoundsField != null;
            bool disposeReady = dispose != null && disposePrefix != null;
            bool overlaysReady = composeOverlays != null && overlaysPrefix != null;

            if (!composeReady || !renderReady || !mouseReady || !wheelReady || !disposeReady || !overlaysReady)
            {
                api.Logger.Warning("[HandbookOpt][CreativeNavigation] No se encontró toda la estructura esperada de la cuadrícula; se conserva la navegación vanilla.");
                return;
            }

            // Do not temporarily replace the native arrays if another mod already patches
            // these hot paths. The search-only optimization remains independent.
            if (HasForeignPatches(compose, harmony.Id)
                || HasForeignPatches(render, harmony.Id)
                || HasForeignPatches(mouseMove, harmony.Id)
                || HasForeignPatches(mouseWheel, harmony.Id)
                || HasForeignPatches(dispose, harmony.Id)
                || HasForeignPatches(composeOverlays, harmony.Id))
            {
                api.Logger.Warning("[HandbookOpt][CreativeNavigation] Otro mod modifica la cuadrícula creativa; se conserva su navegación para evitar conflictos.");
                return;
            }

            var patchedMethods = new List<MethodBase>(6);
            try
            {
                patchedMethods.Add(compose);
                harmony.Patch(compose,
                    prefix: new HarmonyMethod(composePrefix) { priority = Priority.Last },
                    postfix: new HarmonyMethod(composePostfix) { priority = Priority.Last },
                    finalizer: new HarmonyMethod(composeFinalizer) { priority = Priority.Last });

                patchedMethods.Add(render);
                harmony.Patch(render,
                    prefix: new HarmonyMethod(renderPrefix) { priority = Priority.Last },
                    postfix: new HarmonyMethod(renderPostfix) { priority = Priority.Last },
                    finalizer: new HarmonyMethod(renderFinalizer) { priority = Priority.Last });

                patchedMethods.Add(mouseMove);
                harmony.Patch(mouseMove,
                    prefix: new HarmonyMethod(mousePrefix) { priority = Priority.Last },
                    postfix: new HarmonyMethod(mousePostfix) { priority = Priority.Last },
                    finalizer: new HarmonyMethod(mouseFinalizer) { priority = Priority.Last });

                patchedMethods.Add(mouseWheel);
                harmony.Patch(mouseWheel,
                    prefix: new HarmonyMethod(wheelPrefix) { priority = Priority.Last },
                    postfix: new HarmonyMethod(wheelPostfix) { priority = Priority.Last },
                    finalizer: new HarmonyMethod(wheelFinalizer) { priority = Priority.Last });

                patchedMethods.Add(dispose);
                harmony.Patch(dispose, prefix: new HarmonyMethod(disposePrefix) { priority = Priority.First });

                patchedMethods.Add(composeOverlays);
                harmony.Patch(composeOverlays, prefix: new HarmonyMethod(overlaysPrefix) { priority = Priority.Last });
            }
            catch (Exception e)
            {
                for (int i = patchedMethods.Count - 1; i >= 0; i--)
                {
                    try { harmony.Unpatch(patchedMethods[i], HarmonyPatchType.All, harmony.Id); }
                    catch { }
                }
                api.Logger.Warning("[HandbookOpt][CreativeNavigation] No se pudo instalar el conjunto completo; se revierte y se conserva la navegación vanilla: {0}", e.GetBaseException().Message);
                return;
            }

            installed = true;
            api.Logger.Notification("[HandbookOpt][CreativeNavigation] Navegación creativa optimizada: renderizado por rango visible, hover y rueda limitados al viewport, caché LRU de 2 vistas y reutilización de overlays vacíos.");
        }

        private static bool HasForeignPatches(MethodBase method, string ownId)
        {
            Patches info = Harmony.GetPatchInfo(method);
            if (info == null) return false;
            if (HasForeign(info.Prefixes, ownId) || HasForeign(info.Postfixes, ownId)
                || HasForeign(info.Transpilers, ownId) || HasForeign(info.Finalizers, ownId)) return true;
            return false;
        }

        private static bool HasForeign(IEnumerable<Patch> patches, string ownId)
        {
            if (patches == null) return false;
            foreach (Patch patch in patches)
            {
                if (patch != null && !string.Equals(patch.owner, ownId, StringComparison.Ordinal)) return true;
            }
            return false;
        }

        private static bool IsCreativeMode()
        {
            try
            {
                return HandbookOptMod.Capi?.World?.Player?.WorldData?.CurrentGameMode == EnumGameMode.Creative;
            }
            catch { return false; }
        }

        private static bool IsLargeCreativeGrid(GuiElementItemSlotGridBase grid)
        {
            return IsCreativeMode() && grid?.availableSlots != null
                && grid.availableSlots.Count >= MinimumCreativeSlots;
        }

        private static GridState GetState(GuiElementItemSlotGridBase grid)
        {
            return states.GetValue(grid, key =>
            {
                lock (StateLock) TrackedGrids.Add(new WeakReference<GuiElementItemSlotGridBase>(key));
                return new GridState();
            });
        }

        public static void Reset()
        {
            lock (StateLock)
            {
                for (int i = TrackedGrids.Count - 1; i >= 0; i--)
                {
                    if (TrackedGrids[i].TryGetTarget(out GuiElementItemSlotGridBase grid))
                    {
                        if (states.TryGetValue(grid, out GridState state)) state.DisposeCachedViews();
                    }
                }
                TrackedGrids.Clear();
                states = new ConditionalWeakTable<GuiElementItemSlotGridBase, GridState>();
            }
        }

        // ---------------------------------------------------------------------
        // Category/view composition cache
        // ---------------------------------------------------------------------

        private static bool ComposePrefix(GuiElementItemSlotGridBase __instance, out GridState __state)
        {
            __state = null;
            if (__instance == null) return true;
            if (!IsCreativeMode() || __instance.availableSlots == null
                || __instance.availableSlots.Count < MinimumCreativeSlots)
            {
                // A small/non-creative view may follow a large creative one on the same
                // native grid. Let vanilla rebuild it and discard detached cached resources.
                if (states.TryGetValue(__instance, out GridState previousState))
                {
                    previousState.DisposeCachedViews();
                    previousState.ActiveView = null;
                    previousState.PendingSignature = null;
                    previousState.ComposeInProgress = false;
                }
                return true;
            }

            try
            {
                GridState state = GetState(__instance);
                __state = state;
                if (state.ComposeInProgress) return true;

                ViewSignature signature = CreateSignature(__instance);
                if (signature == null) return true;

                if (state.ActiveView == null)
                {
                    state.PendingSignature = signature;
                    state.ComposeInProgress = true;
                    return true;
                }

                if (SignaturesEqual(state.ActiveView.Signature, signature))
                {
                    RowsField.SetValue(__instance, CalculateRows(signature.Slots.Length, signature.Cols));
                    return false;
                }

                // Take the requested cached tab out before inserting the current one. This
                // protects a just-requested view from being selected as the LRU eviction.
                ViewSnapshot requestedView = TakeCachedView(state, signature);

                if (requestedView != null)
                {
                    if (state.ActiveView != null) AddCachedView(state, state.ActiveView);
                    RestoreView(__instance, requestedView);
                    state.ActiveView = requestedView;
                    RowsField.SetValue(__instance, CalculateRows(signature.Slots.Length, signature.Cols));
                    RecalculateViewBounds(__instance, requestedView);
                    return false;
                }

                // Allocate replacement holders before detaching the active view. If the
                // client API is unavailable or a holder allocation fails, vanilla remains
                // attached to its original resources and can safely perform the rebuild.
                ICoreClientAPI api = HandbookOptMod.Capi;
                if (api == null) return true;
                LoadedTexture nextSlotTexture = new LoadedTexture(api);
                LoadedTexture nextHighlightTexture = new LoadedTexture(api);
                LoadedTexture nextCrossedOutTexture = new LoadedTexture(api);

                // Keep the last category's expensive arrays/textures alive in the bounded
                // cache. Give the native compositor fresh texture holders so it cannot
                // dispose or overwrite resources belonging to the cached view.
                if (state.ActiveView != null)
                {
                    AddCachedView(state, state.ActiveView);
                    state.ActiveView = null;
                }
                __instance.slotQuantityTextures = null;
                __instance.slotTexture = nextSlotTexture;
                __instance.highlightSlotTexture = nextHighlightTexture;
                __instance.crossedOutTexture = nextCrossedOutTexture;
                state.PendingSignature = signature;
                state.ComposeInProgress = true;
                return true;
            }
            catch (Exception e)
            {
                LogFallback("composición de pestaña", e);
                return true;
            }
        }

        private static void ComposePostfix(GuiElementItemSlotGridBase __instance, GridState __state)
        {
            if (__state == null || !__state.ComposeInProgress || __state.PendingSignature == null) return;
            try
            {
                __state.ActiveView = CaptureView(__instance, __state.PendingSignature);
            }
            catch (Exception e)
            {
                LogFallback("guardar vista compuesta", e);
                __state.ActiveView = null;
            }
            finally
            {
                __state.PendingSignature = null;
                __state.ComposeInProgress = false;
            }
        }

        private static Exception ComposeFinalizer(Exception __exception, GuiElementItemSlotGridBase __instance, GridState __state)
        {
            if (__exception == null || __state == null || !__state.ComposeInProgress) return __exception;

            try
            {
                DisposeActiveResources(__instance);
                ICoreClientAPI api = HandbookOptMod.Capi;
                if (api != null)
                {
                    __instance.slotTexture = new LoadedTexture(api);
                    __instance.highlightSlotTexture = new LoadedTexture(api);
                    __instance.crossedOutTexture = new LoadedTexture(api);
                }
                __instance.slotQuantityTextures = null;
                __state.ActiveView = null;
            }
            catch { }
            __state.PendingSignature = null;
            __state.ComposeInProgress = false;
            LogFallback("composición nativa", __exception);
            return __exception;
        }

        private static ViewSignature CreateSignature(GuiElementItemSlotGridBase grid)
        {
            if (grid?.availableSlots == null || grid.Bounds == null || grid.Bounds.ParentBounds == null) return null;
            int count = grid.availableSlots.Count;
            SlotStamp[] stamps = new SlotStamp[count];
            int index = 0;

            foreach (var entry in grid.availableSlots)
            {
                ItemSlot slot = entry.Value;
                ItemStack stack = slot?.Itemstack;
                SlotStamp stamp = new SlotStamp
                {
                    SlotId = entry.Key,
                    Slot = slot,
                    Stack = stack,
                    StackSize = stack?.StackSize ?? 0
                };

                if (stack?.Collectible != null)
                {
                    stamp.ShowsDamage = stack.Collectible.ShouldDisplayItemDamage(stack);
                    if (stamp.ShowsDamage)
                    {
                        stamp.RemainingDurability = stack.Collectible.GetRemainingDurability(stack);
                        stamp.MaxDurability = stack.Collectible.GetMaxDurability(stack);
                        stamp.DamageColor = stack.Collectible.GetItemDamageColor(stack);
                    }
                }

                stamps[index++] = stamp;
            }

            DescribeRenderedSlots(grid, out int renderedCount, out long renderedHash);

            ElementBounds bounds = grid.Bounds;
            ElementBounds parent = bounds.ParentBounds;
            return new ViewSignature
            {
                Slots = stamps,
                Cols = GetColumns(grid),
                Bounds = bounds,
                ParentBounds = parent,
                Scale = grid.Scale,
                Width = bounds.OuterWidth,
                Height = bounds.OuterHeight,
                ParentWidth = parent.OuterWidth,
                ParentHeight = parent.OuterHeight,
                SlotSize = GuiElementPassiveItemSlot.unscaledSlotSize,
                SlotPadding = GuiElementItemSlotGridBase.unscaledSlotPadding,
                RenderedCount = renderedCount,
                RenderedHash = renderedHash
            };
        }

        private static void DescribeRenderedSlots(
            GuiElementItemSlotGridBase grid,
            out int count,
            out long hash)
        {
            count = 0;
            hash = 1469598103934665603L;
            var rendered = grid?.renderedSlots;
            if (rendered == null) return;

            foreach (var entry in rendered)
            {
                ItemStack stack = entry.Value?.Itemstack;
                hash ^= entry.Key;
                unchecked { hash *= 1099511628211L; }
                hash ^= stack == null ? 0 : RuntimeHelpers.GetHashCode(stack);
                unchecked { hash *= 1099511628211L; }
                hash ^= stack?.StackSize ?? 0;
                unchecked { hash *= 1099511628211L; }
                count++;
            }
        }

        private static int GetColumns(GuiElementItemSlotGridBase grid)
        {
            FieldInfo colsField = AccessTools.Field(typeof(GuiElementItemSlotGridBase), "cols");
            return colsField == null ? 0 : (int)colsField.GetValue(grid);
        }

        private static bool SignaturesEqual(ViewSignature left, ViewSignature right)
        {
            if (ReferenceEquals(left, right)) return true;
            if (left == null || right == null || left.Slots == null || right.Slots == null) return false;
            if (left.Slots.Length != right.Slots.Length || left.Cols != right.Cols
                || !ReferenceEquals(left.Bounds, right.Bounds)
                || !ReferenceEquals(left.ParentBounds, right.ParentBounds)
                || left.Scale != right.Scale
                || left.Width != right.Width || left.Height != right.Height
                || left.ParentWidth != right.ParentWidth || left.ParentHeight != right.ParentHeight
                || left.SlotSize != right.SlotSize || left.SlotPadding != right.SlotPadding
                || left.RenderedCount != right.RenderedCount || left.RenderedHash != right.RenderedHash)
                return false;

            for (int i = 0; i < left.Slots.Length; i++)
            {
                SlotStamp a = left.Slots[i];
                SlotStamp b = right.Slots[i];
                if (a.SlotId != b.SlotId || !ReferenceEquals(a.Slot, b.Slot)
                    || !ReferenceEquals(a.Stack, b.Stack) || a.StackSize != b.StackSize
                    || a.ShowsDamage != b.ShowsDamage
                    || a.RemainingDurability != b.RemainingDurability
                    || a.MaxDurability != b.MaxDurability || a.DamageColor != b.DamageColor)
                    return false;
            }
            return true;
        }

        private static ViewSnapshot CaptureView(GuiElementItemSlotGridBase grid, ViewSignature signature)
        {
            return new ViewSnapshot
            {
                Signature = signature,
                SlotBounds = grid.SlotBounds,
                ScissorBounds = ScissorBoundsField.GetValue(grid) as ElementBounds[],
                QuantityTextures = grid.slotQuantityTextures,
                SlotTexture = grid.slotTexture,
                HighlightSlotTexture = grid.highlightSlotTexture,
                CrossedOutTexture = grid.crossedOutTexture,
                TextComposer = TextComposerField?.GetValue(grid),
                Rows = (int)RowsField.GetValue(grid)
            };
        }

        private static void RestoreView(GuiElementItemSlotGridBase grid, ViewSnapshot view)
        {
            grid.SlotBounds = view.SlotBounds;
            ScissorBoundsField.SetValue(grid, view.ScissorBounds);
            grid.slotQuantityTextures = view.QuantityTextures;
            grid.slotTexture = view.SlotTexture;
            grid.highlightSlotTexture = view.HighlightSlotTexture;
            grid.crossedOutTexture = view.CrossedOutTexture;
            if (TextComposerField != null)
                TextComposerField.SetValue(grid, view.TextComposer);
            RowsField.SetValue(grid, view.Rows);
        }

        private static void RecalculateViewBounds(GuiElementItemSlotGridBase grid, ViewSnapshot view)
        {
            grid.Bounds.CalcWorldBounds();
            for (int i = 0; view.SlotBounds != null && i < view.SlotBounds.Length; i++)
                view.SlotBounds[i]?.CalcWorldBounds();
            for (int i = 0; view.ScissorBounds != null && i < view.ScissorBounds.Length; i++)
                view.ScissorBounds[i]?.CalcWorldBounds();
        }

        private static ViewSnapshot TakeCachedView(GridState state, ViewSignature signature)
        {
            for (int i = state.CachedViews.Count - 1; i >= 0; i--)
            {
                if (SignaturesEqual(state.CachedViews[i].Signature, signature))
                {
                    ViewSnapshot result = state.CachedViews[i];
                    state.CachedViews.RemoveAt(i);
                    return result;
                }
            }
            return null;
        }

        private static void AddCachedView(GridState state, ViewSnapshot view)
        {
            if (view == null) return;
            int viewSlots = view.Signature?.Slots?.Length ?? int.MaxValue;
            if (viewSlots > MaxCachedSlotsPerView)
            {
                DisposeView(view);
                return;
            }

            for (int i = state.CachedViews.Count - 1; i >= 0; i--)
            {
                if (ReferenceEquals(state.CachedViews[i], view)) return;
                if (SignaturesEqual(state.CachedViews[i].Signature, view.Signature))
                {
                    DisposeView(state.CachedViews[i]);
                    state.CachedViews.RemoveAt(i);
                }
            }

            state.CachedViews.Add(view);
            while (state.CachedViews.Count > CachedViewsPerGrid || GetCachedSlotCount(state) > MaxCachedSlotsPerGrid)
            {
                ViewSnapshot oldest = state.CachedViews[0];
                state.CachedViews.RemoveAt(0);
                DisposeView(oldest);
            }
        }

        private static int GetCachedSlotCount(GridState state)
        {
            int total = 0;
            for (int i = 0; i < state.CachedViews.Count; i++)
                total += state.CachedViews[i].Signature?.Slots?.Length ?? 0;
            return total;
        }

        private static void DisposeView(ViewSnapshot view)
        {
            if (view == null) return;
            var disposed = new HashSet<LoadedTexture>(TextureReferenceComparer);
            DisposeTexture(view.SlotTexture, disposed);
            DisposeTexture(view.HighlightSlotTexture, disposed);
            DisposeTexture(view.CrossedOutTexture, disposed);
            if (view.QuantityTextures != null)
            {
                for (int i = 0; i < view.QuantityTextures.Length; i++)
                    DisposeTexture(view.QuantityTextures[i], disposed);
            }
            view.SlotBounds = null;
            view.ScissorBounds = null;
            view.QuantityTextures = null;
            view.SlotTexture = null;
            view.HighlightSlotTexture = null;
            view.CrossedOutTexture = null;
            view.TextComposer = null;
            view.Signature = null;
        }

        private static void DisposeTexture(LoadedTexture texture, HashSet<LoadedTexture> disposed)
        {
            if (texture == null || !disposed.Add(texture)) return;
            try { texture.Dispose(); } catch { }
        }

        private static void DisposeActiveResources(GuiElementItemSlotGridBase grid)
        {
            var disposed = new HashSet<LoadedTexture>(TextureReferenceComparer);
            if (grid.slotQuantityTextures != null)
            {
                for (int i = 0; i < grid.slotQuantityTextures.Length; i++)
                    DisposeTexture(grid.slotQuantityTextures[i], disposed);
            }
            DisposeTexture(grid.slotTexture, disposed);
            DisposeTexture(grid.highlightSlotTexture, disposed);
            DisposeTexture(grid.crossedOutTexture, disposed);
        }

        private static bool ComposeSlotOverlaysPrefix(
            GuiElementItemSlotGridBase __instance,
            ItemSlot slot,
            int slotId,
            int slotIndex,
            ref bool __result)
        {
            try
            {
                if (!IsLargeCreativeGrid(__instance) || slot?.Itemstack?.Collectible == null) return true;
                ItemStack stack = slot.Itemstack;
                if (stack.Collectible.ShouldDisplayItemDamage(stack)) return true;

                LoadedTexture[] overlays = __instance.slotQuantityTextures;
                if (overlays == null || slotIndex < 0 || slotIndex >= overlays.Length) return true;

                // A zero-id holder is already the exact empty overlay the vanilla method
                // would recreate. Avoid its Dispose()+new LoadedTexture() churn. If a slot
                // changed from a damaged item, let vanilla clear the old non-empty overlay.
                LoadedTexture existing = overlays[slotIndex];
                if (existing == null)
                {
                    ICoreClientAPI api = HandbookOptMod.Capi;
                    if (api == null) return true;
                    overlays[slotIndex] = new LoadedTexture(api);
                    __result = true;
                    return false;
                }
                if (existing.TextureId == 0)
                {
                    // PostRenderInteractiveElements relies on this return value to remove
                    // the slot from DirtySlots. Report the same successful result as vanilla.
                    __result = true;
                    return false;
                }
                return true;
            }
            catch { return true; }
        }

        private static void DisposePrefix(GuiElementItemSlotGridBase __instance)
        {
            if (__instance == null || !states.TryGetValue(__instance, out GridState state)) return;
            state.DisposeCachedViews();
            states.Remove(__instance);
        }

        // ---------------------------------------------------------------------
        // Visible-range virtualization for drawing and hover checks
        // ---------------------------------------------------------------------

        private static void RenderPrefix(GuiElementItemSlotGridBase __instance, int ___cols, out SliceState __state)
        {
            __state = null;
            try
            {
                if (!TryBeginSlice(__instance, ___cols, out SliceState slice)) return;
                __state = slice;
            }
            catch (Exception e) { LogFallback("recorte de renderizado", e); }
        }

        private static void RenderPostfix(SliceState __state) => RestoreSlice(__state);
        private static Exception RenderFinalizer(Exception __exception, SliceState __state)
        {
            RestoreSlice(__state);
            if (__exception != null) LogFallback("renderizado nativo", __exception);
            return __exception;
        }

        private static void MouseMovePrefix(
            GuiElementItemSlotGridBase __instance,
            ICoreClientAPI api,
            MouseEvent args,
            int ___cols,
            bool ___isLeftMouseDownStartedInsideElem,
            bool ___isRightMouseDownStartedInsideElem,
            out SliceState __state)
        {
            __state = null;
            // The native method returns immediately outside the grid; avoid preparing a slice
            // for ordinary mouse movement elsewhere in the inventory GUI.
            if (api == null || __instance?.Bounds?.ParentBounds == null || args == null
                || !__instance.Bounds.ParentBounds.PointInside(args.X, args.Y)) return;

            // The native drag-fill code stores array-relative indexes. Keep the full native
            // arrays during an actual left/right drag so those indexes remain unchanged.
            if (___isLeftMouseDownStartedInsideElem || ___isRightMouseDownStartedInsideElem) return;
            try
            {
                if (!TryBeginSlice(__instance, ___cols, out SliceState slice, mouseOnly: true)) return;
                __state = slice;
            }
            catch (Exception e) { LogFallback("recorte de hover", e); }
        }

        private static void MouseMovePostfix(SliceState __state) => RestoreSlice(__state);
        private static Exception MouseMoveFinalizer(Exception __exception, SliceState __state)
        {
            RestoreSlice(__state);
            if (__exception != null) LogFallback("hover nativo", __exception);
            return __exception;
        }

        private static void MouseWheelPrefix(
            GuiElementItemSlotGridBase __instance,
            ICoreClientAPI api,
            int ___cols,
            out SliceState __state)
        {
            __state = null;
            if (__instance == null || api == null || !__instance.KeyboardControlEnabled) return;
            bool ctrl = api.Input.KeyboardKeyState[(int)GlKeys.ControlLeft]
                || api.Input.KeyboardKeyState[(int)GlKeys.ControlRight];
            if (!ctrl || __instance.Bounds?.ParentBounds == null
                || !__instance.Bounds.ParentBounds.PointInside(api.Input.MouseX, api.Input.MouseY)) return;
            try
            {
                // The native Ctrl+wheel slot lookup only needs the hit-tested slot IDs and
                // bounds. It does not retain array-relative indexes, so a visible slice is safe.
                if (!TryBeginSlice(__instance, ___cols, out SliceState slice, mouseOnly: true)) return;
                __state = slice;
            }
            catch (Exception e) { LogFallback("recorte de rueda", e); }
        }

        private static void MouseWheelPostfix(SliceState __state) => RestoreSlice(__state);
        private static Exception MouseWheelFinalizer(Exception __exception, SliceState __state)
        {
            RestoreSlice(__state);
            if (__exception != null) LogFallback("rueda nativa", __exception);
            return __exception;
        }

        private static bool TryBeginSlice(
            GuiElementItemSlotGridBase grid,
            int cols,
            out SliceState state,
            bool mouseOnly = false)
        {
            state = null;
            if (!IsLargeCreativeGrid(grid) || cols <= 0 || grid.Bounds?.ParentBounds == null) return false;

            Vintagestory.API.Datastructures.OrderedDictionary<int, ItemSlot> rendered = grid.renderedSlots;
            ElementBounds[] slotBounds = grid.SlotBounds;
            ElementBounds[] scissorBounds = ScissorBoundsField.GetValue(grid) as ElementBounds[];
            LoadedTexture[] quantityTextures = grid.slotQuantityTextures;
            if (rendered == null || slotBounds == null || scissorBounds == null || quantityTextures == null) return false;

            int count = Math.Min(rendered.Count, Math.Min(slotBounds.Length, Math.Min(scissorBounds.Length, quantityTextures.Length)));
            if (count < MinimumCreativeSlots) return false;

            GridState gridState = GetState(grid);
            RefreshSlotPositions(grid, gridState, slotBounds, scissorBounds, count);

            ElementBounds parent = grid.Bounds.ParentBounds;
            double top = parent.absY;
            double bottom = top + parent.OuterHeight;

            int first = LowerBoundFirstVisible(slotBounds, count, top);
            int afterLast = LowerBoundAfterVisible(slotBounds, count, bottom);
            int start = Math.Max(0, first - cols * ExtraRowsAroundViewport);
            int end = Math.Min(count, afterLast + cols * ExtraRowsAroundViewport);
            if (end <= start || (start == 0 && end == count)) return false;

            GridWorkspace workspace = gridState.Workspace;
            if (workspace.InUse) return false;
            int visibleCount = end - start;
            workspace.EnsureCapacity(visibleCount);
            workspace.RenderedSlots.Clear();

            for (int i = start, target = 0; i < end; i++, target++)
            {
                int slotId = rendered.GetKeyAtIndex(i);
                ItemSlot slot = rendered[slotId];
                if (slotBounds[i] == null || scissorBounds[i] == null || quantityTextures[i] == null)
                {
                    workspace.RenderedSlots.Clear();
                    return false;
                }
                workspace.RenderedSlots.Add(slotId, slot);
                workspace.SlotBounds[target] = slotBounds[i];
                if (!mouseOnly)
                {
                    workspace.ScissorBounds[target] = scissorBounds[i];
                    workspace.QuantityTextures[target] = quantityTextures[i];
                }
            }

            state = new SliceState
            {
                Grid = grid,
                Workspace = workspace,
                OriginalRenderedSlots = rendered,
                OriginalSlotBounds = slotBounds,
                OriginalScissorBounds = scissorBounds,
                OriginalQuantityTextures = quantityTextures,
                Active = true
            };

            workspace.InUse = true;
            try
            {
                grid.renderedSlots = workspace.RenderedSlots;
                grid.SlotBounds = workspace.SlotBounds;
                if (!mouseOnly)
                {
                    ScissorBoundsField.SetValue(grid, workspace.ScissorBounds);
                    grid.slotQuantityTextures = workspace.QuantityTextures;
                }
                return true;
            }
            catch
            {
                RestoreSlice(state);
                state = null;
                throw;
            }
        }

        private static void RefreshSlotPositions(
            GuiElementItemSlotGridBase grid,
            GridState gridState,
            ElementBounds[] slotBounds,
            ElementBounds[] scissorBounds,
            int count)
        {
            if (grid?.Bounds == null || gridState == null || slotBounds == null || count <= 0) return;
            grid.Bounds.CalcWorldBounds();
            double originX = grid.Bounds.absX;
            double originY = grid.Bounds.absY;
            double originH = grid.Bounds.OuterHeight;
            bool samePlace = ReferenceEquals(gridState.PositionedBounds, slotBounds)
                && !double.IsNaN(gridState.SlotBoundsOriginX)
                && !double.IsNaN(gridState.SlotBoundsOriginY)
                && Math.Abs(gridState.SlotBoundsOriginX - originX) <= 0.25
                && Math.Abs(gridState.SlotBoundsOriginY - originY) <= 0.25
                && Math.Abs(gridState.SlotBoundsOriginH - originH) <= 0.25;
            if (samePlace) return;

            for (int i = 0; i < count; i++)
            {
                slotBounds[i]?.CalcWorldBounds();
                if (scissorBounds != null && i < scissorBounds.Length) scissorBounds[i]?.CalcWorldBounds();
            }
            gridState.PositionedBounds = slotBounds;
            gridState.SlotBoundsOriginX = originX;
            gridState.SlotBoundsOriginY = originY;
            gridState.SlotBoundsOriginH = originH;
        }

        private static int LowerBoundFirstVisible(ElementBounds[] bounds, int count, double top)
        {
            int low = 0;
            int high = count;
            while (low < high)
            {
                int mid = low + ((high - low) >> 1);
                ElementBounds b = bounds[mid];
                double end = b.absY + b.absInnerHeight;
                if (end < top) low = mid + 1;
                else high = mid;
            }
            return low;
        }

        private static int LowerBoundAfterVisible(ElementBounds[] bounds, int count, double bottom)
        {
            int low = 0;
            int high = count;
            while (low < high)
            {
                int mid = low + ((high - low) >> 1);
                if (bounds[mid].absY <= bottom) low = mid + 1;
                else high = mid;
            }
            return low;
        }

        private static void RestoreSlice(SliceState state)
        {
            if (state == null || !state.Active) return;
            try
            {
                state.Grid.renderedSlots = state.OriginalRenderedSlots;
                state.Grid.SlotBounds = state.OriginalSlotBounds;
                if (state.OriginalScissorBounds != null)
                    ScissorBoundsField.SetValue(state.Grid, state.OriginalScissorBounds);
                if (state.OriginalQuantityTextures != null)
                    state.Grid.slotQuantityTextures = state.OriginalQuantityTextures;
            }
            catch { }
            finally
            {
                state.Workspace.InUse = false;
                state.Active = false;
            }
        }

        private static int CalculateRows(int count, int cols)
        {
            return cols <= 0 ? 0 : (int)Math.Ceiling(1f * count / cols);
        }

        private static void LogFallback(string path, Exception exception)
        {
            if (System.Threading.Interlocked.Exchange(ref exceptionLogged, 1) != 0) return;
            try
            {
                HandbookOptMod.Capi?.Logger?.Warning(
                    "[HandbookOpt][CreativeNavigation] Se conserva la ruta nativa después de un error en {0}: {1}",
                    path, exception.GetBaseException().Message);
            }
            catch { }
        }
    }
}
