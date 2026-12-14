using CaeManager.Application.Common;
using CaeManager.Domain.Common;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.Persistence.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace CaeManager.Infrastructure.Persistence.Seed;

/// <summary>
/// El marcador de Tenant TEC participante (<c>Tenants.EsParticipanteTec</c>, D3) de los tres Tenants TEC de
/// <see cref="InboundDemoSeeder"/>, para que el cierre de Outbound al Tenant TEC sin línea Outbound vigente se ejercite en la
/// demo de Development y en la de staging. Solo en Development, <see cref="SeedVolumenAsync"/> aplica las mismas
/// garantías al lote independiente de siete Tenants TEC de volumen. Ningún lote incluye a su Tenant TCE.
///
/// <para>
/// <b>Por qué con bootstrap.</b> El trigger <c>proteger_es_participante_tec</c> (migración <c>AnadeEsParticipanteTecATenants</c>)
/// rechaza poner el marcador a cualquier rol que no sea <c>cae_app_aprovisionamiento</c> o un superusuario, así que la siembra
/// de tráfico (<c>cae_app_runtime</c>) no puede escribirlo. El escritor de producción,
/// <c>MarcarTenantComoParticipanteTecCommand</c>, exige una Sesión Privilegiada de Aprovisionamiento que el arranque no tiene.
/// Se escribe, como la línea Inbound de <see cref="LineaInboundDemoSeeder"/>, con la identidad de bootstrap, que en
/// Development, CI y el servicio <c>migrador</c> de staging es <c>postgres</c>, superusuario. Diseño de D3, «Protección del
/// marcador en la base de datos», comprobación (2): los seeders de demo y de staging marcan con un rol que el trigger admite.
/// </para>
///
/// <para>
/// <b>Lo que acota esta excepción al escritor único.</b> En el arranque, solo en Development y con las claves de cada
/// siembra, se completan los tres Tenants TEC de <see cref="InboundDemoSeeder"/> o los siete de <see cref="InboundVolumenSeeder"/>.
/// En staging, solo los tres de demostración por el modo de línea de órdenes de <see cref="InboundDemoAdministrativa"/>
/// con el servicio <c>migrador</c>. Cada lote exige nombres únicos y el marcador de datos de demo en todos sus Tenants TEC.
/// Se marca una sola columna, <c>EsParticipanteTec</c>, por <see cref="Domain.Tenants.Tenant.MarcarComoParticipanteTec"/>,
/// dentro del <see cref="AmbitoTenantExplicito"/> de cada Tenant (el registro de auditoría que el interceptor añade queda en
/// ese Tenant). Un Tenant ya marcado no se vuelve a escribir y nada lo desmarca. La otra escritura, con los mismos
/// límites, es el CIF del Tenant propietario de cada Tenant TEC del lote
/// (DN-1, en staging por decisión de Chris del 2026-12-05). Antes de declarar cada CIF se comprueba la única
/// Empresa propia viva de ese Tenant. Las lecturas de autoverificación de la vía administrativa son las siguientes:
/// <see cref="NombresMarcadosAsync"/>, la columna de los cuatro Tenants del lote, Tenant TCE incluido, con el contexto de
/// tráfico; y <see cref="CifsDelLoteAsync"/>, si esos cuatro Tenants tienen CIF declarado y si es el de la siembra, con la
/// identidad de bootstrap, porque ningún rol de la aplicación lee <c>CifsPropietarioTenant</c>.
/// </para>
///
/// <para>
/// Las referencias a <see cref="InboundDemoSeeder"/> son constantes, que se incrustan al compilar, como en
/// <see cref="LineaInboundDemoSeeder"/>, salvo el CIF de la demostración (<see cref="CifDeclaradoDe"/>): la regla que lo
/// calcula vive en <see cref="InboundDemoSeeder"/> y se llama en vez de copiarse, para que el CIF del Tenant propietario y
/// el de la Empresa propia sembrada no puedan divergir. Es una arista Núcleo -&gt; Composición, que
/// <c>DependenciasEntreModulosTests</c> mide e informa sin congelar.
/// </para>
/// </summary>
public static class ParticipanteTecDemoSeeder
{
    /// <summary>Los Tenants TEC de la siembra Inbound: los que se marcan. El Tenant TCE no está.</summary>
    public static readonly IReadOnlyList<string> NombresTenantsTec =
        [InboundDemoSeeder.NombreTenantMoncayo, InboundDemoSeeder.NombreTenantRibera, InboundDemoSeeder.NombreTenantSomontano];

