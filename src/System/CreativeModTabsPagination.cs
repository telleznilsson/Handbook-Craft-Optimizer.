using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using Cairo;
using HarmonyLib;
using Vintagestory.API.Client;
using Vintagestory.API.Common;

namespace HandbookOpt
{
    /// <summary>
    /// Adds paging arrows to the native right-side mod-tab column in the creative
    /// inventory. In Vintage Story 1.22.7 the creative inventory is composed by
    /// GuiDialogInventory while Creative mode is active; GuiDialogCreative is also
    /// accepted for compatibility with builds that expose that dialog separately.
    /// Original GuiTab objects and the original callback
    /// are retained; the native element receives a temporary page-sized view only
    /// while composing, rendering, or processing input.
    /// </summary>
    internal static class CreativeModTabsPagination
    {
        private const double ButtonWidth = 28;
        private const double ButtonHeight = 18;
        private const double ButtonBandHeight = 24;
        private const double BottomBandHeight = 24;

        private static readonly FieldInfo TabsField = AccessTools.Field(typeof(GuiElementVerticalTabs), "tabs");
        private static readonly FieldInfo HoverTexturesField = AccessTools.Field(typeof(GuiElementVerticalTabs), "hoverTextures");
        private static readonly FieldInfo TabWidthsField = AccessTools.Field(typeof(GuiElementVerticalTabs), "tabWidths");
        private static readonly FieldInfo HandlerField = AccessTools.Field(typeof(GuiElementVerticalTabs), "handler");
        private static readonly FieldInfo UnscaledTabHeightField = AccessTools.Field(typeof(GuiElementVerticalTabs), "unscaledTabHeight");
        private static readonly FieldInfo ComposerInteractiveElementsField = AccessTools.Field(typeof(GuiComposer), "interactiveElements");
        private static readonly FieldInfo UnscaledTabSpacingField = AccessTools.Field(typeof(GuiElementVerticalTabs), "unscaledTabSpacing");
        private static readonly FieldInfo UnscaledTabPaddingField = AccessTools.Field(typeof(GuiElementVerticalTabs), "unscaledTabPadding");
        private static readonly FieldInfo SelectedFontField = AccessTools.Field(typeof(GuiElementVerticalTabs), "selectedFont");
        private static readonly MethodInfo MemberwiseCloneMethod = typeof(object).GetMethod("MemberwiseClone", BindingFlags.Instance | BindingFlags.NonPublic);

        private static readonly MethodInfo ComposeMethod = AccessTools.Method(
            typeof(GuiElementVerticalTabs), nameof(GuiElementVerticalTabs.ComposeTextElements),
            new[] { typeof(Context), typeof(ImageSurface) });
        private static ConditionalWeakTable<GuiElementVerticalTabs, TabsState> states =
            new ConditionalWeakTable<GuiElementVerticalTabs, TabsState>();

        private static ICoreClientAPI capi;
        private static bool installed;
        private static int loggedOnce;
        private static int widthLoggedOnce;
        private static int upEnabledTexture = -1;
        private static int upDisabledTexture = -1;
        private static int downEnabledTexture = -1;
        private static int downDisabledTexture = -1;

        private sealed class PageView
        {
            public int Start;
            public int Length;
            public GuiTab[] SourceTabs;
            public GuiTab[] Tabs;
            public LoadedTexture[] HoverTextures;
            public int[] TabWidths;
        }

        private sealed class TabsState
        {
            public GuiTab[] AllTabs;
            public LoadedTexture[] AllHoverTextures;
            public int[] AllTabWidths;
            public Action<int, GuiTab> OriginalHandler;
            public int[] PageStarts;
            public int PageIndex;
            public int PageStart;
            public int PageLength;
            public int BuiltPageIndex = -1;
            public int BuiltPageStart = -1;
            public int BuiltPageLength = -1;
            public int ActiveGlobalIndex = -1;
            public bool PagingAvailable;
            public bool Disabled;
            public double LastWidth = -1;
            public double LastHeight = -1;
            public double LastScale = -1;
            public GuiTab[] PageTabs;
            public LoadedTexture[] PageHoverTextures;
            public int[] PageTabWidths;
            public PageView[] CachedPages;
            public Action<int, GuiTab> PageHandler;
            public bool NeedsCompose = true;
            public bool Slicing;
            public bool BoundsWidthExpanded;
            public ElementBounds ExpandedBounds;
            public double OriginalFixedWidth;
            public double OriginalPercentWidth;
            public double OriginalFixedOffsetX;
            public ElementSizing OriginalHorizontalSizing;
            public double AppliedFixedWidth;
            public double AppliedPercentWidth;
            public double AppliedFixedOffsetX;
            public ElementSizing AppliedHorizontalSizing;
            public double RequiredTextWidth;
            public double AppliedTextWidth;

            public void Dispose()
            {
                AllTabs = null;
                AllHoverTextures = null;
                AllTabWidths = null;
                OriginalHandler = null;
                PageStarts = null;
                PageTabs = null;
                PageHoverTextures = null;
                PageTabWidths = null;
                CachedPages = null;
                PageHandler = null;
                Slicing = false;
            }
        }

        private sealed class SliceLease
        {
            public TabsState State;
            public object OriginalTabs;
            public object OriginalHoverTextures;
            public object OriginalTabWidths;
            public object OriginalHandler;
            public bool Active;
        }

