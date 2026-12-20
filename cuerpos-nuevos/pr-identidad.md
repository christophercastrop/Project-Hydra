## Qué cambia

Si cambia el DNI, el NIE o el pasaporte del Trabajador en el Tenant de la Empresa contratista en el contrato de acceso (TEC), el carné anterior deja de estar disponible para descargar. La portería deniega la entrada con ese QR y permite registrar la salida de una entrada abierta. «Aptos hoy» refleja el bloqueo en la consulta individual y en el listado del Centro de Trabajo.

El Gestor CAE del Tenant del Cliente empresarial (TCE) puede revocar la credencial. Para emitirla o regenerarla necesita una evidencia aceptada que coincida con el documento actual. Corregir solo el nombre o los separadores del número no exige renovar el carné. Si otro contrato del Centro de Trabajo acredita la identidad, se siguen evaluando los incumplimientos y las tolerancias de ambos contratos.

## Por qué

La credencial conservaba el documento de la evidencia usada al emitirla. Tras corregir la identidad del Trabajador, el QR descargado podía seguir dando acceso y una regeneración con la misma evidencia repetía el problema.

## Despliegue

Aplicar `20261214000000_ContrastaIdentidadCredencialAcceso` después de C-1 y **antes de arrancar la versión nueva, incluso para registrar salidas**. Conserva la firma de `app_inbound_tec_credenciales()` y añade `app_inbound_tce_coteja_identidad(uuid,uuid,uuid,uuid)`. El TCE recibe el resultado del cotejo sin el número actual. Solo `cae_app_runtime` recibe ejecución entre los roles de aplicación.

**INFERENCE · Compatibilidad parcial.** La versión anterior respeta la restricción de descarga, pero su portería puede admitir un QR ya descargado y todavía puede emitir o regenerar con la evidencia antigua. La protección solo es efectiva al retirar las instancias y circuitos anteriores. `Down` suprime el cotejo y restablece la lectura previa.

## Evidencia

**FACT · Local.** La comparación de `37eca5a34` con `d53abec32` muestra cambios en los mensajes, la prueba del listado completo sin ficha y la sincronización de la prueba de regeneración concurrente. No consta una ejecución local individual de la cabeza.

**FACT · Ensayo conjunto.** En `09f793a7d` se registraron compilación sin avisos, modelo alineado con las migraciones y cero fallos en Web (17 817 pruebas) y Application (12 946). Estos resultados corresponden solo al árbol combinado.

- `ComprobarCredencialTests` cubre la entrada denegada y la salida permitida. `CredencialesAccesoTests` y `ObtenerCredencialesContratoAccesoQueryTests` cubren la emisión, la regeneración y la revocación.
- `EvaluadorAptitudInboundTests` y `AptosHoyDelCentroTests` contrastan los bloqueos entre contratos. `PorteriaCentroTests` y `PanelCredencialesContratoTests` comprueban los avisos sin revelar una baja.

**CI · PostgreSQL.** `CredencialesTecBajoRuntimeTests` y `EvidenciasInboundBajoRuntimeTests` cubren la normalización, el carné compartido entre Centros de Trabajo, la falta de ficha y la recuperación con una serie nueva. `RegistroYRegeneracionConcurrentesTests` espera al cotejo durante la regeneración. `LecturaInboundBajoRuntimeTests` y `RespuestasSinAutorizacionInboundTests` comprueban permisos y denegaciones. No consta resultado para esta cabeza.

## Huecos conocidos

Los 17 ficheros revisados corresponden al último tramo de la revisión. Los dos hallazgos bajos sobre la lectura sin ficha y el aviso motivaron cambios posteriores. Faltan su reevaluación en `d53abec32` y un ensayo de relevo con un QR descargado antes del cambio.

## Revisión Codex

Revisor: revisor-puente
SHA revisado: 37eca5a347d0087dc03386b43e1c90b7921fa99b
Cobertura: 17 de 17 ficheros del delta 7a5328529..37eca5a (no es el diff completo `origin/main...HEAD`; lo anterior se cubrió en las rondas 1 y 2). FichaCentroInbound.razor, los dos resx y CentroInboundPantallasTests se revisaron sobre su hunk y su contexto inmediato.
Refutación: recorrer las candidatas con documentos distintos, el mismo documento con separadores y una evidencia sin documento; que la candidata no coincidente falle por NoEncontrada, Conflicto, YaEmitida o EstadoNoAdmite antes del cotejo; que un fallo deje cambios rastreados para la candidata siguiente (TransaccionDeComando hace rollback y ChangeTracker.Clear); reintentos transitorios por candidata; un UPDATE del DNI antes, durante y después del FOR SHARE OF t; baja de Trabajador frente a la emisión; coste con muchas evidencias y con el panel sin centro ni trabajador; DenegadasSinFicha con p_tec ajeno o nulo, credencial de otro Tenant TEC, asignación retirada, participación eliminada, contrato Finalizado o con cierre real, producto, credencial Revocada o eliminada y filas duplicadas entre las dos RETURN QUERY en READ COMMITTED; que esas filas sostengan el carné, habiliten Regenerar o Emitir o cambien la revocación subsidiaria; el bit que revela al Tenant TCE; lectura con y sin cotejo dentro y fuera de la foto REPEATABLE READ; panel frente a comando en Emitir, Regenerar y Revocar; salida con credencial que requiere reemisión y sin ficha; Up y Down, firma, propietario y ACL; la causa 7 en Aptos hoy (completa y restringida), en la portería y en el historial; mutaciones que sobreviven a las pruebas
Veredicto: hallazgos abiertos: 2
