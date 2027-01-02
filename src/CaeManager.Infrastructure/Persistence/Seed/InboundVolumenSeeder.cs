using System.Security.Cryptography;
using System.Text;
using CaeManager.Application.Common;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Domain.Subcontratas;
using CaeManager.Domain.Tenants;
using CaeManager.Domain.Trabajadores;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Operaciones;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Aprovisionamiento = CaeManager.Infrastructure.Persistence.Seed.DelegacionDemoSeeder;
using Veredicto = CaeManager.Infrastructure.Persistence.Seed.PerfilVolumenInbound.Veredicto;

namespace CaeManager.Infrastructure.Persistence.Seed;

/// <summary>
/// Qué dejó la siembra de volumen: el Tenant TCE, sus Tenants TEC aportantes y la Gestora CAE que valida.
/// </summary>
public sealed record ResultadoSiembraVolumenInbound(Guid TenantTceId, IReadOnlyList<Guid> TenantsTecIds, Guid GestoraCaeId);

/// <summary>
/// Siembra de <b>Development</b> de volumen de Inbound (V10 del diseño de volumen; línea base de B-15): un Tenant TCE con
/// <see cref="PerfilVolumenInbound.Centros"/> Centros de un mismo Cliente empresarial, <see cref="PerfilVolumenInbound.TenantsTec"/>
/// Tenants TEC aportantes con Empresas contratistas repetidas entre Centros, unos mil documentos pendientes de validar y
/// evidencias Aceptadas y Rechazadas. Lo que lee el evaluador de aptitud (<c>EvaluadorAptitudInbound</c>) y la cola de
/// validación (<c>ObtenerColaValidacionInboundQuery</c>), a una escala donde se vean sus costes. El plan (cuánto, dónde y en qué
/// estado) es <see cref="PerfilVolumenInbound"/>: puro y determinista, sin aleatoriedad.
///
/// <para>
/// <b>Qué deja.</b> En el Tenant TCE: su Gestora CAE con la Asignación de Cartera del Tenant entero, su Empresa propia,
/// el Cliente empresarial titular de los Centros, las Empresas contraparte locales y un contrato de acceso Activo y vinculado
/// por cada Empresa contratista y Centro, la plantilla de exigencias del Cliente empresarial y una plantilla por Centro con
/// tipos repetidos entre las dos capas (los que ejercitan «Cubre N niveles»). En cada Tenant TEC: su Usuario único, la Empresa
/// propia, 40 Trabajadores con su documentación, su consentimiento de lectura (revocado en uno de ellos), su confirmación del
/// Tenant TCE y las asignaciones de sus Trabajadores a cada contrato y a su Centro: las piezas del consentimiento único (B-09a2),
/// con las mismas entidades de dominio que usan los Commands del Tenant TEC. A cada documento de un Tenant TEC se le
/// adjunta el PDF de prueba de <see cref="InboundDemoPdf"/> por el camino de la subida real, así que Validar lo encuentra y el
/// Tenant TEC puede descargarlo. Y, en el Tenant TCE otra vez, las evidencias de los documentos que el plan da por validados o
/// rechazados. El Centro mayor añade dos «No aplica» de entrega de EPI (contratos 0000 y 0001, con un acta común)
/// y dos equivalencias de formación, una en cada capa que la exige. Así la medición de aptitud lee ambas tablas con datos.
/// </para>
///
/// <para>
/// <b>Lo que no hace, y por qué.</b> No contrata la línea Inbound del Producto Contratado: en esa tabla la identidad de la
/// aplicación solo lee. La contrata aparte <see cref="LineaInboundDemoSeeder.SeedVolumenAsync"/>, con el contexto de bootstrap y
/// las mismas garantías que la de la siembra Inbound (DECISION_LOG 2026-12-05, opción (a), que amplía la del 2026-11-16: solo en
/// Development, con el marcador de demo y las dos claves), llamada desde el arranque justo después de esta siembra; sin la
/// línea, la Gestora CAE de Development no abre la cola (el gate DN-7 de la lectura entre Tenants). No siembra
/// tipos de documento que revelen salud (la aptitud médica y su evidencia de solo conclusión). Tampoco da archivo a las copias
/// que guardan las evidencias en el Tenant TCE: su referencia es determinista y sin fichero detrás.
/// </para>
///
/// <para>
/// <b>Inerte por defecto.</b> Corre solo con <c>DatosPrueba:Activo</c> y <see cref="ClaveConfiguracion"/>, y únicamente en
/// Development: comparte la contraseña pública de <see cref="CredencialesDemo"/>, así que cualquier otro entorno lanza antes de
/// escribir nada, y también si uno de sus nombres de Tenant ya existe sin el marcador de datos de demo. Nunca contra staging ni
/// producción. Idempotente por artefacto: la estructura del Tenant TCE va en una transacción y se da por sembrada si tiene historial de
/// vigencia de contratos (el primero lleva un cambio de fin, y nada lo edita ni lo borra); cada Tenant TEC, en la suya, si existe su primer Trabajador; y las evidencias, en otra, si el Tenant TCE tiene
/// alguna. Una pasada cortada deja lo que ya estaba entero y la siguiente completa el resto, sin duplicar nada. Los archivos
/// se adjuntan solo a los documentos que aún no los tienen. En la demo antigua se añade la Empresa propia del Tenant TCE.
/// </para>
///
/// <para>
/// <b>Frontera.</b> No toca RLS ni autorización. Cada fila se escribe dentro del <see cref="AmbitoTenantExplicito"/> del Tenant que
/// la posee; ninguna escritura cruza de Tenant: el Tenant TEC del contrato y el documento original son Ids en las filas del Tenant
/// TCE, como en el producto, y se leen de vuelta dentro del ámbito del Tenant TEC que los posee; el contrato y su Centro, Ids en
/// las asignaciones del Tenant TEC, leídos en el ámbito del Tenant TCE. La cartera de la
/// Gestora CAE pasa por el mismo <see cref="AsignacionesOperativasWriter"/> que la aplicación. Es Composición, como
/// <see cref="InboundDemoSeeder"/>: compone el aprovisionamiento de la demo con las tablas Inbound.
/// </para>
/// </summary>
public static class InboundVolumenSeeder
{
    public const string ClaveConfiguracion = "DatosPrueba:InboundVolumen:Activo";

    public const string NombreTenantTce = "Logística Volumen Norte S.A. (Inbound volumen)";
    private const string RazonSocialTce = "Logística Volumen Norte S.A.";
    private static readonly string CifTce = DatosPruebaSeeder.GenerarCifValido(8_400_100);
    public const string ClienteEmpresarial = "Centros Volumen Norte S.A.";

    public const string EmailGestoraTce = "gestora.volumen.inbound@caemanager.local";

    private static readonly string[] EmpresasContratistas =
    [
        "Montajes Cierzo S.L.",
        "Electricidad Valdelinares S.L.",
        "Limpiezas Matarraña S.L.",
        "Mantenimientos Ebro Medio S.L.",
        "Instalaciones Bardenas S.L.",
        "Transportes Monegros S.L.",
        "Pintura Industrial Gállego S.L.",
    ];

