using System.Text.Json;
using CaeManager.Application.Common;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.CatalogoBase;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using CaeManager.Domain.Inbound.ContratosAcceso;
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

namespace CaeManager.Infrastructure.Persistence.Seed;

/// <summary>
/// Siembra de <b>Development</b> de la línea Inbound, para que las pantallas Inbound ya en Blazor enseñen datos al arrancar
/// la aplicación en local en vez de estados vacíos. Deja el Tenant del Cliente empresarial que exige documentación (Tenant
/// TCE, <see cref="NombreTenantTce"/>) y los Tenants de tres Empresas contratistas (Tenants TEC), cada uno con su Usuario
/// único.
///
/// <list type="bullet">
/// <item><b>Tenant TCE</b>: su Administrador y una Gestora CAE interna con la Asignación de Cartera del Tenant entero;
/// su Empresa propia y el Cliente empresarial titular de tres Centros; las Empresas contraparte locales de cada Empresa
/// contratista; contratos de acceso en cada estado de B-05 (Activo con condiciones y renovación en el historial, Pendiente de
/// confirmar, Suspendido, Finalizado, Cancelado, Rechazado y uno Activo sin vincular con su Tenant TEC); y dos plantillas
/// de requisitos de B-14 (las de un Centro y las exigencias del Cliente empresarial).</item>
/// <item><b>Tenants TEC</b>: la Empresa propia, Trabajadores con su documentación en varios estados de vigencia y, donde el
/// contrato lo admite, la lectura del Tenant TCE de B-09a2: el consentimiento único, la confirmación del Tenant TCE y la
/// asignación de Trabajadores a cada contrato y su Centro (dos vigentes y una retirada).</item>
/// </list>
///
/// <para>
/// <b>Lo que no siembra, y por qué</b> (solo lo que el backend en main ya modela):
/// <list type="bullet">
/// <item>La línea Inbound del Producto Contratado: en esa tabla cae_app_runtime, la identidad de esta siembra fuera de la base
/// local, solo lee. La siembra aparte <see cref="LineaInboundDemoSeeder"/>, con el contexto de bootstrap (DECISION_LOG
/// 2026-11-16), justo después de esta y con las mismas claves.</item>
/// <item>El papel Inbound de la Asignación de Operación (B-02b): la cartera de la Gestora CAE cuelga de la operación raíz que
/// existe hoy, sin servicio Inbound.</item>
/// <item>El catálogo base de B-13: es global, ningún rol de la aplicación lo escribe y hoy solo tiene requisitos inactivos
/// pendientes de revisión legal. Los requisitos sembrados son propios del Tenant TCE o exigencias del Cliente empresarial,
/// sin requisito base.</item>
/// <item>Las evidencias Inbound (validado, rechazado): solo nacen de leer el documento original del Tenant TEC a través del
/// contrato y la lectura del Tenant TCE (<c>RegistrarEvidenciaInboundCommand</c>), y su modelo no tiene «por validar», «incompleto» ni
/// «vencido en tolerancia». Los documentos originales del Tenant TEC sí se siembran, en varios estados de vigencia, y los
/// del Tenant TEC Montajes Moncayo (el de la lectura del Tenant TCE) llevan un PDF de prueba adjunto (<see cref="InboundDemoPdf"/>),
/// para que el Gestor CAE pueda validarlos en directo: sin archivo, el registro de la Evidencia lo rechaza.</item>
/// <item>Dos estados no tienen Command todavía: rechazar por el Tenant TEC (B-09) y suspender (B-18). El Rechazado y el
/// Suspendido usan los métodos de dominio <see cref="ContratoAcceso.RechazarPorTenantContratista"/> y
/// <see cref="ContratoAcceso.Suspender"/>; el resto, los mismos métodos de dominio que llaman los Commands de B-05.</item>
/// <item>Las Empresas contraparte del Tenant TCE se dan de alta como Subcontratas, porque el alta de una Empresa contratista
/// Inbound no existe todavía (B-06 y B-07): aparecen también en las pantallas de Subcontratas del Tenant TCE.</item>
/// </list>
/// </para>
///
/// <para>
/// <b>Inerte por defecto.</b> Corre solo con <c>DatosPrueba:Activo</c> y <see cref="ClaveConfiguracion"/>, y únicamente en
/// Development: comparte la contraseña pública de <see cref="CredencialesDemo"/>, así que cualquier otro entorno lanza antes
/// de escribir nada, y también si uno de sus nombres de Tenant ya existe sin el marcador de datos de demo. No envía correo:
/// las cuentas son de un dominio no entregable (<c>@caemanager.local</c>). Idempotente por Tenant, con una guarda que la
/// interfaz no puede alterar en el Tenant TCE (su historial de vigencia), y Trabajadores o Documentos, dados de baja incluidos,
/// en cada Tenant TEC. Cada alta se siembra en una transacción por Tenant. El Tenant TCE finaliza la obra de Moncayo
/// tras la retirada en el Tenant TEC y puede completar ese paso en otra pasada. Lo que el revisor edite después
/// (el rol o la cartera de la Gestora CAE, las notas de un contrato, las bajas de un Tenant TEC) no se vuelve a tocar.
/// Las únicas reparaciones son completar el rol y la aceptación de términos de una
/// cuenta que una pasada cortada dejó sin rol, añadir la Empresa propia que faltaba en el Tenant TCE de la demo antigua,
/// pasar a general el seguro intacto de ese lote solo en la orden administrativa
/// y adjuntar el PDF de prueba a un Documento vivo del Tenant TEC Montajes Moncayo sin archivo.
/// Para empezar de cero, se retiran los Tenants de la demo.
/// </para>
///
/// <para>
/// <b>El mismo lote en staging, por otra puerta.</b> <see cref="InboundDemoAdministrativa"/> (modo de línea de órdenes
/// <c>--sembrar-demo-inbound</c>) llama al mismo núcleo, <see cref="SembrarLoteInboundAsync"/>, con una contraseña aleatoria por
/// cuenta, las cuentas en un dominio de quien la lanza, la fecha de la demostración y el catálogo sin más tipo de salud que el certificado de aptitud (D7):
/// allí la aptitud médica se sustituye por <see cref="TipoTrabajosEnAltura"/>. Esta clase sigue negándose fuera de Development.
/// </para>
///
/// <para>
/// <b>Frontera.</b> No toca RLS ni autorización. Cada fila se escribe dentro del <see cref="AmbitoTenantExplicito"/> del
/// Tenant que la posee: el contrato de acceso, su historial y las plantillas en el Tenant TCE; el consentimiento, la
/// confirmación del Tenant TCE y las asignaciones, en el Tenant TEC que decide. Ninguna escritura cruza de Tenant: el Tenant
/// TEC del contrato, y el contrato y su Centro de las asignaciones, son Ids, como en el producto. La cartera pasa por el mismo <see cref="AsignacionesOperativasWriter"/> que la
/// aplicación. Los PDF de prueba se guardan por el almacén de la aplicación dentro del ámbito del Tenant TEC que los posee.
/// Es Composición en el registro de módulos: compone el aprovisionamiento de la demo con las tablas Inbound.
/// </para>
/// </summary>
public static class InboundDemoSeeder
{
    public const string ClaveConfiguracion = "DatosPrueba:Inbound:Activo";

    /// <summary>La versión del texto del consentimiento de lectura que registra la siembra: sin contenido legal, solo la marca.</summary>
    public const string VersionTextoConsentimiento = "siembra-demo";

