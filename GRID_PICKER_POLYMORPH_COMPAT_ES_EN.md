# HandbookOpt 2.5.2-dev.9 — Polymorph grid-picker compatibility

## Español

### Base y alcance
Esta versión parte del checkpoint funcional **HandbookOpt 2.5.2-dev.4 — PolymorphCleanBase_RenderScaleFix**, basado en **HandbookOpt 2.5.1 — DISABLE Repaired**. Conserva las correcciones DISABLE y los dos ajustes de escala ya probados en `src/System/CraftPickerDialog.cs`.

El cambio nuevo de esta versión actualiza el contrato de propiedad compartido con Polymorph. No cambia el resto del flujo de selección de HandbookOpt. Tampoco integra código de HandbookWarmup ni modifica archivos de Polymorph.

### Configuración compartida

La clave del mundo es `gridRecipePicker`. La declara `worldconfig.json` de **Polymorph 3.0.1-dev.1**, que añade un menú desplegable a la creación/edición del mundo y permite usar `/worldconfig gridRecipePicker ...`. HandbookOpt no incluye una copia de `worldconfig.json` ni declara de nuevo la clave.

Valores admitidos:

- `auto` (predeterminado): si solo está instalado HandbookOpt, este controla la cuadrícula; si solo está Polymorph, Polymorph la controla; si están ambos, ninguno toma el control hasta que un administrador elija.
- `handbookopt`: HandbookOpt controla la selección de recetas de la cuadrícula.
- `polymorph`: Polymorph controla la selección de recetas de la cuadrícula.
- `none`: ambos selectores modificados se apartan y se utiliza el comportamiento vanilla.

Un valor vacío o una clave ausente se interpreta como `auto`. Si el mundo conserva el valor antiguo `notchoosen` de HandbookOpt dev.4, ambos mods lo interpretan como `auto`; HandbookOpt lo convierte a `auto` desde el servidor al inicializar el mundo. Un valor desconocido hace que ambos selectores modificados se aparten. Si el mod seleccionado deja de estar instalado, el otro selector instalado puede tomar el control.

### Comandos

```text
/worldconfig gridRecipePicker auto
/worldconfig gridRecipePicker handbookopt
/worldconfig gridRecipePicker polymorph
/worldconfig gridRecipePicker none
```

El selector desplegable también aparece en las opciones del mundo gracias al `worldconfig.json` de Polymorph. Si ambos mods están instalados y el valor continúa en `auto`, Polymorph avisa a los administradores en el chat y ofrece enlaces para elegir HandbookOpt, Polymorph o ninguno. HandbookOpt no duplica ese aviso.

Después de cambiar el valor, todos los jugadores deben salir y volver a entrar para recibir la configuración sincronizada del mundo.

Si Polymorph no está instalado, HandbookOpt sigue funcionando sin que la clave exista: `auto` le entrega la cuadrícula a HandbookOpt. En ese caso no habrá el comando ni el selector desplegable de Polymorph para cambiar el valor, porque HandbookOpt no declara la clave por separado.

### Compatibilidad y archivos preservados

- Los controles de propiedad ya existentes en el pipeline de paquetes, selecciones pendientes, `FindMatchingRecipe`, `FoundMatch`, sincronización de salida, auto-fill y ALT permanecen intactos.
- `CraftPickerDialog.cs` conserva los dos arreglos Render Scale Fix ya probados: `ExcessScale` solo se aplica a modos `Custom`.
- Las correcciones DISABLE y el resto de los archivos de la base funcional se conservan.
- Solo se incorpora el nuevo `GridRecipePickerOwnership.cs` del desarrollador de Polymorph; no se importa su `CraftPickerDialog.cs` del dev.4 anterior ni su `modinfo.json` genérico.
- No se modifica ni se incluye el código fuente de Polymorph. Para probar el contrato conjunto, el desarrollador proporcionó el build coincidente `Polymorph 3.0.1-dev.1`.

## English

### Base and scope
This version starts from the working checkpoint **HandbookOpt 2.5.2-dev.4 — PolymorphCleanBase_RenderScaleFix**, based on **HandbookOpt 2.5.1 — DISABLE Repaired**. It preserves the repaired DISABLE modules and the two already-tested scale adjustments in `src/System/CraftPickerDialog.cs`.

The new change updates the shared ownership contract with Polymorph. It does not otherwise change HandbookOpt's recipe-selection pipeline. It does not integrate HandbookWarmup code or modify Polymorph files.

### Shared configuration

The world key is `gridRecipePicker`. It is declared by **Polymorph 3.0.1-dev.1**'s `worldconfig.json`, which adds a dropdown to world creation/editing and enables `/worldconfig gridRecipePicker ...`. HandbookOpt does not include its own `worldconfig.json` or declare the key a second time.

Supported values:

- `auto` (default): if only HandbookOpt is installed, HandbookOpt owns the grid; if only Polymorph is installed, Polymorph owns it; if both are installed, neither takes ownership until an admin chooses.
- `handbookopt`: HandbookOpt owns crafting-grid recipe selection.
- `polymorph`: Polymorph owns crafting-grid recipe selection.
- `none`: both patched pickers stand down and vanilla behavior is used.

An empty value or missing key is treated as `auto`. If a world still contains the old `notchoosen` value from HandbookOpt dev.4, both mods interpret it as `auto`; HandbookOpt converts it to `auto` on the server during world initialization. An unknown value makes both patched pickers stand down. If the selected mod is no longer installed, the other installed picker can take ownership.

### Commands

```text
/worldconfig gridRecipePicker auto
/worldconfig gridRecipePicker handbookopt
/worldconfig gridRecipePicker polymorph
/worldconfig gridRecipePicker none
```

The dropdown is also available in world settings through Polymorph's `worldconfig.json`. When both mods are installed and the value remains `auto`, Polymorph informs admins in chat and provides clickable links to choose HandbookOpt, Polymorph, or neither. HandbookOpt does not duplicate that notification.

After changing the value, all players must leave and rejoin to receive the synchronized world configuration.

When Polymorph is not installed, HandbookOpt continues to work without the key being present: `auto` gives the grid to HandbookOpt. In that situation, Polymorph's command and dropdown are unavailable because HandbookOpt does not declare the key independently.

### Compatibility and preserved files

- Existing ownership guards in the packet pipeline, pending selections, `FindMatchingRecipe`, `FoundMatch`, output synchronization, auto-fill, and ALT remain unchanged.
- `CraftPickerDialog.cs` retains the two already-tested Render Scale Fix changes: `ExcessScale` is applied only to `Custom` modes.
- The repaired DISABLE modules and the rest of the working baseline are preserved.
- Only the developer's updated `GridRecipePickerOwnership.cs` is imported; his `CraftPickerDialog.cs` from the earlier dev.4 and his generic `modinfo.json` are not copied.
- Polymorph source code is neither modified nor included. The matching test build provided by its developer is `Polymorph 3.0.1-dev.1`.
