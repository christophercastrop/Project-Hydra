<style media="print">
@page { size: A4; margin: 14mm }
body { font: 10pt/1.16 sans-serif; margin: 0 }
h1,h2 { font-size: 14pt; margin: 6pt 0 }
p,pre { margin: 4pt 0 }
code { font-size: 8.5pt }
pre,pre code { white-space: pre-wrap; overflow-wrap: anywhere }
hr { break-after: page; border: 0 }
</style>

# Staging · Tenant TCE y Tenant TEC · 13/12/2026

**No ejecutar todavía** (coordinadora, 2026-12-13). Antes tienen que estar en staging el alta por Soporte TALVEG, la corrección del CIF (PR #680), las pantallas de abrir y conceder Aprovisionamiento, la Empresa propia de la siembra y la corrección del seguro general. La coordinadora comunicará el SHA exacto del paso 1. El espacio disponible en el VPS sigue **SIN COMPROBAR**. Ninguna orden se ha ejecutado durante esta revisión.

**Correo real.** El alta de portería, el reenvío y la corrección del correo intentan enviar la activación. La recuperación, los avisos de acceso y el paso 32 pueden enviar correo. Un envío no se deshace. Prepara con `Cerrado`. La siembra administrativa no envía correo. Solo Chris opera el VPS. No compartas la consola, los enlaces ni los ficheros. *RUNBOOK-DEMO-STAGING-2026-11-25.md:143–152,186–190 · GUION-REVISADO.md, sección A · InboundDemoAdministrativa.cs:40–42*

## 1 · Confirmar el despliegue antes de tocar datos

**SIN COMPROBAR** · Confirma el SHA que comunique la coordinadora. Debe corresponder a la punta de `main` que incluya `cx-demo-parte1`, la comprobación del CIF acreditado contra la Empresa propia, la corrección de `inbound/demo-seguro-general` y las migraciones PostgreSQL revisadas sin borrados. Si no consta, para. Antes del arranque deben figurar el modo `Cerrado` y la URL HTTPS del paso 2. La interfaz no acredita el esquema. *GUION-REVISADO.md, secciones A y D*

Espera al CI del envío a `main` y a **Desplegar → staging** en verde para ese SHA. Si se omite o falla el trabajo, para. El despliegue firmado puede migrar y sembrar datos. La vuelta atrás solo recupera la imagen compatible. *.github/workflows/deploy.yml:477–480,577–602,802–855,915–925 · ci-deploy.sh:1157–1158,1210*

**Sesión única.** Desde el equipo de Chris, espera una consola de root. Si falla SSH o sudo, para. Salir descarta las variables de consola. Solo lectura en este paso. *RUNBOOK-DEMO-STAGING-2026-11-25.md:20–39*

```bash
ssh -t chris@app.talveg.es "sudo -i"
```

Exige `exited 0` del migrador y `https://staging.talveg.es/salud` disponible. Si falla cualquiera, para. *ci-deploy.sh:1041 · docker-compose.staging.yml:40–46,55–58,169–176 · RUNBOOK-DESPLIEGUE-LOCAL.md:359*

```bash
docker inspect --format '{{.State.Status}} {{.State.ExitCode}}' caemanager-staging-migrador
```

En esa consola, fija el directorio y exporta la etiqueta activa. Exige el SHA aprobado de 40 hexadecimales. Si falta o difiere, para. Repite al reconectar. *SIEMBRA-DEMO-INBOUND-STAGING-2026-11-18.md:25–33 · docker-compose.staging.yml:48–58*

```bash
cd /opt/talveg/deploy/local && IMAGEN_TAG="$(docker inspect --format '{{.Config.Image}}' "$(bash /opt/talveg/deploy/relevo-app.sh activa staging)" | cut -d: -f2)" && export IMAGEN_TAG && echo "$IMAGEN_TAG"
```

**Una sola ranura viva.** Antes de seguir, y otra vez después de cada relevo, espera una única ranura de staging. La anterior puede seguir atendiendo y enviando correo con sus ajustes antiguos hasta vaciarse, sin límite fijo. Si aparecen dos, espera. Solo lectura. *relevo-app.sh:778–798,819–876*

```bash
docker ps --filter name=caemanager-staging-app --format '{{.Names}} {{.Status}}'
```

**Montaje de Caddy.** Exige ver `/etc/caddy/ranuras`. Si no aparece, para: el relevo de staging recrearía el Caddy que comparte con producción. Solo lectura. *relevo-app.sh:205–248*

```bash
docker inspect -f '{{range .Mounts}}{{println .Destination}}{{end}}' caemanager-caddy | grep -Fx /etc/caddy/ranuras
```

## 2 · Configurar y relevar con la misma imagen

Edita a mano solo `/opt/talveg/deploy/local/.env.staging`. Conserva los ajustes previos en privado. Fija `Inbound__Validacion__Habilitado=true`, `Smtp__UrlBasePublica=https://staging.talveg.es` y `EnvioCorreo__Modo=Cerrado`. Conserva la configuración SMTP privada. **SIN COMPROBAR** · Confirma si hace falta entrega para 32 o recuperación y qué buzón exacto controla Chris. Solo entonces usa `SoloPermitidos` con `EnvioCorreo__DestinatariosPermitidos__0` igual al destinatario real controlado. Revisa todos los índices. Nunca uses `Abierto`. *appsettings.json:19–21 · Program.cs:280–283,368–371 · Caddyfile:198–205 · RUNBOOK-DESPLIEGUE-LOCAL.md:221,283–284*

Valida la guarda sin enviar. Espera `salida=0`. Otro código bloquea el relevo. La guarda comprueba el formato, Chris comprueba los destinatarios. *relevo-app.sh:445–456,677–681,887–890*

```bash
bash /opt/talveg/deploy/relevo-app.sh comprobar-guarda staging "$IMAGEN_TAG"; echo "salida=$?"
```

Sin otro despliegue en curso, aplica cada cambio mediante relevo con cerrojo. Un `up` aislado no conmuta la ranura. Espera «Caddy conmutado» y `salida=0`. Ante error, para aunque ya haya conmutado. El migrador vuelve a ejecutarse. Para revertir, restaura los ajustes seguros y repite el paso 2. *RUNBOOK-DESPLIEGUE-SIN-CORTE-P1-F2.md:308–320 · relevo-app.sh:683–695,719–756,796*

```bash
flock -w 600 /opt/talveg/deploy/.ci-deploy.lock bash /opt/talveg/deploy/relevo-app.sh desplegar staging "$IMAGEN_TAG"; echo "salida=$?"
```

Comprueba en la nueva ranura los tres valores guardados, en orden. Si falta alguno o difiere, para. Usa sesiones de navegador nuevas por la afinidad de Caddy. *relevo-app.sh:14–18,895–897 · RUNBOOK-DEMO-STAGING-2026-11-25.md:44–50*

```bash
docker exec "$(bash /opt/talveg/deploy/relevo-app.sh activa staging)" printenv Inbound__Validacion__Habilitado Smtp__UrlBasePublica EnvioCorreo__Modo
```

---

## 3 · Completar el lote Inbound con el correo cerrado

**Antes del primer ensayo, nunca como reinicio.** Si ya ha empezado el recorrido, conserva los datos y reanuda desde la sección C de `GUION-REVISADO.md`. La autoverificación exige los recuentos originales de contratos por estado, dos plantillas, tres Trabajadores, nueve documentos y las asignaciones previstas. Las altas del ensayo pueden provocar discrepancias. *InboundDemoAdministrativa.cs:537–585*

**Fecha de la siembra.** Recomiendo sembrar como mucho cuatro días antes del ensayo. Si quedan Tenants pendientes, la fecha de demostración debe estar entre hoy y nueve días después. El certificado sembrado de Seguridad Social vence cinco días antes de esa fecha. Mientras siga vigente y pendiente de validar, M puede carecer de «Subir». Ensaya el paso 23 desde cuatro días antes de la fecha ancla y comprueba también que la emisión de la renovación no sea futura. En un lote conservado, comprueba sus fechas reales. *InboundDemoAdministrativa.cs:127–137,233–236,271 · InboundDemoSeeder.cs:786–787 · DocumentoEfectivo.cs:48–50 · RequerimientosTenantTecConBackend.cs:37–53,71 · SubirDocumento.razor:399–424*

### Límites del guion fechado el 13/12/2026

| Elemento | Último día válido | Si cambia el día de la demo |
|---|---|---|
| Zaragoza nuevo, pasos 2 y 11 | 12/01/2027 | Actualiza inicio y fin del contrato en el guion. |
| Renovación de Seguridad Social, 23 | 13/01/2027 | Regenera `seguridad-social.pdf` y actualiza sus fechas. |
| Altura sin firma y firmada, 24 y 27 | 13/02/2027 y 13/04/2027 | Regenera ambos PDF y actualiza sus fechas. |
| Teruel nuevo, 15 y 37 | 13/06/2027 | Actualiza el contrato y regenera `normas-acceso-teruel.pdf`. |
| Seguro, 23 y 28 | 09/09/2027 | Regenera `seguro-rc.pdf` y coteja la vigencia ya sembrada. |
| Zaragoza sembrado, 14 y 16 | Fecha ancla + 245 días | Comprueba que sigue vinculado y vigente. |
| QR del 31 | Como máximo, el día siguiente a la descarga | Descarga otra vez el carné si caduca antes del cierre. |

**Si cambia la fecha**, actualiza conjuntamente el guion y los cinco PDF según `LEEME.md`. Conserva el Cliente empresarial correspondiente a cada lote en las normas y el seguro. Cambiar `InboundDemo__FechaDemostracion` no vuelve a fechar un lote existente ni regenera documentos. No se admiten emisiones futuras ni vencimientos anteriores al día de la subida. El paso 14 necesita un contrato vinculado vigente. *ObtenerAvisosContratoNuevoQuery.cs:118–121 · SubirDocumento.razor:399–424 · 20261203040000_LecturaInboundPorParticipacion.cs:95–109 · InboundDemoSeeder.cs:628–638 · ObtenerQuienLeeQuery.cs:192–199,339–346 · ObtenerCarnesTecQuery.cs:70–73,99–117 · ComprobarCredencialQuery.cs:129–136*

**Copia previa.** Staging no tiene copia automática y la siembra no se deshace. Mira primero el tamaño de la base y el espacio libre. Si cabe con holgura, guarda una copia privada de PostgreSQL. No incluye los ficheros de `/data`. Si el volcado falla o no cabe, para y avisa a la coordinadora. *docker-compose.staging.yml:143–148*

```bash
docker exec caemanager-staging-db psql -U postgres -d caemanager -Atc 'SELECT pg_size_pretty(pg_database_size(current_database()))'; df -h /root
```

```bash
(umask 077; docker exec caemanager-staging-db pg_dump -U postgres -Fc caemanager > /root/staging-antes-demo.dump && ls -lh /root/staging-antes-demo.dump)
```

**Usuario del migrador.** El contenedor empieza como root y baja al usuario de la aplicación, que en la imagen de .NET es 1654. Confírmalo en la ranura activa: `Uid` y `Gid` deben dar 1654. Si dan otro número, para. *docker-entrypoint.sh:16–35*

```bash
docker exec "$(bash /opt/talveg/deploy/relevo-app.sh activa staging)" awk '/^(Uid|Gid):/{print $1,$3}' /proc/1/status
```

Prepara después el directorio en memoria. Si ya existe, reutilízalo solo si es privado, con ese propietario y modo 0700. Si falta, créalo. Espera silencio y código cero. Ante error, para sin ampliar permisos. El directorio es temporal y no afecta a PostgreSQL. *RUNBOOK-DEMO-STAGING-2026-11-25.md:52–58 · ensayo-restauracion-borg.sh:92–98,121 · SiembraDemoDireccionAdministrativa.cs:168–190*

```bash
mkdir /dev/shm/demo-inbound && chmod 0700 /dev/shm/demo-inbound && chown 1654:1654 /dev/shm/demo-inbound
```

Repite la lectura del SHA del paso 1. Con la base activa, sigue en la misma consola sin despliegues simultáneos. Usa `InboundDemo__DominioCorreo=talveg.es` solo si coincide con el dominio original del lote. En otro caso, sustituye ese valor por el dominio original antes de ejecutar la orden. `Production` es el nombre interno del entorno. El fichero Compose y el de variables seleccionan staging. La orden toma el día actual de Madrid. Anota esa fecha: si hay que repetir la orden otro día, escribe la misma mientras siga entre hoy y nueve días después. Si la demo es otro día, sustituye el valor de `InboundDemo__FechaDemostracion` por la fecha elegida en formato `AAAA-MM-DD`, respetando los límites anteriores. *SIEMBRA-DEMO-INBOUND-STAGING-2026-11-18.md:18,25–33 · InboundDemoAdministrativa.cs:71–83,127–134,154–168,212,233–245,376–380 · InboundDemoSeeder.cs:942–945*

```bash
docker compose -f docker-compose.staging.yml --env-file .env.staging run --rm --no-deps -v /dev/shm/demo-inbound:/run/demo-inbound -e DatosPrueba__Activo=false -e DatosPrueba__Inbound__Activo=false -e InboundDemo__ConfirmarEntorno=Production -e InboundDemo__DominioCorreo=talveg.es -e InboundDemo__DirectorioCredenciales=/run/demo-inbound -e InboundDemo__FechaDemostracion="$(TZ=Europe/Madrid date +%F)" migrador --sembrar-demo-inbound; echo "salida=$?"
```

**Éxito.** Exige los cuatro Tenants, una Empresa propia del Tenant TCE, «seguro general sí» sin «sin reparación porque…», la línea Inbound vigente, «Autoverificación: el lote es el que la siembra declara.» y `salida=0`. Ante negativa, interrupción, discrepancias o salida distinta de cero, para. Puede haber escrituras parciales. Antes del primer ensayo, corrige la causa y repite con el mismo dominio. *RUNBOOK-DEMO-STAGING-2026-11-25.md:62–84 · Program.cs:1137–1162 · InboundDemoAdministrativa.cs:537–585,620–646*

**Sin deshacer automático.** Puede añadir la Empresa propia, declarar CIF de los Tenants TEC, reparar el requisito original del seguro y confirmar asignaciones. Conserva cuentas y fechas anteriores. También pone un PDF de prueba a los Documentos operativos sin archivo ni anonimizar del Tenant TEC Montajes Moncayo, aunque estén vencidos o se crearan a mano, y repasa las asignaciones Outbound de todos los Tenants, igual que cada despliegue. Nunca retires el lote. *InboundDemoSeeder.cs:509–558 · Program.cs:1555–1561* `--rm` solo retira el contenedor temporal. Solo Chris custodia `/dev/shm/demo-inbound/credenciales-demo-inbound-*.json` (0600) con las credenciales nuevas. Las anteriores corresponden a la entrega original. *InboundDemoAdministrativa.cs:53–55,247–266,273–297 · InboundDemoSeeder.cs:342–350,405–464 · RUNBOOK-DEMO-STAGING-2026-11-25.md:13–18*

## 4 · Verificar los accesos antes del ensayo

**Plataforma TALVEG.** **SIN COMPROBAR** · Identifica las dos cuentas existentes que serán A y B. La siembra Inbound no las crea. Ambas deben ser Actores de Plataforma TALVEG activos del mismo Tenant de origen, con escritura y segundo factor. Comprueba ambos accesos por separado. A verifica «Normal» en `/configuracion/plataforma`, administración global, pasos 3 y 4, destino HTTPS de staging y B en el selector. B abre 5 aunque falte la concesión. Si falla, para sin inicializar la plataforma. Solo consulta y cierra las sesiones. *GUION-REVISADO.md, sección A · ObtenerGestionAprovisionamientoQuery.cs:33–57 · InboundDemoAdministrativa.cs:139–141*

**Tenant TCE y Tenant TEC.** Usa T, G y M de la sección A. Las cuentas nuevas de T y M deben configurar el segundo factor en su primer acceso fuera de Development. T revisa `/usuarios` y comprueba que G figura activa con el rol «Gestor CAE». En `/inbound/contratos`, Montajes Moncayo debe estar vinculada en Zaragoza y sin vincular en el contrato indefinido de Teruel. G comprueba los contratos de Delta Sur, «Dar de alta», ambos Centros de Trabajo, Teruel sin plantilla y la cola del paso 25 disponible. No busques su Asignación de Cartera interna en «Asignar empresas». *InboundDemoSeeder.cs:284–317,332–340 · IdentitySeeder.cs:150–167 · Usuarios.razor.cs:1745–1773,1950–1962 · CatalogoIncorporacionCartera.cs:335–344 · ResponsabilidadInbound.cs:65–80*

**Documentos.** M, Administrador del Tenant TEC Montajes Moncayo, verifica «Concedida» y «Lee» en 14, y en Zaragoza el criterio «Cobertura mínima de 600.000 € por siniestro.», sin subir nada. En Seguridad Social, sin evidencia aceptada, M debe ver «Pendiente de subir», «Sin vigencia» y «Subir»: ahí no aparece el vencimiento. G lo coteja en «Documentos por validar» y en «Fechas» de la ficha. La orden de siembra acredita que el seguro es general del Tenant TEC. En el seguro genérico comprueba «Documento de prueba · demo». Consulta sus fechas en la aplicación. El PDF sembrado no las contiene. Para sustituirlo, debe haberse aplicado el rechazo del paso 23. Sigue el paso 26. Cada consulta de la cola intenta aplicar hasta 25 decisiones vencidas de la cartera, incluidas las de otras Gestoras CAE. Si M sigue sin ver el cambio, G vuelve a consultar la cola. El lote administrativo excluye los tipos de salud. *InboundDemoAdministrativa.cs:271,531–556 · RequerimientosTenantTecConBackend.cs:37–53,71 · InboundDemoPdf.cs:7–25 · InboundDemoSeeder.cs:580–595,835–836 · ServicioValidacionInboundConBackend.cs:115–128 · VeredictosInboundCommands.cs:410,430–462*

**PDF ficticios.** En el lote nuevo, la Empresa propia del Tenant TCE es Logística Delta Sur S.A. y el Cliente empresarial titular de los Centros de Trabajo es Centros Delta Sur S.A. Usa los cinco PDF de `salida/`. En el lote antiguo, el Cliente empresarial es Logística Delta Sur S.A. y la Empresa propia puede figurar como Logística Delta Sur, S.A., con coma. Usa `salida-lote-antiguo/` para `normas-acceso-teruel.pdf` y `seguro-rc.pdf`, y `salida/` para Seguridad Social y ambas versiones de altura. Coteja nombres y fechas antes de 18 y 23. Si algo difiere, para. *GUION-REVISADO.md, sección A y pasos 18, 23–28 · InboundDemoSeeder.cs:120–123,343–350 · generar_documentos_demo.py:16,98–109,139–156*

**Portería, antes de 32.** T, Administrador del Tenant TCE, reutiliza P. Si figura «Pendiente de activar» sin enlace vigente, «Más acciones» → «Editar» → «Generar enlace nuevo» → «Copiar enlace». Si falta, con correo cerrado la crea en `/usuarios` con «Control de acceso» → «Crear y enviar enlace» → «Copiar enlace». Entrega el enlace en privado y P activa su cuenta. T reabre `/usuarios` después de la activación. En «Asignar Centros», si Teruel ya está marcado, pulsa «Cancelar». Si falta, conserva los demás Centros, marca Teruel y pulsa «Guardar». P vuelve a abrir `/inbound/control-acceso` → «Mis Centros». Si falta Teruel, para. El complemento administrativo de credenciales solo asigna Zaragoza. Para deshacer el cambio de Centros, restaura la selección previa. El alta y la activación persisten. *GUION-REVISADO.md, pasos 32–33 · RUNBOOK-DEMO-STAGING-2026-11-25.md:141–148 · Usuarios.CentrosControlAcceso.cs:14–18 · AsignarCentrosControlAcceso.razor:87–102,143–150,211–226 · CredencialesDemoInboundAdministrativa.cs:597–608*

**Correo y recuperación.** Si hace falta correo real, repite el paso 2 antes de 32 y vuelve a `Cerrado` al terminar. La recuperación de contraseña encola el envío en segundo plano. La confirmación de pantalla no acredita la entrega. Con correo cerrado no dependas de ella. *OlvideContrasena.razor.cs:29–44 · RecuperacionContrasena.cs:130–144,160–172,191–211*

**La cola de validación escribe.** Al vencer «Deshacer», la decisión queda pendiente de aplicación. Cada consulta de la cola intenta aplicar hasta 25 decisiones vencidas de la cartera, incluidas las de otras Gestoras CAE. Si M sigue sin ver el cambio, G vuelve a consultar la cola. No la abras como simple consulta si alguien está ensayando. *VeredictosInboundCommands.cs:410,430–462*

**Al terminar el ensayo.** B cierra la Sesión Privilegiada. Cerrarla no retira la concesión del paso 4: A la retira en `/plataforma/conceder-aprovisionamiento` con «Revocar» → «Confirmar revocación», hasta ver «Se ha revocado la concesión.». El CIF acreditado permanece. Devuelve el correo a `Cerrado`, quita los destinatarios temporales, repite el relevo y comprueba que queda una sola ranura. Chris borra la copia previa y las credenciales temporales cuando ya no hagan falta. *ConcederAprovisionamiento.razor:98–115 · CerrarSesionPrivilegiadaCommand.cs:59–61*

**Solo para deshacer el despliegue.** Si Chris confirma que la imagen anterior admite el mismo esquema sin reescribir el historial, con correo cerrado puede recuperarla. Exige «VUELTA ATRÁS COMPLETADA» y salud correcta. Si se deniega, para. No revierte datos ni migraciones. *volver-atras.sh:5–34,149,206–261*

```bash
bash /opt/talveg/deploy/volver-atras.sh staging anterior
```