    public const string NombreTenantTce = "Logística Delta Sur S.A. (Inbound demo)";
    public const string NombreTenantMoncayo = "Montajes Moncayo S.L. (Inbound demo)";
    public const string NombreTenantRibera = "Electricidad Ribera Baja S.L. (Inbound demo)";
    public const string NombreTenantSomontano = "Limpiezas Somontano S.L. (Inbound demo)";

    /// <summary>Para la allowlist de <see cref="RetiradaTenantDemoService.NombresTenantsDeDemo"/>.</summary>
    public static readonly IReadOnlyList<string> NombresTenants =
        [NombreTenantTce, NombreTenantMoncayo, NombreTenantRibera, NombreTenantSomontano];

    public const string EmailAdministradorTce = "admin.deltasur.inbound@caemanager.local";
    public const string EmailGestoraTce = "gestora.deltasur.inbound@caemanager.local";
    public const string EmailUsuarioMoncayo = "usuario.moncayo.inbound@caemanager.local";
    public const string EmailUsuarioRibera = "usuario.ribera.inbound@caemanager.local";
    public const string EmailUsuarioSomontano = "usuario.somontano.inbound@caemanager.local";

    // DI-05 sigue abierta: el selector de Centros exige un Cliente empresarial distinto de la Empresa propia.
    private const string RazonSocialTce = "Logística Delta Sur S.A.";
    private static readonly string CifTce = DatosPruebaSeeder.GenerarCifValido(8_300_100);
    public const string ClienteEmpresarial = "Centros Delta Sur S.A.";
    private static readonly string CifClienteEmpresarial = DatosPruebaSeeder.GenerarCifValido(8_300_000);
    public const string Moncayo = "Montajes Moncayo S.L.";
    public const string Ribera = "Electricidad Ribera Baja S.L.";
    public const string Somontano = "Limpiezas Somontano S.L.";

    public const string CentroZaragoza = "Plataforma logística Zaragoza Norte";
    public const string CentroHuesca = "Almacén regulador Huesca";
    public const string CentroTeruel = "Centro de cross-docking Teruel";

    /// <summary>
    /// Las notas de cada contrato sembrado, únicas en el Tenant TCE: con ellas la siembra reencuentra sus contratos en otro
    /// arranque (el Tenant TEC necesita su Id y su Centro para las asignaciones) sin una columna propia.
    /// </summary>
    public static class Contratos
    {
        public const string MoncayoActivo = "Montaje y revisión de estanterías de la nave 2.";
        public const string MoncayoFinalizado = "Ampliación del muelle de carga (obra terminada).";
        public const string MoncayoSinVincular = "Mantenimiento de puertas seccionales.";
        public const string RiberaPendiente = "Revisión de la instalación eléctrica de baja tensión.";
        public const string RiberaSuspendido = "Sustitución de luminarias del almacén.";
        public const string SomontanoRechazado = "Limpieza industrial de la zona de cross-docking.";
        public const string SomontanoCancelado = "Limpieza de fin de obra (no llegó a empezar).";

        public static readonly IReadOnlyList<string> Todas =
            [MoncayoActivo, MoncayoFinalizado, MoncayoSinVincular, RiberaPendiente, RiberaSuspendido, SomontanoRechazado, SomontanoCancelado];
    }

    // Tipos del catálogo de serie, copiado a cada Tenant al aprovisionarlo.
    private const string AptitudMedica = "Certificado de aptitud médica";
    private const string EntregaEpi = "Entrega de EPI";
    private const string FormacionArt19 = "Formación PRL del puesto";
    private const string Rnt = "RNT";
    private const string CorrienteSeguridadSocial = "Certificado de estar al corriente con la Seguridad Social";
    private const string CorrienteHacienda = "Certificado de estar al corriente con Hacienda";
    private const string SeguroResponsabilidadCivil = "Seguro de Responsabilidad Civil";
    private const string CoberturaSeguro = "Cobertura mínima de 600.000 € por siniestro.";

    /// <summary>
    /// El sustituto de <see cref="AptitudMedica"/> en el lote de staging (D7, DECISION_LOG 2026-11-17 y 2026-12-19: de los
    /// tipos de salud, allí solo se copia el certificado de aptitud, y el recorrido no lo usa): la formación en trabajos en altura, que es de Trabajador, no
    /// revela salud y cuadra con el criterio del requisito del Centro.
    /// </summary>
    public const string TipoTrabajosEnAltura = "Trabajos en altura";

    /// <summary>Días de tolerancia de los requisitos que la admiten (R-6 la niega a salud, formación PRL y seguros).</summary>
    public const int ToleranciaDias = 15;