        public static void Install(ICoreClientAPI api, Harmony harmony)
        {
            if (installed || api == null || harmony == null) return;
            capi = api;

            MethodInfo render = AccessTools.Method(typeof(GuiElementVerticalTabs), nameof(GuiElementVerticalTabs.RenderInteractiveElements), new[] { typeof(float) });
            MethodInfo compose = ComposeMethod;
            MethodInfo mouseDown = AccessTools.Method(typeof(GuiElementVerticalTabs), nameof(GuiElementVerticalTabs.OnMouseDownOnElement), new[] { typeof(ICoreClientAPI), typeof(MouseEvent) });
            MethodInfo setValue = AccessTools.Method(typeof(GuiElementVerticalTabs), nameof(GuiElementVerticalTabs.SetValue), new[] { typeof(int) });
            MethodInfo setValueWithTrigger = AccessTools.Method(typeof(GuiElementVerticalTabs), nameof(GuiElementVerticalTabs.SetValue), new[] { typeof(int), typeof(bool) });
            MethodInfo dispose = AccessTools.Method(typeof(GuiElementVerticalTabs), nameof(GuiElementVerticalTabs.Dispose), Type.EmptyTypes);

            MethodInfo composePrefix = AccessTools.Method(typeof(CreativeModTabsPagination), nameof(ComposePrefix));
            MethodInfo composePostfix = AccessTools.Method(typeof(CreativeModTabsPagination), nameof(ComposePostfix));
            MethodInfo composeFinalizer = AccessTools.Method(typeof(CreativeModTabsPagination), nameof(ComposeFinalizer));
            MethodInfo renderPrefix = AccessTools.Method(typeof(CreativeModTabsPagination), nameof(RenderPrefix));
            MethodInfo renderPostfix = AccessTools.Method(typeof(CreativeModTabsPagination), nameof(RenderPostfix));
            MethodInfo renderFinalizer = AccessTools.Method(typeof(CreativeModTabsPagination), nameof(RenderFinalizer));
            MethodInfo mousePrefix = AccessTools.Method(typeof(CreativeModTabsPagination), nameof(MouseDownPrefix));
            MethodInfo mousePostfix = AccessTools.Method(typeof(CreativeModTabsPagination), nameof(MouseDownPostfix));
            MethodInfo mouseFinalizer = AccessTools.Method(typeof(CreativeModTabsPagination), nameof(MouseDownFinalizer));
            MethodInfo setValuePostfix = AccessTools.Method(typeof(CreativeModTabsPagination), nameof(SetValuePostfix));
            MethodInfo setValueWithTriggerPostfix = AccessTools.Method(typeof(CreativeModTabsPagination), nameof(SetValueWithTriggerPostfix));
            MethodInfo disposePrefix = AccessTools.Method(typeof(CreativeModTabsPagination), nameof(DisposePrefix));

            if (TabsField == null || HoverTexturesField == null || TabWidthsField == null || HandlerField == null
                || UnscaledTabHeightField == null || UnscaledTabSpacingField == null || ComposerInteractiveElementsField == null || MemberwiseCloneMethod == null
                || render == null || compose == null || mouseDown == null || setValue == null || setValueWithTrigger == null || dispose == null
                || composePrefix == null || composePostfix == null || composeFinalizer == null
                || renderPrefix == null || renderPostfix == null || renderFinalizer == null
                || mousePrefix == null || mousePostfix == null || mouseFinalizer == null
                || setValuePostfix == null || setValueWithTriggerPostfix == null || disposePrefix == null)
            {
                api.Logger.Warning("[HandbookOpt][CreativeTabs] No se encontró la estructura esperada de las pestañas verticales; se conserva la lista vanilla.");
                return;
            }

            MethodBase[] methods = { compose, render, mouseDown, setValue, setValueWithTrigger, dispose };
            for (int i = 0; i < methods.Length; i++)
            {
                if (HasForeignPatches(methods[i], harmony.Id))
                {
                    api.Logger.Warning("[HandbookOpt][CreativeTabs] Otro mod modifica las pestañas verticales; no se instala la paginación para evitar conflictos.");
                    return;
                }
            }

            var patched = new List<MethodBase>(6);
            try
            {
                patched.Add(compose);
                harmony.Patch(compose,
                    prefix: new HarmonyMethod(composePrefix) { priority = Priority.Last },
                    postfix: new HarmonyMethod(composePostfix) { priority = Priority.Last },
                    finalizer: new HarmonyMethod(composeFinalizer) { priority = Priority.Last });

                patched.Add(render);
                harmony.Patch(render,
                    prefix: new HarmonyMethod(renderPrefix) { priority = Priority.Last },
                    postfix: new HarmonyMethod(renderPostfix) { priority = Priority.Last },
                    finalizer: new HarmonyMethod(renderFinalizer) { priority = Priority.Last });

                patched.Add(mouseDown);
                harmony.Patch(mouseDown,
                    prefix: new HarmonyMethod(mousePrefix) { priority = Priority.Last },
                    postfix: new HarmonyMethod(mousePostfix) { priority = Priority.Last },
                    finalizer: new HarmonyMethod(mouseFinalizer) { priority = Priority.Last });

                patched.Add(setValue);
                harmony.Patch(setValue, postfix: new HarmonyMethod(setValuePostfix) { priority = Priority.Last });

                patched.Add(setValueWithTrigger);
                harmony.Patch(setValueWithTrigger, postfix: new HarmonyMethod(setValueWithTriggerPostfix) { priority = Priority.Last });

                patched.Add(dispose);
                harmony.Patch(dispose, prefix: new HarmonyMethod(disposePrefix) { priority = Priority.First });
            }
            catch (Exception e)
            {
                for (int i = patched.Count - 1; i >= 0; i--)
                {
                    try { harmony.Unpatch(patched[i], HarmonyPatchType.All, harmony.Id); } catch { }
                }
                api.Logger.Warning("[HandbookOpt][CreativeTabs] No se pudo instalar el conjunto completo; se conserva la lista vanilla: {0}", e.GetBaseException().Message);
                return;
            }

            installed = true;

            // Wheel navigation is installed independently from the paging core. If a
            // game/API build or another mod changes this inherited callback, the arrow
            // paging and vanilla tab selection remain available without it.
            MethodInfo mouseWheel = AccessTools.Method(typeof(GuiElement), nameof(GuiElement.OnMouseWheel),
                new[] { typeof(ICoreClientAPI), typeof(MouseWheelEventArgs) });
            MethodInfo mouseWheelPostfix = AccessTools.Method(typeof(CreativeModTabsPagination), nameof(MouseWheelPostfix));
            if (mouseWheel != null && mouseWheelPostfix != null)
            {
                try
                {
                    harmony.Patch(mouseWheel, postfix: new HarmonyMethod(mouseWheelPostfix) { priority = Priority.Last });
                    api.Logger.Notification("[HandbookOpt][CreativeTabs] Navegación por rueda del ratón habilitada sobre la lista lateral de mods.");
                }
                catch (Exception e)
                {
                    try { api.Logger.Warning("[HandbookOpt][CreativeTabs] No se pudo habilitar la rueda del ratón; se conservan las flechas de paginación: {0}", e.GetBaseException().Message); } catch { }
                }
            }
            else
            {
                try { api.Logger.Warning("[HandbookOpt][CreativeTabs] No se encontró OnMouseWheel; se conservan las flechas de paginación."); } catch { }
            }

            api.Logger.Notification("[HandbookOpt][CreativeTabs] Paginación de la lista de mods preparada; solo se aplica al panel del inventario creativo.");
        }

