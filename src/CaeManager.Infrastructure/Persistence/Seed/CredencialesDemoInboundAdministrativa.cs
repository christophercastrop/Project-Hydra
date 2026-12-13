using System.Security.Cryptography;
using System.Text.Json;
using CaeManager.Application.Common;
using CaeManager.Application.Documentos;
using CaeManager.Domain.Comercial;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.AccesoFisico;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.ControlAcceso;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.MultiTenancy;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace CaeManager.Infrastructure.Persistence.Seed;

/// <summary>
/// Lo que le falta al lote de staging de <see cref="InboundDemoAdministrativa"/> para el recorrido de portería de la demo
/// Inbound, y SOLO eso, como operación administrativa explícita en un servidor que arranca como <c>Production</c>. El lote
/// deja a propósito sin portería, evidencias ni credenciales a quien lo revisa pantalla a pantalla, y hoy ninguna pantalla
/// emite credenciales; este modo las añade encima, sin reescribir nada (decisión de Chris del 2026-11-24: «solo añadir»).
///
/// <list type="bullet">
/// <item>El Usuario de portería del Tenant TCE (rol «Control de acceso», términos aceptados) y su asignación al Centro de
/// Zaragoza. Su contraseña es aleatoria y solo va al fichero del directorio de credenciales (tmpfs): nunca a un registro ni a la
/// salida. Sin invitación ni correo.</item>
/// <item>Las evidencias Aceptadas de los requisitos que bloquean en ese Centro para Laura Gimeno Royo y Javier Lasheras Pina
/// (Tenant TEC Montajes Moncayo) y para su Empresa contratista, con la procedencia y la copia del archivo que les da el producto
/// (<c>RegistrarEvidenciaInboundCommand</c>): contrato Activo, lectura vigente del Tenant TCE (consentimiento, confirmación y asignación), Documento original, sus fechas
/// sin corregir, el PDF copiado al almacén del Tenant TCE y su SHA-256. Fuera del alcance literal del encargo (las pide la
/// emisión: sin una evidencia Aceptada no hay credencial).</item>
/// <item>La credencial de cada uno, por el método de dominio de <c>EmitirCredencialCommand</c> (<see cref="CredencialAcceso.Emitir"/>),
/// con su misma instantánea del sujeto (la de su evidencia Aceptada más reciente) y la misma fila de auditoría («Creado» del
/// interceptor, con la instantánea marcada como sensible).</item>
/// </list>
///
/// <para>
/// <b>Solo añadir.</b> Cada pieza se crea solo si no existe: la cuenta por su correo, la asignación por Usuario y Centro, la
/// evidencia por requisito y sujeto (o por contrato y Documento original, el índice único del producto) en cualquier estado, y
/// la credencial por Trabajador si no tiene una Emitida. Nada se actualiza ni se borra: una cuenta que ya existe no se toca (ni
/// su contraseña ni su rol, salvo completar el de una cuenta cortada sin ningún rol), y una segunda ejecución no escribe nada,
/// ni siquiera el fichero de credenciales. Lo que existe y no sirve al recorrido (otro rol, una evidencia Rechazada) no se
/// corrige: la autoverificación lo cuenta como discrepancia y el modo sale con 1.
/// </para>
///
/// <para>
/// <b>Falla cerrada, antes de escribir.</b> <see cref="ValidarPrecondiciones"/> no toca la base. Después, y todavía sin crear el
/// fichero, se niega si el Tenant TCE o el Tenant TEC del lote no existen con su marcador de demo (o un Tenant sin marcador lleva
/// su nombre), si la Gestora CAE del lote no está en el Tenant TCE con el dominio indicado (el dominio es el del lote), si la
/// cuenta de portería pertenece a otro Tenant o si falta una pieza del lote (contrato, Centro, consentimiento, confirmación, asignación, Trabajador,
/// Documento original o su PDF).
/// </para>
///
/// <para>
/// <b>Una sola identidad.</b> Todo va con el contexto de tráfico, bajo RLS y dentro del ámbito del Tenant que posee cada fila:
/// en el Tenant TEC solo se lee (el consentimiento, la confirmación, las asignaciones, los Trabajadores, los Documentos originales y sus PDF); todo lo que se escribe
/// es del Tenant TCE. No envía correo: no nombra el servicio de correo, ni un Command, ni la invitación (lo vigila
/// <c>CredencialesDemoInboundSoloDesdeElModoCliTests</c>), y solo se alcanza desde el modo <see cref="ArgumentoEmitir"/> de
/// <c>Program.cs</c>.
/// </para>
///
/// <para>
/// <b>Huecos declarados.</b> (1) La lectura de los originales no pasa por las funciones de lectura entre Tenants, así que no deja
/// la traza de <c>AccesosLecturaInbound</c> en el Tenant TEC (esas funciones toman el usuario del contexto firmado, que aquí no
/// hay). (2) Las evidencias y las credenciales llevan como autora a la Gestora CAE del lote, como en la siembra de Development;
/// la fila de auditoría no lleva actor, porque no hay sesión. (3) El certificado de la Seguridad Social del Tenant TEC venció
/// dentro de la tolerancia del requisito y no se corrige: con él, la Empresa contratista, y por tanto Laura, queda en
/// tolerancia. (4) La comprobación de las piezas de la lectura (contrato, participaciones, línea Inbound, consentimiento,
/// revocación, confirmación y asignaciones) va sin bloqueo de filas y fuera de cualquier transacción de escritura (el modo no
/// abre ninguna: cada guardado va por su cuenta): una revocación, una retirada o un cambio de contrato que llegue entre la
/// comprobación y la copia de los originales no se ve, y la copia sigue con la lectura que se comprobó.
/// </para>
/// </summary>
public static class CredencialesDemoInboundAdministrativa
{
    public const string ArgumentoEmitir = "--emitir-credenciales-demo-inbound";

    public const string Seccion = "InboundCredencialesDemo";
    public const string ClaveConfirmarEntorno = Seccion + ":ConfirmarEntorno";
    public const string ClaveDominioCorreo = Seccion + ":DominioCorreo";
    public const string ClaveDirectorioCredenciales = Seccion + ":DirectorioCredenciales";

    /// <summary>La parte local de la cuenta de portería: la misma que la de la siembra de Development.</summary>
    public static readonly string ParteLocalPorteria = AccesoFisicoDemoSeeder.EmailPorteriaTce.Split('@')[0];

    public const string NombrePorteria = "Portería Logística Delta Sur (Inbound demo)";

    public static string EmailPorteria(string dominio) => $"{ParteLocalPorteria}@{dominio}";

    private const string FormacionArt19 = "Formación PRL del puesto";
    private const string CorrienteSeguridadSocial = "Certificado de estar al corriente con la Seguridad Social";
    private const string SeguroResponsabilidadCivil = "Seguro de Responsabilidad Civil";

