# HandbookOpt 2.5.1 — Guía de módulos DISABLE / DISABLE Modules Guide

**Versión del mod:** 2.5.1  
**Archivo de configuración:** `ModConfig/handbookopt.json`  
**Idioma / Language:** Español e inglés

---

# ESPAÑOL

## Cómo configurar los módulos

1. Inicia Vintage Story una vez con HandbookOpt instalado para que genere `ModConfig/handbookopt.json`.
2. Cierra completamente el juego.
3. Abre `VintagestoryData/ModConfig/handbookopt.json` y cambia a `false` únicamente los módulos que quieras desactivar.
4. Guarda el archivo y vuelve a iniciar el juego.

Los cambios se leen al iniciar el cliente. **Reinicia el juego por completo** después de editar el archivo. Los valores predeterminados son `true`, para conservar el comportamiento anterior.

`true` = módulo activado.  
`false` = módulo desactivado: HandbookOpt no instala los parches Harmony ni registra los listeners propios de ese módulo cuando corresponde. El comportamiento queda en manos del juego o de otro mod.

## Qué hace cada opción

| Clave JSON | Activado (`true`) | Desactivado (`false`) |
|---|---|---|
| `CreativeSearchOptimization` | Optimiza la búsqueda de objetos en el inventario creativo. | No instala la optimización de búsqueda creativa; la búsqueda queda a cargo del juego u otro mod. |
| `CreativeNavigationOptimization` | Optimiza la navegación, el desplazamiento y el renderizado de cuadrículas creativas grandes. | No instala la optimización de navegación creativa; se utiliza la navegación/renderizado del juego u otro mod. |
| `CreativeModTabPagination` | Añade paginación vertical y ajuste de ancho para las pestañas de mods del inventario creativo. | No instala la paginación ni el ajuste de ancho; se usa la lista de pestañas del juego u otro mod. |
| `VanillaHandbookSearchOptimization` | Optimiza el filtrado/búsqueda del Handbook vanilla y limpia el estado de búsqueda de HandbookOpt al cerrarlo. | No instala los parches `FilterItems` ni `OnGuiClosed` de este módulo. El juego u otro optimizador controla la búsqueda y el cierre del Handbook. |
| `HandbookItemDetailCache` | Reutiliza los textos de información de objetos ya generados para evitar recalcularlos repetidamente. | No instala los interceptores de `GetHandbookInfo` y no lee ni escribe la caché. La generación de detalles queda en manos del juego u otros mods. |
| `MealRecipeFix` | Espacia la regeneración de entradas de recetas de comidas del Handbook (el ajuste de HandbookOpt amplía el intervalo aproximado de 1 a 5 segundos). | No instala el parche `RenderListEntryTo`; se conserva el temporizador normal del juego u otro mod. |
| `PauseSync` | Sincroniza en un jugador la pausa entre el selector de recetas de HandbookOpt y el Handbook vanilla. Usa hooks de apertura, cierre y cambio de pausa del Handbook. | No instala los tres hooks `OnGuiOpened`, `OnGuiClosed` y `onTogglePause`; tampoco sondea ni modifica el interruptor/preferencia de pausa del Handbook vanilla. **El control de pausa propio del selector sigue funcionando independientemente** en un jugador. |
| `ModalInputGuard` | Impide que clics, movimiento, rueda y eventos de ranura atraviesen el selector y lleguen a diálogos cubiertos. También suprime el hover cuando otro diálogo está delante y controla la interacción con el mundo mientras el selector está abierto. | No instala los interceptores globales de entrada ni registra el listener de interacción con el mundo de este módulo. El juego u otro mod gestiona el enrutamiento de entrada. |
| `OpenStorageInventories` | Incluye contenedores que el jugador tiene abiertos al calcular `Available`, materiales disponibles y planes/llenado de recetas. | No consulta ni incluye inventarios de almacenamiento abiertos; los cálculos usan la mochila, la hotbar y la cuadrícula de crafteo. Tampoco se consulta el token de cambios de esos contenedores. |

## Ejemplo de configuración

```json
{
  "ConfigVersion": 2,
  "CreativeSearchOptimization": true,
  "CreativeNavigationOptimization": true,
  "CreativeModTabPagination": true,
  "VanillaHandbookSearchOptimization": false,
  "HandbookItemDetailCache": false,
  "MealRecipeFix": false,
  "PauseSync": false,
  "ModalInputGuard": true,
  "OpenStorageInventories": true
}
```

El ejemplo desactiva las cuatro funciones que intervienen directamente en la búsqueda/detalles/recetas de comidas y sincronización del Handbook vanilla. Mantiene activas las funciones del inventario creativo, la protección de entrada del selector y el uso de contenedores abiertos.

## Funciones principales que no son interruptores

- **CraftSync y selección ALT explícita:** permanecen activos. Son parte central de la selección/sincronización de recetas y no se desactivan con estos módulos.
- **Catálogo e índice de recetas (`CraftCatalog` / `IndexGridRecipe`):** no se modifican ni se desactivan con esta configuración.
- **Selector de recetas y su integración de ventana:** permanecen disponibles. Los interruptores anteriores no desinstalan el selector ni cambian su diseño, foco, arrastre o capas de ventana.
- **Pausa propia del selector:** puede seguir utilizándose en un jugador aunque `PauseSync=false`; lo que se desactiva es la comunicación con el control de pausa del Handbook vanilla.

