<style>
@page { size: A4 portrait; margin: 11mm 12mm }
@media print {
body { margin:0; max-width:none; font:8.5pt/1.12 Arial,sans-serif; color:#152b39 }
h1 { font-size:15pt; margin:0 0 5pt }
h2 { font-size:12pt; margin:6pt 0 4pt; color:#125862 }
p { margin:3pt 0 }
table { width:100%; table-layout:fixed; border-collapse:collapse; font:inherit }
tr { break-inside:avoid }
th,td { box-sizing:border-box; text-align:left; vertical-align:top; padding:1.55pt 2pt; border-bottom:.5pt solid #abc1c5; overflow-wrap:anywhere }
th { color:#125862; border-top:1pt solid }
th:nth-child(1){width:4%} th:nth-child(2){width:6%} th:nth-child(3){width:16%} th:nth-child(4){width:33%} th:nth-child(5){width:20%}
code { font:inherit; overflow-wrap:anywhere }
.salto { break-before:page; page-break-before:always }
}
</style>

# Teruel · Tenant TCE y Tenant TEC · 13/12/2026

**Solo en staging, con buzones controlados y perfiles de navegador separados.** El alta de usuarios puede enviar correo. Entrega los enlaces en privado. Comprueba el CIF antes de acreditarlo y finaliza solo el contrato nuevo de Teruel.

## A · Comprobaciones antes de empezar

**Coordinación del despliegue.** Confirma el SHA que comunique la coordinadora, sus migraciones PostgreSQL, el alta por Soporte TALVEG y la comprobación del CIF contra la Empresa propia. La interfaz no certifica la versión ni el esquema. A abre 3 y 4. B abre 5, aunque falte la concesión. G comprueba que 25 carga sin «La cola de validación no está disponible» (`Inbound__Validacion__Habilitado=true`). A coteja el destino HTTPS de 3 con `Smtp__UrlBasePublica`. Para 32 y recuperación, revisa `EnvioCorreo__Modo` y `EnvioCorreo__DestinatariosPermitidos__0`.

**Siembra y seguro.** Antes del primer ensayo, completa la pasada administrativa aditiva Inbound con el dominio original. Exige «seguro general sí» para el Tenant TCE, sin el aviso «sin reparación porque…», y «Cobertura mínima de 600.000 € por siniestro.». La corrección de `inbound/demo-seguro-general` permite aportar el seguro como documento general del Tenant TEC. Si falla la comprobación, detén ese tramo. Nunca uses la autoverificación para reiniciar un ensayo.

**Administración de staging.** T comprueba la línea Inbound vigente y Montajes Moncayo S.L. vinculada en Zaragoza y sin vincular en el indefinido de Teruel. G revisa ambos Centros de Trabajo y Teruel sin plantilla. M verifica 14 y, en Zaragoza, el criterio del seguro, sin subir nada. En Seguridad Social, sin evidencia aceptada, debe ver «Pendiente de subir», «Sin vigencia» y «Subir». G coteja el vencimiento anterior en «Documentos por validar». Con estos PDF y contratos, haz el recorrido completo entre el 13/12/2026 y el 12/01/2027, ambos inclusive. Consulta los demás límites en `PREPARAR-STAGING.md`. **T abre `/inbound/reglas-aviso`.** Sin la serie de migraciones, comprueba «Las reglas de aviso no están disponibles» (la pantalla no permite verificar si los avisos están desactivados) y, con ella, «Las reglas se guardan, pero todavía no se envían avisos». No se demuestran.

**Cuentas.** Sustituye D por el dominio original. T = Administrador del Tenant TCE (`admin.deltasur.inbound@D`), G = Gestora CAE del Tenant TCE (`gestora.deltasur.inbound@D`), M = Administrador del Tenant TEC Montajes Moncayo (`usuario.moncayo.inbound@D`), P = portería del Tenant TCE (`porteria.deltasur.inbound@D`, opcional hasta 32). Inés solo necesita carné.

**Soporte TALVEG.** A y B son dos Actores de Plataforma TALVEG activos del mismo Tenant de origen, con escritura y segundo factor. A comprueba «Normal» en `/configuracion/plataforma`, administración global y B en el selector de 4. No inicialices la plataforma. Buzones de ejemplo fuera del lote, `soporte.demo@D` y `aprovisionamiento.demo@D`.

**Lote nuevo.** M identifica la Empresa propia del Tenant TCE, **Logística Delta Sur S.A.** G identifica al Cliente empresarial titular de los Centros de Trabajo, **Centros Delta Sur S.A.** Usa los cinco PDF ficticios de `salida/`. Zaragoza = Plataforma logística Zaragoza Norte. Teruel = Centro de cross-docking Teruel (TE-X).

**Lote antiguo.** Si el Cliente empresarial es **Logística Delta Sur S.A.**, usa `salida-lote-antiguo/` para las normas y el seguro, y `salida/` para los otros tres PDF. La Empresa propia del Tenant TCE puede llevar coma, «Logística Delta Sur, S.A.». Coteja ambos nombres y usa los que muestre cada pantalla.

## B · 1–12 · Alta por Soporte TALVEG y primer contrato

Si están libres, usa el CIF ficticio B98712045, la organización «Climatización del Ebro B98712045» y esa misma razón social con «S.L.» al final. N es Ana Montes, primera Administradora del Tenant TEC nuevo, `direccion.B98712045@D`. En 4 y 5 escribe «Acreditar el CIF para la demostración». Abre las rutas en staging.

| Nº | Actor | Pantalla | Acción | Dato | Resultado visible |
|---|---|---|---|---|---|
| 1 | T | /inbound/contratos | «Dar de alta» → introduce CIF y razón social → «Dar de alta Empresa contratista» → «Atrás». | Empresa contratista nueva | Empresa seleccionada con su CIF. |
| 2 | T | Alta del contrato | En «Contacto de la Empresa contratista», rellena «Nombre y apellidos» y «Correo» → «Continuar». Elige Centro y fechas → «Continuar» → «Dar de alta contrato de acceso». Abre la Empresa. | Ana Montes y correo de N. «Plataforma logística Zaragoza Norte · Centros Delta Sur S.A.» 13/12/2026–12/01/2027 | «Activo», «Sin vincular» y CIF correcto. |
| 3 | A, T | /plataforma/alta-organizacion | A rellena el alta, marca «Confirmo que esta organización no está ya dada de alta.» → «Crear» → «Copiar». Entrega a N → «Ocultar». T prueba «Vincular contrato» dos veces → «Cerrar». | Organización, razón social, mismo CIF, Ana y correo de N. Enlace de 60 min, sin correo. | «Se ha creado «Climatización del Ebro B98712045»». «El CIF o NIF de la empresa contratista participante queda pendiente de registrar. Al registrarlo se comprobará que no conste en otra organización.» T ve «Sin coincidencia» y «No hay ninguna cuenta con el CIF B98712045»: es lo esperado hasta 6. No repitas el alta. |
| 4 | A | /plataforma/conceder-aprovisionamiento | «Revisar concesión» → coteja los cuatro datos → «Confirmar concesión». | Cuenta B, Tenant TEC nuevo, 1 día, motivo | «Se ha concedido Aprovisionamiento. Identificador de la concesión — [identificador]». |
| 5 | B | /cuenta/iniciar-sesion → /plataforma/abrir-aprovisionamiento | En perfil nuevo, «Iniciar sesión» → código del autenticador → «Verificar». Elige el Tenant TEC nuevo → «Abrir sesión». | Cuenta B, concesión del 4, motivo, 1 hora | Sesión Privilegiada de Aprovisionamiento con «Salir de la sesión». |
| 6 | B | /plataforma/inbound/acreditar-tenant-tec | Comprueba «Organización activa». Introduce el CIF de la Empresa propia, sal del campo y marca la verificación → «Acreditar empresa contratista». | «He verificado que el CIF o NIF indicado pertenece a» la organización del 3. | «Organización acreditada» y nombre correcto. |
| 7 | B | Banda de soporte | «Salir de la sesión» → revisa destino y motivo → «Cerrar la sesión de soporte». | Aprovisionamiento del 5 | «Sesión de soporte cerrada.» y «Normal». |
| 8 | T | Contratos → Empresa | Reabre la ficha → «Vincular contrato» → coteja CIF → «Vincular contrato». | Zaragoza del 2 | «Vinculado» y «Activo». |
| 9 | N | Enlace del 3 | Establece y repite la clave → «Guardar y entrar» → «Contraseña actualizada» → enlace «Iniciar sesión» → «Iniciar sesión». | Correo de N | Configuración del segundo factor. |
| 10 | N | /cuenta/configurar-2fa | Si aparece «Contraseña actual», introdúcela y pulsa «Continuar». Si aparece «Ten a mano tu aplicación autenticadora», pulsa «Continuar». Escanea el QR e introduce el código de seis dígitos → «Activar autenticación en dos pasos» → «Descargar en un fichero» → «He guardado los códigos, continuar». | Código actual. Si procede, lee y marca los términos → «Aceptar y continuar». | Inicio con navegación visible. |
| 11 | N | Inicio | En «Puedes confirmar al Cliente Logística Delta Sur S.A. en» pulsa «Mis contratos de acceso». | Zaragoza | «Cliente nuevo: sin confirmar», contrato «Activo». |
| 12 | N | /inbound/mis-contratos-acceso | «Confirmar Cliente». Vuelve a Inicio y reabre la lista. | Empresa propia del Tenant TCE | «Confirmado», sigue «Activo». Desaparece el aviso. |

<div class="salto"></div>

## B · 13–31 · Tenant TEC Montajes Moncayo y documentos de Teruel

**Cambia de cuenta.** N termina en 12. Confirmar el par no concede lectura documental. T y G actúan en el Tenant TCE y M en el Tenant TEC Montajes Moncayo. Al cambiar de cuenta, reabre la pantalla. Las rutas cortas llevan delante `/inbound/`. Sin la serie de migraciones, el menú del Tenant TCE no tiene contador de asignaciones pendientes y, con ella, «Contratos de acceso» muestra el total visible si es mayor que cero (21–22).

**Contrato del 15.** Busca por razón social o CIF de cualquier Empresa contratista visible, aunque la fila muestre otra. Coteja Montajes Moncayo S.L., Teruel, fin 13/06/2027 y notas. Desde la lista, la ficha abre «Trabajadores». Si un enlace abre otra pestaña, vuelve a «Trabajadores» para confirmar la asignación y emitir la credencial. No uses el indefinido ni el de Zaragoza. En los selectores del lote antiguo, conserva el nombre de su Cliente empresarial.

**Subidas de M (23, 24 y 27).** En Requerimientos, elige la fila de Teruel → «Subir» → adjunta el PDF, rellena «Fecha de emisión» y «Fecha de vencimiento» con las impresas → «Subir». Tras «Documento subido», pulsa «Más tarde» y vuelve a elegir la fila de Teruel. Evita «Reglas de aviso» y el enlace del nombre del documento.

**Validación de G (23, 25 y 28).** Pulsa «Sin agrupar» y filtra por «Centro» → «Centro de cross-docking Teruel» y por el requerimiento. Recorre las páginas (20 documentos por página). En «Documentos por validar», comprueba «Emisión» y «Vencimiento» en la fila de Teruel. Pulsa el nombre de Montajes Moncayo S.L. o de Inés → «Descargar». Revisa el PDF y coteja las fechas en «Fechas», de solo lectura. Desmarca «Al terminar, pasar al siguiente» antes de decidir.

**Antes de pasar a M.** En «Decisión registrada», la ficha explica que la decisión se aplicará al consultar la cola. Cada consulta de la cola intenta aplicar hasta 25 decisiones vencidas de la cartera, incluidas las de otras Gestoras CAE. Si M sigue sin ver el cambio, G vuelve a consultar la cola.

| Nº | Actor | Pantalla | Acción | Dato o fichero | Resultado visible |
|---|---|---|---|---|---|
| 13 | T, G | /usuarios → contratos | T comprueba que G figura con «Activo» y el rol «Gestor CAE». G abre `/inbound/contratos`. | Gestora CAE del Tenant TCE | G ve los contratos de Delta Sur y puede pulsar «Dar de alta». |
| 14 | M | quien-lee | Comprueba la autorización y la fila de la Empresa propia del Tenant TCE. | Logística Delta Sur S.A. | «Concedida» y «Lee». Sin ambas, detén este tramo. |
| 15 | G | contratos | «Dar de alta» → Montajes Moncayo (B83000018) → Ana Montes y correo de M → «Continuar». Elige «Centro de cross-docking Teruel · Centros Delta Sur S.A.», fechas y notas → «Continuar» → «Dar de alta contrato de acceso». | 13/12/2026–13/06/2027. Notas «Revisión de lucernarios en Teruel» | «Activo» con ese fin. Abre Montajes Moncayo y coteja las notas. |
| 16 | G, M | Ficha del 15 | G pulsa «Vincular contrato». Coteja «Razón social», «CIF», «Este contrato» y «Como en» → «Vincular contrato». | En «Como en», Zaragoza y sus fechas. | G ve «Vinculado». M ve «Activo» en mis-contratos-acceso. |
| 17 | G | plantillas | «Añadir» → «Centro» → Teruel → «Añadir». En la ficha pulsa «Añadir», busca y selecciona el requisito → «Guardar». | «Trabajos en altura» | La plantilla de Teruel incluye el requisito bloqueante. |
| 18 | G | informacion-centro | «Añadir documento» → Teruel. En «Título *» escribe «Normas de acceso». Elige «Otra instrucción» y «Firmado» → «Subir documento PDF» → elige el fichero → «Añadir documento». | normas-acceso-teruel.pdf del lote correspondiente | En el detalle de «Normas de acceso», G ve Teruel y «Sin firmar». |
| 19 | M | informacion-centro-tec | Abre «Otra instrucción · versión 1 · publicada el [fecha]». Comprueba «Normas de acceso», Teruel y «Pendiente de firmar · vence el [fecha]». «Descargar» → lee el PDF → rellena «Nombre de quien firma» y «Cargo» → marca «He leído y recibido la información» → «Firmar información». | Ana Montes, Gerente | M ve «Firmado [fecha] por Ana Montes, Gerente». Al reabrir el detalle, G ve «Firmó Ana Montes, Gerente · [fecha]». |
| 20 | M | /trabajadores | «+ Nuevo trabajador» → verifica o elige Montajes Moncayo → «Guardar y terminar». | Inés / Valero Gil, 88100973W, 17/04/1992 | Se cierra el alta y aparece Inés. |
| 21 | M | mis-contratos-acceso | Abre el enlace de Teruel → «Asignar Trabajadores» → marca Inés → «Asignar 1 Trabajador». | Contrato del 15 | «Pendiente de confirmar». |
| 22 | G, M | Ficha → «Trabajadores» | G pulsa «Actualizar la lista». Busca a Inés → «Confirmar asignación». M puede pulsar «Volver a cargar contratos» en su ficha del 21. | Inés Valero Gil | G ve «Confirmada» y M, «Asignado». |
| 23 | G, M | validacion / requerimientos | G revisa el «Seguro de Responsabilidad Civil». En el seguro genérico comprueba «Documento de prueba · demo». Consulta sus fechas en la aplicación. El PDF sembrado no las contiene. «Rechazar» → «Documento equivocado». En «Qué tiene que corregir (lo verá la Empresa contratista)» escribe «El PDF aportado no contiene el seguro de responsabilidad civil.» → «Rechazar». Ejecuta 26 para este documento. M comprueba el rechazo, sube el PDF de demostración del seguro y renueva el «Certificado de estar al corriente con la Seguridad Social». | seguro-rc.pdf del lote, 600.000 € por siniestro, 13/09/2026–09/09/2027. seguridad-social.pdf 13/12/2026–13/01/2027 | PDF genérico rechazado. Seguro general del Tenant TEC y renovación pendientes de validar. |
| 24 | M | requerimientos | En Inés → Teruel → «Trabajos en altura», comprueba «Pendiente de subir» y sigue la pauta de subidas. | altura-sin-firma.pdf 08/12/2026–13/02/2027 | «Documento subido», «Pendiente de validar». |
| 25 | G | validacion | Revisa la altura de Inés → «Marcar incompleto» → en «Qué falta», «Falta la firma o el sello». Escribe el motivo en «Qué tiene que completar (lo verá la Empresa contratista)» → «Marcar incompleto». | «Debe firmar la entidad formadora en la última página.» | «Marcado como incompleto, vuelve a la Empresa contratista. Falta la firma o el sello». Aparece «Deshacer (10 s)». |
| 26 | G, M | validacion / requerimientos | Con «Al terminar, pasar al siguiente» desmarcado, espera a que desaparezca «Deshacer» y aparezca «Decisión registrada». Pulsa «Volver a Documentos por validar» → «Sin agrupar». | Documento de 23 o versión sin firma de 25 | M reabre Requerimientos y comprueba el estado y el motivo. |
| 27 | M | requerimientos | Reabre la fila de Inés. Comprueba «Incompleto» y «Motivo: Falta la firma o el sello. Debe firmar la entidad formadora en la última página.». Sigue la pauta de subidas. | altura-firmada.pdf 08/12/2026–13/04/2027 | «Pendiente de validar». |
| 28 | G, M | validacion / requerimientos | G revisa el PDF de demostración del seguro, la renovación de Seguridad Social y la altura firmada. En cada uno, «Validar» → «Validar». Tras cada decisión, vuelve a la cola como en 26. Tras la última, M reabre Requerimientos. | 600.000 € por siniestro. Coteja las fechas de 23 y 27. En la cola, localiza el certificado con «Emisión 13/12/2026 · Vencimiento 13/01/2027». Abre y valida solo ese. Deja pendiente el certificado antiguo. | «Validado tras confirmarlo». M ve altura «Validado» sin motivo. |
| 29 | G | centros → Teruel | Busca a Inés en «Aptos hoy». | Inés Valero Gil | «Puede entrar hoy» y «Sin requisitos que impidan la entrada». |
| 30 | G | Ficha → «Trabajadores» | Pulsa «Actualizar la lista». En credenciales, busca a Inés → «Emitir credencial» → «Emitir credencial». | Contrato del 15 | Emisión a nombre de Inés. |
| 31 | M | credenciales | Coteja nombre y Centro de Trabajo → «Descargar carné». Entrégaselo a Inés. | Inés, Teruel | PDF con QR. Conserva el mismo carné hasta 38. El QR vale como máximo hasta mañana o hasta el fin del acceso, lo que ocurra antes. |

<div class="salto"></div>

## B · 32–38 · Portería y cierre

T, G y P actúan en el Tenant TCE. M consulta el Tenant TEC Montajes Moncayo. **Completa el cotejo de «Mis ingresos» en 36 antes de finalizar el contrato. Al cerrarlo, la visita desaparece de esa pantalla.**

**Lector USB (34, 35 y 38).** Lee el QR en el campo de código. Si el lector envía Intro, espera el resultado. Si no lo envía, pulsa «Comprobar credencial». Si el QR ha caducado al reanudar, repite 31 mientras el contrato siga vigente.

| Nº | Actor | Pantalla | Acción | Dato | Resultado visible |
|---|---|---|---|---|---|
| 32 | T, P | /usuarios | Busca P. Si falta, «+ Nuevo usuario» → «Crear y enviar enlace» → «Copiar enlace». Si pone «Pendiente de activar» y no hay enlace vigente, «Más acciones» → «Editar» → «Generar enlace nuevo» → «Copiar enlace». Entrega el enlace en privado. P activa la cuenta como en 9 y completa 10 si se solicita. | Portería Delta Sur, buzón de P, rol «Control de acceso» | Cuenta activa. El complemento de credenciales solo prepara Zaragoza. |
| 33 | T, P | /usuarios | Tras activar P, T reabre `/usuarios` → fila de P → «Más acciones» → «Asignar Centros». Si Teruel ya está marcado, pulsa «Cancelar». Si falta, márcalo y pulsa «Guardar». | Conserva Zaragoza y los demás Centros seleccionados. | P vuelve a abrir «Mis Centros» y ve Teruel. |
| 34 | P, Inés | control-acceso → Teruel | Lee el QR según la pauta del lector. Solo con «Puede entrar» en verde y el nombre de Inés → «Registrar entrada». | Carné del 31 | «Entrada de Inés Valero Gil registrada.» |
| 35 | P | Portería de Teruel | Relee el QR → «Registrar salida». Tras la confirmación, comprueba otra vez sin registrar entrada. | Mismo QR | «Salida de Inés Valero Gil registrada.» Vuelve el verde y se ofrece la entrada. |
| 36 | G, M | bitacora / mis-ingresos | G busca la visita en la bitácora. M abre «Mis ingresos» y coteja las dos marcas de «Portería» antes de 37. | Inés y Teruel | Coinciden entrada y salida en hora peninsular. |
| 37 | G, M | contratos / mis-contratos-acceso | Tras el cotejo de 36, G comprueba Empresa contratista, notas y fin del 15 → «Finalizar» → «Finalizar». M reabre su lista de contratos. | Solo Teruel con fin 13/06/2027 | «Finalizado» en ambos lados. La visita deja de figurar en «Mis ingresos». |
| 38 | P | Portería de Teruel | Relee el QR según la pauta del lector. | Mismo QR vigente del 31 | «No puede entrar» en rojo, sin «Registrar entrada». «Credencial no válida» no demuestra el efecto del cierre. |

## C · Recuperación sin borrar datos

**Regla general.** Si dudas de un guardado, reabre y busca el resultado antes de repetir. Reanuda desde el primer resultado ausente. Conserva los datos y no repitas la autoverificación administrativa. Si no puedes identificar el punto de reanudación, avisa a coordinación con paso, hora y mensaje, sin enlaces ni códigos.

**1–3.** Si el CIF ya existe, comprueba si es el ensayo en curso. Para otra ejecución, reserva otro CIF válido, nombre y buzón libres. Si falta el Centro de Trabajo o se deniega la escritura, revisa la línea Inbound y la Asignación de Cartera. Ante alta incierta, A busca la organización en 4. Si la URL es errónea, detén la entrega. Si el enlace caducó, N usa «¿Olvidaste tu contraseña?» solo con entrega de correo habilitada y comprobada.

**4–8.** A revisa origen común, cuenta B activa y concesión vigente. B inicia sesión con código reciente, sin sesión recordada ni código de recuperación. Si el CIF de la Empresa propia o el destino discrepan, no acredites. Ejecuta 7 incluso si falla 6. Al acabar el ensayo, A busca la concesión del 4 → «Revocar» → «Confirmar revocación» y comprueba «Se ha revocado la concesión.». Cerrar la sesión en 7 no la retira, y sin confirmar sigue vigente. Si no vuelve «Normal», detente. Si 8 sigue sin coincidencia, coteja 3 y 6 y recarga. Ante «Has alcanzado el límite de consultas», espera: hay 30 por usuario y hora, y 200 por Tenant TCE cada 24 h.

**9–12.** Comprueba el buzón y la hora del autenticador. Si falta el aviso, abre 12 directamente y verifica vínculo y vigencia. Si ya pone «Confirmado», no repitas. Si el mismo Cliente empresarial tiene contratos activos y pendientes, revisa las fechas y los estados «Activo» y «Pendiente de confirmar». Pulsa «Mis contratos de acceso». «Confirmar Cliente» también acepta los contratos pendientes, incluidos los ocultos por los filtros.

**13–19.** Si G no puede gestionar los contratos o M carece de lectura documental, detén el tramo y avisa a T o M. No añadas otra Asignación de Cartera. Coteja notas y vínculo previo. Si este no sirve, usa «Buscar por el CIF» si aparece y verifica Montajes Moncayo. Reutiliza plantilla, requisito o acuse idénticos. Si falta el documento, revisa vínculo, Teruel y «Firmado». Si el PDF discrepa, comprueba la carpeta del lote.

**20–24.** Busca por DNI antes de repetir el alta. Si falta Inés, comprueba Empresa, contrato activo y asignación en ambos lados. Si falta «Subir» en el seguro, revisa «seguro general sí», el rechazo aplicado y la versión actual. No valides el PDF genérico. Si ya consta el PDF de demostración del seguro, no lo rechaces ni lo dupliques. Para Seguridad Social, comprueba el vencimiento anterior y la emisión de la renovación.

**25–31.** Si la cola no carga, revisa la configuración de A. Ante una decisión errónea, usa «Deshacer» enseguida: el servidor solo lo admite durante 10 s. Si el vencimiento es anterior a la emisión, M debe corregir el original antes de que G decida. Si la versión desplegada no guarda «Marcar incompleto», usa en 25 «Rechazar» → «Firma o sello ausente» y espera en 27 «Rechazado» y «Motivo: Debe firmar la entidad formadora en la última página.», sin «Falta la firma o el sello.». Si el estado no cambia, repite 26 y recarga M. Ante rojo o falta de carné, revisa 22 y los documentos de 28. Conserva el certificado antiguo de Seguridad Social. Busca la emisión existente antes de emitir otra. Si cambió el documento de identidad de Inés, detén la prueba con ese carné. Sin la serie de migraciones, el cambio por sí solo no bloquea la descarga ni la entrada y, con ella, G ve «La credencial de acceso ya no permite entrar. Emite otra o revócala.», M ve «No disponible», sin descarga, y el QR anterior no permite entrar. Antes de regenerarlo, G comprueba que la evidencia aceptada más reciente contiene el documento actual. Si falta, valida una con el documento actual y actualiza la lista. Pulsa «Más acciones» → «Regenerar credencial» → «Regenerar credencial». M repite 31 y P comprueba el QR nuevo antes del cierre.

**32–38.** Si P no ve Teruel, verifica activación, rol y 33. Si falla el lector, usa el código decodificado localmente. Ante una marca dudosa, coteja 36. No finalices con una entrada abierta ni sin completar 36. Si el contrato ya está finalizado, G consulta la bitácora. Si sigue verde, no registres entrada. Verifica contrato, QR y conexión y comunica la incidencia. Tras 38, T restablece solo la selección previa de P si el cambio era temporal.

## D · Diferencias y límites de la revisión

**FACT · Parte 1.** El alta de N, la acreditación del CIF y la activación personal son operaciones distintas. B necesita haber superado el código del autenticador en esa sesión en las últimas 12 horas. No sirven el navegador recordado ni un código de recuperación. `AltaTenantPropietario.razor:102–105,133–159`, `AbrirSesionPrivilegiadaCommand.cs:92–112`, `MarcarTenantComoParticipanteTecCommand.cs:101–140`. «Asignar empresas» excluye la Asignación de Cartera interna de G. `InboundDemoSeeder.cs:332–340`, `CatalogoIncorporacionCartera.cs:335–344`. `RecorridoDemoInboundParte1E2ETests.cs` (PR #685) recorre esta parte. El 14/12/2026 se detenía en 8 por un defecto del producto, con corrección en la PR #697, y lo posterior no se había ejecutado.

**FACT · Datos y seguro.** La siembra distingue ambas Empresas y conserva el Cliente empresarial antiguo. Solo la pasada administrativa repara el seguro específico original, y solo si la auditoría acredita que nadie lo ha editado. El lote administrativo excluye los tipos de salud. `InboundDemoSeeder.cs:120–122,343–350,405–464,732–734,786–787`, `InboundDemoAdministrativa.cs:271,531–556`, `generar_documentos_demo.py:16,98–109,139–156`.

**FACT · Parte 2.** `RecorridoDemoInboundE2ETests.cs:19–71,75–159,172–300` contempla contrato, plantilla, asignación, rechazo y corrección de altura, validaciones, carné, marcas, cotejo y denegación tras finalizar. La PR #692 añade 18–19 y las dos subidas de 23, con PDF propios y el vencimiento anterior de Seguridad Social puesto por SQL. La PR #695 añade «Marcar incompleto» y las fechas en solo lectura. La prueba de la parte 1 contempla la revocación de la concesión del 4 y la denegación de una apertura ya preparada. La de la parte 2 reutiliza una cuenta de portería existente y comprueba que la visita desaparece de «Mis ingresos» tras 37. Las pruebas específicas de 14, del alta de P y de la regeneración tras cambiar la identidad pertenecen a la serie de migraciones. Ejecución **SIN COMPROBAR**. `RecorridoDemoInboundParte1E2ETests.cs:502–535`, `RecorridoDemoInboundE2ETests.cs:67–81,409–420,477–484`. Sin prueba en navegador de la cola con varias páginas ni del lector sin Intro.

**FACT · Validación y cierre.** Cada consulta de la cola intenta aplicar hasta 25 decisiones vencidas de la cartera, incluidas las de otras Gestoras CAE. Los certificados de solo conclusión se registran al instante, sin Deshacer, Rechazar ni Marcar incompleto. «Mis ingresos» exige contrato activo. `ServicioValidacionInboundConBackend.cs:115–128`, `VeredictosInboundCommands.cs:410,430–462`, `20261123130000_AnadeLecturaIngresosTec.cs:97`. La validación viene apagada y AU-TEC 0.1 figura sin aprobación. `appsettings.json:20–21`, `TextoAutorizacionUnica.cs:8,76–81`.

**SIN COMPROBAR** · Despliegue, esquema aplicado, cuentas, lote y vigencias reales, correo, lector, impresión en tres A4 y recorrido combinado. Revisión local por lectura, sin ejecutar pruebas.