    /// <summary>Los dos Trabajadores del recorrido, en el orden de la siembra: Laura (índice 0) y Javier (índice 1).</summary>
    internal static readonly IReadOnlyList<(string Nombre, string Apellidos)> Trabajadores =
        [("Laura", "Gimeno Royo"), ("Javier", "Lasheras Pina")];

    /// <summary>
    /// Una evidencia que el recorrido necesita: el tipo de documento (el mismo nombre en los dos Tenants) y su sujeto, el
    /// Trabajador por su índice en <see cref="Trabajadores"/> o, con <c>null</c>, la Empresa contratista.
    /// </summary>
    internal sealed record EvidenciaRequerida(string Tipo, int? Trabajador);

    /// <summary>
    /// Los requisitos que bloquean el acceso al Centro de Zaragoza en el lote de staging (sin tipos de salud: el bloqueante es
    /// <see cref="InboundDemoSeeder.TipoTrabajosEnAltura"/>), para cada sujeto. La de Javier en altura venció hace un mes y su
    /// tipo no admite tolerancia que lo cubra: es la que le da rojo.
    /// </summary>
    internal static readonly IReadOnlyList<EvidenciaRequerida> EvidenciasDelRecorrido =
    [
        new(InboundDemoSeeder.TipoTrabajosEnAltura, 0),
        new(FormacionArt19, 0),
        new(InboundDemoSeeder.TipoTrabajosEnAltura, 1),
        new(FormacionArt19, 1),
        new(SeguroResponsabilidadCivil, null),
        new(CorrienteSeguridadSocial, null),
    ];

    public sealed record Opciones(string DominioCorreo, string DirectorioCredenciales, string EntornoConfirmado);

    /// <summary>Lo que se observa antes de escribir, por pieza.</summary>
    /// <param name="CuentaSinRoles">La cuenta existe y no tiene ningún rol (un alta cortada).</param>
    /// <param name="EvidenciasExistentes">Las requeridas que ya tienen una evidencia, en cualquier estado.</param>
    /// <param name="ConEvidenciaAceptada">Trabajadores con alguna evidencia Aceptada en el contrato.</param>
    /// <param name="ConCredencialEmitida">Trabajadores con una credencial Emitida en el Tenant TCE.</param>
    internal sealed record Observado(
        bool CuentaExiste, bool CuentaSinRoles, bool CuentaConTerminos, bool AsignacionExiste,
        IReadOnlySet<EvidenciaRequerida> EvidenciasExistentes, IReadOnlySet<int> ConEvidenciaAceptada,
        IReadOnlySet<int> ConCredencialEmitida);

    /// <summary>Lo que esta ejecución añade. Vacío en una segunda ejecución.</summary>
    internal sealed record Plan(
        bool CrearCuenta, bool AnadirRol, bool AceptarTerminos, bool AnadirAsignacion,
        IReadOnlyList<EvidenciaRequerida> Evidencias, IReadOnlyList<int> Credenciales)
    {
        public bool Vacio => !CrearCuenta && !AnadirRol && !AceptarTerminos && !AnadirAsignacion && Evidencias.Count == 0 && Credenciales.Count == 0;
    }

    /// <summary>Lo que quien lanza el modo puede ver y registrar: ningún dato secreto ni personal salvo el correo de la cuenta.</summary>
    /// <param name="FicheroCredenciales">Ruta del fichero, o <c>null</c> si la cuenta ya existía y no se ha creado ninguno.</param>
    /// <param name="Anadido">Una línea por pieza añadida, sin datos personales.</param>
    /// <param name="Discrepancias">Lo medido al terminar que no deja el recorrido como se declara. Vacía si cuadra.</param>
    public sealed record Resultado(
        string EmailPorteria, bool ContrasenaEntregada, string? FicheroCredenciales,
        IReadOnlyList<string> Anadido, IReadOnlyList<string> Medido, IReadOnlyList<string> Discrepancias)
    {
        public bool Escribio => Anadido.Count > 0;
    }

    public static Opciones LeerOpciones(IConfiguration configuration) => new(
        configuration[ClaveDominioCorreo] ?? string.Empty,
        configuration[ClaveDirectorioCredenciales] ?? string.Empty,
        configuration[ClaveConfirmarEntorno] ?? string.Empty);

    // ── Precondiciones (antes de escribir nada) ─────────────────────────────

    /// <summary>
    /// Todo lo que se puede comprobar sin tocar la base, con las reglas de <see cref="InboundDemoAdministrativa.ValidarPrecondiciones"/>.
    /// Lanza <see cref="InvalidOperationException"/> con el motivo exacto.
    /// </summary>
    /// <param name="informacionDeMontajes">Contenido de <c>/proc/self/mountinfo</c> (parámetro para poder probarlo).</param>
    public static void ValidarPrecondiciones(
        IConfiguration configuration, IHostEnvironment entorno, Opciones opciones,
        string? informacionDeMontajes, bool esLinux, UnixFileMode? modoDelDirectorio)
    {
        if (!string.Equals(opciones.EntornoConfirmado, entorno.EnvironmentName, StringComparison.Ordinal))
            throw new InvalidOperationException(
                $"{ClaveConfirmarEntorno} debe ser exactamente el entorno en el que se ejecuta ('{entorno.EnvironmentName}'), " +
                $"y es '{opciones.EntornoConfirmado}': se pide para que quien lanza la operación diga a mano contra qué base de datos va a escribir.");

        if (configuration.GetValue<bool>("DatosPrueba:Activo")
            || configuration.GetValue<bool>(InboundDemoSeeder.ClaveConfiguracion)
            || configuration.GetValue<bool>(AccesoFisicoDemoSeeder.ClaveConfiguracion))
            throw new InvalidOperationException(
                $"Con DatosPrueba:Activo, {InboundDemoSeeder.ClaveConfiguracion} o {AccesoFisicoDemoSeeder.ClaveConfiguracion} activos la " +
                "siembra local escribiría con la contraseña compartida de la demo (CredencialesDemo). Esta operación no se mezcla con ella: " +
                "desactívalos para esta ejecución.");

        try
        {
            SiembraDemoDireccionAdministrativa.ValidarDominio(opciones.DominioCorreo);
            SiembraDemoDireccionAdministrativa.ValidarDirectorioDeSalida(
                opciones.DirectorioCredenciales, informacionDeMontajes, esLinux, modoDelDirectorio);
        }
        // Sin la excepción original como causa: es un rechazo previsto y su mensaje se imprime tal cual, con la clave de este modo.
        catch (InvalidOperationException ex)
        {
            throw new InvalidOperationException(ex.Message
                .Replace(SiembraDemoDireccionAdministrativa.ClaveDominioCorreo, ClaveDominioCorreo, StringComparison.Ordinal)
                .Replace(SiembraDemoDireccionAdministrativa.ClaveDirectorioCredenciales, ClaveDirectorioCredenciales, StringComparison.Ordinal));
        }
    }

