using CaeManager.Application.Centros;
using CaeManager.Application.Common;
using System.Text.Json;
using CaeManager.Domain.Auditoria;
using CaeManager.Domain.ApiKeys;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Configuracion;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.DocumentosIa;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Integraciones;
using CaeManager.Domain.Plantillas;
using CaeManager.Domain.Subcontratas;
using CaeManager.Domain.Trabajadores;
using CaeManager.Domain.Visitas;
using CaeManager.Infrastructure.Identity;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace CaeManager.Infrastructure.Auditing;

/// <summary>
/// Registra en RegistroAuditoria cada alta/modificación/baja de una entidad
/// de dominio (ver Project-Hydra-Negocio/tecnico/ARCHITECTURE.md, "Auditoría y soft delete"), y también de
/// las cuatro entidades de Identity que dejan rastro de quién gestiona a
/// quién y de cómo se entra a una cuenta: <see cref="ApplicationUser"/> (alta,
/// edición, baja, activación/desactivación de una cuenta),
/// <see cref="IdentityUserRole{TKey}"/> (concesión y revocación de un rol — el
/// caso más grave, "quién hizo Administrador a quién", ver
/// Project-Hydra-Negocio/tecnico/CIERRE-TURNO-NOCTURNO-2026-09-18.md § 12), <see cref="IdentityUserLogin{TKey}"/>
/// (vinculación de un login externo/SSO) e <see cref="IdentityUserToken{TKey}"/>
/// (el secreto del segundo factor). Identity vive fuera del namespace
/// CaeManager.Domain (Infrastructure.Identity), así que estas cuatro entran
/// por una excepción explícita en vez de por el filtro de namespace — ver
/// <see cref="TiposDeIdentidadAuditados"/> y ConstruirRegistros. Enmascara antes de serializar las
/// propiedades de PropiedadesSensiblesPorTipo, que hoy cubre estas familias:
///
/// 1. Secretos cifrados por ValueConverter en CaeManagerDbContext
///    (CanalGestionDocumental, CredencialAccesoEmpresa,
///    CredencialAccesoSubcontrata, AccesoPlataformaCaeEmpresa,
///    CredencialIntegracion, CredencialConexionPlataformaCae, SuscripcionWebhook, LineaWhatsApp): nunca deben quedar en texto plano en el historial (ver
///    Project-Hydra-Negocio/tecnico/DATABASE.md). Esta lista debe crecer junto con cualquier propiedad
///    nueva que se cifre en reposo — el cifrado en la BD no protege el
///    historial de auditoría, que lee el valor plano directamente del
///    ChangeTracker antes de que el ValueConverter lo cifre.
/// 2. Contenido de Comunicaciones que la auditoría no necesita copiar
///    (Mensaje, AdjuntoMensaje) — ver el comentario de esas dos entradas.
/// 3. Datos personales de entidades hermanas del mensaje y contenido
///    derivado por IA a partir de él (ParticipanteConversacion,
///    ContactoWhatsApp, ClasificacionRelevanciaCae, SugerenciaGestionCorreo,
///    SugerenciaVisitaCorreo, Conversacion, NotaInternaConversacion,
///    AlertaCriticaConversacion, ContactoAgenda, DeteccionTrabajador,
///    ReclamacionDocumental) — DEC-37/38 extienden el criterio del punto 2:
///    ni el remitente en una fila distinta ni un resumen generado a partir
///    del correo quedan exentos por ello. Ver el comentario de esas entradas.
/// 4. Secretos de autenticación de <see cref="ApplicationUser"/>
///    (PasswordHash, SecurityStamp), de <see cref="IdentityUserToken{TKey}"/>
///    (Value — el secreto TOTP del segundo factor, y las claves de
///    recuperación) y de <see cref="IdentityUserLogin{TKey}"/> (ProviderKey —
///    el identificador de la cuenta en el proveedor externo, que
///    <c>cae_app_soporte</c> no puede leer en AspNetUserLogins desde la
///    migración SoporteSinLecturaDeUserLogins y que RegistrosAuditoria sí le
///    concede): Identity los guarda en la misma fila que los datos que
///    sí interesa auditar (rol, activación, nombre, qué proveedor y qué
///    token), así que no se puede excluir la entidad entera — solo estos
///    campos. Un registro de auditoría que copiara el secreto TOTP sería una
///    segunda vía de suplantar el segundo factor, legible por el rol
///    Administrador desde /auditoria. Los registros anteriores a este
///    enmascarado conservan el ProviderKey en claro: los datos históricos no
///    se reparan.
/// 5. Lo que el usuario tecleó en un listado (<see cref="FiltroGuardado"/>,
///    ValoresJson): los valores de un filtro guardado o de la vista recordada
///    pueden llevar la búsqueda libre — un nombre, un DNI. Ver el comentario
///    de esa entrada.
/// 6. La ficha de altas en plataforma de <see cref="Trabajador"/> (número de
///    afiliación a la Seguridad Social, nacionalidad, vínculo y permiso de
///    trabajo): se enmascaran en toda entrada de Trabajador, esté o no
///    anonimizado; el resto de sus datos personales solo al anonimizarlo
///    (punto 7). Ver el comentario de esa entrada.
/// 7. Los datos personales de un <see cref="Trabajador"/> al anonimizarlo
///    (decisión de Chris, 2026-10-15): la entrada que deja
///    <see cref="Trabajador.Anonimizar"/> no copia los valores anteriores de
///    <see cref="Trabajador.CamposDeDatosPersonales"/>, y en la misma
///    transacción <c>EjecucionPurgaService</c> llama a la función
///    <c>app_enmascarar_auditoria_de_trabajador_anonimizado</c>, que reescribe
///    con "***" esos mismos campos en las entradas anteriores de ese Trabajador.
///    Ver <see cref="EsAnonimizacionDeTrabajador"/>.
/// 8. Los datos personales de la ficha de <see cref="Empresa"/> 360: quién
///    firma los documentos y el nombre, el teléfono y el correo de los
///    contactos de la Organización SPA, de formación y del Técnico PRL. Se
///    enmascaran en toda entrada de Empresa. Ver el comentario de esa entrada.
/// 9. Los datos personales de la ficha de <see cref="Centro"/> 360: el nombre y
///    el teléfono del contacto de control de accesos y el nombre, el teléfono y
///    el correo del Técnico de prevención. Se enmascaran en toda entrada de
///    Centro. El horario de acceso y los indicadores de trabajos especiales no
///    son datos personales y quedan en claro. Ver el comentario de esa entrada.
/// 10. El contacto de la <see cref="Visita"/> 360: su nombre, su teléfono y su
///    correo, con el mismo criterio que la ficha de Centro 360 (punto 9). Se
///    enmascaran en toda entrada de Visita, también cuando se rellenan al
///    crearla copiando el contacto del Centro.
///    Igual el contacto de <see cref="CanalGestionDocumental"/>: su nombre y sus correos.
/// 11. El contacto de reclamación de una Delegación de Empresa (ver el
///    comentario de esa entrada).
/// 12. La foto del Trabajador en <see cref="VisitaTrabajador"/> (documento y
///    nombre mostrado, tomados al asignarlo): se enmascaran en toda entrada de
///    la asignación. Ver el comentario de esa entrada.
/// 13. El contacto de seguridad del Tenant beneficiario
///    (<see cref="CaeManager.Domain.Tenants.ContactoSeguridadTenant"/>): su nombre, su teléfono y
///    su correo, con el criterio del punto 10. Ver el comentario de esa entrada.
/// 14. La solicitud de un derecho del interesado
///    (<see cref="CaeManager.Domain.DerechosInteresado.SolicitudDerechoInteresado"/>, #2002): el nombre del
///    interesado, el Trabajador al que se refiere y los textos libres (descripción, motivo de prórroga,
///    resultado, motivo de denegación).
///    Ver el comentario de esa entrada.
/// 15. Lo que una entidad declara por sí misma con <see cref="IPropiedadesSensiblesAuditoria"/>, sin que este
///    interceptor nombre su tipo (ADR-013): hoy, la instantánea del Trabajador (nombre y documento, de otro Tenant) en la
///    credencial de acceso físico de Inbound, que <c>cae_app_soporte</c> no puede leer en su tabla y sí en RegistrosAuditoria;
///    la evidencia Inbound (nombre y documento del sujeto, conclusión de aptitud médica y motivo literal de rechazo, que
///    en una evidencia de salud puede describir datos de salud) y el mismo motivo literal en el veredicto previo a la
///    copia; los códigos de puesto, convenio, actividades y
///    riesgos del perfil del Trabajador de Inbound; el contacto de la Empresa contratista del contrato de acceso (nombre y
///    correo, B-06), que el Tenant TCE escribe en el alta, y las notas del contrato, sujetas a la política de «Nota interna»;
///    con el criterio DEC-38 del punto 3, el tipo que Vega escribe al leer un adjunto de entrada (lectura de Vega de
///    Comunicaciones, DN-K), texto de la IA sacado del contenido de un tercero;
///    y, con el criterio DEC-37 del mismo punto, el asunto y el teléfono de una conversación, el texto de una nota interna,
///    el fragmento que dispara una alerta crítica, la ficha de un contacto y el destinatario de una reclamación documental.
/// 16. El CIF o NIF del Tenant propietario (<see cref="CaeManager.Domain.Tenants.CifPropietarioTenant"/>, DN-1): su tabla
///    no la lee ningún rol de la aplicación y <c>RegistrosAuditoria</c> sí. Ver el comentario de esa entrada.
/// 17. La dirección de acceso a una plataforma (<see cref="DireccionesDeAccesoPorTipo"/>), solo cuando puede llevar credenciales
///    (<see cref="CredencialesEnUrl"/>: usuario:clave@, ?password=…). Se decide valor a valor, así que en una misma edición la
///    anterior puede salir enmascarada y la nueva en claro; una dirección limpia se sigue registrando.
/// </summary>
public class AuditoriaInterceptor(IActorAuditoria actorAuditoria) : SaveChangesInterceptor
{
    // Estado de cumplimiento materializado Inbound (IN-20a): proyección recalculable, no se audita. Se nombra por texto
    // para que el núcleo no dependa del módulo Inbound (Modulos-Nucleo-a-Inbound).
    private const string EspacioCumplimientoInbound = "CaeManager.Domain.Inbound.Cumplimiento";

