## Qué cambia

Las pantallas de Requerimientos y Credenciales del Tenant de la Empresa contratista en el contrato de acceso (TEC) vuelven a consultar los datos cada minuto. Solo se repintan ante cambios relevantes. Conservan el Cliente empresarial seleccionado, el buscador y los filtros válidos. Si desaparece la selección, se abre la primera pestaña sin filtros.

La descarga espera a que termine la lectura en curso, vuelve a consultar y firma el QR solo al descargar. Una denegación de acceso retira los datos y detiene el refresco. La falta de consentimiento para la entrega documental conserva las filas que se pueden consultar. Si el estado de entrega es indeterminado, se descarta la actualización.

## Por qué

Quien trabaja en el TEC tenía que recargar la página para ver un rechazo documental o una credencial recién emitida. La actualización debe respetar una subida en curso y evitar que una respuesta tardía sustituya los datos del contexto actual.

## Despliegue

**Sin migración propia.** En la serie, el refresco conserva el esquema de identidad de `20261214000000`. No modifica permisos de base de datos ni políticas RLS.

**INFERENCE · Relevo compatible.** Los circuitos Blazor anteriores pueden seguir funcionando sin refresco automático. El cambio se completa cuando se renuevan o terminan esos circuitos. Si se despliega junto con identidad, sigue siendo necesario aplicar primero su migración y retirar la portería anterior para que el cotejo proteja todas las entradas.

## Evidencia

**FACT · Local.** Tras la revisión de `d7e9e8344`, `f0b71eb35` conserva la carga de asignaciones cuando falta permiso para consultar la entrega y añade pruebas sin consentimiento. La cabeza `e5e5b428f` incorpora además el contador. No consta una ejecución local individual de esa cabeza.

**FACT · Ensayo conjunto.** En `09f793a7d` se registraron compilación sin avisos, modelo alineado con las migraciones y cero fallos en Web (17 817 pruebas) y Application (12 946). Estos resultados corresponden solo al árbol combinado.

- `RefrescoListadosTenantTecTests` cubre el minuto de espera, la exclusión de lecturas simultáneas, las denegaciones, los fallos transitorios, la descarga y el descarte al cambiar de contexto.
- `ConsentimientoLecturaHandlersTests` contrasta `SoloEntrega` con la consulta completa sin consentimiento y con revocación. `RequerimientosTenantTecConBackendTests` comprueba que la fila sin entrega sigue visible.
- `ObtenerCarnesTecQueryTests` comprueba la disponibilidad del carné sin firma. `CarnesTenantTecTests` exige que el adaptador solo solicite la firma al descargar.
- `PestanasTests` comprueba el foco al cambiar las pestañas. `visibilidadPagina.test.mjs` ejercita los selectores que impiden el refresco. `CampanaAvisosVisibilidadTests` cubre la visibilidad y la cancelación en el ciclo compartido.

**CI · Navegador.** No consta un resultado de extremo a extremo para el foco, los filtros o la descarga tras un refresco. Las pruebas de componentes y de JavaScript no acreditan por sí solas ese recorrido.

## Huecos conocidos

La revisión abarcó 20 ficheros del refresco sin determinar el total de la rama. Falta revisar la cabeza completa y reevaluar los dos hallazgos bajos sobre la carga de asignaciones y la cobertura sin consentimiento. Con una pestaña oculta, una edición, una subida o una descarga en curso se puede omitir el ciclo. El minuto de espera no garantiza que el cambio aparezca en ese plazo.

## Revisión Codex

Revisor: revisor-puente
SHA revisado: d7e9e8344ac71e278b6f0db01db8857a103c1f4e
Cobertura: 20 de M ficheros, con M sin determinar. diff-refresco-2.diff tiene 70.501 líneas y mezcla trabajo ajeno al refresco (ReglasAviso, Caducidades, entidades de Configuración Inbound, snapshot de migraciones). Leí sus líneas 1-1800 y los 20 ficheros del delta completo, con su contexto en el worktree. El resto de la rama no está revisado, así que esta revisión no vale como completa.
Refutación: denegación (UnauthorizedAccessException y ActoExcluidoDelEncargoException) en la carga inicial, en el refresco, en la descarga, en CerrarSubir/ContinuarSubida y con el detalle abierto, siguiendo turno, Detener, retirar y Dispose; Consentimiento nulo o revocado bajo SoloEntrega frente al panorama completo; null de ObtenerQuienLee en el refresco; fallo pasajero de la entrega y NoDisponible en el refresco; racha de fallos que empieza en la carga inicial o en el refresco, con recuperación; ArgumentOutOfRange y ObjectDisposed del lector; selección de pestaña con orden de filas invertido y desaparición del Cliente empresarial; desempate de filas por Id; descarga después de un listado sin firma; mutaciones de puedeRefrescarListado, de la espera entre reintentos, de la selección de pestaña y del cortocircuito de SoloEntrega; otros consumidores de ObtenerRequerimientosTecQuery (SubidaDocumentoTenantTecConBackend) y de la sobrecarga de dos argumentos de EntregaDocumentalTec.ConsultarAsync; datos personales en los registros.
Veredicto: hallazgos abiertos: 2