    /// <summary>La razón social de la Empresa contratista del Tenant TEC de ese índice.</summary>
    public static string RazonSocialDeTec(int tec) => EmpresasContratistas[tec];

    // Los siete nombres de los Tenants TEC, como constantes literales y no calculados: la allowlist de retirada del Núcleo
    // (RetiradaTenantDemoService) las enumera una a una y se incrustan al compilar, así que ese tipo no lee en ejecución esta
    // siembra (Composición). InboundVolumenGuardasTests.Cada_nombre_de_Tenant_TEC_es_su_constante_literal_y_la_razon_social_de_su_Empresa_contratista
    // fija que cada una coincide con la razón social de su Empresa contratista.
    public const string NombreTenantTec1 = "Montajes Cierzo S.L. (Inbound volumen)";
    public const string NombreTenantTec2 = "Electricidad Valdelinares S.L. (Inbound volumen)";
    public const string NombreTenantTec3 = "Limpiezas Matarraña S.L. (Inbound volumen)";
    public const string NombreTenantTec4 = "Mantenimientos Ebro Medio S.L. (Inbound volumen)";
    public const string NombreTenantTec5 = "Instalaciones Bardenas S.L. (Inbound volumen)";
    public const string NombreTenantTec6 = "Transportes Monegros S.L. (Inbound volumen)";
    public const string NombreTenantTec7 = "Pintura Industrial Gállego S.L. (Inbound volumen)";

    internal static readonly IReadOnlyList<string> NombresTenantsTec =
        [NombreTenantTec1, NombreTenantTec2, NombreTenantTec3, NombreTenantTec4, NombreTenantTec5, NombreTenantTec6, NombreTenantTec7];

    public static string NombreTenantTec(int tec) => NombresTenantsTec[tec];

    internal static string CifDeTec(int tec) => DatosPruebaSeeder.GenerarCifValido(PerfilVolumenInbound.SemillaCifEmpresa(tec));

    public static string EmailUsuarioTec(int tec) => $"usuario.tec{tec + 1}.volumen.inbound@caemanager.local";

    /// <summary>
    /// Los ocho nombres de los Tenants de la siembra: el Tenant TCE y sus siete Tenants TEC. La retirada de Tenants de demo no la
    /// lee: enumera las constantes, y un test fija que las dos listas coinciden.
    /// </summary>
    public static readonly IReadOnlyList<string> NombresTenants = [NombreTenantTce, .. NombresTenantsTec];

    /// <summary>
    /// Los días que antes de la fecha de la siembra empiezan los contratos y se dan los consentimientos, las confirmaciones y las
    /// asignaciones.
    /// </summary>
    private const int DiasDeAntiguedad = 90;

    public static bool EstaActiva(IConfiguration configuration) =>
        configuration.GetValue<bool>("DatosPrueba:Activo") && configuration.GetValue<bool>(ClaveConfiguracion);

    /// <summary>
    /// La guarda, aparte de <see cref="SeedAsync"/> para que el arranque la invoque antes de cualquier escritura. Lanza en
    /// cualquier entorno que no sea Development, Staging incluido. Inerte si la clave no está activa.
    /// </summary>
    public static void RechazarFueraDeDevelopment(IConfiguration configuration, IHostEnvironment entorno)
    {
        if (!EstaActiva(configuration))
            return;

        if (!entorno.IsDevelopment())
            throw new InvalidOperationException(
                $"{ClaveConfiguracion} solo puede activarse en Development (entorno actual: {entorno.EnvironmentName}): " +
                "siembra miles de filas Inbound con la contraseña pública de la demo local (CredencialesDemo).");
    }

