using System;
using Vintagestory.API.Client;
using Vintagestory.API.Common;

namespace HandbookOpt
{
    /// <summary>
    /// Individual switches for optional HandbookOpt modules.
    /// CraftSync remains core behavior; PauseSync can be disabled independently.
    /// </summary>
    public sealed class HandbookOptConfig
    {
        public int ConfigVersion = 2;

        public bool CreativeSearchOptimization = true;
        public bool CreativeNavigationOptimization = true;
        public bool CreativeModTabPagination = true;

        public bool VanillaHandbookSearchOptimization = true;
        public bool HandbookItemDetailCache = true;
        public bool MealRecipeFix = true;
        public bool PauseSync = true;

        public bool ModalInputGuard = true;
        public bool OpenStorageInventories = true;
    }

    /// <summary>
    /// Loads and persists handbookopt.json through Vintage Story's ModConfig folder.
    /// The switches are client-side because they control client UI and inventory browsing.
    /// </summary>
    internal static class HandbookOptConfigManager
    {
        internal const string FileName = "handbookopt.json";
        static HandbookOptConfig clientConfig = new HandbookOptConfig();

        public static HandbookOptConfig Client => clientConfig;

        public static void LoadClient(ICoreClientAPI api)
        {
            clientConfig = Load(api);
        }

        static HandbookOptConfig Load(ICoreAPI api)
        {
            if (api == null) return new HandbookOptConfig();

            try
            {
                HandbookOptConfig loaded = api.LoadModConfig<HandbookOptConfig>(FileName);
                bool isNew = loaded == null;
                if (isNew) loaded = new HandbookOptConfig();
                // Version 2 adds the independently configurable PauseSync module.
                // Missing fields retain their initializer value (true) for existing configs.
                if (loaded.ConfigVersion < 2) loaded.ConfigVersion = 2;

                // Persist after a successful read so new options appear with their defaults
                // while preserving existing user choices. Never overwrite malformed files.
                api.StoreModConfig(loaded, FileName);

                api.Logger.Notification(
                    "[HandbookOpt][Config] Configuración {0} ({1}); CreativeSearch={2}, CreativeNavigation={3}, CreativeTabs={4}, HandbookSearch={5}, DetailCache={6}, MealRecipeFix={7}, PauseSync={8}, ModalInputGuard={9}, OpenStorage={10}.",
                    isNew ? "creada" : "cargada",
                    api.Side,
                    loaded.CreativeSearchOptimization,
                    loaded.CreativeNavigationOptimization,
                    loaded.CreativeModTabPagination,
                    loaded.VanillaHandbookSearchOptimization,
                    loaded.HandbookItemDetailCache,
                    loaded.MealRecipeFix,
                    loaded.PauseSync,
                    loaded.ModalInputGuard,
                    loaded.OpenStorageInventories);
                return loaded;
            }
            catch (Exception e)
            {
                // Keep the malformed file untouched; use defaults for this session only.
                try { api.Logger.Warning("[HandbookOpt][Config] No se pudo leer handbookopt.json; se usarán los valores predeterminados sin sobrescribir el archivo: {0}", e.GetBaseException().Message); }
                catch { }
                return new HandbookOptConfig();
            }
        }
    }
}