        private static bool HasForeignPatches(MethodBase method, string ownId)
        {
            Patches info = Harmony.GetPatchInfo(method);
            if (info == null) return false;
            return HasForeign(info.Prefixes, ownId) || HasForeign(info.Postfixes, ownId)
                || HasForeign(info.Transpilers, ownId) || HasForeign(info.Finalizers, ownId);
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
            try { return capi?.World?.Player?.WorldData?.CurrentGameMode == EnumGameMode.Creative; }
            catch { return false; }
        }

        private static bool ComposerContainsTabs(GuiComposer composer, GuiElementVerticalTabs target)
        {
            if (composer == null || target == null) return false;
            try
            {
                var elements = ComposerInteractiveElementsField.GetValue(composer) as Dictionary<string, GuiElement>;
                if (elements == null) return false;
                foreach (GuiElement element in elements.Values)
                {
                    if (ReferenceEquals(element, target)) return true;
                }
            }
            catch { }
            return false;
        }

        // Confirm exact composer membership, not merely that the creative dialog happens
        // to be open. This prevents other windows' right-side vertical tabs from changing.
        private static bool BelongsToCreativeInventory(GuiElementVerticalTabs target)
        {
            if (target == null || !IsCreativeMode()) return false;
            try
            {
                var opened = capi?.Gui?.OpenedGuis;
                if (opened == null) return false;
                for (int i = 0; i < opened.Count; i++)
                {
                    GuiDialog dialog = opened[i];
                    if (dialog == null) continue;

                    // Vintage Story 1.22.7 uses GuiDialogInventory for both survival
                    // and creative inventory layouts. IsCreativeMode() is checked
                    // above, and exact composer membership ensures this only selects
                    // the active native inventory's tab control, not other windows.
                    string dialogType = dialog.GetType().Name;
                    bool isCreativeInventoryDialog =
                        string.Equals(dialogType, "GuiDialogInventory", StringComparison.Ordinal)
                        || string.Equals(dialogType, "GuiDialogCreative", StringComparison.Ordinal);
                    if (!isCreativeInventoryDialog) continue;

                    if (ComposerContainsTabs(dialog.SingleComposer, target)) return true;
                    if (dialog.Composers?.Values != null)
                    {
                        foreach (GuiComposer composer in dialog.Composers.Values)
                        {
                            if (ComposerContainsTabs(composer, target)) return true;
                        }
                    }
                }
            }
            catch { }
            return false;
        }

        private static TabsState GetOrCreateState(GuiElementVerticalTabs tabs)
        {
            if (tabs == null) return null;
            if (!IsCreativeMode())
            {
                try
                {
                    if (states.TryGetValue(tabs, out TabsState previous)) RestoreCreativeTabBoundsWidth(tabs, previous);
                }
                catch { }
                return null;
            }

            try
            {
                bool hasExistingState = states.TryGetValue(tabs, out TabsState knownState);
                if (!hasExistingState && !BelongsToCreativeInventory(tabs)) return null;

                GuiTab[] currentTabs = TabsField.GetValue(tabs) as GuiTab[];
                LoadedTexture[] currentTextures = HoverTexturesField.GetValue(tabs) as LoadedTexture[];
                int[] currentWidths = TabWidthsField.GetValue(tabs) as int[];
                Action<int, GuiTab> currentHandler = HandlerField.GetValue(tabs) as Action<int, GuiTab>;
                if (currentTabs == null || currentTabs.Length < 2 || currentTextures == null || currentTextures.Length < currentTabs.Length
                    || currentWidths == null || currentWidths.Length < currentTabs.Length || currentHandler == null)
                    return null;

                if (states.TryGetValue(tabs, out TabsState existing))
                {
                    if (existing.Disabled)
                    {
                        RestoreCreativeTabBoundsWidth(tabs, existing);
                        return null;
                    }
                    if (!existing.Slicing && !ReferenceEquals(currentTabs, existing.AllTabs))
                    {
                        RestoreCreativeTabBoundsWidth(tabs, existing);
                        existing.Dispose();
                        states.Remove(tabs);
                    }
                    else if (existing.Slicing)
                    {
                        return existing.PagingAvailable ? existing : null;
                    }
                    else
                    {
                        EnsureLayout(tabs, existing);
                        bool hasOverflow = existing.PageStarts != null && existing.PageStarts.Length > 1;
                        existing.PagingAvailable = hasOverflow && EnsureArrowTextures();
                        if (existing.PagingAvailable)
                        {
                            if (EnsureCreativeTabNamesFit(tabs, existing)) EnsureLayout(tabs, existing);
                            return existing;
                        }
                        RestoreCreativeTabBoundsWidth(tabs, existing);
                        return null;
                    }
                }

                var state = new TabsState
                {
                    AllTabs = currentTabs,
                    AllHoverTextures = currentTextures,
                    AllTabWidths = currentWidths,
                    OriginalHandler = currentHandler
                };
                int initiallyActive = Array.FindIndex(state.AllTabs, tab => tab != null && tab.Active);
                state.ActiveGlobalIndex = initiallyActive >= 0 ? initiallyActive : Math.Max(0, Math.Min(tabs.ActiveElement, state.AllTabs.Length - 1));
                EnsureLayout(tabs, state);
                state.PageIndex = FindPageForTab(state.PageStarts, state.ActiveGlobalIndex);
                state.PagingAvailable = state.PageStarts != null && state.PageStarts.Length > 1 && EnsureArrowTextures();
                if (state.PagingAvailable && EnsureCreativeTabNamesFit(tabs, state)) EnsureLayout(tabs, state);

                // Cache even the non-overflow case so we do not repeatedly scan the full
                // tab list every rendered frame when a creative category has few mods.
                states.Add(tabs, state);
                if (!state.PagingAvailable)
                {
                    if (state.PageStarts != null && state.PageStarts.Length > 1)
                    {
                        state.Disabled = true;
                        if (System.Threading.Interlocked.Exchange(ref loggedOnce, 1) == 0)
                            capi?.Logger?.Warning("[HandbookOpt][CreativeTabs] No se pudieron crear las flechas; se conserva la lista completa vanilla.");
                    }
                    return null;
                }

                EnsurePageBuilt(tabs, state);
                if (System.Threading.Interlocked.Exchange(ref loggedOnce, 1) == 0)
                    capi?.Logger?.Notification("[HandbookOpt][CreativeTabs] Lista de mods dividida en {0} páginas, con hasta {1} pestañas visibles por página.", state.PageStarts.Length, GetPageCapacity(state));
                return state;
            }
            catch (Exception e)
            {
                if (System.Threading.Interlocked.Exchange(ref loggedOnce, 1) == 0)
                {
                    try { capi?.Logger?.Warning("[HandbookOpt][CreativeTabs] Se conserva la lista vanilla tras un error al preparar la paginación: {0}", e.GetBaseException().Message); } catch { }
                }
                return null;
            }
        }