    /// <summary>Devuelve lo sembrado, o nulo si la siembra está inerte.</summary>
    public static async Task<ResultadoSiembraVolumenInbound?> SeedAsync(
        CaeManagerDbContext dbContext,
        UserManager<ApplicationUser> userManager,
        IUserStore<ApplicationUser> userStore,
        IFileStorageService almacen,
        IConfiguration configuration,
        IHostEnvironment entorno,
        ILogger logger,
        CancellationToken cancellationToken = default)
    {
        if (!EstaActiva(configuration))
            return null;

        RechazarFueraDeDevelopment(configuration, entorno);

        var credenciales = CredencialesDemo.Resolver(configuration, entorno);
        var hoy = DiaDeNegocio.Hoy();

        // Antes de escribir nada: un Tenant que ya se llame como uno de esta siembra y no tenga el marcador de datos de demo no
        // es de esta siembra (podría ser real), y el aprovisionamiento lo adoptaría por su nombre.
        var ajenos = await dbContext.Tenants
            .Where(t => NombresTenants.Contains(t.Nombre) && t.DatosDemoCompletadosEnUtc == null)
            .Select(t => t.Nombre)
            .ToListAsync(cancellationToken);
        if (ajenos.Count > 0)
            throw new InvalidOperationException(
                $"La siembra de volumen Inbound no escribe en {string.Join(", ", ajenos)}: ya existen sin el marcador de datos de demo.");

        async Task<Guid> TenantAsync(string nombre) =>
            await Aprovisionamiento.AprovisionarTenantAsync(
                dbContext, nombre, PerfilVocabularioTenant.ClienteDirecto, logger, cancellationToken,
                esOperadorCaeExterno: false, marcarComoDemo: true, sinTiposDeSalud: false);

        async Task<ApplicationUser> UsuarioAsync(Guid tenantId, string email, string nombre, string rol, bool segundoFactor)
        {
            var usuario = await Aprovisionamiento.CrearUsuarioConsultoraAsync(
                              dbContext, userManager, credenciales, logger, tenantId, email, nombre, rol, cancellationToken)
                          ?? throw new InvalidOperationException($"No se pudo sembrar el usuario Inbound de volumen {email}.");

            using (AmbitoTenantExplicito.Establecer(tenantId))
            {
                // El alta de la cuenta, la de su rol y la aceptación de términos son guardados distintos: una pasada cortada
                // entre ellos deja una cuenta sin rol que la siguiente reutilizaría tal cual. Solo una cuenta sin ningún rol se
                // completa: lo que se haya cambiado después no se toca.
                if ((await userManager.GetRolesAsync(usuario)).Count == 0)
                {
                    var conRol = await userManager.AddToRoleAsync(usuario, rol);
                    if (!conRol.Succeeded)
                        throw new InvalidOperationException(
                            $"No se pudo asignar el rol {rol} al usuario Inbound de volumen {email}: " +
                            string.Join(", ", conRol.Errors.Select(e => e.Description)));
                    if (!await dbContext.AceptacionesTerminos.AnyAsync(a => a.UsuarioId == usuario.Id, cancellationToken))
                        await AceptacionTerminosSeedHelper.AceptarParaUsuarioDeSemillaAsync(dbContext, usuario.Id, cancellationToken);
                }

                // P1-13: todo Administrador lleva 2FA. Solo si aún no la tiene.
                if (segundoFactor && !usuario.TwoFactorEnabled)
                    await IdentitySeeder.AsignarSegundoFactorDeSiembraAsync(usuario, userManager, userStore, entorno, cancellationToken);
            }

            return usuario;
        }

        // ── Tenants y cuentas ─────────────────────────────────────────────────────────────────────────────────────
        var tceId = await TenantAsync(NombreTenantTce);
        var gestora = await UsuarioAsync(
            tceId, EmailGestoraTce, "Gestora CAE Logística Volumen Norte (Inbound volumen)", Roles.GestorCae, segundoFactor: false);

        var tecs = new List<TenantTecDeVolumen>();
        for (var indice = 0; indice < PerfilVolumenInbound.TenantsTec; indice++)
        {
            var tenantId = await TenantAsync(NombreTenantTec(indice));
            var usuario = await UsuarioAsync(
                tenantId, EmailUsuarioTec(indice), $"Usuario único {RazonSocialDeTec(indice)} (Inbound volumen)",
                Roles.Administrador, segundoFactor: true);
            tecs.Add(new TenantTecDeVolumen(
                tenantId, indice, RazonSocialDeTec(indice), CifDeTec(indice),
                usuario.Id));
        }

        // ── Tenant TCE: estructura ────────────────────────────────────────────────────────────────────────────────
        bool tceSembrado;
        using (AmbitoTenantExplicito.Establecer(tceId))
        {
            // Sembrado ya si tiene historial de vigencia (el primer contrato lleva un cambio de fin, ver ConstructorTce): ninguna
            // pantalla lo edita ni lo borra (cae_app_runtime solo lo lee y lo añade), así que la guarda no depende de lo que el
            // revisor cambie en la interfaz, como las Notas, que son un campo libre. Todo el Tenant va en una transacción.
            if (!await dbContext.HistorialVigenciaContratos.AnyAsync(cancellationToken))
                await EnUnaTransaccionAsync(dbContext, logger, NombreTenantTce, async c =>
                {
                    var writer = new AsignacionesOperativasWriter(
                        dbContext, new TenantActualAmbiental { TenantId = tceId }, new EscenariosDireccionDemoSeeder.ActorDeSiembra());
                    await writer.AsegurarOperacionRaizAsync(tceId, DateTime.UtcNow.AddDays(-180), c);
                    await dbContext.SaveChangesAsync(c);
                    await writer.AsegurarCarteraTenantEnteroAsync(tceId, gestora.Id, c);
                    await dbContext.SaveChangesAsync(c);

                    await SiembraEmpresaPropia.AsegurarAsync(dbContext, tceId, RazonSocialTce, CifTce, c);
                    await new ConstructorTce(dbContext, hoy, tecs, gestora.Id, logger).ConstruirAsync(c);
                }, cancellationToken);
            else
                await SiembraEmpresaPropia.RepararTceInboundAsync(
                    dbContext, tceId, NombreTenantTce, RazonSocialTce, "Logística Volumen Norte, S.A.", CifTce, logger, cancellationToken);

            tceSembrado = await dbContext.HistorialVigenciaContratos.AnyAsync(cancellationToken);
            dbContext.ChangeTracker.Clear();
            if (tceSembrado)
            {
                await SembrarExcepcionesYEquivalenciasAsync(dbContext, almacen, gestora.Id, hoy, logger, cancellationToken);
                dbContext.ChangeTracker.Clear();
            }
        }

        if (!tceSembrado)
        {
            logger.LogWarning("La siembra de volumen Inbound deja sin sembrar los Tenants TEC: {Tce} no quedó sembrado.", NombreTenantTce);
            return new ResultadoSiembraVolumenInbound(tceId, [.. tecs.Select(t => t.Id)], gestora.Id);
        }

        // ── Tenants TEC ──────────────────────────────────────────────────────────────────────────────────────────
        var contratoPorNotas = await ContratosPorNotasAsync(dbContext, tceId, cancellationToken);
        foreach (var tec in tecs)
            using (AmbitoTenantExplicito.Establecer(tec.Id))
            {
                var dniPrimero = DatosPruebaSeeder.GenerarDniValido(PerfilVolumenInbound.SemillaDni(tec.Indice, 0));
                if (!await dbContext.Trabajadores.AnyAsync(t => t.Dni == dniPrimero, cancellationToken))
                    await EnUnaTransaccionAsync(dbContext, logger, tec.RazonSocial,
                        c => new ConstructorTec(dbContext, hoy, tec, tceId, contratoPorNotas, logger).ConstruirAsync(c), cancellationToken);
                dbContext.ChangeTracker.Clear();

                // Después de que el Tenant TEC esté sembrado: su documento original lleva archivo, sin el cual Validar no lo encuentra.
                await InboundDemoSeeder.AdjuntarArchivosDePruebaAsync(dbContext, almacen, tec.Id, cancellationToken);
                dbContext.ChangeTracker.Clear();
            }

        // Las evidencias del Tenant TCE se siembran aparte, con SeedEvidenciasAsync: citan originales que el contrato solo deja leer
        // con las asignaciones confirmadas, y eso lo hace después ConfirmacionAsignacionesDemoSeeder con el rol propietario.

        logger.LogInformation(
            "Siembra de volumen Inbound lista en {Entorno}: {Tce} con {Centros} Centros y {Tecs} Tenants TEC.",
            entorno.EnvironmentName, NombreTenantTce, PerfilVolumenInbound.Centros, tecs.Count);
        return new ResultadoSiembraVolumenInbound(tceId, [.. tecs.Select(t => t.Id)], gestora.Id);
    }