    /// <summary>
    /// Lo que separa la siembra de Development de la administrativa (<see cref="InboundDemoAdministrativa"/>): de dónde sale
    /// la contraseña de cada cuenta NUEVA, en qué dominio están las cuentas, el día al que se anclan las fechas y si el
    /// catálogo de cada Tenant se copia sin los tipos de salud, salvo el certificado de aptitud (D7), con la formación en altura en el lugar de la aptitud
    /// médica. Solo la orden administrativa permite reparar el seguro antiguo.
    /// </summary>
    internal sealed record Parametros(
        Func<string, CredencialesDemo> CredencialesDe, CuentasInboundDemo Cuentas, DateOnly Hoy, bool SinTiposDeSalud,
        bool RepararSeguro = false)
    {
        /// <summary>El tipo de Trabajador que bloquea el acceso al Centro de Zaragoza, y su criterio.</summary>
        public (string Tipo, string Criterio) Bloqueante => SinTiposDeSalud
            ? (TipoTrabajosEnAltura, "Formación vigente en trabajos en altura.")
            : (AptitudMedica, "Apto para trabajos en altura.");
    }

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
                "siembra datos Inbound con la contraseña pública de la demo local (CredencialesDemo).");
    }

    public static async Task SeedAsync(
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
            return;

        RechazarFueraDeDevelopment(configuration, entorno);

        var credenciales = CredencialesDemo.Resolver(configuration, entorno);
        await SembrarLoteInboundAsync(
            dbContext, userManager, userStore, almacen, entorno,
            new Parametros(_ => credenciales, CuentasInboundDemo.Locales, DiaDeNegocio.Hoy(), SinTiposDeSalud: false),
            logger, cancellationToken);
    }

    /// <summary>
    /// Antes de escribir nada: un Tenant que ya se llame como uno de esta siembra y no tenga el marcador de datos de demo no
    /// es de esta siembra (podría ser real), y <c>AprovisionarTenantAsync</c> lo adoptaría por su nombre.
    /// </summary>
    internal static async Task RechazarNombresOcupadosPorUnTenantSinMarcadorAsync(
        CaeManagerDbContext dbContext, CancellationToken cancellationToken)
    {
        var ajenos = await dbContext.Tenants
            .Where(t => NombresTenants.Contains(t.Nombre) && t.DatosDemoCompletadosEnUtc == null)
            .Select(t => t.Nombre)
            .ToListAsync(cancellationToken);
        if (ajenos.Count > 0)
            throw new InvalidOperationException(
                $"La siembra Inbound no escribe en {string.Join(", ", ajenos)}: ya existen sin el marcador de datos de demo.");
    }

    /// <summary>
    /// El lote, SIN la guarda de Development: lo llaman <see cref="SeedAsync"/> (después de su guarda) y la vía
    /// administrativa <see cref="InboundDemoAdministrativa"/> (después de las suyas, solo desde su modo de línea de órdenes;
    /// lo vigila <c>InboundDemoSoloDesdeElModoCliTests</c>). No envía correo ni llama a ningún Command de aprovisionamiento:
    /// las cuentas nacen confirmadas y con su contraseña, sin invitación.
    /// </summary>
    /// <returns>Si esta pasada reparó la Empresa propia o el seguro del Tenant TCE o completó el cierre de la obra.</returns>
    internal static async Task<bool> SembrarLoteInboundAsync(
        CaeManagerDbContext dbContext,
        UserManager<ApplicationUser> userManager,
        IUserStore<ApplicationUser> userStore,
        IFileStorageService almacen,
        IHostEnvironment entorno,
        Parametros parametros,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        var hoy = parametros.Hoy;
        var cuentas = parametros.Cuentas;

        async Task<ApplicationUser> UsuarioAsync(Guid tenantId, string email, string nombre, string rol, bool segundoFactor)
        {
            var usuario = await Aprovisionamiento.CrearUsuarioConsultoraAsync(
                              dbContext, userManager, parametros.CredencialesDe(email), logger, tenantId, email, nombre, rol, cancellationToken)
                          ?? throw new InvalidOperationException($"No se pudo sembrar el usuario Inbound {email}.");

            using (AmbitoTenantExplicito.Establecer(tenantId))
            {
                // El alta de la cuenta, la de su rol y la aceptación de términos son guardados distintos: una pasada cortada
                // entre ellos deja una cuenta sin rol que la siguiente reutilizaría tal cual (y la cartera de la Gestora CAE no
                // se podría emitir). Solo una cuenta sin ningún rol se completa: la interfaz mantiene siempre un rol, así que
                // uno que el revisor haya cambiado no se toca.
                if ((await userManager.GetRolesAsync(usuario)).Count == 0)
                {
                    var conRol = await userManager.AddToRoleAsync(usuario, rol);
                    if (!conRol.Succeeded)
                        throw new InvalidOperationException(
                            $"No se pudo asignar el rol {rol} al usuario Inbound {email}: " +
                            string.Join(", ", conRol.Errors.Select(e => e.Description)));
                    if (!await dbContext.AceptacionesTerminos.AnyAsync(a => a.UsuarioId == usuario.Id, cancellationToken))
                        await AceptacionTerminosSeedHelper.AceptarParaUsuarioDeSemillaAsync(dbContext, usuario.Id, cancellationToken);
                }

                // P1-13: todo Administrador lleva 2FA. Solo si aún no la tiene, para que otro arranque no reescriba la cuenta.
                if (segundoFactor && !usuario.TwoFactorEnabled)
                    await IdentitySeeder.AsignarSegundoFactorDeSiembraAsync(usuario, userManager, userStore, entorno, cancellationToken);
            }

            return usuario;
        }

        async Task<Guid> TenantAsync(string nombre) =>
            await Aprovisionamiento.AprovisionarTenantAsync(
                dbContext, nombre, PerfilVocabularioTenant.ClienteDirecto, logger, cancellationToken,
                esOperadorCaeExterno: false, marcarComoDemo: true, sinTiposDeSalud: parametros.SinTiposDeSalud);

        await RechazarNombresOcupadosPorUnTenantSinMarcadorAsync(dbContext, cancellationToken);

        // ── Tenants y cuentas ─────────────────────────────────────────────────────────────────────────────────────
        var tceId = await TenantAsync(NombreTenantTce);
        var administradorTce = await UsuarioAsync(
            tceId, cuentas.AdministradorTce, "Administración Logística Delta Sur (Inbound demo)", Roles.Administrador, segundoFactor: true);
        var gestoraTce = await UsuarioAsync(
            tceId, cuentas.GestoraTce, "Gestora CAE Logística Delta Sur (Inbound demo)", Roles.GestorCae, segundoFactor: false);

        var tecs = new List<TenantTec>();
        foreach (var (nombreTenant, razonSocial, email, indice) in new[]
                 {
                     (NombreTenantMoncayo, Moncayo, cuentas.UsuarioMoncayo, 0),
                     (NombreTenantRibera, Ribera, cuentas.UsuarioRibera, 1),
                     (NombreTenantSomontano, Somontano, cuentas.UsuarioSomontano, 2),
                 })
        {
            var tenantId = await TenantAsync(nombreTenant);
            // El Usuario único del Tenant TEC es su Administrador: con 2FA de siembra, como todo Administrador.
            var usuario = await UsuarioAsync(
                tenantId, email, $"Usuario único {razonSocial} (Inbound demo)", Roles.Administrador, segundoFactor: true);
            tecs.Add(new TenantTec(tenantId, indice, razonSocial, CifDeTec(indice), usuario.Id));
        }

        // ── Tenant TCE ───────────────────────────────────────────────────────────────────────────────────────────
        var reparoTce = false;
        using (AmbitoTenantExplicito.Establecer(tceId))
        {
            // Sembrado ya si tiene historial de vigencia: ninguna pantalla lo edita ni lo borra (cae_app_runtime solo lo lee
            // y lo añade). El alta del Tenant TCE incluye la cartera de la Gestora CAE en la misma transacción.
            // Solo queda para después el cierre de la obra, que depende de la retirada en el Tenant TEC.
            if (!await dbContext.HistorialVigenciaContratos.AnyAsync(cancellationToken))
                await EnUnaTransaccionAsync(dbContext, logger, NombreTenantTce, async c =>
                {
                    var writer = new AsignacionesOperativasWriter(
                        dbContext, new TenantActualAmbiental { TenantId = tceId }, new EscenariosDireccionDemoSeeder.ActorDeSiembra());
                    await writer.AsegurarOperacionRaizAsync(tceId, DateTime.UtcNow.AddDays(-180), c);
                    await dbContext.SaveChangesAsync(c);
                    await writer.AsegurarCarteraTenantEnteroAsync(tceId, gestoraTce.Id, c);
                    await dbContext.SaveChangesAsync(c);

                    await SiembraEmpresaPropia.AsegurarAsync(dbContext, tceId, RazonSocialTce, CifTce, c);
                    await new ConstructorTce(dbContext, hoy, administradorTce.Id, tecs, parametros.Bloqueante).ConstruirAsync(c);
                }, cancellationToken);
            else
            {
                reparoTce = await SiembraEmpresaPropia.RepararTceInboundAsync(
                    dbContext, tceId, NombreTenantTce, RazonSocialTce, "Logística Delta Sur, S.A.", CifTce, logger, cancellationToken);
                if (parametros.RepararSeguro)
                    reparoTce |= await RepararSeguroAsync(dbContext, tceId, logger, cancellationToken);
            }

            // Un Tenant TEC sembrado sin sus contratos se quedaría sin asignaciones en las siguientes pasadas.
            if (!await dbContext.HistorialVigenciaContratos.AnyAsync(cancellationToken))
            {
                dbContext.ChangeTracker.Clear();
                logger.LogWarning("La siembra Inbound deja sin sembrar los Tenants TEC: {Tce} no quedó sembrado.", NombreTenantTce);
                return reparoTce;
            }

            // Los contratos de la siembra de cada Tenant TEC, por sus Notas. Solo los vinculados con ese Tenant TEC y, si el
            // revisor ha repetido unas Notas en otro contrato, el más antiguo: las Notas son un campo libre y editable.
            var contratosPorTec = new Dictionary<Guid, Dictionary<string, ContratoSembrado>>();
            var deLaSiembra = await dbContext.ContratosAcceso
                .Where(c => c.Notas != null && Contratos.Todas.Contains(c.Notas) && c.TenantContratistaId != null)
                .Select(c => new
                {
                    c.Id,
                    c.CentroId,
                    Notas = c.Notas!,
                    Tec = c.TenantContratistaId!.Value,
                    c.FechaInicio,
                    c.FechaFin,
                    c.Estado,
                    c.FechaCierreReal
                })
                .ToListAsync(cancellationToken);
            foreach (var grupo in deLaSiembra.GroupBy(c => c.Tec))
                contratosPorTec[grupo.Key] = grupo.GroupBy(c => c.Notas)
                    .Select(g => g.OrderBy(c => c.FechaInicio).ThenBy(c => c.Id).First())
                    .Where(c => c.Estado == EstadoContratoAcceso.Activo && c.FechaCierreReal is null)
                    .ToDictionary(c => c.Notas, c => new ContratoSembrado(c.Id, c.CentroId, c.FechaInicio, c.FechaFin));
            dbContext.ChangeTracker.Clear();

            foreach (var tec in tecs)
            {
                ContratoSembrado? obraParaCerrar = null;
                using (AmbitoTenantExplicito.Establecer(tec.Id))
                {
                    // Las bajas también cuentan para no reponer datos editados. Se conservan el Tenant propietario
                    // explícito y la RLS del ámbito.
                    var yaSembrado = await dbContext.Trabajadores.IgnoreQueryFilters().AnyAsync(t => t.TenantId == tec.Id, cancellationToken) || await dbContext.Documentos.IgnoreQueryFilters().AnyAsync(d => d.TenantId == tec.Id, cancellationToken);
                    var contratos = contratosPorTec.GetValueOrDefault(tec.Id) ?? new Dictionary<string, ContratoSembrado>();
                    if (!yaSembrado)
                    {
                        await EnUnaTransaccionAsync(dbContext, logger, tec.RazonSocial,
                            c => new ConstructorTec(dbContext, hoy, tec, tceId, contratos, parametros.Bloqueante.Tipo, logger).ConstruirAsync(c), cancellationToken);
                    }
                    dbContext.ChangeTracker.Clear();

                    if (tec.RazonSocial == Moncayo)
                    {
                        // Solo los Documentos de Moncayo se ofrecen a la Gestora CAE y necesitan archivo para ser Evidencias.
                        await AdjuntarArchivosDePruebaAsync(dbContext, almacen, tec.Id, cancellationToken);
                        dbContext.ChangeTracker.Clear();

                        if (contratos.TryGetValue(Contratos.MoncayoFinalizado, out var obra)
                            && await RetiradaDeObraConfirmadaAsync(dbContext, tec, tceId, obra, cancellationToken))
                            obraParaCerrar = obra;
                    }
                }

                // Al salir del ámbito del Tenant TEC se recupera el del Tenant TCE, propietario del contrato.
                if (obraParaCerrar is not null)
                    reparoTce |= await FinalizarObraMoncayoAsync(dbContext, tec, tceId, obraParaCerrar, cancellationToken);
            }
        }

        logger.LogInformation(
            "Siembra Inbound lista en {Entorno}: {Tce} y sus Tenants TEC {Tecs}.",
            entorno.EnvironmentName, NombreTenantTce, string.Join(", ", tecs.Select(t => t.RazonSocial)));
        return reparoTce;
    }

    // El Cliente empresarial cambió de razón social al separar la Empresa propia, pero conserva su CIF.
    // Si hay un requisito retirado y otro de sustitución, ninguno se considera el original.
    private static async Task<(PlantillaRequisitos Plantilla, TipoDocumento Tipo, RequisitoPlantilla Seguro, string? Motivo)?> SeguroDelLoteAsync(
        CaeManagerDbContext db, CancellationToken ct)
    {
        var tipo = await db.TiposDocumento.SingleOrDefaultAsync(t => t.Nombre == SeguroResponsabilidadCivil, ct);
        if (tipo is null || tipo.Archivado || tipo.AmbitoAplicacion != AmbitoAplicacion.Empresa)
            return null;

        var plantillas = await db.PlantillasRequisitos.Include(p => p.Requisitos)
            .Where(p => p.Tipo == TipoPlantillaRequisitos.ExigenciasClienteEmpresarial
                && db.Empresas.Any(e => e.Id == p.ClienteEmpresarialId && e.Cif == CifClienteEmpresarial))
            .ToListAsync(ct);
        if (plantillas is not [{ Activa: true } plantilla]
            || plantilla.Requisitos.Where(r => r.TipoDocumentoId == tipo.Id).ToList() is not [var seguro])
            return null;

        if (seguro is not
            {
                Activo: true, RequisitoBaseId: null, Entidad: EntidadRequisito.Empresa,
                Origen: OrigenRequisito.ExigenciaN3, NivelOrigen: NivelExigencia.N3, BaseNormativa: null, ReferenciaNormativa: null,
                ModoVigencia: ModoVigenciaRequisito.LaPoneElDocumento, VigenciaMeses: null, ToleranciaDias: null,
                BloqueaAcceso: true, BloqueaPago: false, Criterio: CoberturaSeguro, SePideA: DestinatarioRequisito.Todos,
                TiposContratacion: TiposContratacion.Todos, Equivalencias.Count: 0
            })
            return (plantilla, tipo, seguro, "el requisito difiere del lote original");

        var motivo = seguro.AmbitoDocumento == AmbitoDocumentoRequisito.GeneralTec
            ? null : await MotivoParaConservarSeguroAsync(db, plantilla, seguro, ct);
        return (plantilla, tipo, seguro, motivo);
    }

    // EditarRequisito renueva la versión incluso si solo cambia el ámbito. Exigimos las dos altas
    // sin usuario y ninguna modificación, también cuando el autor de una edición no se pudo resolver.
    private static async Task<string?> MotivoParaConservarSeguroAsync(
        CaeManagerDbContext db, PlantillaRequisitos plantilla, RequisitoPlantilla seguro, CancellationToken ct)
    {
        const string sinPrueba = "la auditoría no acredita que el seguro siga intacto";
        var registros = await db.RegistrosAuditoria
            .Where(r => (r.EntidadTipo == nameof(PlantillaRequisitos) && r.EntidadId == plantilla.Id)
                || (r.EntidadTipo == nameof(RequisitoPlantilla) && r.EntidadId == seguro.Id))
            .Select(r => new { r.EntidadTipo, r.Accion, r.UsuarioId, r.ActorRealUsuarioId, r.DatosDespues })
            .OrderBy(r => r.Accion == "Creado").Take(3).ToListAsync(ct);
        if (registros.Any(r => r.Accion != "Creado"))
            return "se editó el requisito o su plantilla";
        if (registros.Count != 2 || registros.Any(r => r.UsuarioId != null || r.ActorRealUsuarioId != null)
            || registros.FirstOrDefault(r => r.EntidadTipo == nameof(PlantillaRequisitos))?.DatosDespues is not { } altaPlantilla
            || registros.FirstOrDefault(r => r.EntidadTipo == nameof(RequisitoPlantilla))?.DatosDespues is not { } altaSeguro)
            return sinPrueba;

        try
        {
            using var raiz = JsonDocument.Parse(altaPlantilla);
            using var requisito = JsonDocument.Parse(altaSeguro);
            var intacto = raiz.RootElement.ValueKind == JsonValueKind.Object
                && raiz.RootElement.TryGetProperty(nameof(plantilla.Version), out var version)
                && version.ValueKind == JsonValueKind.String && version.TryGetGuid(out var inicial) && inicial == plantilla.Version
                && requisito.RootElement.ValueKind == JsonValueKind.Object
                && requisito.RootElement.TryGetProperty(nameof(seguro.AmbitoDocumento), out var ambito)
                && ambito.ValueKind == JsonValueKind.Number && ambito.TryGetInt32(out var inicialSeguro)
                && inicialSeguro == (int)seguro.AmbitoDocumento;
            return intacto ? null : sinPrueba;
        }
        catch (JsonException)
        {
            return sinPrueba;
        }
    }

    private const string FaltaSeguro = "falta el requisito original o no es único";

    internal static async Task<(bool General, string? Motivo)> MedirSeguroAsync(CaeManagerDbContext db, CancellationToken ct)
    {
        var lote = await SeguroDelLoteAsync(db, ct);
        if (lote is not { } actual)
            return (false, FaltaSeguro);
        return (actual.Seguro.Activo && actual.Seguro.AmbitoDocumento == AmbitoDocumentoRequisito.GeneralTec, actual.Motivo);
    }

    internal static async Task<bool> RepararSeguroAsync(CaeManagerDbContext db, Guid tceId, ILogger logger, CancellationToken ct)
    {
        if (db.TenantPropietarioId != tceId || !await db.Tenants.AnyAsync(
                t => t.Id == tceId && t.Nombre == NombreTenantTce && t.DatosDemoCompletadosEnUtc != null, ct))
        {
            logger.LogWarning("No se repara el seguro de la demo: no coinciden el ámbito, el nombre o el marcador del Tenant TCE.");
            return false;
        }

        var lote = await SeguroDelLoteAsync(db, ct);
        if (lote?.Seguro.AmbitoDocumento == AmbitoDocumentoRequisito.GeneralTec)
            return false;
        if (lote is not { Motivo: null } original || original.Seguro.AmbitoDocumento != AmbitoDocumentoRequisito.EspecificoTce)
        {
            logger.LogWarning("No se repara el seguro de la demo: {Motivo}.", lote?.Motivo ?? FaltaSeguro);
            return false;
        }

        original.Plantilla.EditarRequisito(original.Seguro.Id, original.Tipo, null, new AtributosRequisito(
            OrigenRequisito.ExigenciaN3, ModoVigenciaRequisito.LaPoneElDocumento, null, null, true, CoberturaSeguro,
            DestinatarioRequisito.Todos, TiposContratacion.Todos, [], AmbitoDocumentoRequisito.GeneralTec));
        try
        {
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateConcurrencyException)
        {
            logger.LogWarning("No se repara el seguro de la demo: la plantilla cambió durante la pasada.");
            return false;
        }
    }

    private sealed record TenantTec(Guid Id, int Indice, string RazonSocial, string Cif, Guid UsuarioUnicoId);

    private sealed record ContratoSembrado(Guid Id, Guid CentroId, DateOnly FechaInicio, DateOnly? FechaFin);

    // B095 impide insertar incluso una Asignación histórica tras el cierre. La retirada ya confirmada
    // en el Tenant TEC permite reanudar el cierre si la pasada se cortó entre ambas transacciones.
    private static async Task<bool> RetiradaDeObraConfirmadaAsync(
        CaeManagerDbContext db, TenantTec tec, Guid tceId, ContratoSembrado obra, CancellationToken ct)
    {
        if (obra.FechaFin is not { } fin)
            return false;

        var alta = obra.FechaInicio.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        var retirada = fin.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        return await db.AsignacionesTrabajadorContratoAcceso.AnyAsync(a =>
            a.TenantId == tec.Id && a.TenantTceId == tceId && a.ContratoAccesoId == obra.Id && a.CentroId == obra.CentroId
            && a.AsignadaPorUsuarioId == tec.UsuarioUnicoId && a.AsignadaEnUtc == alta
            && a.RetiradaPorUsuarioId == tec.UsuarioUnicoId && a.RetiradaEnUtc == retirada, ct);
    }

    private static async Task<bool> FinalizarObraMoncayoAsync(
        CaeManagerDbContext db, TenantTec tec, Guid tceId, ContratoSembrado obra, CancellationToken ct)
    {
        if (obra.FechaFin is not { } fin)
            return false;

        var contrato = await db.ContratosAcceso.AsTracking().SingleOrDefaultAsync(c =>
            c.TenantId == tceId && c.Id == obra.Id && c.CentroId == obra.CentroId && c.TenantContratistaId == tec.Id
            && c.Notas == Contratos.MoncayoFinalizado && c.Tipo == TipoContratoAcceso.Obra
            && c.FechaInicio == obra.FechaInicio && c.FechaFin == fin
            && c.Estado == EstadoContratoAcceso.Activo && c.FechaCierreReal == null, ct);
        if (contrato is null)
            return false;

        contrato.Finalizar(fin);
        await db.SaveChangesAsync(ct);
        db.ChangeTracker.Clear();
        return true;
    }

    /// <summary>Los Tenants TEC del lote, en el orden en que se aprovisionan (su índice fija el CIF y los DNI).</summary>
    internal static readonly IReadOnlyList<(string NombreTenant, string RazonSocial, int Indice)> TenantsTec =
        [(NombreTenantMoncayo, Moncayo, 0), (NombreTenantRibera, Ribera, 1), (NombreTenantSomontano, Somontano, 2)];

    /// <summary>El CIF de la Empresa propia del Tenant TEC de ese índice: es la marca de versión del lote en ese Tenant.</summary>
    internal static string CifDeTec(int indice) => DatosPruebaSeeder.GenerarCifValido(8_300_001 + indice);

    /// <summary>
    /// Siembra un Tenant entero en una transacción (la de <see cref="TransaccionDeComando"/>, dentro de la estrategia de
    /// reintento). Si choca con un índice único —lo dado de baja a mano desde la interfaz sigue ocupando su CIF o su DNI—,
    /// avisa y deja ese Tenant como está en vez de tumbar el arranque de Development.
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
                "La siembra Inbound no repone {Nombre}: choca con datos dados de baja a mano. Retira los Tenants de la demo para sembrarlos de nuevo.",
                nombre);
        }
    }

    /// <summary>
    /// Adjunta el PDF de prueba (<see cref="InboundDemoPdf"/>) a cada Documento vivo del Tenant que aún no tiene archivo, por
    /// el camino de la subida real: <see cref="IFileStorageService.GuardarAsync"/> bajo el Tenant propietario (el ámbito
    /// explícito del llamante) y <see cref="Documento.AdjuntarArchivo"/>. Es idempotente por construcción: un Documento con
    /// archivo no se toca, así que una segunda pasada no escribe nada y no duplica ficheros. Cubre también los Documentos de una
    /// base ya sembrada antes de este paso, que no entran en la siembra inicial del Tenant (ya cuenta como sembrado).
    ///
    /// <para>
    /// Regla declarada: en este Tenant de demo, «sin archivo» significa «sin el PDF de prueba», también para un Documento que
    /// alguien creó a mano sin archivo. Lo que sí se respeta es la supresión: un Documento anonimizado (su archivo se borró
    /// por retención) no recupera uno, y los dados de baja y los sustituidos del historial (inmutable) tampoco se tocan.
    /// </para>
    ///
    /// <para>
    /// Un Documento por guardado: si el guardado falla, el fichero recién escrito se retira (sin el token de la siembra, que
    /// puede ser la causa) y no queda nada en el almacén sin fila que lo referencie. No crea Evidencias: nacen de la
    /// validación del Gestor CAE. La retirada de los Tenants de la demo (<see cref="RetiradaTenantDemoService"/>) no borra
    /// los ficheros del almacén de un Tenant, como con cualquier Documento que se suba a mano en él.
    /// </para>
    /// </summary>
    internal static async Task AdjuntarArchivosDePruebaAsync(
        CaeManagerDbContext db, IFileStorageService almacen, Guid tenantId, CancellationToken cancellationToken)
    {
        var sinArchivo = await db.Documentos
            .Operativos()
            .Where(d => d.TenantId == tenantId && d.ArchivoUrl == null && d.AnonimizadoEnUtc == null)
            .ToListAsync(cancellationToken);
        if (sinArchivo.Count == 0)
            return;

        var soloConclusionPorTipo = await db.TiposDocumento
            .ToDictionaryAsync(t => t.Id, t => t.SoloConclusionAptitud || t.Nombre == AptitudMedica, cancellationToken);

        foreach (var documento in sinArchivo)
        {
            var texto = InboundDemoPdf.TextoDe(soloConclusionPorTipo.GetValueOrDefault(documento.TipoDocumentoId));
            string clave;
            using (var pdf = new MemoryStream(InboundDemoPdf.Generar(texto), writable: false))
                clave = await almacen.GuardarAsync(pdf, "documento.pdf", cancellationToken);

            try
            {
                documento.AdjuntarArchivo(clave);
                await db.SaveChangesAsync(cancellationToken);
            }
            catch
            {
                try
                {
                    await almacen.EliminarAsync(clave, CancellationToken.None);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Limpieza de mejor esfuerzo: no puede sustituir a la excepción original.
                }

                db.ChangeTracker.Clear();
                throw;
            }
        }
    }

    private static async Task<Dictionary<string, TipoDocumento>> TiposAsync(CaeManagerDbContext db, CancellationToken cancellationToken) =>
        await db.TiposDocumento.ToDictionaryAsync(t => t.Nombre, cancellationToken);

    private static TipoDocumento Tipo(Dictionary<string, TipoDocumento> tipos, string nombre) =>
        tipos.TryGetValue(nombre, out var tipo)
            ? tipo
            : throw new InvalidOperationException($"El catálogo del Tenant no tiene el Tipo de documento «{nombre}».");

    /// <summary>El Tenant TCE: Cliente empresarial, Centros, contrapartes locales, contratos de acceso y plantillas.</summary>
    private sealed class ConstructorTce(
        CaeManagerDbContext db, DateOnly hoy, Guid administradorId, IReadOnlyList<TenantTec> tecs, (string Tipo, string Criterio) bloqueante)
    {
        private readonly DateTime _ahora = DateTime.UtcNow;

        public async Task ConstruirAsync(CancellationToken cancellationToken)
        {
            // Reconciliador por artefacto, no por Tenant: cada pieza se busca antes de crearla, así que una pasada cortada a
            // medias se completa en la siguiente en vez de volver a crear lo que ya está (y chocar con sus índices únicos).
            var cliente = await EmpresaAsync(ClienteEmpresarial, () => Empresa.CrearComoCliente(
                ClienteEmpresarial, CifClienteEmpresarial, esCritico: true, notas: null, ejecutivoUsuarioId: null), cancellationToken);

            // Cada Empresa contratista tiene en el Tenant TCE su Empresa contraparte local, con el mismo CIF que su Empresa
            // propia en el Tenant TEC: es la que nombra el contrato (EmpresaContratistaId), no el Tenant TEC. Se da de alta
            // como Subcontrata porque el alta de una Empresa contratista Inbound aún no existe (B-06 y B-07).
            var contrapartes = new Dictionary<string, Empresa>();
            foreach (var tec in tecs)
                contrapartes[tec.RazonSocial] = await EmpresaAsync(tec.RazonSocial, () =>
                    Empresa.CrearComoSubcontrata(tec.RazonSocial, tec.Cif, NivelServicioSubcontrata.Gestionada.ToString()), cancellationToken);

            var zaragoza = await CentroAsync(cliente, CentroZaragoza, "ZGZ-N", "Polígono Plaza, calle B, 50197 Zaragoza", cancellationToken);
            var huesca = await CentroAsync(cliente, CentroHuesca, "HU-R", "Polígono Sepes, nave 14, 22006 Huesca", cancellationToken);
            var teruel = await CentroAsync(cliente, CentroTeruel, "TE-X", "Plataforma Platea, parcela 7, 44195 Teruel", cancellationToken);

            // Los contratos y las plantillas que falten van en un único guardado: o entran todos o ninguno.
            var existentes = (await db.ContratosAcceso
                    .Where(c => c.Notas != null && Contratos.Todas.Contains(c.Notas))
                    .Select(c => c.Notas!)
                    .ToListAsync(cancellationToken))
                .ToHashSet();

            Guid TecDe(string razonSocial) => tecs.Single(t => t.RazonSocial == razonSocial).Id;

            void Contrato(
                string razonSocial, Centro centro, string notas, DateOnly inicio, DateOnly? fin,
                CondicionesContratoAcceso? condiciones = null, bool pendiente = false, bool vincular = true,
                Action<ContratoAcceso>? despues = null)
            {
                if (existentes.Contains(notas))
                    return;

                var contrato = ContratoAcceso.Crear(
                    cliente.Id, centro.Id, contrapartes[razonSocial].Id, inicio, fin, notas, condiciones, pendienteDeConfirmar: pendiente);
                if (vincular)
                    contrato.VincularTenantContratista(TecDe(razonSocial));
                despues?.Invoke(contrato);
                db.ContratosAcceso.Add(contrato);
            }

            // Activo con todas sus condiciones y dos cambios de fin en el historial (una edición y una renovación).
            Contrato(
                Moncayo, zaragoza, Contratos.MoncayoActivo, hoy.AddDays(-120), hoy.AddDays(30),
                new CondicionesContratoAcceso(
                    TipoContratoAcceso.Recurrente, PropiaActividadContrato.Si, nivelMaxSubcontrata: 1,
                    cupoTrabajadores: 8, cupoSubcontratas: 1, motivoCupo: "Aforo de la nave 2 durante el montaje."),
                despues: c =>
                {
                    c.Actualizar(hoy.AddDays(60), CambioNotasContrato.Conservar, administradorId, _ahora.AddDays(-40));
                    c.Renovar(hoy.AddDays(245), administradorId, _ahora.AddDays(-5));
                });

            Contrato(
                Moncayo, huesca, Contratos.MoncayoFinalizado, hoy.AddDays(-300), hoy.AddDays(-20),
                new CondicionesContratoAcceso(TipoContratoAcceso.Obra, PropiaActividadContrato.No, 0, null, null, null));

            // Activo, indefinido, sin condiciones fijadas y sin vincular con el Tenant TEC.
            Contrato(Moncayo, teruel, Contratos.MoncayoSinVincular, hoy.AddDays(-60), null, vincular: false);

            Contrato(
                Ribera, zaragoza, Contratos.RiberaPendiente, hoy.AddDays(-3), hoy.AddDays(180),
                new CondicionesContratoAcceso(TipoContratoAcceso.Temporal, PropiaActividadContrato.NoLoSe, 2, null, null, null),
                pendiente: true);

            Contrato(
                Ribera, huesca, Contratos.RiberaSuspendido, hoy.AddDays(-45), hoy.AddDays(90),
                new CondicionesContratoAcceso(TipoContratoAcceso.Puntual, PropiaActividadContrato.No, 0, 4, null, "Turno de noche con aforo reducido."),
                despues: c => c.Suspender());

            Contrato(Somontano, teruel, Contratos.SomontanoRechazado, hoy.AddDays(-10), hoy.AddDays(355), pendiente: true,
                despues: c => c.RechazarPorTenantContratista());

            Contrato(Somontano, zaragoza, Contratos.SomontanoCancelado, hoy.AddDays(30), hoy.AddDays(45),
                despues: c => c.Cancelar(hoy, tieneActividad: false));

            await PlantillasAsync(cliente, zaragoza, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
        }

        private async Task<Empresa> EmpresaAsync(string razonSocial, Func<Empresa> crear, CancellationToken cancellationToken)
        {
            if (await db.Empresas.FirstOrDefaultAsync(e => e.RazonSocial == razonSocial, cancellationToken) is { } existente)
                return existente;

            var empresa = crear();
            db.Empresas.Add(empresa);
            await db.SaveChangesAsync(cancellationToken);
            return empresa;
        }

        private async Task<Centro> CentroAsync(Empresa cliente, string nombre, string codigo, string direccion, CancellationToken cancellationToken)
        {
            if (await db.Centros.FirstOrDefaultAsync(c => c.Nombre == nombre, cancellationToken) is { } existente)
                return existente;

            // La demo simula un alta Outbound del Cliente empresarial que después se usa en contratos Inbound.
            var centro = new Centro(
                ViaAltaCentro.Outbound,
                cliente.Id, cliente.Id, nombre: nombre, codigoCentro: codigo, direccion: direccion, contacto: null, contratoVigenteHasta: null);
            db.Centros.Add(centro);
            await db.SaveChangesAsync(cancellationToken);
            return centro;
        }

        private async Task PlantillasAsync(Empresa cliente, Centro centro, CancellationToken cancellationToken)
        {
            var tipos = await TiposAsync(db, cancellationToken);
            var hayDelCentro = await db.PlantillasRequisitos.AnyAsync(p => p.CentroId == centro.Id, cancellationToken);
            var hayExigencias = await db.PlantillasRequisitos.AnyAsync(p => p.ClienteEmpresarialId == cliente.Id, cancellationToken);

            AtributosRequisito Atributos(
                TipoDocumento tipo, OrigenRequisito origen, ModoVigenciaRequisito modo, int? meses, bool bloquea, string? criterio,
                AmbitoDocumentoRequisito ambito) =>
                new(origen, modo, meses,
                    ToleranciaDias: modo != ModoVigenciaRequisito.SinVencimiento && ReglaToleranciaRequisito.AdmiteTolerancia(tipo) ? ToleranciaDias : null,
                    BloqueaAcceso: bloquea, Criterio: criterio, SePideA: DestinatarioRequisito.Todos,
                    TiposContratacion: TiposContratacion.Todos, Equivalencias: [], AmbitoDocumento: ambito);

            void Requisito(PlantillaRequisitos plantilla, string nombreTipo, OrigenRequisito origen, ModoVigenciaRequisito modo,
                int? meses, bool bloquea, string? criterio, AmbitoDocumentoRequisito ambito)
            {
                var tipo = Tipo(tipos, nombreTipo);
                plantilla.AnadirRequisito(tipo, requisitoBase: null, Atributos(tipo, origen, modo, meses, bloquea, criterio, ambito));
            }

            if (!hayDelCentro)
                PlantillaDelCentro();
            if (!hayExigencias)
                PlantillaDeExigencias();

            void PlantillaDelCentro()
            {
                var delCentro = PlantillaRequisitos.ParaCentro(centro.Id);
                Requisito(delCentro, bloqueante.Tipo, OrigenRequisito.PropioTenant, ModoVigenciaRequisito.Fija, 12, true,
                    bloqueante.Criterio, AmbitoDocumentoRequisito.GeneralTec);
                Requisito(delCentro, FormacionArt19, OrigenRequisito.PropioTenant, ModoVigenciaRequisito.SinVencimiento, null, true,
                    null, AmbitoDocumentoRequisito.GeneralTec);
                Requisito(delCentro, EntregaEpi, OrigenRequisito.PropioTenant, ModoVigenciaRequisito.SinVencimiento, null, false,
                    "Calzado de seguridad y chaleco de alta visibilidad.", AmbitoDocumentoRequisito.EspecificoCentro);
                db.PlantillasRequisitos.Add(delCentro);
            }

            void PlantillaDeExigencias()
            {
                var exigencias = PlantillaRequisitos.ParaExigenciasDe(cliente.Id);
                Requisito(exigencias, SeguroResponsabilidadCivil, OrigenRequisito.ExigenciaN3, ModoVigenciaRequisito.LaPoneElDocumento, null, true,
                    CoberturaSeguro, AmbitoDocumentoRequisito.GeneralTec);
                Requisito(exigencias, CorrienteSeguridadSocial, OrigenRequisito.ExigenciaN3, ModoVigenciaRequisito.Fija, 1, true,
                    null, AmbitoDocumentoRequisito.GeneralTec);
                Requisito(exigencias, CorrienteHacienda, OrigenRequisito.ExigenciaN3, ModoVigenciaRequisito.Fija, 12, false,
                    null, AmbitoDocumentoRequisito.GeneralTec);
                Requisito(exigencias, Rnt, OrigenRequisito.ExigenciaN3, ModoVigenciaRequisito.Fija, 1, false,
                    null, AmbitoDocumentoRequisito.GeneralTec);
                db.PlantillasRequisitos.Add(exigencias);
            }
        }
    }

    /// <summary>
    /// Un Tenant TEC: Empresa propia, Trabajadores con documentación en varios estados y, si tiene contrato vinculado que lo
    /// admita, la lectura del Tenant TCE tal como la exige B-09a2: el consentimiento único del Tenant TEC, la confirmación del
    /// Tenant TCE y la asignación de sus Trabajadores a cada contrato y a su Centro. Las mismas entidades de dominio que usan
    /// los Commands del Tenant TEC (<c>DarConsentimientoLectura</c>, <c>DecidirTenantTce</c> y
    /// <c>AsignarTrabajadorContratoAcceso</c>), todas por su Usuario único, el Administrador del Tenant TEC.
    /// </summary>
    private sealed class ConstructorTec(
        CaeManagerDbContext db, DateOnly hoy, TenantTec tec, Guid tceId, IReadOnlyDictionary<string, ContratoSembrado> contratos,
        string tipoBloqueante, ILogger logger)
    {
        // Personas inventadas, tres por Tenant TEC en el orden en que se aprovisionan.
        private static readonly (string Nombre, string Apellidos)[,] Personas =
        {
            { ("Laura", "Gimeno Royo"), ("Javier", "Lasheras Pina"), ("Marina", "Bielsa Cortés") },
            { ("Óscar", "Lacambra Sesé"), ("Pilar", "Aznárez Ubieto"), ("Rubén", "Escartín Mur") },
            { ("Nerea", "Salcedo Abad"), ("Iván", "Ferrer Larrosa"), ("Sara", "Molinos Badía") },
        };

        public async Task ConstruirAsync(CancellationToken cancellationToken)
        {
            var propia = await SiembraEmpresaPropia.AsegurarAsync(db, tec.Id, tec.RazonSocial, tec.Cif, cancellationToken);
            var dnis = Enumerable.Range(0, Personas.GetLength(1))
                .Select(i => DatosPruebaSeeder.GenerarDniValido(63_100_000 + tec.Indice * 10 + i)).ToList();

            // Trabajadores y documentación van en un único guardado: o entran todos o ninguno.
            if (!await db.Trabajadores.AnyAsync(t => t.Dni != null && dnis.Contains(t.Dni), cancellationToken))
                await DocumentacionAsync(propia, dnis, cancellationToken);

            var porDni = await db.Trabajadores
                .Where(t => t.Dni != null && dnis.Contains(t.Dni))
                .ToDictionaryAsync(t => t.Dni!, t => t.Id, cancellationToken);
            await LecturaAsync(propia.Id, dnis.Select(d => porDni[d]).ToList(), cancellationToken);
        }

        private async Task DocumentacionAsync(Empresa propia, IReadOnlyList<string> dnis, CancellationToken cancellationToken)
        {
            var tipos = await TiposAsync(db, cancellationToken);

            // Documentos de Empresa: al día, a punto de vencer y vencido hace pocos días (dentro de la tolerancia del
            // requisito del Tenant TCE que la admite).
            db.Documentos.Add(Documento.DeEmpresa(propia.Id, Tipo(tipos, SeguroResponsabilidadCivil).Id, hoy.AddMonths(-3), VigenciaDocumento.VenceEl(hoy.AddDays(270))));
            db.Documentos.Add(Documento.DeEmpresa(propia.Id, Tipo(tipos, CorrienteSeguridadSocial).Id, hoy.AddDays(-35), VigenciaDocumento.VenceEl(hoy.AddDays(-5))));
            db.Documentos.Add(Documento.DeEmpresa(propia.Id, Tipo(tipos, CorrienteHacienda).Id, hoy.AddMonths(-11), VigenciaDocumento.VenceEl(hoy.AddDays(12))));

            // Trabajadores: el primero al día, el segundo con la aptitud médica vencida y el tercero sin la aptitud y con la
            // fecha de vencimiento de la EPI sin confirmar.
            var trabajadores = new List<Trabajador>();
            for (var i = 0; i < Personas.GetLength(1); i++)
            {
                var (nombre, apellidos) = Personas[tec.Indice, i];
                var trabajador = Trabajador.DeEmpresa(propia.Id, nombre, apellidos, dnis[i], fechaNacimiento: hoy.AddYears(-30 - i));
                db.Trabajadores.Add(trabajador);
                trabajadores.Add(trabajador);
            }

            Documento DeTrabajador(Trabajador t, string nombreTipo, DateOnly emision, VigenciaDocumento vigencia)
            {
                var documento = Documento.DeTrabajador(t.Id, Tipo(tipos, nombreTipo).Id, emision, vigencia);
                db.Documentos.Add(documento);
                return documento;
            }

            // El tipo que bloquea el acceso al Centro: la aptitud médica en Development y, en el lote de staging (D7), la
            // formación en trabajos en altura, con las mismas fechas.
            DeTrabajador(trabajadores[0], tipoBloqueante, hoy.AddMonths(-2), VigenciaDocumento.VenceEl(hoy.AddMonths(10)));
            DeTrabajador(trabajadores[0], FormacionArt19, hoy.AddMonths(-8), VigenciaDocumento.NoCaduca);
            DeTrabajador(trabajadores[0], EntregaEpi, hoy.AddMonths(-1), VigenciaDocumento.NoCaduca);
            DeTrabajador(trabajadores[1], tipoBloqueante, hoy.AddMonths(-13), VigenciaDocumento.VenceEl(hoy.AddDays(-30)));
            DeTrabajador(trabajadores[1], FormacionArt19, hoy.AddMonths(-20), VigenciaDocumento.NoCaduca);
            DeTrabajador(trabajadores[2], EntregaEpi, hoy.AddDays(-60), VigenciaDocumento.SinConfirmar);
            await db.SaveChangesAsync(cancellationToken);
        }

        /// <summary>
        /// La lectura del Tenant TCE, solo en Montajes Moncayo: su consentimiento único y la confirmación del Tenant TCE, desde
        /// el día en que empezó su contrato más antiguo; dos de sus tres Trabajadores asignados al contrato Activo y su Centro,
        /// y el tercero asignado al contrato Finalizado y retirado al terminar la obra. Como en el producto desde B-09a2, sin
        /// ninguna asignación el Tenant TCE solo lee los Documentos de la Empresa propia. El consentimiento y la confirmación se
        /// siembran siempre; las asignaciones, contrato a contrato, y se avisa en el log del contrato que no se encuentre.
        /// </summary>
        private async Task LecturaAsync(Guid empresaId, IReadOnlyList<Guid> trabajadores, CancellationToken cancellationToken)
        {
            if (tec.RazonSocial != Moncayo)
                return;

            // El consentimiento y la confirmación se siembran siempre: no dependen de ningún contrato.
            var desdeUtc = hoy.AddDays(-300).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
            db.ConsentimientosLecturaDocumental.Add(
                ConsentimientoLecturaDocumental.Otorgar(tec.UsuarioUnicoId, VersionTextoConsentimiento, desdeUtc, empresaId));
            db.ConfirmacionesTenantTce.Add(ConfirmacionTenantTce.Confirmar(tceId, tec.UsuarioUnicoId, desdeUtc));

            async Task<AsignacionTrabajadorContratoAcceso> AsignarAsync(ContratoSembrado contrato, Guid trabajadorId)
            {
                await db.BloquearAsignacionAsync(contrato.Id, trabajadorId, compartido: false, cancellationToken);
                var asignacion = AsignacionTrabajadorContratoAcceso.Asignar(
                    tceId, contrato.Id, contrato.CentroId, trabajadorId, tec.UsuarioUnicoId,
                    contrato.FechaInicio.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc));
                db.AsignacionesTrabajadorContratoAcceso.Add(asignacion);
                return asignacion;
            }

            // Si las Notas de un contrato cambiaron tras una pasada cortada, se omiten solo sus asignaciones y se avisa.
            // Dos de los tres Trabajadores quedan asignados al contrato Activo y a su Centro.
            if (contratos.TryGetValue(Contratos.MoncayoActivo, out var activo))
            {
                await AsignarAsync(activo, trabajadores[0]);
                await AsignarAsync(activo, trabajadores[1]);
            }
            else
                logger.LogWarning(
                    "La siembra Inbound omite en {Tec} las asignaciones del contrato «{Contrato}» porque no lo encuentra activo por las Notas.",
                    tec.RazonSocial, Contratos.MoncayoActivo);

            // La retirada al terminar la obra solo se admite sobre una asignación ya guardada.
            // Se guarda por segunda vez dentro de la misma transacción.
            if (!contratos.TryGetValue(Contratos.MoncayoFinalizado, out var obra) || obra.FechaFin is not { } fin)
            {
                logger.LogWarning(
                    "La siembra Inbound omite en {Tec} la asignación del contrato «{Contrato}» porque no encuentra la obra activa con fecha de fin.",
                    tec.RazonSocial, Contratos.MoncayoFinalizado);
                await db.SaveChangesAsync(cancellationToken);
                return;
            }
            var alTerminar = await AsignarAsync(obra, trabajadores[2]);
            await db.SaveChangesAsync(cancellationToken);

            alTerminar.Retirar(tec.UsuarioUnicoId, fin.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc));
            await db.SaveChangesAsync(cancellationToken);
        }
    }
}

