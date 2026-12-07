---
description: Reglas de versionado, empaquetado ZIP y publicación de releases
trigger: glob
globs: "package.sh, release.sh, build.yaml, manifest.json, EasyMovie.Plugin/meta.json, RELEASE-CHECKLIST.md"
alwaysApply: false
---

- **Bump de versión**: Cambiar únicamente `VERSION` en `package.sh` (sincroniza `EasyMovie.Plugin.csproj`, `EasyMovie.Plugin/meta.json` y `build.yaml`; `release.sh` actualiza `manifest.json`). Cambiar `TARGET_ABI` solo si cambia la compatibilidad de Jellyfin.
- **Ejecución de `package.sh`**: Modifica metadatos, borra ZIPs previos y genera uno nuevo; no ejecutar sin confirmación explícita.
- **Ejecución de `release.sh`**: Tiene efectos remotos (ejecuta `package.sh`, commit, push y release en GitHub); nunca ejecutar sin confirmación explícita por cada release.
- **Integridad del artefacto**: Verificar que el ZIP contenga solo `EasyMovie.Plugin.dll`, `logo.png` y `meta.json`, y que el MD5 de `manifest.json` coincida con el ZIP.
- **Checklist**: Consultar `RELEASE-CHECKLIST.md` antes de un release; tomar la salida real de `dotnet test` como fuente de verdad sobre conteos históricos.
- **Deploy local Docker (`jellyfin`)**: La ruta real de plugins en el contenedor `jellyfin` (`jellyfin/jellyfin:12.4`) es `/data/plugins/EasyMovie Subscription_<VERSION>/` (volumen `jellyfin-server_jellyfin_plugins`), no `/config/plugins/`.
- **Invocación de `release.sh` desde PowerShell**: Ejecutar `wsl --cd "/mnt/f/RiderProjects/EasyMovie Plugin" ./release.sh "<changelog>"` (sin `bash -c '...'` que recorta comillas) y evitar symlinks sin barra en `.gitignore` porque `release.sh` usa `git add -A`.