    /// <summary>
    /// Las evidencias del Tenant TCE de volumen. Después de <see cref="SeedAsync"/> y de <c>ConfirmacionAsignacionesDemoSeeder</c>:
    /// la base solo acepta una evidencia si su original es legible para el contrato (la línea Inbound contratada, el
    /// consentimiento vigente y, para un Trabajador, su asignación Confirmada, C4). Por eso la revocación del consentimiento del
    /// Tenant TEC que lo revoca va aquí, al final. Inerte si la siembra lo está.
    /// </summary>
    public static async Task SeedEvidenciasAsync(
        CaeManagerDbContext dbContext,
        ResultadoSiembraVolumenInbound? sembrado,
        ILogger logger,
        CancellationToken cancellationToken = default)
    {
        if (sembrado is null)
            return;

        var tceId = sembrado.TenantTceId;
        var tecs = sembrado.TenantsTecIds
            .Select((id, indice) => new TenantTecDeVolumen(id, indice, RazonSocialDeTec(indice), CifDeTec(indice), Guid.Empty))
            .ToList();
        bool tceSembrado;
        using (AmbitoTenantExplicito.Establecer(tceId))
        {
            tceSembrado = await dbContext.HistorialVigenciaContratos.AnyAsync(cancellationToken);
            dbContext.ChangeTracker.Clear();
        }
        if (!tceSembrado)
            return;

        var contratoPorNotas = await ContratosPorNotasAsync(dbContext, tceId, cancellationToken);
        var gestora = new { Id = sembrado.GestoraCaeId };
        // ── Tenant TCE: evidencias ───────────────────────────────────────────────────────────────────────────────
        // Después de los Tenants TEC, que son quienes poseen los documentos y los Trabajadores que citan: se leen de vuelta
        // dentro de su ámbito, así que una pasada cortada entre los dos pasos se completa en la siguiente. Límite conocido: si un
        // Tenant TEC no quedó sembrado se avisa y se omiten sus evidencias, y como la guarda es «ninguna evidencia en el Tenant TCE»
        // no se completan en una pasada posterior: para rehacerlas hay que retirar los Tenants de demo y sembrar de nuevo.
        List<Guid> tecsConEvidencias;
        using (AmbitoTenantExplicito.Establecer(tceId))
        {
            tecsConEvidencias = await TecsConEvidenciasAsync();
            dbContext.ChangeTracker.Clear();
        }

        // Las lecturas de los Tenants TEC solo hacen falta para sembrar las evidencias: con ellas ya sembradas, un arranque no
        // lee nada más.
        if (tecsConEvidencias.Count == 0)
        {
            var lecturas = new Dictionary<int, LecturaTec>();
            foreach (var tec in tecs)
                using (AmbitoTenantExplicito.Establecer(tec.Id))
                {
                    var lectura = await dbContext.ConsentimientosLecturaDocumental.AnyAsync(c => c.RevocadoEnUtc == null, cancellationToken)
                        ? await LecturaTec.LeerAsync(dbContext, tec, cancellationToken)
                        : null;
                    if (lectura is null)
                        logger.LogWarning("La siembra de volumen Inbound omite las evidencias de {Tec}: no quedó sembrado o ya no consiente la lectura.", tec.RazonSocial);
                    else
                        lecturas[tec.Indice] = lectura;
                    dbContext.ChangeTracker.Clear();
                }

            using (AmbitoTenantExplicito.Establecer(tceId))
            {
                await EnUnaTransaccionAsync(dbContext, logger, NombreTenantTce,
                    c => new ConstructorEvidencias(dbContext, tceId, gestora.Id, lecturas, contratoPorNotas, logger).ConstruirAsync(c),
                    cancellationToken);
                tecsConEvidencias = await TecsConEvidenciasAsync();
                dbContext.ChangeTracker.Clear();
            }
        }

        // La revocación es una transición del consentimiento ya guardado (la base rechaza uno que nazca revocado) y queda después
        // de las evidencias de ese Tenant TEC, que se aceptaron mientras el consentimiento estaba vigente. Solo con ellas ya
        // guardadas y solo el consentimiento de esta siembra: uno otorgado después desde la aplicación no se toca.
        foreach (var tec in tecs.Where(t => !PerfilVolumenInbound.ConsentimientoVigente(t.Indice) && tecsConEvidencias.Contains(t.Id)))
            using (AmbitoTenantExplicito.Establecer(tec.Id))
            {
                var consentimiento = await dbContext.ConsentimientosLecturaDocumental.AsTracking()
                    .SingleOrDefaultAsync(c => c.RevocadoEnUtc == null
                        && c.VersionTexto == PerfilVolumenInbound.VersionTextoConsentimiento, cancellationToken);
                if (consentimiento is not null)
                {
                    consentimiento.Revocar(consentimiento.OtorgadoPorUsuarioId, DateTime.UtcNow);
                    await dbContext.SaveChangesAsync(cancellationToken);
                }
                dbContext.ChangeTracker.Clear();
            }

        Task<List<Guid>> TecsConEvidenciasAsync() =>
            dbContext.EvidenciasInbound.Select(e => e.TenantOrigenId).Distinct().ToListAsync(cancellationToken);
    }

    // Pieza independiente del historial de vigencia para completar también la siembra anterior. El acta y las cuatro
    // filas se guardan juntas. No reponer excepciones vencidas ni equivalencias retiradas por quien revisa la demo.
    private static async Task SembrarExcepcionesYEquivalenciasAsync(
        CaeManagerDbContext db, IFileStorageService almacen, Guid gestoraId, DateOnly hoy, ILogger logger, CancellationToken ct)
    {
        var codigo = PerfilVolumenInbound.CodigoDelCentro(PerfilVolumenInbound.CentroMayor);
        var notas = new[] { PerfilVolumenInbound.NotasDelContrato(0), PerfilVolumenInbound.NotasDelContrato(1) };
        var contratos = await db.ContratosAcceso.AsNoTracking()
            .Where(c => c.Notas != null && notas.Contains(c.Notas) && c.Estado == EstadoContratoAcceso.Activo
                && c.TenantContratistaId != null && db.Centros.Any(centro => centro.Id == c.CentroId && centro.CodigoCentro == codigo))
            .ToListAsync(ct);
        var tipos = await TiposAsync(db, ct);
        if (contratos.Count != 2 || contratos.Select(c => c.Notas).Distinct().Count() != 2
            || contratos.Any(c => c.CentroId != contratos[0].CentroId || !c.VigenteEn(hoy))
            || BuscarTipo(tipos, "Acta de reunión de coordinación") is not { Archivado: false } acta
            || BuscarTipo(tipos, "Formación Riesgos Específicos") is not { Archivado: false } alternativa
            || BuscarTipo(tipos, PerfilVolumenInbound.TipoFormacion) is not { Archivado: false } formacion
            || BuscarTipo(tipos, PerfilVolumenInbound.TipoEpi) is not { Archivado: false } epi)
        {
            logger.LogWarning("La siembra de volumen Inbound omite «No aplica» y equivalencias: faltan contratos o tipos del Centro mayor o son ambiguos.");
            return;
        }

        var centroId = contratos[0].CentroId;
        var clienteEmpresarialId = contratos[0].ClienteEmpresarialId;
        var capas = await db.PlantillasRequisitos.AsNoTracking().Include(p => p.Requisitos)
            .Where(p => p.Activa && (p.CentroId == centroId || p.ClienteEmpresarialId == clienteEmpresarialId))
            .ToListAsync(ct);
        var entrega = BuscarEntregaEpi(capas, centroId, epi.Id, logger);
        if (entrega is null)
            return;

        var cursos = capas.SelectMany(p => p.Requisitos).Where(r => r.Activo && r.TipoDocumentoId == formacion.Id).ToList();
        if (!ReglaNoAplicaRequisito.AdmiteNoAplica(entrega)
            || cursos.Count != 2 || !cursos.All(EquivalenciaDocumental.AdmiteEquivalencias))
        {
            logger.LogWarning("La siembra de volumen Inbound omite «No aplica» y equivalencias: cambiaron los requisitos del Centro mayor.");
            return;
        }

        var contratoIds = contratos.Select(c => c.Id).ToList();
        var cursoIds = cursos.Select(r => r.Id).ToList();
        if (await db.ExcepcionesRequisito.AnyAsync(e => e.RequisitoId == entrega.Id && contratoIds.Contains(e.ContratoAccesoId), ct)
            || await db.EquivalenciasDocumentales.AnyAsync(e => e.TipoDocumentoId == alternativa.Id && cursoIds.Contains(e.RequisitoId), ct))
            return;

        foreach (var curso in cursos)
            db.EquivalenciasDocumentales.Add(EquivalenciaDocumental.Crear(alternativa, curso));

        var respaldo = Documento.DeEmpresa(clienteEmpresarialId, acta.Id, hoy, VigenciaDocumento.NoCaduca);
        db.Documentos.Add(respaldo);
        foreach (var contrato in contratos)
            db.ExcepcionesRequisito.Add(ExcepcionRequisito.Marcar(
                contrato.Id, entrega, sujetoId: null, "Visitas limitadas a oficinas sin acceso a la zona de carga.",
                "Ana Ruiz", "Responsable de prevención", respaldo.Id, gestoraId, hoy, vigenteHasta: null, hoy));

        using var pdf = new MemoryStream(InboundDemoPdf.Generar("Acta de prueba · Exención de EPI en oficinas"), writable: false);
        var clave = await almacen.GuardarAsync(pdf, "acta.pdf", ct);
        try
        {
            respaldo.AdjuntarArchivo(clave);
            await db.SaveChangesAsync(ct);
        }
        catch
        {
            try
            {
                await almacen.EliminarAsync(clave, CancellationToken.None);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(ex, "No se pudo retirar el acta de prueba tras fallar la siembra de volumen.");
            }
            throw;
        }
    }

