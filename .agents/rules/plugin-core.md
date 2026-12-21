---
description: Reglas de desarrollo, arquitectura Jellyfin, prerolls y políticas de suscripción en EasyMovie.Plugin
trigger: glob
globs: "EasyMovie.Plugin/**"
alwaysApply: false
---

- **Target y compilación**: `net10.0`, `Nullable` e `ImplicitUsings` habilitados; mantener APIs nuevas explícitamente anulables y cero warnings.
- **APIs de Jellyfin**: Usar tipos/extensiones existentes (`Jellyfin.Controller` y `Jellyfin.Model` 12.4.0); no agregar dependencias ni abstraer APIs de Jellyfin sin validar patrón previo.
- **Inyección de dependencias**: Registrar servicios y tareas programadas en `PluginServiceRegistrator.cs` junto con su prueba correspondiente.
- **Recursos web**: Declarar nuevos recursos (`configPage.html`, `Web/overlay.js`, etc.) explícitamente como `EmbeddedResource` en `EasyMovie.Plugin.csproj`.
- **Carpetas excluidas**: No editar `bin/`, `obj/`, ZIPs de release ni archivos de IDE.
- **Fail-safe de API**: Ante fallo o respuesta inválida de la API de suscripciones, preservar el acceso del usuario (no bloquear por errores transitorios).
- **Flujo de expirados**: Bloquear contenido solicitado y entregar el video de expiración configurado de forma independiente.
- **Prerolls y clientes**: Para activos, próximos a expirar y cortesía, no reemplazar fuente/cola del reproductor; usar overlay web compatible (`Jellyfin Web`, `Jellyfin for Android` 2.7.x), preroll nativo solo en clientes validados (evitar `Jellyfin Android` 2.6.x cuyo ExoPlayer congela `[MP4 -> HLS/fMP4]`) y continuar sin intro en desconocidos. Consultar `docs/PREROLL-RELIABILITY-PLAN.md` antes de modificar prerolls.
- **Anti-bucles**: Un intro del plugin nunca recibe otro intro y una sesión no debe recibir prerolls repetidos.
- **Políticas trial**: Preservar restricciones de usuarios trial y validar acceso a bibliotecas y Live TV (`TrialUserRegressionTests`).