    /// <summary>
    /// Los cuatro Tenants del lote, solo con constantes (no <c>InboundDemoSeeder.NombresTenants</c>, que es un campo y
    /// crearía una dependencia del Núcleo hacia la Composición): el Tenant TCE está para que la autoverificación vea un
    /// Tenant TCE marcado por error.
    /// </summary>
    private static readonly string[] NombresDelLote = [.. NombresTenantsTec, InboundDemoSeeder.NombreTenantTce];

    public static async Task SeedAsync(
        CaeManagerDbContext dbContextBootstrap,
        IConfiguration configuration,
        IHostEnvironment entorno,
        ILogger logger,
        CancellationToken cancellationToken = default)
    {
        if (!configuration.GetValue<bool>("DatosPrueba:Activo") || !configuration.GetValue<bool>(InboundDemoSeeder.ClaveConfiguracion))
            return;

        if (!entorno.IsDevelopment())
            throw new InvalidOperationException(
                $"{InboundDemoSeeder.ClaveConfiguracion} solo puede activarse en Development (entorno actual: {entorno.EnvironmentName}): " +
                "el marcador de Tenant TEC participante de la demostración se escribe con el rol propietario.");

        await DeclararCifsTenantsTecAsync(dbContextBootstrap, logger, cancellationToken);
        await MarcarTenantsTecAsync(dbContextBootstrap, logger, cancellationToken);
    }

    /// <summary>También completa bases de volumen anteriores a D3 y DN-1, aunque ya tengan contratos y evidencias.</summary>
    public static async Task SeedVolumenAsync(
        CaeManagerDbContext dbContextBootstrap, IConfiguration configuration, IHostEnvironment entorno, ILogger logger,
        CancellationToken cancellationToken = default)
    {
        if (!InboundVolumenSeeder.EstaActiva(configuration))
            return;

        InboundVolumenSeeder.RechazarFueraDeDevelopment(configuration, entorno);
        var nombres = InboundVolumenSeeder.NombresTenantsTec;
        var cifs = nombres.Select((nombre, indice) => (nombre, indice))
            .ToDictionary(t => t.nombre, t => InboundVolumenSeeder.CifDeTec(t.indice));
        // La declaración valida todos los CIF antes del primer guardado, incluso si ya estaban declarados.
        await DeclararCifsDelLoteAsync(dbContextBootstrap, nombres, nombre => cifs[nombre], logger, cancellationToken);
        await MarcarLoteAsync(dbContextBootstrap, nombres, logger, cancellationToken);
    }

    /// <summary>
    /// DN-1 (decisión de Chris del 2026-12-05, opción 1, punto 2): el CIF del Tenant propietario de los tres Tenants TEC de la
    /// demostración, en <c>CifsPropietarioTenant</c>, para que un contrato de acceso se pueda vincular a ellos por su CIF. En
    /// producción lo declara el Actor de Plataforma TALVEG con <c>MarcarTenantComoParticipanteTecCommand</c>, que exige una
    /// Sesión Privilegiada de Aprovisionamiento que el arranque no tiene; aquí se escribe con la identidad de bootstrap, por
    /// la misma razón que el marcador.
    ///
    /// <para>
    /// SIN la guarda de Development, como <see cref="MarcarTenantsTecAsync"/>: lo llaman <see cref="SeedAsync"/>, después de su
    /// guarda, y la vía administrativa <see cref="InboundDemoAdministrativa"/>, solo desde su modo de línea de órdenes y con el
    /// contexto de bootstrap del servicio <c>migrador</c> (decisión de Chris del 2026-12-05: el CIF de la demostración también
    /// se siembra en staging; lo vigila <c>InboundDemoSoloDesdeElModoCliTests</c>). Lo que lo acota en los dos caminos es lo
    /// mismo que al marcador: solo los tres Tenants TEC de la siembra, por su nombre, Tenant a Tenant (<c>Tenants.Nombre</c> no
    /// es único: un nombre de la demo repetido se niega) y comprobados los tres antes de escribir en ninguno: si falta uno, uno
    /// está repetido o uno no lleva el marcador de datos de demo (<c>DatosDemoCompletadosEnUtc</c>), no declara nada. Antes de
    /// escribir comprueba también, con la misma identidad, que ninguno de los tres CIF deterministas está ya declarado como el
    /// de otro Tenant (índice único de <c>Cif</c>): si lo está, se niega con un mensaje que dice qué Tenant de la demo choca y
    /// qué hacer, sin el valor del CIF. Las altas van en una sola transacción, dentro de la estrategia de reintento del contexto,
    /// para que no quede un lote a medias. Cada fila va
    /// dentro del <see cref="AmbitoTenantExplicito"/> de su Tenant (el registro de auditoría del CIF queda en ese Tenant, con el
    /// CIF enmascarado). El CIF determinista de la siembra (<see cref="CifDeclaradoDe"/>) debe coincidir al declararlo
    /// con el de la única Empresa propia viva. Si falla el cotejo, se deshace el lote. Un Tenant que ya tiene CIF
    /// no se vuelve a escribir, y nada lo cambia ni lo borra.
    /// </para>
    /// </summary>
    internal static async Task<int> DeclararCifsTenantsTecAsync(
        CaeManagerDbContext dbContextBootstrap, ILogger logger, CancellationToken cancellationToken) =>
        await DeclararCifsDelLoteAsync(dbContextBootstrap, NombresTenantsTec, CifDeclaradoDe, logger, cancellationToken);

