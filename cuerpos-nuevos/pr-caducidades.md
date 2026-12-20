## Qué cambia

La emisión diaria de caducidades del Servicio TALVEG Inbound solo cuenta evidencias de Trabajadores con una asignación confirmada y vigente para el contrato de acceso, el Centro de Trabajo y el Tenant de la Empresa contratista en ese contrato (TEC). La comprobación agrupa las evidencias por contrato y TEC. Las caducidades de Empresa no requieren una asignación de Trabajador.

El servicio comprueba la vigencia de la línea Inbound del Producto Contratado antes de emitir. Si la línea ha vencido, vuelve a consultarla al cabo de una hora. Una recontratación en el mismo día permite recuperar los hechos de Trabajadores sin duplicar los de Empresa.

## Por qué

Una evidencia podía generar avisos aunque el Trabajador ya no tuviera una asignación válida. Además, dar por terminado el día con la línea vencida impedía recuperar esas caducidades al recontratar el servicio antes de medianoche.

## Despliegue

Aplicar `20261214020000_AnadeConfirmacionParaCaducidadesInbound` después de identidad. Añade `app_inbound_evidencias_confirmadas_para_caducidades(uuid[],date)` sin alterar tablas. Exige el contexto firmado del Tenant del Cliente empresarial (TCE) sin usuario y admite solo hoy o ayer según la fecha de Madrid. Comprobar que el propietario pueda eludir RLS e invocar `app_inbound_trabajadores_del_contrato`. Entre los roles de aplicación solo ejecuta la función nueva `cae_app_runtime`.

**INFERENCE · Esquema compatible, relevo condicionado.** La versión anterior ignora la función y puede emitir sin comprobar la asignación. Antes de dar por efectivo el filtro, retirar su capacidad de asumir el liderazgo de `caducidades-inbound`. `Down` elimina la función y requiere retirar antes al emisor nuevo.

## Evidencia

**FACT · Local.** En `3187829d6`, el modelo del `Designer` aún coincide con el de avisos y omite los cambios de IN-48. En la serie de ensayo `09f793a7d` ya coincide con el modelo posterior a identidad, pero esa serie incorpora caducidades en `321cf2c33`. No consta una ejecución local de las pruebas nuevas de `3187829d6`.

**FACT · Ensayo conjunto.** En `09f793a7d` se registraron compilación sin avisos, modelo alineado con las migraciones y cero fallos en Web (17 817 pruebas) y Application (12 946). Estos resultados corresponden solo al árbol combinado.

- `CaducidadesInboundTests` y `HechosAvisosInboundTests` cubren la selección de evidencias y la emisión de hechos. `CaducidadesInboundHostedServiceTests` comprueba la espera horaria, la recontratación durante la emisión y los reintentos por Tenant propietario.
- **CI · PostgreSQL.** `CaducidadesInboundBajoRuntimeTests` cubre la separación por TCE y contrato, la firma sin usuario, el margen de fechas, la confirmación por lote, el fallo sin emisión parcial y la recuperación sin duplicados al recontratar. No consta resultado para la cabeza revisada.

## Huecos conocidos

**NO FUSIONABLE en `3187829d6`.** El último dictamen cubre los tres ficheros modificados en esa ronda y deja dos hallazgos abiertos.

- **Media.** Con la cadena de caducidades activa, los avisos internos apagados y la línea vencida, el mismo proceso emite hechos de Empresa el primer día y los omite en días sucesivos. Falta fijar el comportamiento sin línea y probar el paso de un día al siguiente en Madrid.
- **Baja.** Un fallo al consultar la línea impide emitir también los hechos de Empresa. Si dura hasta medianoche, se pueden perder los avisos de ese día.

Al integrar la rama hay que conservar el modelo generado posterior a identidad y el tratamiento de la reincorporación por Participación de IN-48.

## Revisión Codex

Revisor: revisor-puente
SHA revisado: 3187829d6970385354ebf0b4b9ef41e1ffbf6840
Cobertura: 3 de 3 ficheros
Refutación: Tenant TCE con C-1 Activa o Apagada, avisos internos apagados (el valor por omisión) y encendidos; línea Inbound vencida, recontratada a media mañana, recontratada durante la emisión y que vence en mitad de la emisión; Tenant sin línea a lo largo de varios días de Madrid (D, D+1 y D+3); Tenant TEC sin línea, contando las lecturas por hora; fallo de la consulta de la línea antes de EmitirAsync frente a la espera tras fallos; frontera exacta `now == _sinLineaHasta`; proceso nuevo por cambio de líder o reinicio; diccionarios por Tenant y consulta de la línea dentro del `AmbitoTenantExplicito` de cada Tenant; mutantes que quitan `&& lineaVigente`, que mueven la consulta detrás de la emisión o que restauran 321cf2c33, contra las pruebas nuevas de Web y de integración; reintento del margen de Madrid cuando la prueba cruza la medianoche
Veredicto: hallazgos abiertos: 2