    /// <summary>
    /// Las entidades de Identity que se auditan pese a vivir fuera del
    /// namespace de dominio, y el <c>EntidadTipo</c> en castellano con el que
    /// se archiva cada una. Es la ÚNICA fuente de ese conjunto: la usan
    /// <see cref="ConstruirRegistros"/> para decidir si una entrada entra,
    /// <see cref="ResolverTipoEId"/> para nombrarla, y el trinquete
    /// <c>EscritorasDeIdentitySinAuditarTests</c> para congelarla. Los
    /// nombres viven en <see cref="EntidadTipoAuditoria"/> (Domain) porque
    /// también los consumen <c>TenantSelladoInterceptor</c> y la pantalla
    /// /auditoria — ver el comentario de esa clase.
    ///
    /// <para>
    /// <b>Hueco declarado, no olvido: las bajas en cascada</b> (hallazgo de la
    /// revisión de Codex, misión N6/V4). Este interceptor solo ve lo que está
    /// en el <c>ChangeTracker</c>, y las tres tablas de relación cuelgan de
    /// <c>AspNetUsers</c> con <c>ON DELETE CASCADE</c> (migración
    /// <c>LineaBase</c>). Cuando algo borra una cuenta sin cargar antes sus
    /// roles, sus logins y sus tokens —hoy, <c>RetiradaTenantDemoService</c>—,
    /// PostgreSQL borra esas filas sin que EF llegue a verlas: queda auditada
    /// la baja de la cuenta ("Usuario / Eliminado") pero no la de cada fila
    /// dependiente. No lo abre este cambio: es el mismo hueco que tiene
    /// "RolDeUsuario" desde #704, y se acepta con el mismo criterio —
    /// desaparecen porque desapareció la cuenta, y esa sí deja rastro. Cerrarlo
    /// exigiría que quien borra cargue las dependientes, y eso es un cambio de
    /// ese servicio, no de este interceptor.
    /// </para>
    /// </summary>
    public static readonly IReadOnlyDictionary<Type, string> TiposDeIdentidadAuditados =
        new Dictionary<Type, string>
        {
            [typeof(ApplicationUser)] = EntidadTipoAuditoria.Usuario,
            [typeof(IdentityUserRole<Guid>)] = EntidadTipoAuditoria.RolDeUsuario,
            [typeof(IdentityUserLogin<Guid>)] = EntidadTipoAuditoria.LoginExterno,
            [typeof(IdentityUserToken<Guid>)] = EntidadTipoAuditoria.TokenDeUsuario,
        };

    /// <summary>
    /// La propiedad con la dirección de acceso de cada entidad que guarda una. No va en <see cref="PropiedadesSensiblesPorTipo"/>
    /// porque no es un secreto por sí misma: solo se enmascara el valor que puede llevar credenciales (punto 17).
    /// </summary>
    private static readonly Dictionary<Type, string> DireccionesDeAccesoPorTipo = new()
    {
        [typeof(CanalGestionDocumental)] = nameof(CanalGestionDocumental.UrlAcceso),
        [typeof(CredencialAccesoEmpresa)] = nameof(CredencialAccesoEmpresa.UrlAcceso),
        [typeof(CredencialAccesoSubcontrata)] = nameof(CredencialAccesoSubcontrata.UrlAcceso),
        [typeof(PlataformaCaeClienteEmpresarial)] = nameof(PlataformaCaeClienteEmpresarial.UrlPortal),
    };