    private static async Task<int> DeclararCifsDelLoteAsync(
        CaeManagerDbContext dbContextBootstrap, IReadOnlyList<string> nombres, Func<string, string> cifDe,
        ILogger logger, CancellationToken cancellationToken)
    {
        var tenants = await dbContextBootstrap.Tenants
            .Where(t => nombres.Contains(t.Nombre))
            .Select(t => new { t.Id, t.Nombre, t.DatosDemoCompletadosEnUtc })
            .ToListAsync(cancellationToken);

        // Tenants.Nombre no es único. Comprobar cada nombre evita que uno repetido oculte otro ausente.
        var delLote = new List<(Guid Id, string Nombre, string Cif)>();
        foreach (var nombre in nombres)
        {
            var conEseNombre = tenants.Where(t => t.Nombre == nombre).ToList();
            if (conEseNombre.Count == 0)
                throw new InvalidOperationException(
                    $"El CIF del Tenant propietario de la demostración necesita el Tenant «{nombre}» de su siembra Inbound.");

            if (conEseNombre.Count > 1)
                throw new InvalidOperationException(
                    $"Hay {conEseNombre.Count} Tenants con el nombre «{nombre}»: el CIF del Tenant propietario de la demostración " +
                    "solo se declara si cada Tenant TEC de la siembra es único por su nombre, así que no se declara el de ninguno. " +
                    "Antes de repetir la orden, averigua cuál es el de la demostración y que el Actor de Plataforma TALVEG renombre o retire el otro.");

            var tenant = conEseNombre[0];

            if (tenant.DatosDemoCompletadosEnUtc is null)
                throw new InvalidOperationException(
                    $"El Tenant «{nombre}» no tiene el marcador de datos de demo: no se le declara el CIF del Tenant propietario.");

            // Normalizar solo devuelve null si no queda ningún carácter; el CIF determinista de la siembra nunca está vacío,
            // y si algún día lo estuviera la negativa va aquí, antes de escribir, y no como un CIF vacío en la consulta.
            var cif = ValidadorIdentificacion.Normalizar(cifDe(nombre))
                ?? throw new InvalidOperationException(
                    $"El CIF determinista de la demostración para el Tenant TEC «{nombre}» queda vacío al normalizarlo: no se declara ninguno.");
            delLote.Add((tenant.Id, nombre, cif));
        }

        var cifsDelLote = delLote.Select(t => t.Cif).ToList();
        var yaDeclarados = await dbContextBootstrap.CifsPropietarioTenant
            .Where(c => cifsDelLote.Contains(c.Cif))
            .Select(c => new { c.TenantId, c.Cif })
            .ToListAsync(cancellationToken);
        foreach (var ocupado in yaDeclarados)
        {
            var (id, nombre, _) = delLote.Single(t => t.Cif == ocupado.Cif);
            if (ocupado.TenantId != id)
                throw new InvalidOperationException(
                    $"El CIF determinista de la demostración para el Tenant TEC «{nombre}» ya está declarado como CIF del Tenant " +
                    $"propietario de otro Tenant ({ocupado.TenantId}), que no es el de la demostración: no se declara el CIF de " +
                    "ninguno de los Tenants TEC del lote. Antes de repetir la orden, averigua qué Tenant es ese: si es un resto de " +
                    "pruebas, que el Actor de Plataforma TALVEG lo retire; si es un Tenant real, esta base no admite la demo Inbound.");
        }

        var ids = delLote.Select(t => t.Id).ToList();
        var conCif = await dbContextBootstrap.CifsPropietarioTenant
            .Where(c => ids.Contains(c.TenantId))
            .Select(c => c.TenantId)
            .ToListAsync(cancellationToken);
        var pendientes = delLote.Where(t => !conCif.Contains(t.Id)).ToList();
        if (pendientes.Count == 0)
            return 0;

        // Una sola transacción para el lote, dentro de la estrategia de reintento como PilotoOutboundSeeder y
        // TransaccionDeComando: FabricaContextoDeBootstrap.Crear() deja EnableRetryOnFailure en el arranque, en la vía
        // administrativa y en el arnés, y NpgsqlRetryingExecutionStrategy no admite una transacción abierta fuera de ella.
        // Dentro, TenantSelladoInterceptor mueve el Tenant de sesión de cada guardado con su punto de guardado. Cada intento
        // empieza sin lo que dejó el anterior: un guardado ya aceptado de un intento deshecho no se volvería a insertar, y un
        // registro de auditoría añadido en un guardado fallido se insertaría dos veces.
        await dbContextBootstrap.Database.CreateExecutionStrategy().ExecuteAsync(async ct =>
        {
            DescartarIntentoAnterior(dbContextBootstrap);
            await using var transaccion = await dbContextBootstrap.Database.BeginTransactionAsync(ct);
            try
            {
                var repositorio = new CifPropietarioTenantRepository(dbContextBootstrap);
                foreach (var (id, nombre, cif) in pendientes)
                {
                    using (AmbitoTenantExplicito.Establecer(id))
                    {
                        var declaracion = CifPropietarioTenant.Declarar(id, cif);
                        if (!await repositorio.CoincideConEmpresaPropiaAsync(declaracion, ct))
                            throw new InvalidOperationException(
                                $"El Tenant «{nombre}» debe tener una única Empresa propia viva con el CIF de la siembra. No se declara ninguno.");

                        dbContextBootstrap.CifsPropietarioTenant.Add(declaracion);
                        await dbContextBootstrap.SaveChangesAsync(ct);
                    }
                }

                await transaccion.CommitAsync(ct);
            }
            catch
            {
                // Sin RollbackAsync explícito, como TransaccionDeComando: el DisposeAsync de la transacción ya la deshace.
                DescartarIntentoAnterior(dbContextBootstrap);
                throw;
            }
        }, cancellationToken);

        logger.LogInformation("CIF del Tenant propietario declarado en {Declarados} Tenants TEC de la demostración.", pendientes.Count);
        return pendientes.Count;
    }

