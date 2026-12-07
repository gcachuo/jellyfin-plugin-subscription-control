# Guía de Agente — EasyMovie Plugin

Plugin de Jellyfin (`EasyMovie Plugin.sln`, .NET 9) que consulta la API de suscripciones de EasyMovie, sincroniza políticas de acceso y gestiona prerolls.

## 1. Comandos Rápidos (WSL + SDK 9.0.315 obligatorio)
Usar siempre `/home/gcachuo/.dotnet/dotnet` desde `/mnt/f/RiderProjects/EasyMovie Plugin` (el `dotnet` del sistema es .NET 8).
- **Test único**: `wsl --cd "/mnt/f/RiderProjects/EasyMovie Plugin" /home/gcachuo/.dotnet/dotnet test EasyMovie.Plugin.Tests/EasyMovie.Plugin.Tests.csproj --filter <NombreTest>`
- **Suite completa (60 tests)**: `wsl --cd "/mnt/f/RiderProjects/EasyMovie Plugin" /home/gcachuo/.dotnet/dotnet test "EasyMovie Plugin.sln" --verbosity normal`
- **Build / Dev**: `wsl --cd "/mnt/f/RiderProjects/EasyMovie Plugin" /home/gcachuo/.dotnet/dotnet build "EasyMovie Plugin.sln"`
- **Git**: Revisar `git status` antes de editar; no mezclar cambios del usuario, no `push`/releases sin permiso e ignorar cambios solo CRLF/LF.

## 2. Mapa de Arquitectura
- `EasyMovie.Plugin/`: plugin de producción (`Api/`, `Configuration/`, `Models/`, `Playback/`, `Providers/`, `Services/`, `Tasks/`, `Web/`).
- `EasyMovie.Plugin.Tests/`: pruebas unitarias (xUnit + Moq).
- `EasyMovie.Plugin.IntegrationTests/`: pruebas de integración, WireMock y regresiones.
- `docs/`: decisiones y planes técnicos (`PREROLL-RELIABILITY-PLAN.md`).
- `package.sh`, `release.sh`, `build.yaml`, `manifest.json`: versionado, empaquetado ZIP y releases.

## 3. Enrutamiento de Reglas (Progressive Disclosure)
Si tu entorno no inyectó automáticamente la regla por glob, lee el manual correspondiente ANTES de editar archivos en estas rutas:
- Archivos en `EasyMovie.Plugin/**` -> Lee `.agents/rules/plugin-core.md`
- Pruebas (`EasyMovie.Plugin.Tests/**`, `EasyMovie.Plugin.IntegrationTests/**`, `run-regression-tests.sh`) -> Lee `.agents/rules/testing.md`
- Empaquetado y releases (`package.sh`, `release.sh`, `build.yaml`, `manifest.json`, `EasyMovie.Plugin/meta.json`, `RELEASE-CHECKLIST.md`) -> Lee `.agents/rules/release-packaging.md`
- **Estado actual / Continuar trabajo previo** -> Lee `.agents/memory/active-context.md`

## 4. Protocolo de Memoria Viva (Auto-Documentación en Devin y Antigravity)
Tus archivos en `.agents/` son tu memoria persistente en este repositorio. Antes de finalizar una tarea o crear un commit, aplica estas reglas:
1. **Aprendizaje Permanente (`.agents/rules/*.md`)**: Si el usuario te corrige, si un comando requirió flags no documentados o si resolviste un bug por una regla oculta del proyecto, haz un *upsert* (agrega o reemplaza 1 línea telegráfica) en el archivo de regla del dominio correspondiente. Prohibido inflar este `/AGENTS.md` raíz.
2. **Estado de Sesión (`.agents/memory/active-context.md`)**: Al terminar un feature, refactor o fix de varios pasos, sobrescribe este archivo actualizando qué se hizo y qué queda pendiente (máximo 50 líneas).
3. **Higiene Anti-Bloat (Cuidado de ACUs)**: Edita siempre reemplazando reglas obsoletas; nunca hagas *append* cronológico en los archivos de reglas ni edites la memoria en tareas triviales de un solo paso.
