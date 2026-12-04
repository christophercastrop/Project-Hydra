using CaeManager.Application.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace CaeManager.Infrastructure.Persistence.Seed;

/// <summary>
/// El marcador de Tenant TEC participante (<c>Tenants.EsParticipanteTec</c>, D3) de los tres Tenants TEC de
/// <see cref="InboundDemoSeeder"/>, para que el cierre de Outbound al Tenant TEC sin línea Outbound vigente se ejercite en la
/// demo de Development y en la de staging. El Tenant TCE de esa siembra no se marca.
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
/// <b>Lo que acota esta excepción al escritor único.</b> En el arranque, solo en Development y con las mismas claves que
/// <see cref="InboundDemoSeeder"/>; en staging, solo por el modo de línea de órdenes de <see cref="InboundDemoAdministrativa"/>,
/// con el servicio <c>migrador</c> (<see cref="MarcarTenantsTecAsync"/>). En los dos casos, solo sobre los tres Tenants TEC de
/// esa siembra, localizados por su nombre y con el marcador de datos de demo (un Tenant real que se llamara igual no se
/// toca); una sola columna, <c>EsParticipanteTec</c>, por <see cref="Domain.Tenants.Tenant.MarcarComoParticipanteTec"/>,
/// dentro del <see cref="AmbitoTenantExplicito"/> de cada Tenant (el registro de auditoría que el interceptor añade queda en
/// ese Tenant); e idempotente: un Tenant ya marcado no se vuelve a escribir, y nada lo desmarca. No escribe ninguna otra
/// tabla ni ningún otro Tenant. La única lectura más es <see cref="NombresMarcadosAsync"/>: la columna de los cuatro Tenants
/// del lote, Tenant TCE incluido, para la autoverificación de la vía administrativa, con el contexto de tráfico.
/// </para>
///
/// <para>
/// Las referencias a <see cref="InboundDemoSeeder"/> son constantes, que se incrustan al compilar, como en
/// <see cref="LineaInboundDemoSeeder"/>.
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

        await MarcarTenantsTecAsync(dbContextBootstrap, logger, cancellationToken);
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
        CaeManagerDbContext dbContextBootstrap, ILogger logger, CancellationToken cancellationToken)
    {
        var tenants = await dbContextBootstrap.Tenants
            .Where(t => NombresTenantsTec.Contains(t.Nombre))
            .ToListAsync(cancellationToken);

        foreach (var nombre in NombresTenantsTec)
        {
            var tenant = tenants.SingleOrDefault(t => t.Nombre == nombre)
                ?? throw new InvalidOperationException(
                    $"El marcador de Tenant TEC participante de la demostración necesita el Tenant «{nombre}», que siembra InboundDemoSeeder antes.");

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