    // ── Plan (sin base: lo que se añade a partir de lo observado) ───────────

    /// <summary>
    /// Qué añadir. La cuenta, si no existe; su rol y sus términos, solo con la cuenta nueva o con una cortada sin ningún rol (la
    /// interfaz mantiene siempre uno, así que uno que alguien haya cambiado no se toca); la asignación, si falta; cada evidencia
    /// requerida que no tenga ninguna; y la credencial de cada Trabajador sin una Emitida que tenga, o vaya a tener, una
    /// evidencia Aceptada (sin ella el producto no la emite).
    /// </summary>
    internal static Plan Planificar(Observado observado)
    {
        var completarCuenta = !observado.CuentaExiste || observado.CuentaSinRoles;
        var evidencias = EvidenciasDelRecorrido.Where(e => !observado.EvidenciasExistentes.Contains(e)).ToList();
        var credenciales = Enumerable.Range(0, Trabajadores.Count)
            .Where(i => !observado.ConCredencialEmitida.Contains(i)
                        && (observado.ConEvidenciaAceptada.Contains(i) || evidencias.Any(e => e.Trabajador == i)))
            .ToList();

        return new Plan(
            CrearCuenta: !observado.CuentaExiste,
            AnadirRol: completarCuenta,
            AceptarTerminos: completarCuenta && !observado.CuentaConTerminos,
            AnadirAsignacion: !observado.AsignacionExiste,
            evidencias, credenciales);
    }

    // ── Escritura ───────────────────────────────────────────────────────────

    /// <summary>La entrada del modo de CLI: resuelve sus piezas del ámbito que le pasa <c>Program.cs</c>.</summary>
    public static async Task<Resultado> EmitirAsync(
        IServiceProvider servicios, IConfiguration configuration, IHostEnvironment entorno, Opciones opciones, ILogger logger,
        CancellationToken cancellationToken = default)
    {
        var dbContext = servicios.GetRequiredService<CaeManagerDbContext>();
        var userManager = servicios.GetRequiredService<UserManager<ApplicationUser>>();
        var almacen = servicios.GetRequiredService<IFileStorageService>();

        var esLinux = OperatingSystem.IsLinux();
        ValidarPrecondiciones(
            configuration, entorno, opciones,
            esLinux ? await File.ReadAllTextAsync("/proc/self/mountinfo", cancellationToken) : null,
            esLinux, esLinux && Directory.Exists(opciones.DirectorioCredenciales) ? File.GetUnixFileMode(opciones.DirectorioCredenciales) : null);

        return await EjecutarAsync(dbContext, userManager, almacen, entorno, opciones, DiaDeNegocio.Hoy(), logger, cancellationToken);
    }

    /// <summary>El original del Tenant TEC que cita una evidencia: su Documento, sus fechas y su PDF.</summary>
    private sealed record Original(Guid DocumentoId, DateOnly Emision, DateOnly? Vencimiento, string? ArchivoUrl);

    /// <summary>
    /// Las piezas de la lectura de B-09a2 que viven en el Tenant TEC, salvo la Empresa propia y los tipos: su consentimiento único
    /// sin revocar, ninguna revocación sin restablecer de la lectura de <paramref name="tceId"/>, la confirmación vigente (no
    /// sustituida) de ese Tenant TCE en estado Confirmado y, como resultado, los Trabajadores con una asignación vigente y
    /// Confirmada por el Tenant TCE al contrato y a su Centro actual (C4 desde las asignaciones confirmables: una pendiente o
    /// rechazada no da lectura). Si falta una de las tres primeras, se niega con <see cref="InvalidOperationException"/>
    /// antes de escribir nada. Se llama dentro del <see cref="AmbitoTenantExplicito"/> del Tenant TEC (solo lee); la comparten
    /// este modo y <see cref="AccesoFisicoDemoSeeder"/>, que registran evidencias leyendo los originales del Tenant TEC.
    /// </summary>
    internal static async Task<HashSet<Guid>> TrabajadoresConLecturaAsync(
        CaeManagerDbContext dbContext, Guid tceId, Guid contratoId, Guid centroContratoId, CancellationToken cancellationToken)
    {
        var consentimientos = await dbContext.ConsentimientosLecturaDocumental
            .CountAsync(c => c.RevocadoEnUtc == null, cancellationToken);
        if (consentimientos != 1)
            throw new InvalidOperationException(
                $"El Tenant TEC no tiene un único consentimiento de lectura sin revocar (medido: {consentimientos}). No se escribe nada.");

        var revocado = await dbContext.RevocacionesLecturaTenantTce
            .AnyAsync(r => r.TenantTceId == tceId && r.RestablecidaEnUtc == null, cancellationToken);
        if (revocado)
            throw new InvalidOperationException(
                "El Tenant TEC tiene revocada, sin restablecer, la lectura del Tenant TCE: el producto no dejaría leer sus documentos. No se escribe nada.");

        var confirmado = await dbContext.ConfirmacionesTenantTce
            .AnyAsync(c => c.TenantTceId == tceId && c.SustituidaEnUtc == null && c.Estado == EstadoConfirmacionTenantTce.Confirmado,
                cancellationToken);
        if (!confirmado)
            throw new InvalidOperationException(
                "El Tenant TEC no tiene la confirmación vigente del Tenant TCE en estado Confirmado. No se escribe nada.");

        return (await dbContext.AsignacionesTrabajadorContratoAcceso
                .Where(a => a.TenantTceId == tceId && a.ContratoAccesoId == contratoId && a.CentroId == centroContratoId
                            && a.RetiradaEnUtc == null && a.Estado == EstadoAsignacionTrabajadorContrato.Confirmada)
                .Select(a => a.TrabajadorId)
                .ToListAsync(cancellationToken))
            .ToHashSet();
    }