        // The vanilla tab composer measures every label to determine tabWidths, but
        // allocates its base texture only to Bounds.InnerWidth. When a mod name is
        // wider than that fixed creative-tab column, the text is clipped even though
        // the hover texture knows the larger width. Expand the exact creative inventory
        // control in the direction its tabs are drawn so both columns can show full labels.
        private static bool EnsureCreativeTabNamesFit(GuiElementVerticalTabs tabs, TabsState state)
        {
            if (tabs?.Bounds == null || state?.AllTabs == null || state.BoundsWidthExpanded) return false;

            try
            {
                double scale = tabs.Scale > 0 ? tabs.Scale : 1;
                tabs.Bounds.CalcWorldBounds();
                double currentWidth = tabs.Bounds.InnerWidth;
                double requiredWidth = MeasureCreativeTabTextWidth(tabs, state.AllTabs, scale);
                state.RequiredTextWidth = requiredWidth;
                if (requiredWidth <= currentWidth + 1) return false;
                // Right=true tabs extend from the bounds' left edge toward the right.
                // Right=false tabs extend leftward from the bounds' right edge. Keep
                // the expansion inside the screen on the corresponding side.
                double originalRenderX = tabs.Bounds.renderX;
                double originalRightEdge = originalRenderX + currentWidth;
                double screenWidth = capi?.Render?.FrameWidth ?? 0;
                double availableWidth = requiredWidth;
                if (screenWidth > 0)
                {
                    double availableOnExpansionSide = tabs.Right
                        ? screenWidth - originalRenderX - 12 * scale
                        : originalRightEdge - 12 * scale;
                    availableWidth = Math.Max(currentWidth, availableOnExpansionSide);
                }
                double targetWidth = Math.Min(requiredWidth, availableWidth);
                if (targetWidth <= currentWidth + 1) return false;

                ElementBounds bounds = tabs.Bounds;
                double parentWidth = bounds.ParentBounds?.OuterWidth ?? 0;
                double widthDelta = targetWidth - currentWidth;
                double originalFixedWidth = bounds.fixedWidth;
                double originalPercentWidth = bounds.percentWidth;
                double originalFixedOffsetX = bounds.fixedOffsetX;
                ElementSizing originalSizing = bounds.horizontalSizing;

                if (originalSizing == ElementSizing.Fixed)
                {
                    bounds.fixedWidth += widthDelta / scale;
                }
                else if (originalSizing == ElementSizing.Percentual || originalSizing == ElementSizing.PercentualSubstractFixed)
                {
                    if (parentWidth <= 1) return false;
                    bounds.percentWidth += widthDelta / parentWidth;
                }
                else
                {
                    // FitToChildren bounds are controlled by their parent layout. Do
                    // not force a different sizing model on the game's composer.
                    return false;
                }

                bounds.MarkDirtyRecursive();
                bounds.CalcWorldBounds();
                if (bounds.InnerWidth <= currentWidth + 1)
                {
                    bounds.fixedWidth = originalFixedWidth;
                    bounds.percentWidth = originalPercentWidth;
                    bounds.fixedOffsetX = originalFixedOffsetX;
                    bounds.horizontalSizing = originalSizing;
                    bounds.MarkDirtyRecursive();
                    bounds.CalcWorldBounds();
                    return false;
                }

                // Preserve the edge from which the native tabs are laid out.
                // Right=true draws from the left edge; Right=false draws backward
                // from the right edge. Center/right-aligned layouts may otherwise
                // shift the labels when the bounds width changes.
                double renderXShift = tabs.Right
                    ? originalRenderX - bounds.renderX
                    : originalRightEdge - (bounds.renderX + bounds.InnerWidth);
                if (Math.Abs(renderXShift) > 0.5)
                {
                    bounds.fixedOffsetX += renderXShift / scale;
                    bounds.MarkDirtyRecursive();
                    bounds.CalcWorldBounds();
                }

                state.BoundsWidthExpanded = true;
                state.ExpandedBounds = bounds;
                state.OriginalFixedWidth = originalFixedWidth;
                state.OriginalPercentWidth = originalPercentWidth;
                state.OriginalFixedOffsetX = originalFixedOffsetX;
                state.OriginalHorizontalSizing = originalSizing;
                state.AppliedFixedWidth = bounds.fixedWidth;
                state.AppliedPercentWidth = bounds.percentWidth;
                state.AppliedFixedOffsetX = bounds.fixedOffsetX;
                state.AppliedHorizontalSizing = bounds.horizontalSizing;
                state.AppliedTextWidth = bounds.InnerWidth;
                state.NeedsCompose = true;

                if (System.Threading.Interlocked.Exchange(ref widthLoggedOnce, 1) == 0)
                {
                    capi?.Logger?.Notification(
                        "[HandbookOpt][CreativeTabs] Ancho de la lista creativa ampliado a {0}px para mostrar nombres completos (texto más ancho: {1}px).",
                        (int)Math.Round(bounds.InnerWidth), (int)Math.Round(requiredWidth));
                }
                return true;
            }
            catch (Exception e)
            {
                try { capi?.Logger?.Debug("[HandbookOpt][CreativeTabs] No se pudo ampliar el ancho de los nombres; se conserva el ancho vanilla: {0}", e.GetBaseException().Message); } catch { }
                return false;
            }
        }

        private static double MeasureCreativeTabTextWidth(GuiElementVerticalTabs tabs, GuiTab[] allTabs, double scale)
        {
            if (tabs?.Font == null || allTabs == null || allTabs.Length == 0) return 0;

            double padding = ReadDouble(UnscaledTabPaddingField, tabs, 3) * scale;
            double maxWidth = 0;
            CairoFont selectedFont = SelectedFontField?.GetValue(tabs) as CairoFont;
            using (var surface = new ImageSurface(Format.Argb32, 1, 1))
            using (var context = new Context(surface))
            {
                tabs.Font.SetupContext(context);
                for (int i = 0; i < allTabs.Length; i++)
                {
                    string name = allTabs[i]?.Name;
                    if (string.IsNullOrEmpty(name)) continue;
                    double width = (int)(context.TextExtents(name).Width + 1 + 2 * padding);
                    if (width > maxWidth) maxWidth = width;
                }

                // The selected overlay uses a separate font, so account for it too.
                if (selectedFont != null)
                {
                    selectedFont.SetupContext(context);
                    for (int i = 0; i < allTabs.Length; i++)
                    {
                        string name = allTabs[i]?.Name;
                        if (string.IsNullOrEmpty(name)) continue;
                        double width = (int)(context.TextExtents(name).Width + 1 + 2 * padding);
                        if (width > maxWidth) maxWidth = width;
                    }
                }
            }

            // Match the extra pixel added by GuiElementVerticalTabs and leave a
            // small right-side buffer so the final glyph is not tight against the edge.
            return Math.Ceiling(maxWidth) + 5 * scale;
        }