    private static readonly Dictionary<Type, HashSet<string>> PropiedadesSensiblesPorTipo = new()
    {
        [typeof(CanalGestionDocumental)] =
            [nameof(CanalGestionDocumental.Usuario), nameof(CanalGestionDocumental.Contrasena), nameof(CanalGestionDocumental.EmailsDestinatarios), nameof(CanalGestionDocumental.NombreContacto)],
        [typeof(CredencialAccesoEmpresa)] = [nameof(CredencialAccesoEmpresa.Usuario), nameof(CredencialAccesoEmpresa.Contrasena)],
        [typeof(CredencialAccesoSubcontrata)] = [nameof(CredencialAccesoSubcontrata.Usuario), nameof(CredencialAccesoSubcontrata.Contrasena)],
        [typeof(AccesoPlataformaCaeEmpresa)] = [nameof(AccesoPlataformaCaeEmpresa.Usuario), nameof(AccesoPlataformaCaeEmpresa.Contrasena)],
        [typeof(CredencialIntegracion)] = [nameof(CredencialIntegracion.RefreshToken), nameof(CredencialIntegracion.AccessToken)],
        [typeof(CredencialConexionPlataformaCae)] = [nameof(CredencialConexionPlataformaCae.SecretoApi)],
        [typeof(SuscripcionWebhook)] = [nameof(SuscripcionWebhook.ClientState)],
        [typeof(LineaWhatsApp)] = [nameof(LineaWhatsApp.TokenAcceso)],
        // La contraseña del zip, protegida con Data Protection hasta que el fichero está cifrado, y la clave del
        // fichero en el almacén de exportaciones: ninguna de las dos se copia a la auditoría (#2008).
        [typeof(CaeManager.Domain.Exportacion.SolicitudExportacionCompleta)] =
        [
            nameof(CaeManager.Domain.Exportacion.SolicitudExportacionCompleta.ContrasenaProtegida),
            nameof(CaeManager.Domain.Exportacion.SolicitudExportacionCompleta.UbicacionFichero),
        ],

        // Columnas que cae_app_soporte no puede leer en su tabla (migraciones
        // SoporteSinLecturaDeCredenciales, SoporteSinColumnasSecretasRestantes,
        // SoporteSinCodigoSeguroDocumentosGenerados, SoporteSinJsonSensibles y
        // SoporteSinCodigoVerificacionNiPayloadWebhook; OWASP ASVS 4.0.3 V4.1.3 y
        // V2.10.4): sin esto, Soporte TALVEG las leería en RegistrosAuditoria, que sí
        // tiene concedido. HashClave es el SHA-256 de la clave de API; UltimoError, el
        // texto del proveedor al fallar; CodigoVerificacion, el código impreso en un
        // documento oficial; PayloadCrudo, el contenido del webhook, cifrado en su tabla
        // pero en claro al serializarlo aquí; CodigoSeguroVerificacion, el código impreso
        // en un documento generado; los JSON, los datos personales usados al generar o
        // leídos por la IA; y la solicitud de Microsoft 365 es una tabla entera retirada,
        // de la que aquí solo queda su Id y su Tenant.
        [typeof(ClaveApi)] = [nameof(ClaveApi.HashClave)],
        [typeof(ClaveIntegracionTenant)] = [nameof(ClaveIntegracionTenant.HashClave)],
        [typeof(ConexionIntegracion)] = [nameof(ConexionIntegracion.UltimoError)],
        [typeof(VerificacionDocumentoOficial)] =
            [nameof(VerificacionDocumentoOficial.CodigoVerificacion), nameof(VerificacionDocumentoOficial.HuellaOriginalSha256)],
        [typeof(EventoWebhook)] = [nameof(EventoWebhook.PayloadCrudo)],
        [typeof(DocumentoGenerado)] = [nameof(DocumentoGenerado.CodigoSeguroVerificacion), nameof(DocumentoGenerado.DatosUtilizadosJson)],
        [typeof(LoteGeneracionDocumento)] = [nameof(LoteGeneracionDocumento.ContextoJson)],
        [typeof(ExtraccionIaCache)] = [nameof(ExtraccionIaCache.ExtraccionJson)],
        [typeof(SolicitudConexionMicrosoft365)] =
        [
            nameof(SolicitudConexionMicrosoft365.UsuarioSolicitanteId),
            nameof(SolicitudConexionMicrosoft365.ClienteId),
            nameof(SolicitudConexionMicrosoft365.GestorPropietarioId),
            nameof(SolicitudConexionMicrosoft365.FechaExpiracionUtc),
        ],

        // DEC-9 (propietario, 2026-09-02): a diferencia de las entradas de
        // arriba, estas tres propiedades no son secretos cifrados en reposo —
        // son CONTENIDO. El rastro de auditoría existe para decir quién cambió
        // qué y cuándo, no para copiar el correo: cuerpo, remitente y nombre
        // del adjunto siguen viviendo en las filas Mensajes/AdjuntosMensaje,
        // así que enmascararlos aquí no quita ninguna capacidad forense. Lo
        // que sí quita es una segunda vía de lectura del buzón sin las puertas
        // de Comunicaciones: /auditoria la lee el rol Administrador, que no es
        // el rol con acceso a la bandeja, y CuerpoHtml puede llegar a 1 MiB
        // (Mensaje.LongitudMaximaCuerpoHtml) en cada alta de mensaje.
        // El identificador externo de WhatsApp y el error de entrega los escribe el
        // proveedor y pueden llevar el teléfono o el correo del contacto.
        [typeof(Mensaje)] =
        [
            nameof(Mensaje.CuerpoHtml), nameof(Mensaje.Remitente), nameof(Mensaje.MensajeExternoId), nameof(Mensaje.ErrorEntrega),
        ],
        [typeof(AdjuntoMensaje)] = [nameof(AdjuntoMensaje.NombreArchivo), nameof(AdjuntoMensaje.MotivoRechazo)],
        [typeof(RespuestaSugerida)] =
            [nameof(RespuestaSugerida.Texto), nameof(RespuestaSugerida.TextoHash), nameof(RespuestaSugerida.HuellaFuentesMacro)],

        // DEC-37/DEC-38 (propietario, 2026-09-02): extienden DEC-9 a las
        // entidades hermanas del mensaje y a su contenido derivado por IA.
        // DEC-37 — "No crear una excepción simplemente porque el PII esté en
        // una entidad hermana del mensaje": el email de un participante y el
        // teléfono/nombre de un contacto de WhatsApp identifican a una
        // persona igual que Mensaje.Remitente, aunque vivan en su propia
        // fila. DEC-38 — un resumen generado por IA a partir del correo
        // tampoco es "menos sensible que el contenido fuente" por el mero
        // hecho de ser derivado: sería una vía indirecta para reconstruirlo.
        // La auditoría conserva que cambió, quién y cuándo — nunca el texto
        // del resumen ni el valor de estos campos.
        [typeof(ParticipanteConversacion)] = [nameof(ParticipanteConversacion.Email)],
        [typeof(ContactoWhatsApp)] = [nameof(ContactoWhatsApp.Telefono), nameof(ContactoWhatsApp.Nombre)],
        [typeof(ClasificacionRelevanciaCae)] = [nameof(ClasificacionRelevanciaCae.Resumen)],
        [typeof(SugerenciaGestionCorreo)] = [nameof(SugerenciaGestionCorreo.Resumen)],
        [typeof(SugerenciaVisitaCorreo)] = [nameof(SugerenciaVisitaCorreo.Resumen)],

        // Mismo criterio que DEC-37 para el Trabajador leído en un Documento. El resto de filas con texto de una
        // conversación o con el contacto de una persona lo declaran ellas mismas (punto 15 del comentario de clase).
        // La fila de origen conserva el valor; el rastro, quién la cambió y cuándo.
        // AuditoriaDeComunicacionesEnmascaraContenidoTests obliga a decidir cada texto nuevo de Comunicaciones.
        [typeof(DeteccionTrabajador)] =
            [nameof(DeteccionTrabajador.Nombre), nameof(DeteccionTrabajador.Apellidos), nameof(DeteccionTrabajador.Dni)],

        // Punto 4 del comentario de clase: secretos de autenticación de
        // Identity. PasswordHash y SecurityStamp cambian en el mismo
        // SaveChanges que un alta de cuenta o un restablecimiento de
        // contraseña — el resto de la fila (rol, activación, nombre) sí
        // interesa auditar, así que se enmascaran los dos campos, no se
        // excluye la entidad.
        [typeof(ApplicationUser)] = [nameof(ApplicationUser.PasswordHash), nameof(ApplicationUser.SecurityStamp)],

        // Mismo punto 4: el VALOR del token es el secreto. En
        // AspNetUserTokens ese valor es, para el proveedor
        // "[AspNetUserStore]" / nombre "AuthenticatorKey", la clave TOTP en
        // claro (Identity no la cifra en reposo) — copiarla al historial la
        // pondría al alcance de /auditoria, que lee el rol Administrador. Lo
        // que SÍ queda es qué proveedor y qué token cambiaron, y en qué
        // cuenta, que es lo que el registro existe para responder. Las claves
        // de recuperación de dos factores comparten tabla y quedan
        // enmascaradas por el mismo camino.
        [typeof(IdentityUserToken<Guid>)] = [nameof(IdentityUserToken<Guid>.Value)],

        // Mismo punto 4: ProviderKey es el identificador estable de la persona en el proveedor
        // externo (el «oid»/«sub» de Entra ID o de Google). #1903 retiró su SELECT a
        // cae_app_soporte en AspNetUserLogins; sin esta entrada, Soporte TALVEG lo leería igual
        // en RegistrosAuditoria. Lo que SÍ queda es qué cuenta, qué LoginProvider y cuándo se
        // vinculó o desvinculó, que es lo que el registro existe para responder; el
        // identificador concreto sigue en la fila de AspNetUserLogins mientras exista.
        [typeof(IdentityUserLogin<Guid>)] = [nameof(IdentityUserLogin<Guid>.ProviderKey)],

        // Punto 5 del comentario de clase (revisión del 2026-10-10): mismo
        // criterio que DEC-9 — es CONTENIDO, no un secreto. ValoresJson lleva
        // lo que el usuario dejó puesto en un listado, y un filtro guardado
        // incluye la búsqueda libre: quien busca a un Trabajador por su DNI y
        // guarda el filtro dejaría ese DNI en datos antes/después, legible
        // desde /auditoria aunque el Trabajador se borre. El
        // rastro conserva quién guardó, cambió o borró qué filtro, de qué
        // pantalla y con qué nombre, y cuándo; los valores siguen en la fila
        // FiltrosGuardados mientras exista. La vista recordada no escribe la
        // búsqueda (VistaRecordadaDeListado), pero comparte fila y columna.
        [typeof(FiltroGuardado)] = [nameof(FiltroGuardado.ValoresJson)],

        // Punto 6 del comentario de clase (2026-10-15): la ficha de altas en
        // plataforma de Trabajador 360. El rastro conserva qué campo cambió,
        // quién y cuándo; nunca el número de afiliación ni el resto de la ficha.
        // Nombre, apellidos, DNI, correo, teléfono, fecha de nacimiento, puesto y
        // observaciones sí quedan en claro mientras el Trabajador conserva sus
        // datos; al anonimizarlo se enmascaran también en el historial (punto 7).
        [typeof(Trabajador)] =
        [
            nameof(Trabajador.NumeroAfiliacionSeguridadSocial), nameof(Trabajador.Nacionalidad),
            nameof(Trabajador.TipoVinculo), nameof(Trabajador.FechaAltaEmpresa), nameof(Trabajador.FechaBajaEmpresa),
            nameof(Trabajador.FiguraEnRnt), nameof(Trabajador.TipoPermisoTrabajo),
            nameof(Trabajador.CaducidadPermisoTrabajo), nameof(Trabajador.MotivoPermisoTrabajo),
        ],

        // Punto 8 del comentario de clase (2026-10-16): los datos personales de la
        // ficha de Empresa 360. El rastro conserva qué campo cambió, quién y cuándo;
        // nunca el nombre, el teléfono ni el correo de una persona de contacto. El
        // canal de firma, la custodia del sello, la modalidad preventiva y los
        // nombres de la Organización SPA y de la Mutua son datos de organizaciones
        // y quedan en claro.
        // Punto 9 del comentario de clase (2026-10-16): los datos personales de la
        // ficha de Centro 360, con el mismo criterio que los contactos de Empresa 360
        // (punto 8). El rastro conserva qué campo cambió, quién y cuándo; nunca el
        // nombre, el teléfono ni el correo de una persona de contacto.
        [typeof(Centro)] =
        [
            nameof(Centro.ControlAccesosNombre), nameof(Centro.ControlAccesosTelefono),
            nameof(Centro.TecnicoPrevencionNombre), nameof(Centro.TecnicoPrevencionTelefono), nameof(Centro.TecnicoPrevencionCorreo),
        ],
        // Punto 10 del comentario de clase (2026-10-17): el contacto de la Visita 360, con el
        // mismo criterio que la ficha de Centro 360 (punto 9). El rastro conserva qué campo
        // cambió, quién y cuándo; nunca el nombre, el teléfono ni el correo del contacto.
        [typeof(Visita)] =
        [
            nameof(Visita.ContactoNombre), nameof(Visita.ContactoTelefono), nameof(Visita.ContactoCorreo),
        ],
        // Punto 13 del comentario de clase (2026-10-27): el contacto de seguridad del Tenant
        // beneficiario, con el mismo criterio que el contacto de la Visita 360 (punto 10). El rastro
        // conserva el estado, quién lo propuso o lo resolvió y cuándo; nunca su nombre, su teléfono
        // ni su correo. app_resolver_contacto_seguridad tampoco los copia en su auditoría.
        [typeof(CaeManager.Domain.Tenants.ContactoSeguridadTenant)] =
        [
            nameof(CaeManager.Domain.Tenants.ContactoSeguridadTenant.Nombre),
            nameof(CaeManager.Domain.Tenants.ContactoSeguridadTenant.Telefono),
            nameof(CaeManager.Domain.Tenants.ContactoSeguridadTenant.Correo),
        ],
        // Punto 14 del comentario de clase (#2002): la solicitud de un derecho del interesado. El rastro conserva
        // el tipo de derecho, el canal, el estado, los plazos y quién dio cada paso y cuándo; nunca el nombre del
        // interesado, el Trabajador al que se refiere ni lo que escribió quien registró, prorrogó, resolvió o
        // denegó, que puede describir datos de salud, sindicales o de cualquier otra categoría. RegistrosAuditoria
        // la lee cae_app_soporte: sin TrabajadorId, Soporte TALVEG sabe que hubo una solicitud de tal tipo en el
        // Tenant, pero no de quién.
        [typeof(CaeManager.Domain.DerechosInteresado.SolicitudDerechoInteresado)] =
        [
            nameof(CaeManager.Domain.DerechosInteresado.SolicitudDerechoInteresado.NombreInteresado),
            nameof(CaeManager.Domain.DerechosInteresado.SolicitudDerechoInteresado.TrabajadorId),
            nameof(CaeManager.Domain.DerechosInteresado.SolicitudDerechoInteresado.Descripcion),
            nameof(CaeManager.Domain.DerechosInteresado.SolicitudDerechoInteresado.MotivoProrroga),
            nameof(CaeManager.Domain.DerechosInteresado.SolicitudDerechoInteresado.Resultado),
            nameof(CaeManager.Domain.DerechosInteresado.SolicitudDerechoInteresado.MotivoDenegacion),
        ],

        // #2009: la IP de quien aceptó el contrato es evidencia, no historial. La tabla de aceptaciones no la deja leer
        // a cae_app_soporte; su «Creado» en RegistrosAuditoria, que Soporte TALVEG sí lee, tampoco la copia.
        [typeof(CaeManager.Domain.Cumplimiento.AceptacionContractualTenant)] =
            [nameof(CaeManager.Domain.Cumplimiento.AceptacionContractualTenant.Ip)],

        // Punto 16 del comentario de clase (DN-1, 2026-12-05): el CIF o NIF del Tenant propietario. Ningún rol de la
        // aplicación lee CifsPropietarioTenant (el NIF de una persona física es un dato personal, DA-11), y
        // RegistrosAuditoria la leen cae_app_soporte, cae_app_aprovisionamiento, /auditoria y la exportación completa: sin
        // esta entrada, la declaración dejaría el CIF en claro en una tabla que sí leen. El rastro conserva qué Tenant lo
        // declaró, quién (el Actor real de la Sesión Privilegiada) y cuándo; nunca el valor.
        [typeof(CaeManager.Domain.Tenants.CifPropietarioTenant)] = [nameof(CaeManager.Domain.Tenants.CifPropietarioTenant.Cif)],

        // Punto 12: la foto del Trabajador en su asignación a una Visita (histórico congelado de la exportación de
        // extranjeros del mes, decisión de Chris, 2026-10-20) copia su documento y su nombre. Son datos personales que
        // ya están en el Trabajador; la auditoría de la asignación no necesita otra copia que la anonimización no alcance.
        [typeof(VisitaTrabajador)] =
        [
            nameof(VisitaTrabajador.DocumentoIdentidad), nameof(VisitaTrabajador.NombreMostrado),
        ],
        // Punto 11 (2026-10-18): el contacto de reclamación de una Delegación de Empresa, persona física de un tercero,
        // con el mismo criterio que la ficha de Empresa 360 (punto 8). Como su valor nunca llega al historial, no hace
        // falta enmascararlo a posteriori al anonimizar la Delegación.
        [typeof(DelegacionEmpresa)] = [.. DelegacionEmpresa.CamposDeDatosPersonales],
        [typeof(Empresa)] =
        [
            nameof(Empresa.FirmanteDocumentos),
            nameof(Empresa.ContactoSpaNombre), nameof(Empresa.ContactoSpaTelefono), nameof(Empresa.ContactoSpaCorreo),
            nameof(Empresa.ContactoFormacionNombre), nameof(Empresa.ContactoFormacionTelefono),
            nameof(Empresa.ContactoFormacionCorreo),
            nameof(Empresa.TecnicoPrlNombre), nameof(Empresa.TecnicoPrlTelefono), nameof(Empresa.TecnicoPrlCorreo),
        ]
    };