    /// <summary>
    /// El trabajo, DESPUÉS de <see cref="ValidarPrecondiciones"/> (que depende del sistema operativo y de <c>/proc</c>).
    /// </summary>
    /// <param name="hoy">El día de negocio, con el que se juzga la vigencia de los documentos originales.</param>
    internal static async Task<Resultado> EjecutarAsync(
        CaeManagerDbContext dbContext, UserManager<ApplicationUser> userManager, IFileStorageService almacen,
        IHostEnvironment entorno, Opciones opciones, DateOnly hoy, ILogger logger, CancellationToken cancellationToken)
    {
        var emailPorteria = EmailPorteria(opciones.DominioCorreo);

        // ── El lote: los dos Tenants con su marcador ─────────────────────────────────────────────────────────────
        await InboundDemoSeeder.RechazarNombresOcupadosPorUnTenantSinMarcadorAsync(dbContext, cancellationToken);
        var tenants = await dbContext.Tenants
            .Where(t => (t.Nombre == InboundDemoSeeder.NombreTenantTce || t.Nombre == InboundDemoSeeder.NombreTenantMoncayo)
                        && t.DatosDemoCompletadosEnUtc != null)
            .ToDictionaryAsync(t => t.Nombre, t => t.Id, cancellationToken);
        if (!tenants.TryGetValue(InboundDemoSeeder.NombreTenantTce, out var tceId)
            || !tenants.TryGetValue(InboundDemoSeeder.NombreTenantMoncayo, out var tecId))
            throw new InvalidOperationException(
                $"El lote Inbound no está sembrado entero: faltan el Tenant TCE «{InboundDemoSeeder.NombreTenantTce}» o el Tenant TEC " +
                $"«{InboundDemoSeeder.NombreTenantMoncayo}» con su marcador de demo. Se siembra antes con {InboundDemoAdministrativa.ArgumentoSembrar}. " +
                "No se escribe nada.");

        // La cuenta de portería, si existe, es del Tenant TCE: si no, podría ser una cuenta real y no se toca.
        ApplicationUser? porteria;
        using (AmbitoIdentificacionSinTenant.Abrir())
            porteria = await userManager.FindByEmailAsync(emailPorteria);
        if (porteria is not null && porteria.TenantId != tceId)
            throw new InvalidOperationException(
                $"Ya existe una cuenta {emailPorteria} que NO pertenece al Tenant TCE del lote: podría ser una cuenta real. No se escribe nada.");

        // ── Tenant TCE: la Gestora CAE (el dominio es el del lote), el contrato, el Centro, los tipos y lo ya añadido ──
        ApplicationUser gestora;
        Guid contratoId, empresaContratistaId, zaragozaId, centroContratoId;
        EvidenciaInbound.Sujeto empresa;
        Dictionary<string, (Guid Id, bool SoloConclusion)> tiposTce;
        List<(Guid TipoId, Guid? TrabajadorId, Guid DocumentoId, bool Aceptada)> evidenciasTce;
        HashSet<Guid> conCredencialEmitida;
        bool cuentaSinRoles = false, cuentaConTerminos = false, asignacionExiste = false;
        using (AmbitoTenantExplicito.Establecer(tceId))
        {
            var emailGestora = InboundDemoAdministrativa.CuentasDe(opciones.DominioCorreo).GestoraTce;
            gestora = await userManager.FindByEmailAsync(emailGestora) is { } g && g.TenantId == tceId
                ? g
                : throw new InvalidOperationException(
                    $"La Gestora CAE del lote ({emailGestora}) no está en el Tenant TCE: {ClaveDominioCorreo} = '{opciones.DominioCorreo}' " +
                    "tiene que ser el dominio con el que se sembró el lote. No se escribe nada.");

            var contrato = await dbContext.ContratosAcceso
                .Where(c => c.Notas == InboundDemoSeeder.Contratos.MoncayoActivo && c.TenantContratistaId == tecId
                            && c.Estado == EstadoContratoAcceso.Activo && c.FechaCierreReal == null)
                .Select(c => new { c.Id, c.EmpresaContratistaId, c.CentroId })
                .ToListAsync(cancellationToken);
            if (contrato.Count != 1)
                throw new InvalidOperationException(
                    $"El Tenant TCE no tiene un único contrato de acceso Activo con «{InboundDemoSeeder.NombreTenantMoncayo}» (medido: {contrato.Count}). " +
                    "No se escribe nada.");
            (contratoId, empresaContratistaId, centroContratoId) = (contrato[0].Id, contrato[0].EmpresaContratistaId, contrato[0].CentroId);

            // Las piezas de app_inbound_lectura_del_contrato que viven en el Tenant TCE (su auxiliar
            // app_inbound_tenant_contratista_del_contrato): el contrato vigente hoy, las participaciones vigentes vinculadas
            // apuntan a un solo Tenant TEC, el del lote, y la línea Inbound vigente del Tenant TCE.
            var idContrato = contratoId;
            if (!await dbContext.ContratosAcceso.Where(c => c.Id == idContrato).AnyAsync(ContratoAcceso.EstaVigenteEn(hoy), cancellationToken))
                throw new InvalidOperationException(
                    $"El contrato de acceso con «{InboundDemoSeeder.NombreTenantMoncayo}» no está vigente hoy ({hoy:yyyy-MM-dd}): " +
                    "el producto no dejaría leer los documentos del Tenant TEC. No se escribe nada.");
            var tenantsVinculados = (await dbContext.ParticipacionesContratoAcceso
                    .Where(p => p.ContratoAccesoId == idContrato && p.TenantContratistaId != null)
                    .ToListAsync(cancellationToken))
                .Where(p => p.VigenteEn(hoy))
                .Select(p => p.TenantContratistaId!.Value)
                .Distinct()
                .ToList();
            if (tenantsVinculados.Count != 1 || tenantsVinculados[0] != tecId)
                throw new InvalidOperationException(
                    $"El contrato de acceso no tiene hoy una participación vigente vinculada solo al Tenant TEC «{InboundDemoSeeder.NombreTenantMoncayo}» " +
                    $"(Tenants vinculados medidos: {tenantsVinculados.Count}): el producto no dejaría leer sus documentos. No se escribe nada.");
            var ahoraLinea = DateTime.UtcNow;
            if (!await dbContext.ProductosContratados.AnyAsync(
                    p => p.TenantId == tceId && p.Linea == LineaProductoContratado.Inbound && p.Estado == EstadoProductoContratado.Vigente
                         && !p.EstaEliminado && p.VigenteDesdeUtc <= ahoraLinea,
                    cancellationToken))
                throw new InvalidOperationException(
                    "El Tenant TCE no tiene la línea Inbound vigente: el producto no le dejaría leer los documentos del Tenant TEC. No se escribe nada.");

            // La Empresa contratista con la que el Tenant TCE la representa en el contrato (su Empresa contraparte local), como en
            // el producto: no una FK hacia el otro Tenant. Se lee aquí para que su falta niegue antes de escribir.
            var empresas = await dbContext.Empresas
                .Where(e => e.Id == empresaContratistaId)
                .Select(e => new EvidenciaInbound.Sujeto(null, e.RazonSocial, e.Cif))
                .ToListAsync(cancellationToken);
            if (empresas.Count != 1)
                throw new InvalidOperationException("El Tenant TCE no tiene la Empresa contratista del contrato del recorrido. No se escribe nada.");
            empresa = empresas[0];

            zaragozaId = await dbContext.Centros.Where(c => c.Nombre == InboundDemoSeeder.CentroZaragoza).Select(c => c.Id).SingleOrDefaultAsync(cancellationToken);
            if (zaragozaId == Guid.Empty)
                throw new InvalidOperationException($"El Tenant TCE no tiene el Centro «{InboundDemoSeeder.CentroZaragoza}». No se escribe nada.");

            var nombresTipos = EvidenciasDelRecorrido.Select(e => e.Tipo).Distinct().ToList();
            tiposTce = await dbContext.TiposDocumento
                .Where(t => nombresTipos.Contains(t.Nombre) && !t.Archivado)
                .ToDictionaryAsync(t => t.Nombre, t => (t.Id, t.SoloConclusionAptitud), cancellationToken);
            if (nombresTipos.FirstOrDefault(n => !tiposTce.ContainsKey(n)) is { } tipoQueFalta)
                throw new InvalidOperationException($"El catálogo del Tenant TCE no tiene el tipo «{tipoQueFalta}». No se escribe nada.");
            if (tiposTce.Values.Any(t => t.SoloConclusion))
                throw new InvalidOperationException(
                    "Un tipo del recorrido es de solo conclusión de aptitud: el lote no es el de staging (sin tipos de salud). No se escribe nada.");

            evidenciasTce = (await dbContext.EvidenciasInbound
                    .Where(e => e.ContratoAccesoId == contratoId)
                    .Select(e => new { e.TipoDocumentoId, e.TrabajadorOrigenId, e.DocumentoOrigenId, e.Estado })
                    .ToListAsync(cancellationToken))
                .Select(e => (e.TipoDocumentoId, e.TrabajadorOrigenId, e.DocumentoOrigenId, e.Estado == EstadoEvidenciaInbound.Aceptada))
                .ToList();
            conCredencialEmitida = (await dbContext.CredencialesAcceso
                    .Where(c => c.TenantOrigenId == tecId && c.Estado == EstadoCredencialAcceso.Emitida)
                    .Select(c => c.TrabajadorOrigenId)
                    .ToListAsync(cancellationToken))
                .ToHashSet();

            if (porteria is not null)
            {
                cuentaSinRoles = (await userManager.GetRolesAsync(porteria)).Count == 0;
                cuentaConTerminos = await dbContext.AceptacionesTerminos.AnyAsync(a => a.UsuarioId == porteria.Id, cancellationToken);
                asignacionExiste = await dbContext.UsuariosControlAccesoCentro.AnyAsync(
                    a => a.UsuarioId == porteria.Id && a.CentroId == zaragozaId, cancellationToken);
            }

            dbContext.ChangeTracker.Clear();
        }

        // ── Tenant TEC (solo lectura): el consentimiento, la confirmación y las asignaciones, Laura y Javier y los originales ──
        var trabajadorIds = new Guid[Trabajadores.Count];
        var sujetos = new EvidenciaInbound.Sujeto[Trabajadores.Count];
        var originales = new Dictionary<EvidenciaRequerida, Original>();
        using (AmbitoTenantExplicito.Establecer(tecId))
        {
            // La lectura del producto desde B-09a2 (app_inbound_lectura_del_contrato y app_inbound_documentos_del_contrato) exige
            // todas estas piezas, y el modo, que copia los documentos, también; si falta una, falla antes de escribir nada:
            //   1. en el Tenant TCE (arriba): el contrato vigente hoy (Activo o Finalizado, empezado, sin pasar su fin ni su cierre
            //      real), las participaciones vigentes vinculadas apuntan a un solo Tenant TEC, el del lote, y la línea
            //      Inbound vigente del Tenant TCE;
            //   2. el consentimiento único del Tenant TEC sin revocar;
            //   3. ninguna revocación de lectura sin restablecer de ese Tenant TEC a este Tenant TCE;
            //   4. la confirmación vigente (no sustituida) del Tenant TCE en estado Confirmado;
            //   5. la asignación vigente y Confirmada por el Tenant TCE de cada Trabajador al contrato y a su Centro actual, con
            //      el Trabajador no eliminado ni anonimizado; para los documentos de Empresa, una única Empresa propia del Tenant
            //      TEC; y ningún tipo de salud que no sea solo conclusión de aptitud.
            // Las piezas 2 a 4 y el alcance de la 5 (las asignaciones vigentes y Confirmadas del contrato en su Centro actual); después, la
            // Empresa propia única del Tenant TEC y ningún tipo de salud que no sea solo conclusión de aptitud.
            var autorizados = await TrabajadoresConLecturaAsync(dbContext, tceId, contratoId, centroContratoId, cancellationToken);
            var propias = await dbContext.Empresas
                .Where(e => e.EsPropia && !e.EstaEliminado)
                .Select(e => e.Id)
                .ToListAsync(cancellationToken);
            if (propias.Count != 1)
                throw new InvalidOperationException(
                    $"El Tenant TEC no tiene una única Empresa propia (medido: {propias.Count}): el producto no le dejaría leer sus documentos de Empresa. No se escribe nada.");
            var empresaPropiaId = propias[0];

            var indiceTec = InboundDemoSeeder.TenantsTec.Single(t => t.NombreTenant == InboundDemoSeeder.NombreTenantMoncayo).Indice;
            for (var i = 0; i < Trabajadores.Count; i++)
            {
                // El DNI es el de la siembra (InboundDemoSeeder: 63_100_000 + índice del Tenant TEC * 10 + índice), y el nombre se
                // comprueba: un Trabajador con ese DNI y otro nombre no es el del lote.
                var dni = DatosPruebaSeeder.GenerarDniValido(63_100_000 + indiceTec * 10 + i);
                var (nombre, apellidos) = Trabajadores[i];
                var trabajador = await dbContext.Trabajadores
                    .Where(t => t.Dni == dni && t.Nombre == nombre && t.Apellidos == apellidos && !t.EstaEliminado && t.AnonimizadoEnUtc == null)
                    .Select(t => new { t.Id, t.Nombre, t.Apellidos, t.Dni })
                    .ToListAsync(cancellationToken);
                if (trabajador.Count != 1)
                    throw new InvalidOperationException(
                        $"El Tenant TEC no tiene al Trabajador {i + 1} del recorrido con los datos de la siembra (medido: {trabajador.Count}). No se escribe nada.");
                if (!autorizados.Contains(trabajador[0].Id))
                    throw new InvalidOperationException(
                        $"El Trabajador {i + 1} del recorrido no tiene una asignación vigente y Confirmada al contrato y a su Centro en el Tenant TEC: el producto no dejaría leer sus documentos. No se escribe nada.");
                trabajadorIds[i] = trabajador[0].Id;
                // El sujeto como lo arma el producto: «Nombre Apellidos» y el documento de identidad de la ficha del Tenant TEC.
                sujetos[i] = new EvidenciaInbound.Sujeto(trabajador[0].Id, $"{trabajador[0].Nombre} {trabajador[0].Apellidos}".Trim(), trabajador[0].Dni);
            }

            // Un tipo de salud no se lee; uno de solo conclusión de aptitud se lee pero su PDF nunca se copia (el producto
            // registra solo la conclusión), así que el modo, que copia el PDF, no lo toma como original.
            var tiposTec = await dbContext.TiposDocumento
                .Where(t => t.Sensibilidad != SensibilidadDocumental.CategoriaEspecialSalud && !t.SoloConclusionAptitud)
                .ToDictionaryAsync(t => t.Id, t => t.Nombre, cancellationToken);
            var documentos = await dbContext.Documentos
                .Operativos()
                .Where(d => d.AnonimizadoEnUtc == null)
                .Where(d => (d.TrabajadorId != null && trabajadorIds.Contains(d.TrabajadorId.Value)) || (d.TrabajadorId == null && d.EmpresaId == empresaPropiaId))
                .Select(d => new
                {
                    d.Id,
                    d.TipoDocumentoId,
                    d.TrabajadorId,
                    d.FechaEmision,
                    d.FechaVencimiento,
                    d.ArchivoUrl,
                    d.EstadoVigencia,
                    d.CreadoEnUtc,
                    d.EsRenuncia,
                })
                .ToListAsync(cancellationToken);

            foreach (var requerida in EvidenciasDelRecorrido)
            {
                Guid? trabajadorId = requerida.Trabajador is { } i ? trabajadorIds[i] : null;
                // Si hubiera más de uno, el documento efectivo del par (tipo + sujeto) por el punto único del producto: el mismo
                // que el Tenant TEC ve como vigente en sus requerimientos.
                var original = DocumentoEfectivo.Ordenar(
                        documentos.Where(d => tiposTec.GetValueOrDefault(d.TipoDocumentoId) == requerida.Tipo && d.TrabajadorId == trabajadorId),
                        d => d.EstadoVigencia, d => d.FechaVencimiento, d => d.FechaEmision, d => d.CreadoEnUtc, d => d.Id,
                        d => d.EsRenuncia, hoy)
                    .FirstOrDefault();
                if (original is not null)
                    originales[requerida] = new Original(original.Id, original.FechaEmision, original.FechaVencimiento, original.ArchivoUrl);
            }

            dbContext.ChangeTracker.Clear();
        }

        // ── Lo observado y el plan ──────────────────────────────────────────────────────────────────────────────
        bool Existe(EvidenciaRequerida requerida)
        {
            var tipoId = tiposTce[requerida.Tipo].Id;
            Guid? trabajadorId = requerida.Trabajador is { } i ? trabajadorIds[i] : null;
            return evidenciasTce.Any(e => (e.TipoId == tipoId && e.TrabajadorId == trabajadorId)
                                          || (originales.TryGetValue(requerida, out var o) && e.DocumentoId == o.DocumentoId));
        }

        var observado = new Observado(
            CuentaExiste: porteria is not null, cuentaSinRoles, cuentaConTerminos, asignacionExiste,
            EvidenciasDelRecorrido.Where(Existe).ToHashSet(),
            Enumerable.Range(0, Trabajadores.Count).Where(i => evidenciasTce.Any(e => e.Aceptada && e.TrabajadorId == trabajadorIds[i])).ToHashSet(),
            Enumerable.Range(0, Trabajadores.Count).Where(i => conCredencialEmitida.Contains(trabajadorIds[i])).ToHashSet());
        var plan = Planificar(observado);

        // Cada evidencia que se va a añadir necesita su original con su PDF: si falta, se niega antes de escribir nada.
        foreach (var requerida in plan.Evidencias)
            if (!originales.TryGetValue(requerida, out var original) || string.IsNullOrEmpty(original.ArchivoUrl))
                throw new InvalidOperationException(
                    $"Al Tenant TEC le falta el Documento original «{requerida.Tipo}» ({DescribirSujeto(requerida)}) o su PDF de prueba: " +
                    "el producto no registra una evidencia sin archivo. No se escribe nada.");

        // Los PDF se leen ya, en el Tenant TEC y todavía sin crear el fichero: uno que falte en el almacén niega la operación antes
        // de escribir nada.
        var contenidos = new Dictionary<EvidenciaRequerida, byte[]>();
        if (plan.Evidencias.Count > 0)
            using (AmbitoTenantExplicito.Establecer(tecId))
                foreach (var requerida in plan.Evidencias)
                {
                    await using var flujo = await almacen.AbrirAsync(originales[requerida].ArchivoUrl!, cancellationToken);
                    using var memoria = new MemoryStream();
                    await flujo.CopyToAsync(memoria, cancellationToken);
                    contenidos[requerida] = memoria.ToArray();
                }

        var anadido = new List<string>();
        string? rutaFichero = null;

        // ── La cuenta de portería: el fichero, con su contraseña, ANTES de crear la cuenta ───────────────────────────
        if (plan.CrearCuenta)
        {
            var contrasena = SiembraDemoDireccionAdministrativa.GenerarContrasena();
            rutaFichero = Path.Combine(opciones.DirectorioCredenciales, $"credenciales-demo-inbound-porteria-{DateTime.UtcNow:yyyyMMddTHHmmssfffZ}.json");
            var opcionesDeFichero = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            // Windows no admite modos Unix: solo se usa en máquinas de desarrollo; el servidor es Linux (ValidarPrecondiciones lo exige).
            if (!OperatingSystem.IsWindows())
                opcionesDeFichero.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            await using (var fichero = new FileStream(rutaFichero, opcionesDeFichero))
                await EscribirCredencialesAsync(fichero, entorno.EnvironmentName, emailPorteria, contrasena, cancellationToken);

            // El alta entera va dentro del ámbito: UserManager.CreateAsync también escribe la auditoría del Tenant.
            using (AmbitoTenantExplicito.Establecer(tceId))
            {
                var nueva = new ApplicationUser
                {
                    UserName = emailPorteria,
                    Email = emailPorteria,
                    NombreCompleto = NombrePorteria,
                    EmailConfirmed = true,
                    DebeCambiarContrasena = false,
                    TenantId = tceId,
                };
                var alta = await userManager.CreateAsync(nueva, contrasena);
                if (!alta.Succeeded)
                    throw new InvalidOperationException(
                        "No se pudo crear la cuenta de portería: " + string.Join(", ", alta.Errors.Select(e => e.Description)));
                porteria = nueva;
            }

            anadido.Add("cuenta de portería del Tenant TCE");
        }

        using (AmbitoTenantExplicito.Establecer(tceId))
        {
            // Los términos antes que el rol: una cuenta cortada se reconoce por no tener ningún rol, así que el rol es lo último del
            // alta y una ejecución interrumpida antes de él la completa entera al repetirse.
            if (plan.AceptarTerminos)
            {
                await AceptacionTerminosSeedHelper.AceptarParaUsuarioDeSemillaAsync(dbContext, porteria!.Id, cancellationToken);
                anadido.Add("aceptación de términos de la cuenta de portería");
            }

            if (plan.AnadirRol)
            {
                var conRol = await userManager.AddToRoleAsync(porteria!, Roles.ControlAcceso);
                if (!conRol.Succeeded)
                    throw new InvalidOperationException(
                        "No se pudo asignar el rol de control de acceso a la cuenta de portería: " + string.Join(", ", conRol.Errors.Select(e => e.Description)));
                anadido.Add($"rol {Roles.ControlAcceso} de la cuenta de portería");
            }

            if (plan.AnadirAsignacion)
            {
                dbContext.UsuariosControlAccesoCentro.Add(new UsuarioControlAccesoCentro(porteria!.Id, zaragozaId));
                await dbContext.SaveChangesAsync(cancellationToken);
                anadido.Add("asignación de la cuenta de portería al Centro de Zaragoza");
            }

            dbContext.ChangeTracker.Clear();
        }

        // ── Las evidencias: el PDF del original, ya leído en el Tenant TEC, se copia al almacén del Tenant TCE ──────
        if (plan.Evidencias.Count > 0)
        {
            var copias = new List<(EvidenciaRequerida Requerida, string Copia, string Huella)>();
            try
            {
                using (AmbitoTenantExplicito.Establecer(tceId))
                {
                    foreach (var requerida in plan.Evidencias)
                    {
                        var contenido = contenidos[requerida];
                        var huella = Convert.ToHexString(SHA256.HashData(contenido)).ToLowerInvariant();
                        using var flujo = new MemoryStream(contenido, writable: false);
                        copias.Add((requerida, await almacen.GuardarAsync(flujo, Path.GetFileName(originales[requerida].ArchivoUrl!), cancellationToken), huella));
                    }

                    var ahora = DateTime.UtcNow;
                    foreach (var (requerida, copia, huella) in copias)
                    {
                        var original = originales[requerida];
                        var sujeto = requerida.Trabajador is { } i ? sujetos[i] : empresa;
                        dbContext.EvidenciasInbound.Add(EvidenciaInbound.Registrar(
                            // El amparo que guarda la evidencia es el id del propio contrato, como en el producto desde B-09a2.
                            new EvidenciaInbound.Procedencia(contratoId, tecId, original.DocumentoId, AutorizacionId: contratoId),
                            tiposTce[requerida.Tipo].Id, sujeto, original.Emision, original.Vencimiento,
                            soloConclusionAptitud: false, conclusion: null, new EvidenciaInbound.ArchivoCopiado(copia, huella),
                            gestora.Id, ahora));
                    }

                    await dbContext.SaveChangesAsync(cancellationToken);
                    dbContext.ChangeTracker.Clear();
                }
            }
            catch
            {
                // Sin fila que la referencie, cada copia sería un binario huérfano con datos del Tenant TEC: se borran, como en el
                // producto, con CancellationToken.None. Un borrado que falla se registra con su excepción, como en el producto, y no
                // tapa el error original.
                using (AmbitoTenantExplicito.Establecer(tceId))
                    foreach (var (_, copia, _) in copias)
                        try { await almacen.EliminarAsync(copia, CancellationToken.None); }
                        catch (Exception errorAlEliminar) { logger.LogError(errorAlEliminar, "No se pudo eliminar la copia de una evidencia que no llegó a guardarse."); }
                throw;
            }

            anadido.AddRange(plan.Evidencias.Select(e => $"evidencia Aceptada «{e.Tipo}» ({DescribirSujeto(e)})"));
        }

        // ── Las credenciales, por el método de dominio y con la instantánea que tomaría el producto ─────────────────
        if (plan.Credenciales.Count > 0)
            using (AmbitoTenantExplicito.Establecer(tceId))
            {
                var ahora = DateTime.UtcNow;
                foreach (var i in plan.Credenciales)
                {
                    var trabajadorId = trabajadorIds[i];
                    // La de SujetoAcreditable: la evidencia Aceptada más reciente del Trabajador en el contrato Activo.
                    var evidencia = await dbContext.EvidenciasInbound
                        .Where(e => e.Estado == EstadoEvidenciaInbound.Aceptada && e.TenantOrigenId == tecId
                                    && e.TrabajadorOrigenId == trabajadorId && e.ContratoAccesoId == contratoId)
                        .OrderByDescending(e => e.ValidadaEnUtc).ThenBy(e => e.Id)
                        .Select(e => new { e.SujetoNombre, e.SujetoDocumentoIdentidad })
                        .FirstOrDefaultAsync(cancellationToken);
                    if (evidencia is null)
                        continue; // Sin evidencia Aceptada el producto no la emite; la autoverificación lo cuenta.

                    // La de EmitirCredencialCommand: tras una revocada o caducada, la serie siguiente a la más alta que tuvo.
                    var serieAnterior = await dbContext.CredencialesAcceso
                        .Where(c => c.TenantOrigenId == tecId && c.TrabajadorOrigenId == trabajadorId)
                        .MaxAsync(c => (int?)c.Serie, cancellationToken);
                    dbContext.CredencialesAcceso.Add(CredencialAcceso.Emitir(
                        new CredencialAcceso.Sujeto(tecId, trabajadorId, evidencia.SujetoNombre, evidencia.SujetoDocumentoIdentidad),
                        gestora.Id, ahora, serieAnterior));
                    anadido.Add($"credencial del Trabajador {i + 1} del recorrido");
                }

                await dbContext.SaveChangesAsync(cancellationToken);
                dbContext.ChangeTracker.Clear();
            }

        var (medido, discrepancias) = await MedirAsync(
            dbContext, userManager, emailPorteria, tceId, tecId, contratoId, zaragozaId, trabajadorIds,
            EvidenciasDelRecorrido.ToDictionary(e => e, e => tiposTce[e.Tipo].Id), cancellationToken);

        // Solo recuentos: ni el correo, ni nombres, ni la contraseña.
        logger.LogInformation(
            "Credenciales de la demo Inbound en {Entorno}: {Anadido} piezas añadidas, {Discrepancias} discrepancias.",
            entorno.EnvironmentName, anadido.Count, discrepancias.Count);

        return new Resultado(emailPorteria, plan.CrearCuenta, rutaFichero, anadido, medido, discrepancias);
    }

