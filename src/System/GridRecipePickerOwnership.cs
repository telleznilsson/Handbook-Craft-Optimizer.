using Vintagestory.API.Common;
using Vintagestory.API.Server;

namespace HandbookOpt
{
    /// <summary>
    /// Shared world-level arbitration contract with Polymorph.
    /// Polymorph's worldconfig.json declares the key, so /worldconfig accepts it and it shows on the world creation /
    /// edit world screen while both mods are installed, the only case where it needs setting. Without Polymorph the key
    /// is usually missing, which reads as auto and gives the grid to HandbookOpt, so nothing here depends on it.
    /// The game copies World.Config to clients as they join, so a change made while players are online applies to
    /// them after they rejoin.
    /// Values: auto (default), handbookopt, polymorph, none.
    /// </summary>
    internal static class GridRecipePickerOwnership
    {
        public const string WorldConfigKey = "gridRecipePicker";
        public const string Auto = "auto";
        public const string HandbookOpt = "handbookopt";
        public const string Polymorph = "polymorph";
        public const string None = "none";

        // Written by 2.5.2-dev.4 before the values were final; read as auto.
        const string LegacyNotChosen = "notchoosen";

        /// <summary>
        /// The mod that owns crafting-grid recipe selection, or none.
        /// auto: whichever picker is installed, and none while both are, until an admin picks one.
        /// A picker that is set but no longer installed hands the grid to the other one.
        /// A value neither mod knows turns both off.
        /// </summary>
        public static string GetOwner(ICoreAPI api)
        {
            if (api == null) return None;

            bool hasHandbookOpt = IsInstalled(api, "handbookopt");
            bool hasPolymorph = IsInstalled(api, "polymorph");

            switch (GetValue(api))
            {
                case Auto:
                    if (hasHandbookOpt && hasPolymorph) return None;
                    if (hasHandbookOpt) return HandbookOpt;
                    if (hasPolymorph) return Polymorph;
                    return None;
                case HandbookOpt:
                    return hasHandbookOpt ? HandbookOpt : (hasPolymorph ? Polymorph : None);
                case Polymorph:
                    return hasPolymorph ? Polymorph : (hasHandbookOpt ? HandbookOpt : None);
                default:
                    return None;
            }
        }

        /// <summary>
        /// Must only be called by the server. An empty key already means auto, so nothing is written for it;
        /// only a value left by a 2.5.2-dev.4 world is changed to auto.
        /// </summary>
        public static void EnsureServerValue(ICoreServerAPI api)
        {
            if (api?.World?.Config == null) return;

            string current = null;
            try { current = api.World.Config.GetString(WorldConfigKey, null); }
            catch { }

            if (current != null && current.Trim().ToLowerInvariant() == LegacyNotChosen)
            {
                api.World.Config.SetString(WorldConfigKey, Auto);
                api.Logger.Notification(
                    "[HandbookOpt][GridPicker] World setting {0}={1} replaced by {2}. Available values: auto, handbookopt, polymorph, none.",
                    WorldConfigKey, current, Auto);
            }
        }

        public static bool IsHandbookOptOwner(ICoreAPI api) => GetOwner(api) == HandbookOpt;

        public static bool IsPolymorphOwner(ICoreAPI api) => GetOwner(api) == Polymorph;

        static string GetValue(ICoreAPI api)
        {
            string configured = null;
            try { configured = api.World?.Config?.GetString(WorldConfigKey, null); }
            catch { }

            if (string.IsNullOrWhiteSpace(configured)) return Auto;
            string value = configured.Trim().ToLowerInvariant();
            return value == LegacyNotChosen ? Auto : value;
        }

        static bool IsInstalled(ICoreAPI api, string modId)
        {
            try { return api.ModLoader?.IsModEnabled(modId) == true; }
            catch { return false; }
        }
    }
}