    /// <summary>
    /// Suelta del contexto lo que un intento de <see cref="DeclararCifsTenantsTecAsync"/> dejó: las filas del CIF, en cualquier
    /// estado (una ya guardada en un intento deshecho quedó como Unchanged y no se volvería a insertar), y todo lo añadido sin
    /// guardar (el registro de auditoría de un guardado fallido). Lo demás del contexto de bootstrap, ya guardado por los
    /// núcleos anteriores, se queda.
    /// </summary>
    private static void DescartarIntentoAnterior(CaeManagerDbContext dbContextBootstrap)
    {
        foreach (var entrada in dbContextBootstrap.ChangeTracker.Entries()
                     .Where(e => e.Entity is CifPropietarioTenant || e.State == EntityState.Added)
                     .ToList())
            entrada.State = EntityState.Detached;
    }

    /// <summary>
    /// El CIF del Tenant propietario que la demostración declara para el Tenant TEC de ese nombre: el determinista de la
    /// siembra (<see cref="InboundDemoSeeder.CifDeTec"/> con el índice de <see cref="InboundDemoSeeder.TenantsTec"/>), el mismo
    /// con el que <see cref="InboundDemoSeeder"/> crea su Empresa propia y que se comprueba al declarar.
    /// </summary>
    internal static string CifDeclaradoDe(string nombreTenant) =>
        InboundDemoSeeder.CifDeTec(InboundDemoSeeder.TenantsTec.Single(t => t.NombreTenant == nombreTenant).Indice);