    /// <summary>
    /// Propiedades cuyo cambio, si es el ÚNICO en un <c>Modified</c>, no
    /// genera fila de auditoría — a diferencia de PropiedadesSensiblesPorTipo,
    /// que enmascara el VALOR pero deja la fila. Sin esta lista,
    /// <c>ActividadUsuarioService</c> escribiría un "Modificado" de
    /// <see cref="ApplicationUser"/> por cada usuario activo cada minuto
    /// (throttle de <c>ActividadUsuarioService.ThrottleEscritura</c>) — ruido
    /// que ahogaría el propio caso que esta auditoría existe para responder
    /// ("quién hizo Administrador a quién"). Si el campo silenciado cambia
    /// JUNTO con otro que no lo está, la fila se genera igual (con el
    /// silenciado incluido) — la exclusión es del disparo, no del campo.
    /// </summary>
    private static readonly Dictionary<Type, HashSet<string>> PropiedadesSilenciosasPorTipo = new()
    {
        [typeof(ApplicationUser)] = [nameof(ApplicationUser.UltimaActividadUtc), nameof(ApplicationUser.ConcurrencyStamp)],
        // RegistrarAsignacion solo renueva la Version (para que asignar y eliminar choquen): no es un cambio del catálogo.
        [typeof(DelegacionEmpresa)] = [nameof(DelegacionEmpresa.Version)],
        [typeof(OficioEmpresa)] = [nameof(OficioEmpresa.Version)],
    };