    private static string DescribirSujeto(EvidenciaRequerida requerida) =>
        requerida.Trabajador is { } i ? $"Trabajador {i + 1} del recorrido" : "Empresa contratista";

    private static async Task EscribirCredencialesAsync(
        FileStream fichero, string entorno, string email, string contrasena, CancellationToken cancellationToken)
    {
        var contenido = new
        {
            aviso = "FICHERO TEMPORAL con contraseñas en claro: entregar y destruir inmediatamente; no copiar, no respaldar.",
            entorno,
            generadoEnUtc = DateTime.UtcNow,
            cuentas = new[] { new { email, rol = Roles.ControlAcceso, tenant = InboundDemoSeeder.NombreTenantTce, contrasena } },
        };

        await JsonSerializer.SerializeAsync(fichero, contenido, new JsonSerializerOptions { WriteIndented = true }, cancellationToken);
        await fichero.FlushAsync(cancellationToken);
    }

    // ── Autoverificación ────────────────────────────────────────────────────

    /// <summary>
    /// Mide, con el contexto de tráfico y en el ámbito del Tenant TCE, lo que el recorrido necesita: la cuenta con su rol, su
    /// asignación, una evidencia Aceptada por requisito y sujeto y una credencial Emitida por Trabajador.
    /// </summary>
    private static async Task<(IReadOnlyList<string> Medido, IReadOnlyList<string> Discrepancias)> MedirAsync(
        CaeManagerDbContext dbContext, UserManager<ApplicationUser> userManager, string emailPorteria, Guid tceId, Guid tecId,
        Guid contratoId, Guid zaragozaId, IReadOnlyList<Guid> trabajadorIds, IReadOnlyDictionary<EvidenciaRequerida, Guid> tipos,
        CancellationToken cancellationToken)
    {
        var discrepancias = new List<string>();
        int aceptadas = 0, credenciales = 0;
        using (AmbitoTenantExplicito.Establecer(tceId))
        {
            var porteria = await userManager.FindByEmailAsync(emailPorteria);
            if (porteria is null || porteria.TenantId != tceId)
                discrepancias.Add("la cuenta de portería no existe en el Tenant TCE");
            else
            {
                if (!await userManager.IsInRoleAsync(porteria, Roles.ControlAcceso))
                    discrepancias.Add($"la cuenta de portería no tiene el rol {Roles.ControlAcceso} (ya existía con otro: no se cambia)");
                if (!await dbContext.AceptacionesTerminos.AnyAsync(a => a.UsuarioId == porteria.Id, cancellationToken))
                    discrepancias.Add("la cuenta de portería no tiene los términos aceptados (ya existía con un rol: no se completan)");
                if (!await dbContext.UsuariosControlAccesoCentro.AnyAsync(a => a.UsuarioId == porteria.Id && a.CentroId == zaragozaId, cancellationToken))
                    discrepancias.Add("la cuenta de portería no está asignada al Centro de Zaragoza");
            }

            var evidencias = await dbContext.EvidenciasInbound
                .Where(e => e.ContratoAccesoId == contratoId && e.Estado == EstadoEvidenciaInbound.Aceptada)
                .Select(e => new { e.TipoDocumentoId, e.TrabajadorOrigenId })
                .ToListAsync(cancellationToken);
            foreach (var (requerida, tipoId) in tipos)
            {
                Guid? trabajadorId = requerida.Trabajador is { } i ? trabajadorIds[i] : null;
                if (evidencias.Any(e => e.TipoDocumentoId == tipoId && e.TrabajadorOrigenId == trabajadorId)) aceptadas++;
                else discrepancias.Add($"sin evidencia Aceptada «{requerida.Tipo}» ({DescribirSujeto(requerida)})");
            }

            var emitidas = await dbContext.CredencialesAcceso
                .Where(c => c.TenantOrigenId == tecId && c.Estado == EstadoCredencialAcceso.Emitida)
                .Select(c => c.TrabajadorOrigenId)
                .ToListAsync(cancellationToken);
            for (var i = 0; i < trabajadorIds.Count; i++)
                if (emitidas.Contains(trabajadorIds[i])) credenciales++;
                else discrepancias.Add($"sin credencial Emitida del Trabajador {i + 1} del recorrido");

            dbContext.ChangeTracker.Clear();
        }

        var medido = new List<string>
        {
            $"  Tenant TCE «{InboundDemoSeeder.NombreTenantTce}»: evidencias Aceptadas del recorrido {aceptadas} de {tipos.Count}, " +
            $"credenciales Emitidas {credenciales} de {trabajadorIds.Count}.",
        };
        return (medido, discrepancias);
    }

