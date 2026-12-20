## Qué cambia

El menú «Contratos de acceso» muestra cuántas asignaciones de Trabajadores esperan una decisión del Gestor CAE del Tenant del Cliente empresarial (TCE). Cuenta solo los contratos de acceso y Centros de Trabajo que puede gestionar. El cupo confirmado se muestra por separado.

El menú lateral y el móvil comparten la consulta. El menú compacto muestra un punto y conserva la cifra en el nombre accesible. Al confirmar o rechazar una asignación se actualiza el total. La campana también lo actualiza cada minuto con la pestaña visible. Si el total es cero, se pierde la capacidad de gestión o falla la lectura, desaparece el indicador y se conserva el enlace.

## Por qué

El cupo confirmado no indicaba cuántas propuestas quedaban por resolver. Para obtener el total sin abrir cada contrato, la consulta proyecta los identificadores visibles antes de agregarlos con `ArrayAgg`. La forma anterior fallaba al traducirse a SQL.

## Despliegue

Aplicar `20261213210000_AnadeRecuentoAsignacionesPendientesInbound` después de las dos migraciones de avisos y antes de activar el nuevo menú. Añade `app_inbound_tce_asignaciones_pendientes(uuid[])` sin cambiar tablas ni políticas RLS. La función exige contexto firmado y `READ COMMITTED`, comprueba la vigencia de la lectura y devuelve solo el total. Entre los roles de aplicación solo puede ejecutarla `cae_app_runtime`.

**INFERENCE · Relevo compatible.** La versión anterior no llama a la función. Ambas versiones pueden convivir una vez comprobados su propietario, que debe coincidir con el de la lectura de asignaciones v2, y los permisos de ejecución. `Down` elimina la función, por lo que antes hay que retirar a sus consumidores.

## Evidencia

**FACT · Local.** El preflight de `04de6f3d3` pasó la compilación con avisos como errores, el formato y las suites Domain, Application, Architecture y Web. Es anterior a la corrección de la traducción y a las nuevas pruebas.

**FACT · Ensayo conjunto.** En `09f793a7d` se registraron compilación sin avisos, modelo alineado con las migraciones y cero fallos en Web (17 817 pruebas) y Application (12 946). Estos resultados corresponden solo al árbol combinado.

- `ContarAsignacionesPendientesQueryTests` delimita la lectura por Tenant propietario, Asignación de Cartera, Centro de Trabajo y capacidad, también en una Sesión Privilegiada de Impersonación.
- `NavMenuCaracterizacionTests`, `ContratosAccesoPantallasTests` y `RefrescoContadoresMenuTests` cubren el indicador, la actualización tras decidir y el descarte de respuestas de un contexto anterior.
- En `117e4057b`, `ContadorAsignacionesPendientesTceEnBaseTests` obtiene la consulta del manejador real y comprueba con `ToQueryString` que Npgsql genera una sola sentencia. Esta prueba no ejecuta SQL.

**CI · PostgreSQL.** En el bloque 3 de `ce0c5a3`, diez pruebas fallaron en la primera llamada al contador. `AsignacionesDelContratoTceBajoRuntimeTests` debe comprobar la secuencia 3 → 2 → 1 → 0, el cero sin contratos visibles, las bajas y la ausencia de trazas individuales. `LecturaInboundBajoRuntimeTests` y `RespuestasSinAutorizacionInboundTests` cubren los permisos y la denegación sin contexto válido.

## Huecos conocidos

Los dos hallazgos bajos de `c061abf36` motivaron las pruebas de `117e4057b`. Faltan el dictamen de esa cabeza y el resultado del bloque 3 con la corrección. Tampoco consta comprobación visual en navegador del menú compacto o móvil.

## Revisión Codex

Revisor: revisor-puente
SHA revisado: c061abf36ade14ce1bad373eb4557c36c2be1b03
Cobertura: 2 de 2 ficheros
Refutación: comparé la expresión anterior y la nueva con el error de NavigationExpandingExpressionVisitor del registro ci-698-b3 (líneas 1323-1349); volví a poner `ArrayAgg(grupo)` en Consulta para ver si la prueba sin base cae; busqué evaluación en cliente de Pendientes, varias sentencias y `GROUP BY 1` leído como ordinal en PostgreSQL; seguí el IQueryable real del handler (filtro de Tenant, Estado Activo, FechaCierreReal, TenantContratistaId, cartera y Centros); probé conjunto visible vacío, REPEATABLE READ y SERIALIZABLE, y el reparto de pruebas entre Tenant TCE, OTRO_TCE y Tenant TEC
Veredicto: hallazgos abiertos: 2
