## Qué cambia

Al reincorporar a la Empresa contratista respecto de la Empresa titular del Centro de Trabajo, el Gestor CAE del Tenant del Cliente empresarial (TCE) debe elegir cómo tratar los requisitos de la Participación anterior en ese contrato de acceso.

- **Conservar** respeta las caducidades originales y el último corte efectivo que no se haya anulado.
- **Rechazar** deja los requisitos anteriores como rechazados hasta validar nueva documentación.
- **Limpiar** vuelve a exigir la documentación y deja los requisitos por acreditar.

La nueva Participación registra la decisión, su autor y la fecha. El Tenant de la Empresa contratista en ese contrato (TEC) recibe el tratamiento y la fecha efectivos sin conocer la identidad de quien decidió.

## Por qué

Una validación tardía podía devolver validez a un documento anterior a la reincorporación. Tras rechazar o limpiar, solo acredita un original subido estrictamente después del corte. El mismo criterio rige para la aptitud, la portería, las credenciales, el informe, las reclamaciones y los avisos.

## Despliegue

Aplicar `20261213220000_AnadeTratamientoRequisitosReingresoInbound` después del contador. Antes, comprobar que no haya dos Participaciones vigentes para el mismo Tenant propietario, contrato y TEC. La migración añade la decisión y el corte a las Participaciones, registra la subida del original en las evidencias y reconstruye el índice único para admitir una sola revalidación por original y contrato tras el corte. Requiere bloqueos exclusivos sobre ambas tablas.

**INFERENCE · Compatibilidad condicionada.** La lectura anterior admite las dos columnas finales de `app_inbound_tec_requerimientos()`. La función `app_inbound_tec_veredictos()` conserva su firma. Confirmar `Max Auto Prepare=0` o renovar las conexiones con consultas preparadas. **Suspender las reincorporaciones hasta retirar todas las instancias y circuitos anteriores.** Podrían omitir la elección y perder el corte heredado.

`Down` elimina decisiones y fechas. Si ya hay revalidaciones, el índice anterior puede impedir la reversión.

## Evidencia

**FACT · Local.** La cabeza `c7fe98d8d` y el SHA revisado `2cfc68d7d` tienen el mismo árbol Git, `4f157b0ec`. No consta una ejecución local individual en las fuentes.

**FACT · Ensayo conjunto.** En `09f793a7d` se registraron compilación sin avisos, modelo alineado con las migraciones y cero fallos en Web (17 817 pruebas) y Application (12 946). Estos resultados corresponden solo al árbol combinado.

- `ParticipacionContratoAccesoTests` y `GestionarParticipacionesContratoAccesoTests` cubren la elección, el historial y los cortes heredados o anulados. `PanelParticipacionesContratoTests` exige elegir de nuevo al cambiar de Empresa.
- `EvidenciasInboundTests` y `EvidenciaInboundTests` distinguen la subida original de la validación. `AptitudEInformeCumplimientoCoincidenTests` y `ComprobarCredencialTests` contrastan el informe y la entrada con la aptitud, incluido un «No apto» vigente.
- `CaducidadesInboundTests`, `HechosAvisosInboundTests` y `ObtenerReclamacionRequisitosInboundTests` aplican el corte a vencimientos, avisos y reclamaciones.

**CI · PostgreSQL.** `EvidenciasInboundBajoRuntimeTests` comprueba la revalidación única de una evidencia sin fecha cuando el original supera el corte. `RequerimientosTecBajoRuntimeTests` y `VeredictosTecBajoRuntimeTests` cubren la separación por contrato y la confidencialidad de la conclusión de salud. No consta resultado de CI para esta cabeza.

## Huecos conocidos

El dictamen sin hallazgos corresponde al SHA anterior a la fusión. Falta acreditar la revisión de la cabeza actual. No se han medido la duración de la reconstrucción del índice ni la convivencia de los dos lectores con conexiones preparadas.

## Revisión Codex

Revisor: revisor-puente
SHA revisado: 2cfc68d7dd8e28b4616770aca04a7ea7c5bbad94
Cobertura: 33 de 33 ficheros (en esta ronda leí entero el diff de 7 ficheros entre f916808 y 2cfc68d, y cada uno de esos 7 ficheros en el worktree con su contexto: RegistroDelOriginal, PrepararAsync y ErrorDelParAsync de VeredictosInboundCommands, RegistrarLoteInbound, ContratoAcceso.AnadirParticipacion y RetirarParticipacion, y los fixtures completos de las dos clases de integración. Los otros 26 ficheros no cambian en el delta y se revisaron en las rondas 1 y 2. El diff del delta me lo pasaron, no lo generé yo)
Refutación: Traduje a mano a PostgreSQL ConNoApto y NoAptoEnConsulta, con ConclusionAptitud nula y convertida a texto, y RecuperablePorCorte frente a la constante false dentro del UNION ALL. Comprobé que el Expression.Invoke se expande antes de traducir y que el delegado compilado conserva la semántica de EsNoApto. Busqué casos en que la cola y RegistroDelOriginal discrepen con el mismo documento: «No apto» sin fecha, Aceptado o Rechazado; «Apto» sin fecha; evidencia ordinaria sin conclusión; evidencia sin fecha más revalidación; evidencia sin fecha más veredicto en ventana; otro Tenant de origen; dos Participaciones vigentes del Tenant TEC. Intenté dejar un «Apto», o un documento sin conclusión, bloqueado sin salida, y un «No apto» caducado o rechazado sin salida. En lote y veredicto revisé el orden de las comprobaciones: YaRegistrada responde antes que SoloConclusionNoAdmitida y antes de leer el otro Tenant. Comparé la migración del delta con la de la base y Up con Down. Para la prueba nueva del Tenant TEC conté qué filas legibles tienen fecha o están en otros contratos, y la muté reintroduciendo la excepción del «No apto». En las pruebas modificadas de cola y registro apliqué tres mutaciones: quitar !noApto, quitar NoApto: false y volver a [var anterior]. Valoré si la vista del Tenant TEC, con y sin la excepción, deja deducir la conclusión de salud.
Veredicto: sin hallazgos