    /// <summary>
    /// Grupos de propiedades que se auditan enteros: en un <c>Modified</c> en el que cambia cualquiera de ellas, el
    /// registro lleva todas, aunque alguna conserve su valor. El sello del expediente de una Visita (D-4, #2005, Codex r3
    /// de la #2266) es uno: al reabrirlo, el «antes» tiene que conservar el sello retirado completo, y la atribución
    /// <c>SinUrgencia</c> de un sello no cambia al retirarlo (es también el valor sin sello), así que sin el grupo se
    /// quedaría fuera del registro.
    /// </summary>
    private static readonly Dictionary<Type, string[]> GruposAuditadosJuntosPorTipo = new()
    {
        [typeof(Visita)] =
        [
            nameof(Visita.FechaHoraExpedienteCompletoUtc), nameof(Visita.AntelacionNominalHoras),
            nameof(Visita.AntelacionEfectivaHoras), nameof(Visita.Tramo), nameof(Visita.Atribucion),
        ],
    };

    /// <summary>
    /// Punto 7 del comentario de clase. Los datos personales del Trabajador más
    /// los campos de la ficha que <see cref="PropiedadesSensiblesPorTipo"/> ya
    /// enmascara siempre: hoy coinciden, pero la unión evita que un campo
    /// sensible deje de enmascararse en la anonimización por no estar en la lista.
    /// </summary>
    private static readonly HashSet<string> CamposPersonalesDeTrabajador =
        [.. Trabajador.CamposDeDatosPersonales, .. PropiedadesSensiblesPorTipo[typeof(Trabajador)]];