/// <summary>
/// Las cinco cuentas de la siembra Inbound: el Administrador y la Gestora CAE del Tenant TCE y el Usuario único de cada
/// Tenant TEC. <see cref="Locales"/> son las de Development (<c>@caemanager.local</c>); <see cref="EnDominio"/> da las mismas
/// partes locales en el dominio de la vía administrativa.
/// </summary>
public sealed record CuentasInboundDemo(
    string AdministradorTce, string GestoraTce, string UsuarioMoncayo, string UsuarioRibera, string UsuarioSomontano)
{
    public static CuentasInboundDemo Locales { get; } = new(
        InboundDemoSeeder.EmailAdministradorTce, InboundDemoSeeder.EmailGestoraTce, InboundDemoSeeder.EmailUsuarioMoncayo,
        InboundDemoSeeder.EmailUsuarioRibera, InboundDemoSeeder.EmailUsuarioSomontano);

    public IReadOnlyList<string> Todas => [AdministradorTce, GestoraTce, UsuarioMoncayo, UsuarioRibera, UsuarioSomontano];

    public CuentasInboundDemo EnDominio(string dominio)
    {
        string En(string email) => $"{email[..email.IndexOf('@')]}@{dominio}";
        return new(En(AdministradorTce), En(GestoraTce), En(UsuarioMoncayo), En(UsuarioRibera), En(UsuarioSomontano));
    }
}