    /// <summary>
    /// Los Tenants del lote, Tenant TCE incluido, que tienen CIF del Tenant propietario declarado, y si es el de la siembra
    /// (<see cref="CifDeclaradoDe"/>): lo lee la autoverificación de la vía administrativa (<c>InboundDemoAdministrativa.MedirAsync</c>)
    /// sin sacar el CIF de aquí. Con la identidad de bootstrap: ningún rol de la aplicación lee <c>CifsPropietarioTenant</c>.
    /// </summary>
    internal static async Task<IReadOnlyDictionary<string, bool>> CifsDelLoteAsync(
        CaeManagerDbContext dbContextBootstrap, CancellationToken cancellationToken)
    {
        var tenants = await dbContextBootstrap.Tenants
            .Where(t => NombresDelLote.Contains(t.Nombre))
            .Select(t => new { t.Id, t.Nombre })
            .ToListAsync(cancellationToken);
        var ids = tenants.Select(t => t.Id).ToList();
        var cifs = await dbContextBootstrap.CifsPropietarioTenant
            .Where(c => ids.Contains(c.TenantId))
            .Select(c => new { c.TenantId, c.Cif })
            .ToListAsync(cancellationToken);

        return cifs
            .Join(tenants, c => c.TenantId, t => t.Id, (c, t) => (t.Nombre, c.Cif))
            .ToDictionary(
                d => d.Nombre,
                d => NombresTenantsTec.Contains(d.Nombre) && d.Cif == ValidadorIdentificacion.Normalizar(CifDeclaradoDe(d.Nombre)));
    }

    /// <summary>
    /// El marcador, SIN la guarda de Development: lo llaman <see cref="SeedAsync"/>, después de su guarda, y la vía
    /// administrativa <see cref="InboundDemoAdministrativa"/>, solo desde su modo de línea de órdenes y con el contexto de
    /// bootstrap del servicio <c>migrador</c> (lo vigila <c>InboundDemoSoloDesdeElModoCliTests</c>). Mismo acotamiento en los
    /// dos caminos. Comprueba los tres Tenants antes de escribir en ninguno: si falta uno o uno no lleva el marcador de datos de
    /// demo, no marca nada. Devuelve cuántos Tenants ha marcado esta ejecución (0 si ya lo estaban todos), para que la vía
    /// administrativa lo cuente como escritura.
    /// </summary>
    internal static async Task<int> MarcarTenantsTecAsync(
        CaeManagerDbContext dbContextBootstrap, ILogger logger, CancellationToken cancellationToken) =>
        await MarcarLoteAsync(dbContextBootstrap, NombresTenantsTec, logger, cancellationToken);

    private static async Task<int> MarcarLoteAsync(
        CaeManagerDbContext dbContextBootstrap, IReadOnlyList<string> nombres, ILogger logger, CancellationToken cancellationToken)
    {
        var tenants = await dbContextBootstrap.Tenants
            .Where(t => nombres.Contains(t.Nombre))
            .ToListAsync(cancellationToken);

        foreach (var nombre in nombres)
        {
            var tenant = tenants.SingleOrDefault(t => t.Nombre == nombre)
                ?? throw new InvalidOperationException(
                    $"El marcador de Tenant TEC participante de la demostración necesita el Tenant «{nombre}» de su siembra Inbound.");

            if (tenant.DatosDemoCompletadosEnUtc is null)
                throw new InvalidOperationException(
                    $"El Tenant «{nombre}» no tiene el marcador de datos de demo: no se le pone el marcador de Tenant TEC participante.");
        }

        var marcados = 0;
        foreach (var tenant in tenants.Where(t => !t.EsParticipanteTec))
        {
            using (AmbitoTenantExplicito.Establecer(tenant.Id))
            {
                tenant.MarcarComoParticipanteTec();
                await dbContextBootstrap.SaveChangesAsync(cancellationToken);
            }

            marcados++;
        }

        if (marcados > 0)
            logger.LogInformation("Marcador de Tenant TEC participante puesto en {Marcados} Tenants TEC de la demostración.", marcados);

        return marcados;
    }

    /// <summary>
    /// Los Tenants de la siembra Inbound que llevan el marcador, por nombre: lo lee la autoverificación de la vía
    /// administrativa (<c>InboundDemoAdministrativa.MedirAsync</c>) para que el marcador solo se nombre en este fichero.
    /// </summary>
    internal static async Task<IReadOnlyList<string>> NombresMarcadosAsync(
        CaeManagerDbContext dbContext, CancellationToken cancellationToken) =>
        await dbContext.Tenants
            .Where(t => NombresDelLote.Contains(t.Nombre) && t.EsParticipanteTec)
            .Select(t => t.Nombre)
            .ToListAsync(cancellationToken);
}