## Cómo comprobarlo en el registro

Al iniciar, busca la línea `[HandbookOpt][Config]`. Muestra los valores realmente cargados para los nueve módulos. Si `PauseSync=false`, también debe aparecer una notificación `[HandbookOpt][PauseSync] Disabled/Desactivado...` confirmando que no se instalaron los hooks del Handbook vanilla.

**Importante:** al desactivar `VanillaHandbookSearchOptimization` y `PauseSync`, HandbookOpt deja libres los parches de búsqueda/cierre y los hooks de pausa del Handbook vanilla. Otros componentes de integración del selector (por ejemplo, su ventana, arrastre y sincronización de crafteo) no forman parte de esos módulos y permanecen activos.

---

# ENGLISH

## How to configure the modules

1. Launch Vintage Story once with HandbookOpt installed so it creates `ModConfig/handbookopt.json`.
2. Fully exit the game.
3. Open `VintagestoryData/ModConfig/handbookopt.json` and change to `false` only the modules you want to disable.
4. Save the file and launch the game again.

The settings are read when the client starts. **Fully restart the game** after editing the file. Defaults are `true` to preserve previous behavior.

`true` = module enabled.  
`false` = module disabled: HandbookOpt does not install that module's Harmony patches or register its own listeners where applicable. The game or another mod takes over that behavior.

## What each setting does

| JSON key | Enabled (`true`) | Disabled (`false`) |
|---|---|---|
| `CreativeSearchOptimization` | Optimizes item searches in the creative inventory. | Does not install the creative-search optimization; the game or another mod owns the search behavior. |
| `CreativeNavigationOptimization` | Optimizes navigation, scrolling and rendering for large creative grids. | Does not install the creative-navigation optimization; the game or another mod handles navigation/rendering. |
| `CreativeModTabPagination` | Adds vertical pagination and width adjustment for creative-inventory mod tabs. | Does not install pagination or width adjustment; the game's tab list or another mod is used. |
| `VanillaHandbookSearchOptimization` | Optimizes vanilla Handbook filtering/search and clears HandbookOpt search state when the Handbook closes. | Does not install this module's `FilterItems` or `OnGuiClosed` patches. The game or another optimizer controls Handbook search and closing. |
| `HandbookItemDetailCache` | Reuses generated item-information text to avoid repeatedly rebuilding it. | Does not install the `GetHandbookInfo` interceptors and does not read/write the cache. Item details are generated by the game or other mods. |
| `MealRecipeFix` | Reduces the refresh frequency of Handbook meal-recipe entries (HandbookOpt changes the approximate interval from 1 to 5 seconds). | Does not install the `RenderListEntryTo` patch; the game's or another mod's normal timer is retained. |
| `PauseSync` | Synchronizes pause state in single-player between the HandbookOpt recipe picker and the vanilla Handbook. Uses the Handbook open, close and pause-toggle hooks. | Does not install the three `OnGuiOpened`, `OnGuiClosed` and `onTogglePause` hooks; it does not poll or modify the vanilla Handbook pause toggle/preference. **The recipe picker's own pause control remains available independently** in single-player. |
| `ModalInputGuard` | Prevents clicks, mouse movement, wheel and slot events from passing through the picker to covered dialogs. Also suppresses hover when another dialog is in front and manages world interaction while the picker is open. | Does not install this module's global input interceptors or world-interaction tick listener. The game or another mod handles input routing. |
| `OpenStorageInventories` | Includes storage inventories currently open to the player when calculating `Available`, available materials and recipe plans/fills. | Does not query or include open storage inventories; calculations use the backpack, hotbar and crafting grid. The storage change token is not queried either. |

## Example configuration

```json
{
  "ConfigVersion": 2,
  "CreativeSearchOptimization": true,
  "CreativeNavigationOptimization": true,
  "CreativeModTabPagination": true,
  "VanillaHandbookSearchOptimization": false,
  "HandbookItemDetailCache": false,
  "MealRecipeFix": false,
  "PauseSync": false,
  "ModalInputGuard": true,
  "OpenStorageInventories": true
}
```

This example disables the four features that directly affect vanilla Handbook search/details/meal recipes and pause synchronization. Creative-inventory features, picker input protection and open-storage support remain enabled.

## Core features that are not toggles

- **CraftSync and explicit ALT recipe-variant selection:** remain enabled. They are core recipe-selection/synchronization behavior and are not disabled by these module switches.
- **Recipe catalog and index (`CraftCatalog` / `IndexGridRecipe`):** are not changed or disabled by this configuration.
- **Recipe picker and its window integration:** remain available. These switches do not remove the picker or change its layout, focus, dragging or draw layers.
- **Picker's own pause control:** can still be used in single-player with `PauseSync=false`; only communication with the vanilla Handbook pause control is disabled.

## How to verify in the log

At startup, find the `[HandbookOpt][Config]` line. It reports the values actually loaded for all nine modules. When `PauseSync=false`, a `[HandbookOpt][PauseSync] Disabled/Desactivado...` notification should also confirm that the vanilla Handbook hooks were not installed.

**Important:** with both `VanillaHandbookSearchOptimization` and `PauseSync` set to `false`, HandbookOpt leaves the vanilla Handbook search/close patches and pause hooks uninstalled. Other recipe-picker integration components (for example, its window, dragging and crafting synchronization) are separate from those modules and remain active.