    private sealed record TenantTecDeVolumen(Guid Id, int Indice, string RazonSocial, string Cif, Guid UsuarioUnicoId);

    /// <summary>Un contrato de la siembra leído en el Tenant TCE: su Id y su Centro actual, el de las asignaciones.</summary>
    private sealed record ContratoSembrado(Guid Id, Guid CentroId);

    /// <summary>
    /// Los contratos de la siembra por sus Notas. Las Notas son un campo libre y editable: si el revisor repite unas en otro
    /// contrato, vale el más antiguo, y solo cuentan los vinculados con un Tenant TEC, como los de la siembra.
    /// </summary>
    private static async Task<Dictionary<string, ContratoSembrado>> ContratosPorNotasAsync(
        CaeManagerDbContext db, Guid tceId, CancellationToken cancellationToken)
    {
        using (AmbitoTenantExplicito.Establecer(tceId))
        {
            var contratos = await db.ContratosAcceso.AsNoTracking()
                .Where(c => c.Notas != null && c.Notas.StartsWith(PerfilVolumenInbound.PrefijoDeNotas) && c.TenantContratistaId != null)
                .Select(c => new { c.Id, c.CentroId, Notas = c.Notas!, c.FechaInicio })
                .ToListAsync(cancellationToken);
            db.ChangeTracker.Clear();
            return contratos.GroupBy(c => c.Notas)
                .ToDictionary(g => g.Key, g => g.OrderBy(c => c.FechaInicio).ThenBy(c => c.Id).Select(c => new ContratoSembrado(c.Id, c.CentroId)).First());
        }
    }

    /// <summary>
    /// Siembra una pieza entera en una transacción (la de <see cref="TransaccionDeComando"/>, dentro de la estrategia de
    /// reintento). Si choca con un índice único —lo dado de baja a mano desde la interfaz sigue ocupando su CIF o su DNI—, avisa y
    /// la deja como está en vez de tumbar el arranque de Development.
    /// </summary>
    private static async Task EnUnaTransaccionAsync(
        CaeManagerDbContext dbContext, ILogger logger, string nombre, Func<CancellationToken, Task> construir, CancellationToken cancellationToken)
    {
        try
        {
            await new TransaccionDeComando(dbContext).EjecutarAsync(async c =>
            {
                // La estrategia de reintento puede repetir el delegado: que no arrastre lo añadido en el intento fallido.
                dbContext.ChangeTracker.Clear();
                await construir(c);
                return Result.Exito();
            }, cancellationToken);
        }
        catch (DbUpdateException ex) when (ex.InnerException is Npgsql.PostgresException { SqlState: Npgsql.PostgresErrorCodes.UniqueViolation })
        {
            dbContext.ChangeTracker.Clear();
            logger.LogWarning(ex,
                "La siembra de volumen Inbound no repone {Nombre}: choca con datos dados de baja a mano. Retira los Tenants de la demo para sembrarlos de nuevo.",
                nombre);
        }
    }

    internal static RequisitoPlantilla? BuscarEntregaEpi(
        IEnumerable<PlantillaRequisitos> capas, Guid centroId, Guid tipoEpiId, ILogger logger)
    {
        var entregas = capas.Where(p => p.CentroId == centroId).SelectMany(p => p.Requisitos)
            .Where(r => r.Activo && r.TipoDocumentoId == tipoEpiId).Take(2).ToList();
        if (entregas.Count == 1)
            return entregas[0];

        logger.LogWarning("La siembra de volumen Inbound omite «No aplica» y equivalencias: se necesita un único requisito activo de EPI del Centro mayor.");
        return null;
    }

    private static async Task<Dictionary<string, TipoDocumento>> TiposAsync(CaeManagerDbContext db, CancellationToken cancellationToken) =>
        TiposConNombreUnico(await db.TiposDocumento.ToListAsync(cancellationToken));

    internal static Dictionary<string, TipoDocumento> TiposConNombreUnico(IEnumerable<TipoDocumento> tipos) =>
        tipos.GroupBy(t => t.Nombre).Where(g => g.Count() == 1).ToDictionary(g => g.Key, g => g.Single());

    /// <summary>
    /// El Tipo de documento por su nombre, o nulo si falta o hay varios con ese nombre en el catálogo del Tenant. Quien lo
    /// pide omite lo que lo usa y avisa, en vez de tumbar el arranque de Development.
    /// </summary>
    private static TipoDocumento? BuscarTipo(Dictionary<string, TipoDocumento> tipos, string nombre) =>
        tipos.GetValueOrDefault(nombre);