    // ── Salida ──────────────────────────────────────────────────────────────

    /// <summary>
    /// Escribe lo añadido, la cuenta, el fichero y lo medido, y —si el recorrido no cuadra— cada discrepancia. Devuelve el código
    /// de salida del modo: 0 si cuadra, 1 si no. Nunca escribe una contraseña: no la tiene.
    /// </summary>
    public static int Informar(Resultado resultado, string nombreDelEntorno, TextWriter salida, TextWriter errores)
    {
        if (resultado.Escribio)
        {
            salida.WriteLine($"Credenciales de la demo Inbound en {nombreDelEntorno}: {resultado.Anadido.Count} piezas añadidas, ninguna fila modificada.");
            foreach (var linea in resultado.Anadido)
                salida.WriteLine($"  + {linea}");
        }
        else
        {
            salida.WriteLine($"Credenciales de la demo Inbound en {nombreDelEntorno}: ya estaba todo y esta ejecución no ha escrito datos.");
        }

        salida.WriteLine(
            $"  Cuenta {resultado.EmailPorteria}  {Roles.ControlAcceso}  en «{InboundDemoSeeder.NombreTenantTce}»  " +
            $"contraseña en el fichero: {(resultado.ContrasenaEntregada ? "sí" : "no (ya existía)")}");
        salida.WriteLine(resultado.FicheroCredenciales is { } fichero
            ? $"Credenciales: {fichero} (entregar y destruir)."
            : "Credenciales: sin fichero nuevo (la cuenta ya existía; su contraseña está en el fichero de la ejecución que la creó).");

        salida.WriteLine("Medido:");
        foreach (var linea in resultado.Medido)
            salida.WriteLine(linea);

        if (resultado.Discrepancias.Count == 0)
        {
            salida.WriteLine("Autoverificación: portería, evidencias y credenciales del recorrido presentes.");
            return 0;
        }

        errores.WriteLine($"Autoverificación FALLIDA: el recorrido de portería no está completo ({resultado.Discrepancias.Count} discrepancias).");
        foreach (var discrepancia in resultado.Discrepancias)
            errores.WriteLine($" - {discrepancia}");
        return 1;
    }

    /// <summary>
    /// Lo que el modo escribe por la salida de error cuando no termina: el tipo y el mensaje (la regla de
    /// <see cref="InboundDemoAdministrativa.Motivo"/>), nunca la traza ni los datos de la excepción.
    /// </summary>
    public static string MensajeDeInterrupcion(Exception excepcion) =>
        $"Emisión de las credenciales de la demo Inbound interrumpida: {InboundDemoAdministrativa.Motivo(excepcion)}{Environment.NewLine}" +
        "Solo añade: corregida la causa, se reanuda repitiendo la orden, que no repite lo ya añadido. Si ya se había creado un " +
        "fichero de credenciales, se conserva: la contraseña de la cuenta de portería solo está en el de la ejecución que la creó.";
}
