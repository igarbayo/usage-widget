# Usage Widget

Mini app para la bandeja del sistema de Windows que muestra el uso de todas las cuentas conectadas a T3 Code (Claude, Antigravity, etc.) en un solo sitio.

## Qué hace

- **Icono en la bandeja**: muestra el porcentaje más alto de todas las cuentas. Verde (<70%), amarillo (70–89%), rojo (≥90%), gris si T3 Code está cerrado.
- **Al pasar el ratón**: resumen de una línea por cuenta (`Claude-74: 0% ses. · 17% sem.`).
- **Al hacer clic**: panel con una barra por cada límite (sesión, semanal…) y cuánto falta para el reinicio.
- **Notificaciones de Windows** al pasar del 80% y del 95% (una vez por ventana de uso).
- **Clic derecho**: Actualizar ahora · Iniciar con Windows · Salir.
- Se actualiza cada minuto.

## Cómo obtiene los datos

Lee las mismas cifras que T3 Code ya recoge, pidiéndoselas a su servidor local (`127.0.0.1:3773`) por WebSocket (`server.getConfig`). Para ello crea con la CLI de T3 Code (`t3 auth session issue`) un token de **solo lectura** (`orchestration:read`) llamado "Bandeja de uso", válido un año, y lo guarda en `%APPDATA%\T3UsageTray\token.txt`. Si caduca, pide otro automáticamente.

Requisitos:
- Windows con .NET Framework 4.x (viene con Windows).
- T3 Code abierto, con "acceso al uso" activado en cada cuenta.

> Usa funciones internas de T3 Code, no una API pública. Si una actualización las cambia, el icono mostrará "error" y habrá que ajustar el código.

## Compilar

No hace falta instalar nada: ejecuta `build.cmd`, que usa el compilador de C# incluido en .NET Framework y genera `T3UsageTray.exe`.

## Ejecutar

Doble clic en `T3UsageTray.exe`. Para que arranque solo, clic derecho en el icono → **Iniciar con Windows**.