        private static void RestoreCreativeTabBoundsWidth(GuiElementVerticalTabs tabs, TabsState state)
        {
            if (tabs?.Bounds == null || state == null || !state.BoundsWidthExpanded) return;
            try
            {
                ElementBounds bounds = state.ExpandedBounds;
                if (ReferenceEquals(bounds, tabs.Bounds)
                    && bounds.horizontalSizing == state.AppliedHorizontalSizing
                    && Math.Abs(bounds.fixedWidth - state.AppliedFixedWidth) < 0.01
                    && Math.Abs(bounds.percentWidth - state.AppliedPercentWidth) < 0.000001
                    && Math.Abs(bounds.fixedOffsetX - state.AppliedFixedOffsetX) < 0.01)
                {
                    bounds.fixedWidth = state.OriginalFixedWidth;
                    bounds.percentWidth = state.OriginalPercentWidth;
                    bounds.fixedOffsetX = state.OriginalFixedOffsetX;
                    bounds.horizontalSizing = state.OriginalHorizontalSizing;
                    bounds.MarkDirtyRecursive();
                    bounds.CalcWorldBounds();
                    state.NeedsCompose = true;
                }
            }
            catch { }
            finally
            {
                state.BoundsWidthExpanded = false;
                state.ExpandedBounds = null;
            }
        }

        private static double VisibleColumnHeight(GuiElementVerticalTabs tabs)
        {
            if (tabs?.Bounds == null) return 0;
            tabs.Bounds.CalcWorldBounds();
            double inner = Math.Max(0, tabs.Bounds.InnerHeight);
            double top = tabs.Bounds.renderY;
            double bottom = top + Math.Max(tabs.Bounds.OuterHeight, inner);
            try
            {
                double frameH = capi?.Render?.FrameHeight ?? 0;
                if (frameH > 1)
                {
                    double visTop = Math.Max(top, 0);
                    double visBottom = Math.Min(bottom, frameH);
                    ElementBounds parent = tabs.Bounds.ParentBounds;
                    if (parent != null)
                    {
                        parent.CalcWorldBounds();
                        visTop = Math.Max(visTop, parent.renderY);
                        visBottom = Math.Min(visBottom, parent.renderY + parent.OuterHeight);
                    }
                    return Math.Max(0, Math.Min(inner, visBottom - visTop));
                }
            }
            catch { }
            return inner;
        }

        private static void EnsureLayout(GuiElementVerticalTabs tabs, TabsState state)
        {
            tabs.Bounds?.CalcWorldBounds();
            double width = tabs.Bounds?.InnerWidth ?? 0;
            double height = VisibleColumnHeight(tabs);
            double scale = tabs.Scale > 0 ? tabs.Scale : 1;
            if (state.PageStarts != null && Math.Abs(state.LastWidth - width) < 0.5
                && Math.Abs(state.LastHeight - height) < 0.5 && Math.Abs(state.LastScale - scale) < 0.01)
                return;

            double tabHeight = ReadDouble(UnscaledTabHeightField, tabs, 25) * scale;
            double spacing = ReadDouble(UnscaledTabSpacingField, tabs, 5) * scale;
            double topReserve = ButtonBandHeight * scale;
            double bottomReserve = BottomBandHeight * scale;
            double bottomLimit = height - bottomReserve;
            var starts = new List<int>();
            int start = 0;
            while (start < state.AllTabs.Length)
            {
                int count = 0;
                double y = topReserve;
                while (start + count < state.AllTabs.Length)
                {
                    GuiTab tab = state.AllTabs[start + count];
                    double nextY = y + Math.Max(0, tab?.PaddingTop ?? 0) + tabHeight + spacing;
                    if (nextY > bottomLimit + 0.5) break;
                    y = nextY;
                    count++;
                }
                if (count <= 0)
                {
                    count = 1;
                }
                starts.Add(start);
                start += count;
            }

            if (starts.Count == 0) starts.Add(0);

            state.PageStarts = starts.ToArray();
            state.LastWidth = tabs.Bounds?.InnerWidth ?? 0;
            state.LastHeight = height;
            state.LastScale = scale;
            state.BuiltPageIndex = -1;
            state.BuiltPageStart = -1;
            state.BuiltPageLength = -1;
            state.PageTabs = null;
            state.PageHoverTextures = null;
            state.PageTabWidths = null;
            state.CachedPages = new PageView[state.PageStarts.Length];
            state.NeedsCompose = true;
            if (state.PageStarts.Length == 0) state.PageStarts = new[] { 0 };
            if (state.PageIndex >= state.PageStarts.Length) state.PageIndex = state.PageStarts.Length - 1;
        }

        private static double ReadDouble(FieldInfo field, object instance, double fallback)
        {
            try
            {
                object value = field?.GetValue(instance);
                if (value is double number && number > 0) return number;
                if (value is float single && single > 0) return single;
            }
            catch { }
            return fallback;
        }

        private static int FindPageForTab(int[] starts, int tabIndex)
        {
            if (starts == null || starts.Length == 0 || tabIndex < 0) return 0;

            // PageStarts is monotonically increasing. Binary search avoids walking
            // every page when native/keyboard navigation selects a distant mod tab.
            int low = 0;
            int high = starts.Length - 1;
            while (low <= high)
            {
                int middle = low + ((high - low) >> 1);
                if (starts[middle] <= tabIndex) low = middle + 1;
                else high = middle - 1;
            }
            return Math.Max(0, high);
        }

        private static int GetPageCapacity(TabsState state)
        {
            if (state?.PageStarts == null || state.PageStarts.Length == 0) return 0;
            return state.PageStarts.Length > 1 ? state.PageStarts[1] - state.PageStarts[0] : state.AllTabs.Length;
        }

        private static GuiTab CloneTab(GuiTab source)
        {
            return source == null ? new GuiTab() : (GuiTab)MemberwiseCloneMethod.Invoke(source, null);
        }

