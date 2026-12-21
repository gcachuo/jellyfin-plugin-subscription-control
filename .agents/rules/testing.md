---
description: Convenciones de pruebas unitarias, integración, E2E y regresiones
trigger: glob
globs: "EasyMovie.Plugin.Tests/**, EasyMovie.Plugin.IntegrationTests/**, run-regression-tests.sh"
alwaysApply: false
---

- **Stack y estilo**: Usar xUnit y FluentAssertions; Moq en unitarias y WireMock en integración HTTP. Imitar fixtures y convenciones vecinas.
- **Validación post-cambio**: Ejecutar la suite completa (118 pruebas base: 90 unitarias + 28 integración en `net10.0`) tras cambios de comportamiento, dependencias, configuración o registro de servicios.
- **Pruebas E2E**: Solo llaman a una API real cuando `EASYMOVIE_API_URL` está definida; sin ella, sus comprobaciones externas se omiten o retornan rápido.
- **Script de regresión**: `run-regression-tests.sh` apunta a producción y pide confirmación interactiva; prohibido ejecutarlo sin aprobación expresa del usuario.
- **Configuración de planes**: `PlansConfigRegressionTests` lee `PLANS_JSON_PATH`; en release exige `test_mode: false` y `test_users` vacío. Nunca activar `test_mode` ni agregar usuarios de prueba para producción.