    /// <summary>
    /// El guardado en el que <see cref="Trabajador.Anonimizar"/> vacía la fila:
    /// <c>AnonimizadoEnUtc</c> pasa de nulo a una fecha. Su entrada se escribe
    /// con los datos personales enmascarados en antes y después; queda qué
    /// campos cambiaron, quién y cuándo, nunca el valor que se suprimía.
    /// </summary>
    private static bool EsAnonimizacionDeTrabajador(EntityEntry entrada) =>
        entrada is { Entity: Trabajador, State: EntityState.Modified }
        && entrada.Property(nameof(Trabajador.AnonimizadoEnUtc)) is { IsModified: true, OriginalValue: null, CurrentValue: not null };

    public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData,
        InterceptionResult<int> result,
        CancellationToken cancellationToken = default)
    {
        if (eventData.Context is DbContext context)
        {
            var actor = await actorAuditoria.ObtenerAsync();
            var registros = ConstruirRegistros(context, actor);

            if (registros.Count > 0)
                context.Set<RegistroAuditoria>().AddRange(registros);
        }

        return await base.SavingChangesAsync(eventData, result, cancellationToken);
    }

    /// <summary>
    /// La vía síncrona también audita — este interceptor era el único de los
    /// tres sin este override, exactamente la clase de agujero por omisión
    /// que el hallazgo N-15 (Project-Hydra-Negocio/seguridad/INFORME-AUDITORIA-2.md) cerró en los otros dos:
    /// un SaveChanges() corriente guardaba sin dejar rastro de auditoría.
    /// Diferencia con TenantSelladoInterceptor: aquí el trabajo compartido
    /// necesita el usuario actual, cuyo contrato es asíncrono. Bloquear con
    /// GetResult() sobre un Task pendiente arriesga deadlock en el circuito
    /// Blazor, así que solo se aprovecha si ya está resuelto (el caso normal:
    /// los claims están cacheados) y si no, se audita sin autoría — un
    /// registro sin usuario es mejor que ningún registro, y es lo mismo que
    /// ya ocurre con los jobs de fondo.
    ///
    /// Lo que sí cambió: ese registro sin autoría se marca ahora con vía
    /// <c>Desconocida</c> en vez de pasar por un acceso normal anónimo. La
    /// diferencia importa cuando exista la impersonación — ADR-011 § 8.5
    /// exige que una sesión privilegiada no pueda auditarse sin actor, y para
    /// prohibirlo primero hay que poder distinguir "no lo sé" de "fue normal".
    /// </summary>
    public override InterceptionResult<int> SavingChanges(
        DbContextEventData eventData,
        InterceptionResult<int> result)
    {
        if (eventData.Context is DbContext context)
        {
            var actor = actorAuditoria.ObtenerSiYaEstaResuelto() ?? ActorAuditoria.SinResolver;
            var registros = ConstruirRegistros(context, actor);

            if (registros.Count > 0)
                context.Set<RegistroAuditoria>().AddRange(registros);
        }

        return base.SavingChanges(eventData, result);
    }

    private static List<RegistroAuditoria> ConstruirRegistros(DbContext context, ActorAuditoria actor)
    {
        var registros = new List<RegistroAuditoria>();
        // Quien actúa por Encargo de administración deja la vía del encargo en TODAS sus
        // escrituras en ese Tenant propietario, no solo en las que necesitaron el techo
        // subido (decisión D-8): la fila dice con qué cláusula administraba. El actor
        // real no cambia: es la persona del Operador CAE externo.
        var via = actor.EncargoAdministracionId is not null
            ? TipoViaAccesoAuditoria.EncargoAdministracion
            : (TipoViaAccesoAuditoria)actor.Via;
        var viaAccesoId = actor.EncargoAdministracionId ?? actor.ViaAccesoId;

        // Se resuelve UNA vez por SaveChanges, fuera del bucle: el tipo de actor
        // es del acto, no de cada entidad que el acto toque, y
        // ResolverTipoActor() lee un AsyncLocal. El cast entre los dos enums es
        // el mismo patrón que la vía de arriba (Domain no referencia
        // Application), y por eso los números de los dos espejos coinciden.
        var tipoActor = (TipoActorAuditoria)actor.ResolverTipoActor();
        var soloComparar = (context as Persistence.CaeManagerDbContext)?.VersionesQueSoloSeComparan;

        foreach (var entrada in context.ChangeTracker.Entries())
        {
            if (entrada.Entity is RegistroAuditoria) continue;

            // DEC-36 (REC-099): sin esta exclusión, insertar un
            // RegistroAccesoDocumentoSensible generaba TAMBIÉN una fila en
            // RegistroAuditoria ("Creado", con el mismo UsuarioId) — visible
            // en /auditoria por cualquier Administrador, sin pasar por
            // Policies.ConsultarAccesoDocumentosSensibles. No revela
            // DocumentoId/Sensibilidad (DatosDespues no se muestra en el
            // listado general), pero sí quién accedió a un documento
            // sensible y cuándo — justo lo que el permiso específico existe
            // para acotar. Codex lo detectó antes de abrir la PR.
            if (entrada.Entity is RegistroAccesoDocumentoSensible) continue;

            // Hueco 2 de Comunicaciones (2026-10-17): el historial de cambios de estado guarda el instante y NUNCA quién lo
            // hizo (no se fiscaliza al Gestor CAE). Sin esta exclusión, su alta generaría una fila «Creado» con el
            // UsuarioId del Gestor CAE y la transición entera, visible en /auditoria — el autor por la puerta de atrás.
            if (entrada.Entity is CambioEstadoConversacion) continue;

            // Inicios de sesión: el propio RegistroInicioSesion ya es el registro
            // de auditoría, con retención de 12 meses y su purga. Duplicarlo como
            // «Creado» en RegistroAuditoria (5 años) guardaría durante años
            // IP, ciudad, coordenadas y huella de dispositivo de cada
            // intento, y rompería la minimización del RGPD.
            if (entrada.Entity is CaeManager.Domain.Seguridad.RegistroInicioSesion) continue;

            // Sesiones de cookie: cada fila lleva el identificador de sesión que viaja en la cookie,
            // y copiarlo a RegistroAuditoria (5 años) lo dejaría fuera de la conservación de
            // 12 meses de SesionesUsuario. El inicio ya queda en RegistrosInicioSesion; la tabla
            // guarda ella misma cuándo se emitió y cuándo se revocó cada sesión. Por eso Sid no está en
            // PropiedadesSensiblesPorTipo: cae_app_soporte no puede leerlo (SoporteSinSidSesionUsuario,
            // OWASP ASVS 4.0.3 V4.1.3), y esta exclusión es lo que evita que lo lea en RegistrosAuditoria.
            if (entrada.Entity is CaeManager.Domain.Seguridad.SesionUsuario) continue;

            // Cada llamada a una plataforma CAE de terceros: el propio UsoConexionPlataformaCae ya es el
            // registro, y duplicarlo en RegistroAuditoria metería dos filas por llamada.
            if (entrada.Entity is UsoConexionPlataformaCae) continue;

            // Estado materializado: dato derivado que el recálculo rehace en la misma transacción que la acción. La acción
            // ya se audita; auditar además cada fila recalculada metería miles de «Creado» o «Modificado» por una sola
            // acción (una Empresa con 800 Centros) en una tabla que se conserva 5 años.
            if (entrada.Entity.GetType().Namespace == typeof(CaeManager.Domain.EstadoMaterializado.EstadoRequisito).Namespace
                || entrada.Entity.GetType().Namespace == EspacioCumplimientoInbound) continue;

            // Bandeja de salida (IN-41; diseño REC-022, D-4 opción a): por el mismo motivo. El hecho lo produce una acción
            // que ya se audita en su transacción; auditar además el evento copiaría su payload a una tabla de 5 años, y cada
            // reclamo, despacho o fallo del servicio de fondo metería filas «Modificado» sin valor. Las marcas de procesado
            // tampoco: el efecto del suscriptor se audita por sí mismo si es de dominio.
            if (entrada.Entity.GetType().Namespace == typeof(CaeManager.Domain.BandejaSalida.EventoBandejaSalida).Namespace) continue;

            var esDominio = entrada.Entity.GetType().Namespace?.StartsWith("CaeManager.Domain", StringComparison.Ordinal) == true;
            var esIdentidadAuditada = TiposDeIdentidadAuditados.ContainsKey(entrada.Entity.GetType());
            if (!esDominio && !esIdentidadAuditada) continue;

            // Consumir todas las marcas incluso sin cambios, para que ninguna etiquete el siguiente guardado.
            List<string>? accionesPropias = null;
            if (entrada.Entity is IAccionAuditoriaPropia propia)
                while (propia.ConsumirAccionAuditoria() is { } pendiente)
                    (accionesPropias ??= []).Add(pendiente);

            if (entrada.State is not (EntityState.Added or EntityState.Modified or EntityState.Deleted)) continue;

            var accion = entrada.State switch
            {
                EntityState.Added => "Creado",
                EntityState.Modified => "Modificado",
                EntityState.Deleted => "Eliminado",
                _ => "Desconocido"
            };

            // Acción de alta pedida por la entidad (p. ej. «CredencialEmitida»): solo sustituye al genérico «Creado», y la
            // decide el estado de la entidad, no una marca (IAccionAuditoriaAlta). La fila sigue siendo la del alta entera.
            if (entrada.State == EntityState.Added && (entrada.Entity as IAccionAuditoriaAlta)?.AccionAuditoriaAlta is { } accionAlta)
                accion = accionAlta;

            var (entidadTipo, entidadId) = ResolverTipoEId(entrada);
            var sensibles = EsAnonimizacionDeTrabajador(entrada)
                ? CamposPersonalesDeTrabajador
                : PropiedadesSensiblesPorTipo.GetValueOrDefault(entrada.Entity.GetType())
                  ?? (entrada.Entity as IPropiedadesSensiblesAuditoria)?.PropiedadesSensiblesAuditoria.ToHashSet();
            var direccionDeAcceso = DireccionesDeAccesoPorTipo.GetValueOrDefault(entrada.Entity.GetType());
            var silenciosas = PropiedadesSilenciosasPorTipo.GetValueOrDefault(entrada.Entity.GetType());

            // En Added/Deleted no hay "propiedad modificada" que distinguir —
            // se registra la fila entera. En Modified sí: filtrar a
            // p.IsModified evita duplicar en Antes/Después el resto de la
            // entidad (comentarios, PII, payloads) cuando solo cambió un
            // campo, y reduce a la mitad el tamaño de cada fila de auditoría
            // en el caso común de una edición puntual.
            var propiedades = entrada.State == EntityState.Modified
                ? entrada.Properties.Where(p => p.IsModified).ToList()
                : entrada.Properties.ToList();

            // Ver GruposAuditadosJuntosPorTipo: si cambia una propiedad del grupo, entran todas.
            if (entrada.State == EntityState.Modified
                && GruposAuditadosJuntosPorTipo.GetValueOrDefault(entrada.Entity.GetType()) is { } grupo
                && propiedades.Any(p => grupo.Contains(p.Metadata.Name)))
            {
                foreach (var nombre in grupo)
                    if (!propiedades.Any(p => p.Metadata.Name == nombre))
                        propiedades.Add(entrada.Property(nombre));
            }

            // Ver PropiedadesSilenciosasPorTipo: un Modified cuyo ÚNICO
            // cambio sea un campo silenciado no genera fila. Solo aplica a
            // Modified — un alta o una baja siempre se registra entera,
            // aunque el campo silenciado esté entre sus propiedades.
            if (entrada.State == EntityState.Modified && silenciosas is not null
                && propiedades.All(p => silenciosas.Contains(p.Metadata.Name)))
                continue;

            // Se pidió comparar la versión y nada más cambia: la entidad queda igual, lo que cambia está en otra tabla.
            // Si además cambió otra propiedad, la fila se genera entera.
            if (entrada.State == EntityState.Modified && soloComparar?.Contains(entrada.Entity) == true
                && propiedades.All(p => p.Metadata.Name == nameof(IVersionable.Version)))
                continue;

            string? datosAntes = entrada.State != EntityState.Added
                ? SerializarValores(propiedades, sensibles, direccionDeAcceso, usarValorOriginal: true)
                : null;

            // Cada reapertura acredita su motivo normalizado, incluso si coincide con el anterior.
            // Solo en el después de ese acto, nunca por el mero resello.
            if (entrada.State == EntityState.Modified && entrada.Entity is Visita
                && entrada.Property(nameof(Visita.ExpedienteReabiertoEnUtc)).IsModified
                && !entrada.Property(nameof(Visita.MotivoReaperturaExpediente)).IsModified)
                propiedades.Add(entrada.Property(nameof(Visita.MotivoReaperturaExpediente)));

            string? datosDespues = entrada.State != EntityState.Deleted
                ? SerializarValores(propiedades, sensibles, direccionDeAcceso, usarValorOriginal: false,
                    motivoEmision: entrada.State == EntityState.Added && entrada.Entity is ClaveApi clave ? clave.MotivoEmision : null)
                : null;

            // Las acciones encadenadas comparten el cambio persistido y el enmascarado. Sustituyen a «Modificado»,
            // sin perder la emisión si la credencial también se dio de alta en este guardado.
            if (entrada.State != EntityState.Modified || accionesPropias is null)
                Registrar(accion);
            if (accionesPropias is not null && (entrada.State == EntityState.Modified
                || (entrada.State == EntityState.Added && entrada.Entity is IAccionAuditoriaAlta)))
                foreach (var accionPropia in accionesPropias)
                    Registrar(accionPropia);

            void Registrar(string nombreAccion) => registros.Add(new RegistroAuditoria(
                entidadTipo, entidadId, nombreAccion, datosAntes, datosDespues,
                usuarioId: actor.UsuarioSimuladoId ?? actor.ActorRealUsuarioId,
                tipoActor: tipoActor,
                actorRealUsuarioId: actor.ActorRealUsuarioId,
                viaAcceso: via,
                viaAccesoId: viaAccesoId));
        }

        return registros;
    }

    /// <summary>
    /// El nombre de tipo y el Id bajo los que se archiva la fila. Las tres
    /// tablas de relación de Identity no tienen propiedad "Id" (su clave es
    /// compuesta: UserId+RoleId, LoginProvider+ProviderKey,
    /// UserId+LoginProvider+Name), así que el camino genérico
    /// (<c>entrada.Property("Id")</c>) lanzaría; en las tres se usa UserId
    /// como EntidadId — es "a quién le pasó esto", que es exactamente lo que
    /// estos registros existen para responder, y lo que la pantalla
    /// /auditoria resuelve a un nombre de cuenta. El nombre de tipo de las
    /// cuatro entidades de Identity se sustituye por uno en castellano (ver
    /// <see cref="TiposDeIdentidadAuditados"/>) en vez del nombre de clase de
    /// Identity — mismo criterio que el resto de EntidadTipo, que ya son
    /// nombres de dominio en castellano (Cliente, Empresa, Trabajador...).
    /// </summary>
    private static (string Tipo, Guid Id) ResolverTipoEId(EntityEntry entrada) => entrada.Entity switch
    {
        ApplicationUser usuario => (EntidadTipoAuditoria.Usuario, usuario.Id),
        IdentityUserRole<Guid> rol => (EntidadTipoAuditoria.RolDeUsuario, rol.UserId),
        IdentityUserLogin<Guid> login => (EntidadTipoAuditoria.LoginExterno, login.UserId),
        IdentityUserToken<Guid> token => (EntidadTipoAuditoria.TokenDeUsuario, token.UserId),
        // Su clave es el Tenant propietario (una fila por Tenant), sin propiedad «Id»: el registro de la declaración del
        // CIF queda a nombre de ese Tenant, con el CIF enmascarado en DatosDespues (entrada de CifPropietarioTenant en la
        // tabla de campos enmascarados, punto 16): el rastro dice qué Tenant, quién y cuándo, nunca el valor.
        CaeManager.Domain.Tenants.CifPropietarioTenant cif => (nameof(CaeManager.Domain.Tenants.CifPropietarioTenant), cif.TenantId),
        _ => (entrada.Entity.GetType().Name, entrada.Property("Id").CurrentValue as Guid? ?? Guid.Empty)
    };

    // DEUDA CONOCIDA, no olvido: los actos sobre los catálogos globales de
    // asignación operativa (Domain.Operaciones) se auditan aquí contra el
    // tenant que ITenantActual tenga resuelto, que en cuatro de los cinco
    // caminos NO es el del propietario de los datos — crear o revocar una
    // delegación se hace desde el tenant de la consultora o el de plataforma.
    // El resultado es que el cliente cuyo reparto se está tocando no ve el
    // acto en su propia auditoría, y ADR-011 § 5 dice que debería.
    //
    // No se arregla excluyéndolos de aquí: eso solo quita la fila del sitio
    // equivocado y deja el hueco igual. Hace falta escribirla contra el tenant
    // propietario con su propio ámbito explícito, y eso es un SaveChanges
    // aparte — el patrón de RegistroActividadSoporte. Va en su propio cambio,
    // con la pérdida de transaccionalidad que implica decidida a la vista.

    private static string SerializarValores(
        IEnumerable<PropertyEntry> propiedades, HashSet<string>? propiedadesSensibles, string? direccionDeAcceso,
        bool usarValorOriginal, string? motivoEmision = null)
    {
        var valores = propiedades.ToDictionary(p => p.Metadata.Name, p => ValorAuditable(p));

        object? ValorAuditable(PropertyEntry propiedad)
        {
            if (propiedadesSensibles?.Contains(propiedad.Metadata.Name) == true) return "***";
            var valor = usarValorOriginal ? propiedad.OriginalValue : propiedad.CurrentValue;
            return propiedad.Metadata.Name == direccionDeAcceso && CredencialesEnUrl.Contiene(valor as string) ? "***" : valor;
        }

        if (motivoEmision is not null) valores[nameof(ClaveApi.MotivoEmision)] = motivoEmision;
        return JsonSerializer.Serialize(valores);
    }
}