        private static void EnsurePageBuilt(GuiElementVerticalTabs instance, TabsState state)
        {
            if (state == null || state.PageStarts == null || state.PageStarts.Length <= 1) return;
            state.PageIndex = Math.Max(0, Math.Min(state.PageIndex, state.PageStarts.Length - 1));

            if (state.CachedPages == null || state.CachedPages.Length != state.PageStarts.Length)
                state.CachedPages = new PageView[state.PageStarts.Length];

            int start = state.PageStarts[state.PageIndex];
            int end = state.PageIndex + 1 < state.PageStarts.Length ? state.PageStarts[state.PageIndex + 1] : state.AllTabs.Length;
            int length = Math.Max(0, end - start);
            PageView view = state.CachedPages[state.PageIndex];
            double scale = instance.Scale > 0 ? instance.Scale : 1;
            double topReserve = ButtonBandHeight * scale;
            bool rebuildView = view == null || view.Start != start || view.Length != length
                || view.Tabs == null || view.Tabs.Length != length
                || view.SourceTabs == null || view.SourceTabs.Length != length;

            // A mod may update a tab label or tab data without replacing the array.
            // Invalidate only the affected cached page when its source tab changed.
            if (!rebuildView)
            {
                for (int i = 0; i < length; i++)
                {
                    GuiTab source = state.AllTabs[start + i];
                    GuiTab cachedSource = view.SourceTabs[i];
                    GuiTab cachedTab = view.Tabs[i];
                    double cachedPadding = (cachedTab?.PaddingTop ?? 0) - (i == 0 ? topReserve : 0);
                    if (!ReferenceEquals(source, cachedSource)
                        || !string.Equals(source?.Name, cachedTab?.Name, StringComparison.Ordinal)
                        || (source?.DataInt ?? 0) != (cachedTab?.DataInt ?? 0)
                        || Math.Abs((source?.PaddingTop ?? 0) - cachedPadding) > 0.0001)
                    {
                        rebuildView = true;
                        break;
                    }
                }
            }

            if (rebuildView)
            {
                view = new PageView
                {
                    Start = start,
                    Length = length,
                    SourceTabs = new GuiTab[length],
                    Tabs = new GuiTab[length],
                    HoverTextures = new LoadedTexture[length],
                    TabWidths = new int[length]
                };

                for (int i = 0; i < length; i++)
                {
                    int globalIndex = start + i;
                    GuiTab source = state.AllTabs[globalIndex];
                    GuiTab clone = CloneTab(source);
                    if (i == 0) clone.PaddingTop += topReserve;
                    view.SourceTabs[i] = source;
                    view.Tabs[i] = clone;
                    view.HoverTextures[i] = state.AllHoverTextures[globalIndex];
                    view.TabWidths[i] = state.AllTabWidths[globalIndex];
                }
                state.CachedPages[state.PageIndex] = view;
            }

            bool pageChanged = state.BuiltPageIndex != state.PageIndex
                || state.BuiltPageStart != start || state.BuiltPageLength != length;
            state.PageStart = view.Start;
            state.PageLength = view.Length;
            state.PageTabs = view.Tabs;
            state.PageHoverTextures = view.HoverTextures;
            state.PageTabWidths = view.TabWidths;
            if (pageChanged)
            {
                state.BuiltPageIndex = state.PageIndex;
                state.BuiltPageStart = start;
                state.BuiltPageLength = length;
                state.NeedsCompose = true;
            }

            // Synchronize only the visible page. Cached GuiTab clones are refreshed
            // from the canonical tabs whenever this page becomes active again.
            instance.ActiveElement = 0;
            for (int i = 0; i < state.PageLength; i++)
            {
                bool active = state.AllTabs[state.PageStart + i]?.Active == true;
                state.PageTabs[i].Active = active;
                if (state.PageStart + i == state.ActiveGlobalIndex) instance.ActiveElement = i;
            }
            if (state.PageHandler == null)
                state.PageHandler = (localIndex, clickedTab) => HandlePageTabClicked(instance, state, localIndex, clickedTab);
        }

        private static void HandlePageTabClicked(GuiElementVerticalTabs instance, TabsState state, int localIndex, GuiTab clickedTab)
        {
            if (state?.AllTabs == null || state.OriginalHandler == null) return;
            int globalIndex = state.PageStart + localIndex;
            if (localIndex < 0 || localIndex >= state.PageLength || globalIndex < 0 || globalIndex >= state.AllTabs.Length) return;

            if (!instance.ToggleTabs)
            {
                for (int i = 0; i < state.AllTabs.Length; i++)
                {
                    if (state.AllTabs[i] != null) state.AllTabs[i].Active = false;
                }
            }

            GuiTab originalTab = state.AllTabs[globalIndex];
            originalTab.Active = clickedTab?.Active ?? true;
            state.ActiveGlobalIndex = globalIndex;
            state.OriginalHandler(globalIndex, originalTab);
        }

        private static SliceLease BeginSlice(GuiElementVerticalTabs instance)
        {
            TabsState state = GetOrCreateState(instance);
            if (state == null || state.Disabled || !state.PagingAvailable || state.PageStarts == null || state.PageStarts.Length <= 1 || state.Slicing) return null;
            SliceLease lease = null;
            try
            {
                EnsureLayout(instance, state);
                if (state.PageStarts.Length <= 1) return null;
                EnsurePageBuilt(instance, state);
                lease = new SliceLease
                {
                    State = state,
                    OriginalTabs = TabsField.GetValue(instance),
                    OriginalHoverTextures = HoverTexturesField.GetValue(instance),
                    OriginalTabWidths = TabWidthsField.GetValue(instance),
                    OriginalHandler = HandlerField.GetValue(instance),
                    Active = true
                };

                state.Slicing = true;
                TabsField.SetValue(instance, state.PageTabs);
                HoverTexturesField.SetValue(instance, state.PageHoverTextures);
                TabWidthsField.SetValue(instance, state.PageTabWidths);
                HandlerField.SetValue(instance, state.PageHandler);
                return lease;
            }
            catch (Exception e)
            {
                if (lease != null) EndSlice(instance, lease);
                else state.Slicing = false;
                try { capi?.Logger?.Debug("[HandbookOpt][CreativeTabs] No se pudo aplicar la vista temporal de página: {0}", e.GetBaseException().Message); } catch { }
                return null;
            }
        }

        private static void EndSlice(GuiElementVerticalTabs instance, SliceLease lease)
        {
            if (lease == null || !lease.Active || instance == null) return;
            try
            {
                TabsField.SetValue(instance, lease.OriginalTabs);
                HoverTexturesField.SetValue(instance, lease.OriginalHoverTextures);
                TabWidthsField.SetValue(instance, lease.OriginalTabWidths);
                HandlerField.SetValue(instance, lease.OriginalHandler);
                if (lease.State != null && lease.State.ActiveGlobalIndex >= 0)
                    instance.ActiveElement = lease.State.ActiveGlobalIndex;
            }
            catch { }
            finally
            {
                if (lease.State != null) lease.State.Slicing = false;
                lease.Active = false;
            }
        }