    /// <summary>
    /// El Tenant TCE: Cliente empresarial, Centros, contrapartes locales, contratos de acceso y plantillas. Cada pieza va con su
    /// guardado, todas dentro de la transacción de quien llama.
    /// </summary>
    private sealed class ConstructorTce(
        CaeManagerDbContext db, DateOnly hoy, IReadOnlyList<TenantTecDeVolumen> tecs, Guid gestoraId, ILogger logger)
    {
        public async Task ConstruirAsync(CancellationToken cancellationToken)
        {
            var cliente = Empresa.CrearComoCliente(
                ClienteEmpresarial, DatosPruebaSeeder.GenerarCifValido(PerfilVolumenInbound.SemillaCifClienteEmpresarial),
                esCritico: true, notas: null, ejecutivoUsuarioId: null);
            db.Empresas.Add(cliente);

            // Cada Empresa contratista tiene en el Tenant TCE su Empresa contraparte local, con el mismo CIF que su Empresa propia
            // en el Tenant TEC: es la que nombra el contrato, no el Tenant TEC.
            var contrapartes = new List<Empresa>();
            foreach (var tec in tecs)
            {
                var contraparte = Empresa.CrearComoSubcontrata(tec.RazonSocial, tec.Cif, NivelServicioSubcontrata.Gestionada.ToString());
                contrapartes.Add(contraparte);
                db.Empresas.Add(contraparte);
            }

            await db.SaveChangesAsync(cancellationToken);

            var centros = new List<Centro>();
            for (var i = 0; i < PerfilVolumenInbound.Centros; i++)
            {
                // La demo simula altas Outbound del Cliente empresarial que después se usan en contratos Inbound.
                var centro = new Centro(
                    ViaAltaCentro.Outbound,
                    cliente.Id, cliente.Id, nombre: PerfilVolumenInbound.NombreDelCentro(i),
                    codigoCentro: PerfilVolumenInbound.CodigoDelCentro(i), direccion: PerfilVolumenInbound.DireccionDelCentro(i),
                    contacto: null, contratoVigenteHasta: null);
                centros.Add(centro);
                db.Centros.Add(centro);
            }

            await db.SaveChangesAsync(cancellationToken);

            // Activos, vinculados con su Tenant TEC y vigentes hoy, sin fin: es lo que el evaluador de aptitud cuenta. El primero
            // se acota a un año con una edición, que deja el historial de vigencia que da el contrato por sembrado.
            foreach (var plan in PerfilVolumenInbound.Contratos)
            {
                var contrato = ContratoAcceso.Crear(
                    cliente.Id, centros[plan.Centro].Id, contrapartes[plan.Tec].Id, hoy.AddDays(-DiasDeAntiguedad), null,
                    PerfilVolumenInbound.NotasDelContrato(plan.Indice));
                contrato.VincularTenantContratista(tecs[plan.Tec].Id);
                if (plan.Indice == 0)
                    contrato.Actualizar(hoy.AddYears(1), CambioNotasContrato.Conservar, gestoraId, DateTime.UtcNow);
                db.ContratosAcceso.Add(contrato);
            }

            await db.SaveChangesAsync(cancellationToken);

            await PlantillasAsync(cliente, centros, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
        }

        private async Task PlantillasAsync(Empresa cliente, IReadOnlyList<Centro> centros, CancellationToken cancellationToken)
        {
            var tipos = await TiposAsync(db, cancellationToken);

            AtributosRequisito Atributos(
                TipoDocumento tipo, OrigenRequisito origen, ModoVigenciaRequisito modo, int? meses, bool bloquea, string? criterio,
                AmbitoDocumentoRequisito ambito) =>
                new(origen, modo, meses,
                    ToleranciaDias: modo != ModoVigenciaRequisito.SinVencimiento && ReglaToleranciaRequisito.AdmiteTolerancia(tipo) ? 15 : null,
                    BloqueaAcceso: bloquea, Criterio: criterio, SePideA: DestinatarioRequisito.Todos,
                    TiposContratacion: TiposContratacion.Todos, Equivalencias: [], AmbitoDocumento: ambito);

            var omitidos = new HashSet<string>(StringComparer.Ordinal);

            void Requisito(PlantillaRequisitos plantilla, string nombreTipo, OrigenRequisito origen, ModoVigenciaRequisito modo,
                int? meses, bool bloquea, string? criterio, AmbitoDocumentoRequisito ambito)
            {
                if (BuscarTipo(tipos, nombreTipo) is not { } tipo)
                {
                    omitidos.Add(nombreTipo);
                    return;
                }

                plantilla.AnadirRequisito(tipo, requisitoBase: null, Atributos(tipo, origen, modo, meses, bloquea, criterio, ambito));
            }

            // Las exigencias del Cliente empresarial y la plantilla de cada Centro comparten dos tipos (la formación y el seguro de
            // responsabilidad civil): «Cubre 2 niveles» en cada contrato. La plantilla del Centro suma la EPI, que bloquea ahí y no
            // en las exigencias del Cliente empresarial. Los dos seguros nacen generales solo en bases nuevas.
            var exigencias = PlantillaRequisitos.ParaExigenciasDe(cliente.Id);
            Requisito(exigencias, PerfilVolumenInbound.TipoFormacion, OrigenRequisito.ExigenciaN3, ModoVigenciaRequisito.Fija, 24, true,
                null, AmbitoDocumentoRequisito.GeneralTec);
            Requisito(exigencias, PerfilVolumenInbound.TipoEpi, OrigenRequisito.ExigenciaN3, ModoVigenciaRequisito.SinVencimiento, null, false,
                null, AmbitoDocumentoRequisito.GeneralTec);
            Requisito(exigencias, PerfilVolumenInbound.TipoSeguroRc, OrigenRequisito.ExigenciaN3, ModoVigenciaRequisito.LaPoneElDocumento, null, true,
                "Cobertura mínima de 600.000 € por siniestro.", AmbitoDocumentoRequisito.GeneralTec);
            Requisito(exigencias, PerfilVolumenInbound.TipoSeguridadSocial, OrigenRequisito.ExigenciaN3, ModoVigenciaRequisito.Fija, 12, true,
                null, AmbitoDocumentoRequisito.GeneralTec);
            Requisito(exigencias, PerfilVolumenInbound.TipoHacienda, OrigenRequisito.ExigenciaN3, ModoVigenciaRequisito.Fija, 12, false,
                null, AmbitoDocumentoRequisito.GeneralTec);
            Requisito(exigencias, PerfilVolumenInbound.TipoRnt, OrigenRequisito.ExigenciaN3, ModoVigenciaRequisito.Fija, 1, false,
                null, AmbitoDocumentoRequisito.GeneralTec);
            db.PlantillasRequisitos.Add(exigencias);

            foreach (var centro in centros)
            {
                var delCentro = PlantillaRequisitos.ParaCentro(centro.Id);
                Requisito(delCentro, PerfilVolumenInbound.TipoFormacion, OrigenRequisito.PropioTenant, ModoVigenciaRequisito.Fija, 12, true,
                    "Formación vigente del puesto.", AmbitoDocumentoRequisito.GeneralTec);
                Requisito(delCentro, PerfilVolumenInbound.TipoEpi, OrigenRequisito.PropioTenant, ModoVigenciaRequisito.SinVencimiento, null, true,
                    "Calzado de seguridad y chaleco de alta visibilidad.", AmbitoDocumentoRequisito.EspecificoCentro);
                Requisito(delCentro, PerfilVolumenInbound.TipoSeguroRc, OrigenRequisito.PropioTenant, ModoVigenciaRequisito.LaPoneElDocumento, null, true,
                    null, AmbitoDocumentoRequisito.GeneralTec);
                db.PlantillasRequisitos.Add(delCentro);
            }

            // Los contratos sembrados llevan un tiempo en marcha, y sus requisitos con ellos: lo que se siembra validado ayer se validó
            // con el documento específico ya pedido (RequisitoEnCapa.PideEspecificoDesdeUtc).
            foreach (var requisito in db.ChangeTracker.Entries<RequisitoPlantilla>().Where(e => e.State == EntityState.Added))
            {
                var alta = DateTime.UtcNow.AddDays(-DiasDeAntiguedad);
                requisito.Property(r => r.CreadoEnUtc).CurrentValue = alta;
                requisito.Property(r => r.AnadidoEnUtc).CurrentValue = alta;
            }

            if (omitidos.Count > 0)
                logger.LogWarning(
                    "La siembra de volumen Inbound omite los requisitos de los Tipos de documento {Tipos}: faltan o son ambiguos en el catálogo del Tenant.",
                    string.Join(", ", omitidos));
        }
    }

    /// <summary>
    /// Un Tenant TEC: Empresa propia, Trabajadores con su documentación, el consentimiento de lectura, la confirmación del Tenant
    /// TCE y la asignación de sus Trabajadores a cada contrato y a su Centro.
    /// </summary>
    private sealed class ConstructorTec(
        CaeManagerDbContext db, DateOnly hoy, TenantTecDeVolumen tec, Guid tceId,
        IReadOnlyDictionary<string, ContratoSembrado> contratoPorNotas, ILogger logger)
    {
        public async Task ConstruirAsync(CancellationToken cancellationToken)
        {
            var propia = await SiembraEmpresaPropia.AsegurarAsync(db, tec.Id, tec.RazonSocial, tec.Cif, cancellationToken);
            var tipos = await TiposAsync(db, cancellationToken);

            var trabajadores = new List<Trabajador>();
            for (var i = 0; i < PerfilVolumenInbound.TrabajadoresPorTec; i++)
            {
                var (nombre, apellidos) = PerfilVolumenInbound.PersonaDelTrabajador(tec.Indice, i);
                var trabajador = Trabajador.DeEmpresa(
                    propia.Id, nombre, apellidos, DatosPruebaSeeder.GenerarDniValido(PerfilVolumenInbound.SemillaDni(tec.Indice, i)),
                    fechaNacimiento: hoy.AddYears(-25 - i % 30));
                trabajadores.Add(trabajador);
                db.Trabajadores.Add(trabajador);
            }

            VigenciaDocumento Vigencia(string tipo, int semilla) =>
                PerfilVolumenInbound.DiasDeVencimiento(tipo, semilla) is { } dias
                    ? VigenciaDocumento.VenceEl(hoy.AddDays(dias))
                    : VigenciaDocumento.NoCaduca;

            // Sin el Tipo de documento en el catálogo (se pudo dar de baja a mano) no se siembra ese documento: se avisa una vez.
            var tiposOmitidos = new HashSet<string>(StringComparer.Ordinal);

            for (var i = 0; i < trabajadores.Count; i++)
                for (var t = 0; t < PerfilVolumenInbound.TiposDeTrabajador.Count; t++)
                {
                    var nombreTipo = PerfilVolumenInbound.TiposDeTrabajador[t];
                    if (BuscarTipo(tipos, nombreTipo) is not { } tipo)
                    {
                        tiposOmitidos.Add(nombreTipo);
                        continue;
                    }

                    var semilla = tec.Indice * 1001 + i * 7 + t;
                    db.Documentos.Add(Documento.DeTrabajador(
                        trabajadores[i].Id, tipo.Id, hoy.AddMonths(-PerfilVolumenInbound.MesesDeEmision(semilla)),
                        Vigencia(nombreTipo, semilla)));
                }

            for (var t = 0; t < PerfilVolumenInbound.TiposDeEmpresa.Count; t++)
            {
                var nombreTipo = PerfilVolumenInbound.TiposDeEmpresa[t];
                if (BuscarTipo(tipos, nombreTipo) is not { } tipo)
                {
                    tiposOmitidos.Add(nombreTipo);
                    continue;
                }

                var semilla = tec.Indice * 1001 + 900 + t;
                db.Documentos.Add(Documento.DeEmpresa(
                    propia.Id, tipo.Id, hoy.AddMonths(-PerfilVolumenInbound.MesesDeEmision(semilla)),
                    Vigencia(nombreTipo, semilla)));
            }

            if (tiposOmitidos.Count > 0)
                logger.LogWarning(
                    "La siembra de volumen Inbound omite en {Tec} los documentos de los Tipos {Tipos}: faltan o son ambiguos en el catálogo del Tenant.",
                    tec.RazonSocial, string.Join(", ", tiposOmitidos));

            await db.SaveChangesAsync(cancellationToken);

            // La lectura del Tenant TCE (B-09a2), con las entidades de los Commands del Tenant TEC (DarConsentimientoLectura,
            // DecidirTenantTce y AsignarTrabajadorContratoAcceso), todas por su Usuario único, el Administrador del Tenant TEC:
            // el consentimiento único (C1), la confirmación del Tenant TCE (C3) y una asignación por Trabajador de cada contrato,
            // al Centro actual del contrato (C4). Si el revisor cambió las Notas de un contrato tras una pasada cortada, ya no
            // se reencuentra por ellas: se omiten sus asignaciones y se avisa.
            var desdeUtc = hoy.AddDays(-DiasDeAntiguedad).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
            var consentimiento = ConsentimientoLecturaDocumental.Otorgar(
                tec.UsuarioUnicoId, PerfilVolumenInbound.VersionTextoConsentimiento, desdeUtc, propia.Id);
            db.ConsentimientosLecturaDocumental.Add(consentimiento);
            db.ConfirmacionesTenantTce.Add(ConfirmacionTenantTce.Confirmar(tceId, tec.UsuarioUnicoId, desdeUtc));

            var sinContrato = 0;
            foreach (var contrato in PerfilVolumenInbound.Contratos.Where(c => c.Tec == tec.Indice && c.Trabajadores.Count > 0))
            {
                if (!contratoPorNotas.TryGetValue(PerfilVolumenInbound.NotasDelContrato(contrato.Indice), out var sembrado))
                {
                    sinContrato++;
                    continue;
                }

                foreach (var trabajador in contrato.Trabajadores)
                {
                    await db.BloquearAsignacionAsync(sembrado.Id, trabajadores[trabajador].Id, compartido: false, cancellationToken);
                    db.AsignacionesTrabajadorContratoAcceso.Add(AsignacionTrabajadorContratoAcceso.Asignar(
                        tceId, sembrado.Id, sembrado.CentroId, trabajadores[trabajador].Id, tec.UsuarioUnicoId, desdeUtc));
                }
            }

            if (sinContrato > 0)
                logger.LogWarning(
                    "La siembra de volumen Inbound omite las asignaciones de {Omitidos} contratos de {Tec}: no encuentra su contrato por las Notas.",
                    sinContrato, tec.RazonSocial);

            await db.SaveChangesAsync(cancellationToken);
        }
    }

    /// <summary>Lo que el Tenant TCE necesita citar de un Tenant TEC: sus documentos y Trabajadores, leídos en su ámbito.</summary>
    private sealed class LecturaTec
    {
        public required TenantTecDeVolumen Tec { get; init; }
        public required Guid EmpresaId { get; init; }
        public required IReadOnlyList<(Guid Id, string Nombre, string Dni)> Trabajadores { get; init; }
        public required IReadOnlyDictionary<(Guid? Trabajador, string Tipo), DocumentoLeido> Documentos { get; init; }

        /// <summary>Nulo si el Tenant TEC no quedó sembrado entero (su transacción se revirtió por un índice único): sin lectura, sin evidencias.</summary>
        public static async Task<LecturaTec?> LeerAsync(
            CaeManagerDbContext db, TenantTecDeVolumen tec, CancellationToken cancellationToken)
        {
            var empresaId = await db.Empresas.AsNoTracking().Where(e => e.Cif == tec.Cif).Select(e => (Guid?)e.Id).SingleOrDefaultAsync(cancellationToken);
            if (empresaId is null)
                return null;

            // En el orden de su índice, que es el que cita el plan: el del DNI que la siembra les puso.
            var porDni = (await db.Trabajadores.AsNoTracking()
                    .Select(t => new { t.Id, t.Nombre, t.Apellidos, t.Dni })
                    .ToListAsync(cancellationToken))
                .Where(t => t.Dni != null)
                .ToDictionary(t => t.Dni!, t => (t.Id, $"{t.Nombre} {t.Apellidos}".Trim(), t.Dni!));
            var trabajadores = new List<(Guid Id, string Nombre, string Dni)>();
            for (var i = 0; i < PerfilVolumenInbound.TrabajadoresPorTec; i++)
            {
                if (!porDni.TryGetValue(DatosPruebaSeeder.GenerarDniValido(PerfilVolumenInbound.SemillaDni(tec.Indice, i)), out var trabajador))
                    return null;
                trabajadores.Add(trabajador);
            }
            var tipos = await db.TiposDocumento.AsNoTracking().ToDictionaryAsync(t => t.Id, t => t.Nombre, cancellationToken);
            var documentos = (await db.Documentos.AsNoTracking().Operativos()
                    .Select(d => new { d.Id, d.TrabajadorId, d.TipoDocumentoId, d.FechaEmision, d.FechaVencimiento })
                    .ToListAsync(cancellationToken))
                .GroupBy(d => (d.TrabajadorId, tipos[d.TipoDocumentoId]))
                .ToDictionary(
                    g => g.Key,
                    g => g.OrderBy(d => d.FechaEmision).ThenBy(d => d.Id).Select(d => new DocumentoLeido(d.Id, d.FechaEmision, d.FechaVencimiento)).First());

            return new LecturaTec
            {
                Tec = tec,
                EmpresaId = empresaId.Value,
                Trabajadores = trabajadores,
                Documentos = documentos,
            };
        }
    }

    private sealed record DocumentoLeido(Guid Id, DateOnly FechaEmision, DateOnly? FechaVencimiento);

    /// <summary>
    /// Las evidencias del Tenant TCE: una por documento que el plan da por validado o rechazado, con la procedencia (contrato,
    /// Tenant TEC y documento original) leída del Tenant TEC. Como en el producto desde B-09a2, el amparo que guarda la evidencia
    /// (<see cref="EvidenciaInbound.AutorizacionId"/>) es el id del propio contrato, el que devuelve la lectura: el
    /// consentimiento del Tenant TEC no sale de él. Se registran todas Aceptadas y, en un segundo guardado, se rechazan las que
    /// toca: el mismo recorrido que el del producto (<c>EvidenciaInbound.Rechazar</c> solo parte de Aceptada). Se fechan un día
    /// antes de la siembra, para quedar antes de la revocación del consentimiento del Tenant TEC que lo revoca. Los archivos son
    /// referencias deterministas sin fichero detrás: nada abre esta siembra.
    /// </summary>
    private sealed class ConstructorEvidencias(
        CaeManagerDbContext db, Guid tceId, Guid gestoraId, IReadOnlyDictionary<int, LecturaTec> lecturas,
        IReadOnlyDictionary<string, ContratoSembrado> contratoPorNotas, ILogger logger)
    {
        public async Task ConstruirAsync(CancellationToken cancellationToken)
        {
            var tipos = await TiposAsync(db, cancellationToken);
            var ahora = DateTime.UtcNow.AddDays(-1);
            var aRechazar = new List<EvidenciaInbound>();
            var omitidas = 0;

            foreach (var documento in PerfilVolumenInbound.Documentos.Where(d => d.Veredicto != Veredicto.Pendiente))
            {
                // Sin lectura del Tenant TEC (no quedó sembrado), sin el contrato o sin el documento original que cambió el
                // revisor a mano: no hay procedencia que citar y esa evidencia no se siembra.
                if (!lecturas.TryGetValue(documento.Tec, out var lectura))
                    continue;

                var contrato = PerfilVolumenInbound.Contratos[documento.Contrato];
                if (!contratoPorNotas.TryGetValue(PerfilVolumenInbound.NotasDelContrato(contrato.Indice), out var sembrado))
                {
                    omitidas++;
                    continue;
                }

                var contratoId = sembrado.Id;

                var trabajadorId = documento.Trabajador is { } i ? lectura.Trabajadores[i].Id : (Guid?)null;
                if (!lectura.Documentos.TryGetValue((trabajadorId, documento.Tipo), out var original))
                {
                    omitidas++;
                    continue;
                }

                if (BuscarTipo(tipos, documento.Tipo) is not { } tipoDocumento)
                {
                    omitidas++;
                    continue;
                }

                var sujeto = documento.Trabajador is { } w
                    ? new EvidenciaInbound.Sujeto(lectura.Trabajadores[w].Id, lectura.Trabajadores[w].Nombre, lectura.Trabajadores[w].Dni)
                    : new EvidenciaInbound.Sujeto(null, lectura.Tec.RazonSocial, lectura.Tec.Cif);

                var evidencia = EvidenciaInbound.Registrar(
                    new EvidenciaInbound.Procedencia(contratoId, lectura.Tec.Id, original.Id, AutorizacionId: contratoId),
                    tipoDocumento.Id, sujeto, original.FechaEmision, original.FechaVencimiento,
                    soloConclusionAptitud: false, conclusion: null,
                    new EvidenciaInbound.ArchivoCopiado($"{tceId:N}/volumen/{original.Id:N}-{contratoId:N}.pdf", Huella(original.Id, contratoId)),
                    gestoraId, ahora);
                db.EvidenciasInbound.Add(evidencia);
                if (documento.Veredicto == Veredicto.Rechazada)
                    aRechazar.Add(evidencia);
            }

            if (omitidas > 0)
                logger.LogWarning(
                    "La siembra de volumen Inbound omite {Omitidas} evidencias sin contrato o documento original que citar.", omitidas);

            await db.SaveChangesAsync(cancellationToken);

            foreach (var evidencia in aRechazar)
                evidencia.Rechazar(
                    CausaRechazoEvidenciaInbound.DatosErroneos, "Rechazo de la siembra de volumen.", gestoraId, ahora);
            await db.SaveChangesAsync(cancellationToken);
        }

        /// <summary>Un SHA-256 en hexadecimal minúsculo derivado de los Ids: distinto por evidencia y sin fichero detrás.</summary>
        private static string Huella(Guid documentoId, Guid contratoId) =>
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{documentoId:N}/{contratoId:N}"))).ToLowerInvariant();
    }
}
