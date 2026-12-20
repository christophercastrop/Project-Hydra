## Qué cambia

La función `app_inbound_tec_requerimientos()` solo devuelve el identificador de un Trabajador con una exención individual «No aplica» si su asignación corresponde al mismo contrato de acceso, Centro de Trabajo, Tenant del Cliente empresarial (TCE) y Tenant de la Empresa contratista en ese contrato (TEC).

Cuenta una asignación por confirmar o confirmada que no se haya retirado. Una asignación rechazada queda fuera incluso sin fecha de retirada. Se mantienen las exenciones generales, las reglas de vigencia y la exclusión de Trabajadores de baja o anonimizados.

## Por qué

La aplicación ya comprobaba las asignaciones al calcular los requerimientos del TEC. La función SQL todavía podía entregar identificadores de Trabajadores ajenos al contrato. Aplicar el filtro en la base evita que esos identificadores salgan de la consulta.

## Despliegue

Aplicar `20261213230000_RestringeNoAplicaALasAsignacionesDelContratoTec` después de IN-48. La migración sustituye el cuerpo de la función de `20261213220000` y conserva su firma, propietario, permisos y columnas de reincorporación. No cambia tablas ni políticas RLS.

**INFERENCE · Relevo compatible.** Ambas versiones comprueban las asignaciones en la aplicación. Pueden convivir sin un relevo exclusivo si se conserva la definición de IN-48 con el filtro individual añadido. `Down` restaura esa definición sin el filtro y vuelve a permitir que la función devuelva identificadores sin asignación.

## Evidencia

**FACT · Local.** En `2a6f753dc`, el cambio respecto a `c7fe98d8d` abarca siete ficheros. La comparación estática de los modelos generados de las migraciones de IN-48 y C-1 confirma que coinciden. No consta una ejecución local individual.

**FACT · Ensayo conjunto.** En `09f793a7d` se registraron compilación sin avisos, modelo alineado con las migraciones y cero fallos en Web (17 817 pruebas) y Application (12 946). Estos resultados corresponden solo al árbol combinado.

- `LecturaInboundPorParticipacionTests` comprueba que el filtro se inserta una sola vez, que se conserva el resto de la función y que `Down` recupera el texto anterior.
- **CI · PostgreSQL.** `RequerimientosTecPorCapasBajoRuntimeTests` cubre los estados de asignación, la retirada, las discrepancias de contrato, Centro de Trabajo, TCE y Trabajador, y los resultados y permisos de la secuencia `Up → Down → Up`.
- **CI · PostgreSQL.** `RequerimientosTecBajoRuntimeTests` aísla los efectos de la baja, la anonimización y la eliminación de la exención con una asignación existente. `RequerimientosTecParidadConResolucionPorCapasTests` contrasta el resultado SQL con la resolución por capas.

## Huecos conocidos

El dictamen cubre seis de siete ficheros. La comparación complementaria del `Designer` no amplía la cobertura declarada por el revisor. Falta completar esa revisión. No constan el resultado de CI ni un ensayo de convivencia.

## Revisión Codex

Revisor: revisor-puente
SHA revisado: 2a6f753dcbd8e126724465773ccf0bf5bfa122c8
Cobertura: 6 de 7 ficheros (el Designer 20261213230000_RestringeNoAplicaALasAsignacionesDelContratoTec.Designer.cs no está en el diff entregado, que solo trae 6 bloques «diff --git», así que no es la salida completa. En el worktree comprobé la cabecera, el atributo [Migration], la clase parcial y que pesa lo mismo que el Designer de la 220000, 774,1 KB. No lo comparé línea a línea porque, sin Bash ni Grep, comparar dos ficheros de 774 KB no es viable)
Refutación: con la asignación de Pilar a otro contrato del mismo Tenant TCE y Centro (_francia), a otro Tenant TCE (_otroTce) y a otro Centro, el «No aplica» no sale. Tampoco con la asignación de otro Trabajador (Luis) del mismo Tenant TEC, ni con un Trabajador de otro Tenant TEC, que la FK compuesta (TenantId, TrabajadorId) no deja asignar en v_tec. Lo mismo con un sujeto inexistente, con un Trabajador anonimizado o dado de baja y con una asignación retirada o rechazada tras confirmar (RetiradaEnUtc nula y Estado 'Rechazada'). Sí sale con la asignación por confirmar y con la confirmada. Comprobé las igualdades frente a NULL: todas las columnas de AsignacionesTrabajadorContratoAcceso son NOT NULL y un c."CentroId" nulo ya lo descarta el JOIN con Centros, así que el filtro falla cerrado. El «No aplica» para todos sigue visible: el filtro global (e."SujetoId" IS NULL) no se toca y el ancla solo aparece en la subconsulta individual. El Up conserva las columnas TratamientoReingreso/ReingresoEnUtc, porque parte del texto de la 220000 y la prueba de arquitectura exige que el Up sin el filtro sea igual al anterior. Up y Down son simétricos, sin DROP, GRANT, REVOKE, ALTER ni DO: CREATE OR REPLACE con la misma firma conserva propietario y ACL, y la prueba de integración lo compara en pg_proc. Revisé la ambigüedad de alias: la «a» interna sombrea la «a» del LEFT JOIN LATERAL del «Modificar», y PostgreSQL resuelve el ámbito más interno, así que el resultado es correcto. Revisé el plan del EXISTS: lo cubren IX_AsignacionesTrabajadorContrato_UnaVigente (TenantId, ContratoAccesoId, TrabajadorId, parcial con RetiradaEnUtc IS NULL) e IX_..._Trabajador, y solo se evalúa por fila de excepción individual. Probé mentalmente las mutaciones: quitar el contrato, el Centro, el Tenant TCE, la retirada, el Estado, el Trabajador, o limitarlo a «Confirmada»; cada una tumba al menos una prueba. Revisé también la paridad, donde Pilar y Jorge quedan asignados al único contrato con «No aplica» individual (_espana)
Veredicto: sin hallazgos