        private static bool RecomposePage(GuiElementVerticalTabs instance, TabsState state)
        {
            if (instance == null || state == null || !state.NeedsCompose) return true;
            try
            {
                ComposeMethod.Invoke(instance, new object[] { null, null });
                return !state.NeedsCompose;
            }
            catch (Exception e)
            {
                state.Disabled = true;
                state.PagingAvailable = false;
                state.NeedsCompose = false;
                RestoreCreativeTabBoundsWidth(instance, state);
                try { capi?.Logger?.Warning("[HandbookOpt][CreativeTabs] No se pudo recomponer la página de mods; se restaura la lista completa vanilla: {0}", e.GetBaseException().Message); } catch { }
                try { ComposeMethod.Invoke(instance, new object[] { null, null }); } catch { }
                return false;
            }
        }

        private static void ComposePrefix(GuiElementVerticalTabs __instance, out SliceLease __state)
        {
            __state = BeginSlice(__instance);
        }

        private static void ComposePostfix(GuiElementVerticalTabs __instance, SliceLease __state)
        {
            if (__state?.State != null) __state.State.NeedsCompose = false;
            EndSlice(__instance, __state);
        }

        private static Exception ComposeFinalizer(GuiElementVerticalTabs __instance, SliceLease __state, Exception __exception)
        {
            EndSlice(__instance, __state);
            return __exception;
        }

        private static void RenderPrefix(GuiElementVerticalTabs __instance, out SliceLease __state)
        {
            __state = null;
            TabsState state = GetOrCreateState(__instance);
            if (state != null && !RecomposePage(__instance, state)) return;
            __state = BeginSlice(__instance);
        }

        private static void RenderPostfix(GuiElementVerticalTabs __instance, SliceLease __state)
        {
            try
            {
                if (__state?.State != null) DrawPageButtons(__instance, __state.State);
            }
            catch (Exception e)
            {
                try { capi?.Logger?.Debug("[HandbookOpt][CreativeTabs] Error aislado al dibujar las flechas: {0}", e.GetBaseException().Message); } catch { }
            }
            finally { EndSlice(__instance, __state); }
        }

        private static Exception RenderFinalizer(GuiElementVerticalTabs __instance, SliceLease __state, Exception __exception)
        {
            EndSlice(__instance, __state);
            return __exception;
        }

        private static bool MouseDownPrefix(GuiElementVerticalTabs __instance, ICoreClientAPI api, MouseEvent args, out SliceLease __state)
        {
            __state = null;
            TabsState state = GetOrCreateState(__instance);
            if (state == null || state.PageStarts == null || state.PageStarts.Length <= 1) return true;
            if (!RecomposePage(__instance, state)) return true;
            if (TryHandleArrowClick(__instance, api, args, state)) return false;
            __state = BeginSlice(__instance);
            return true;
        }

        private static void MouseDownPostfix(GuiElementVerticalTabs __instance, SliceLease __state)
        {
            EndSlice(__instance, __state);
        }

        private static Exception MouseDownFinalizer(GuiElementVerticalTabs __instance, SliceLease __state, Exception __exception)
        {
            EndSlice(__instance, __state);
            return __exception;
        }

        // GuiElementVerticalTabs inherits GuiElement.OnMouseWheel without overriding
        // it. Filter aggressively so this never alters wheel behavior for any other
        // GUI element or dialog.
        private static void MouseWheelPostfix(GuiElement __instance, ICoreClientAPI api, MouseWheelEventArgs args)
        {
            try
            {
                if (!(__instance is GuiElementVerticalTabs tabs) || api?.Input == null || args == null || args.IsHandled)
                    return;

                TabsState state = GetOrCreateState(tabs);
                if (state == null || !state.PagingAvailable || state.PageStarts == null || state.PageStarts.Length <= 1)
                    return;

                ElementBounds bounds = tabs.Bounds;
                if (bounds == null) return;
                bounds.CalcWorldBounds();
                double mouseX = api.Input.MouseX;
                double mouseY = api.Input.MouseY;
                if (mouseX < bounds.absX || mouseX > bounds.absX + bounds.OuterWidth
                    || mouseY < bounds.absY || mouseY > bounds.absY + bounds.OuterHeight)
                    return;

                // This Vintage Story API build exposes the legacy wheel members.
                // Keep them for 1.22.7 compatibility and suppress only their local
                // obsolescence warnings; newer DeltaY/IsFresh members are not present
                // in every API build targeted by HandbookOpt.
#pragma warning disable CS0618
                float wheel = args.valuePrecise;
                if (Math.Abs(wheel) < 0.001f) wheel = args.value;
#pragma warning restore CS0618
                if (Math.Abs(wheel) < 0.001f) return;

                // Positive wheel values move toward earlier pages, negative values
                // toward later pages. Consume the event over the mod-tab column even
                // at either endpoint so it cannot scroll an unrelated GUI underneath.
                args.SetHandled();

                int nextPage = state.PageIndex + (wheel > 0 ? -1 : 1);
                if (nextPage < 0 || nextPage >= state.PageStarts.Length) return;

                state.PageIndex = nextPage;
                EnsurePageBuilt(tabs, state);
                state.NeedsCompose = true;
                RecomposePage(tabs, state);
            }
            catch (Exception e)
            {
                try { capi?.Logger?.Debug("[HandbookOpt][CreativeTabs] Error aislado al navegar páginas con la rueda: {0}", e.GetBaseException().Message); } catch { }
            }
        }

        private static void SetValuePostfix(GuiElementVerticalTabs __instance, int index)
        {
            UpdateActiveTabAfterSetValue(__instance, index);
        }

        private static void SetValueWithTriggerPostfix(GuiElementVerticalTabs __instance, int index, bool triggerHandler)
        {
            UpdateActiveTabAfterSetValue(__instance, index);
        }

        private static void UpdateActiveTabAfterSetValue(GuiElementVerticalTabs instance, int index)
        {
            if (instance == null) return;
            try
            {
                if (!states.TryGetValue(instance, out TabsState state) || state == null || !state.PagingAvailable) return;
                int globalIndex = state.Slicing ? state.PageStart + index : index;
                if (globalIndex < 0 || globalIndex >= state.AllTabs.Length) return;
                state.ActiveGlobalIndex = globalIndex;

                if (!state.Slicing)
                {
                    int page = FindPageForTab(state.PageStarts, globalIndex);
                    if (page != state.PageIndex)
                    {
                        state.PageIndex = page;
                        state.BuiltPageIndex = -1;
                        state.NeedsCompose = true;
                    }
                }
            }
            catch { }
        }

        private static bool TryHandleArrowClick(GuiElementVerticalTabs instance, ICoreClientAPI api, MouseEvent args, TabsState state)
        {
            if (instance?.Bounds == null || api?.Input == null || args == null) return false;
            double scale = instance.Scale > 0 ? instance.Scale : 1;
            double width = ButtonWidth * scale;
            double x = api.Input.MouseX - instance.Bounds.absX;
            double y = api.Input.MouseY - instance.Bounds.absY;
            double buttonX = (instance.Bounds.InnerWidth - width) / 2.0;
            if (x < buttonX || x > buttonX + width) return false;

            double columnHeight = VisibleColumnHeight(instance);
            int direction = 0;
            if (y >= 0 && y <= ButtonBandHeight * scale) direction = -1;
            else if (y >= columnHeight - BottomBandHeight * scale && y <= columnHeight) direction = 1;
            if (direction == 0) return false;

            args.Handled = true;
            int nextPage = state.PageIndex + direction;
            if (nextPage < 0 || nextPage >= state.PageStarts.Length) return true;

            state.PageIndex = nextPage;
            EnsurePageBuilt(instance, state);
            state.NeedsCompose = true;
            RecomposePage(instance, state);
            return true;
        }

        private static bool EnsureArrowTextures()
        {
            if (upEnabledTexture > 0 && upDisabledTexture > 0 && downEnabledTexture > 0 && downDisabledTexture > 0) return true;
            ICoreClientAPI api = capi;
            if (api?.Gui == null) return false;
            try
            {
                if (upEnabledTexture < 0) upEnabledTexture = CreateArrowTexture(api, true, true);
                if (upDisabledTexture < 0) upDisabledTexture = CreateArrowTexture(api, true, false);
                if (downEnabledTexture < 0) downEnabledTexture = CreateArrowTexture(api, false, true);
                if (downDisabledTexture < 0) downDisabledTexture = CreateArrowTexture(api, false, false);
                if (upEnabledTexture > 0 && upDisabledTexture > 0 && downEnabledTexture > 0 && downDisabledTexture > 0) return true;
            }
            catch (Exception e)
            {
                try { api.Logger?.Debug("[HandbookOpt][CreativeTabs] No se pudieron crear las texturas de las flechas: {0}", e.GetBaseException().Message); } catch { }
            }

            DeleteArrowTextures(api);
            return false;
        }

        private static void DeleteArrowTextures(ICoreClientAPI api)
        {
            try
            {
                if (api?.Gui != null)
                {
                    if (upEnabledTexture > 0) api.Gui.DeleteTexture(upEnabledTexture);
                    if (upDisabledTexture > 0) api.Gui.DeleteTexture(upDisabledTexture);
                    if (downEnabledTexture > 0) api.Gui.DeleteTexture(downEnabledTexture);
                    if (downDisabledTexture > 0) api.Gui.DeleteTexture(downDisabledTexture);
                }
            }
            catch { }
            upEnabledTexture = upDisabledTexture = downEnabledTexture = downDisabledTexture = -1;
        }

        private static int CreateArrowTexture(ICoreClientAPI api, bool up, bool enabled)
        {
            const int width = 28;
            const int height = 18;
            using (var surface = new ImageSurface(Format.Argb32, width, height))
            using (var context = new Context(surface))
            {
                context.SetSourceRGBA(0.15, 0.115, 0.09, 0.94);
                context.Rectangle(0.5, 0.5, width - 1, height - 1);
                context.FillPreserve();
                context.SetSourceRGBA(0.58, 0.46, 0.32, 0.95);
                context.LineWidth = 1;
                context.Stroke();

                context.NewPath();
                if (up)
                {
                    context.MoveTo(width / 2.0, 4);
                    context.LineTo(width / 2.0 - 6, height - 4);
                    context.LineTo(width / 2.0 + 6, height - 4);
                }
                else
                {
                    context.MoveTo(width / 2.0, height - 4);
                    context.LineTo(width / 2.0 - 6, 4);
                    context.LineTo(width / 2.0 + 6, 4);
                }
                context.ClosePath();
                if (enabled) context.SetSourceRGBA(0.93, 0.84, 0.66, 1);
                else context.SetSourceRGBA(0.42, 0.39, 0.34, 0.9);
                context.Fill();
                surface.Flush();
                return api.Gui.LoadCairoTexture(surface, true);
            }
        }

        private static void DrawPageButtons(GuiElementVerticalTabs instance, TabsState state)
        {
            if (instance?.Bounds == null || state?.PageStarts == null || state.PageStarts.Length <= 1) return;
            if (upEnabledTexture <= 0 || downEnabledTexture <= 0 || upDisabledTexture <= 0 || downDisabledTexture <= 0) return;

            double scale = instance.Scale > 0 ? instance.Scale : 1;
            float width = (float)(ButtonWidth * scale);
            float height = (float)(ButtonHeight * scale);
            float x = (float)(instance.Bounds.renderX + (instance.Bounds.InnerWidth - width) / 2.0);
            float topY = (float)instance.Bounds.renderY;
            double columnHeight = VisibleColumnHeight(instance);
            float bottomY = (float)(instance.Bounds.renderY + columnHeight - height);

            int upTexture = state.PageIndex > 0 ? upEnabledTexture : upDisabledTexture;
            int downTexture = state.PageIndex < state.PageStarts.Length - 1 ? downEnabledTexture : downDisabledTexture;
            capi?.Render?.Render2DTexture(upTexture, x, topY, width, height);
            capi?.Render?.Render2DTexture(downTexture, x, bottomY, width, height);
        }

        private static void DisposePrefix(GuiElementVerticalTabs __instance)
        {
            if (__instance == null) return;
            try
            {
                if (states.TryGetValue(__instance, out TabsState state))
                {
                    RestoreCreativeTabBoundsWidth(__instance, state);
                    state.Dispose();
                }
                states.Remove(__instance);
            }
            catch { }
        }

        public static void Reset()
        {
            DeleteArrowTextures(capi);
            states = new ConditionalWeakTable<GuiElementVerticalTabs, TabsState>();
            loggedOnce = 0;
            widthLoggedOnce = 0;
        }
    }
}
