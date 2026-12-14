using CaeManager.Application.Common;
using CaeManager.Application.Empresas;
using CaeManager.Domain.Common;
using CaeManager.Domain.Empresas;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace CaeManager.Infrastructure.Persistence.Seed;

/// <summary>
/// La Empresa propia de un Tenant propietario en las siembras de demostración (D-P11: una sola Empresa propia activa por
/// Tenant propietario). Es el único sitio de las siembras de demo que construye una Empresa propia, y la construye por el
/// mismo camino que el producto: el alta pasa por <see cref="ILimiteEmpresaPropia"/> (candado por Tenant y recuento
/// dentro del candado, guardado dentro del delegado), no por el constructor suelto de <see cref="Empresa"/>. Así la
/// prueba de arquitectura <c>AltaDeEmpresaPropiaSoloTrasElLimiteTests</c> no necesita exentar a ninguna siembra que use
/// este asistente, y una siembra que quisiera dejar una segunda Empresa propia recibiría el rechazo del límite en vez de
/// escribirla.
///
/// <para>
/// <b>Idempotente y sin abortar el arranque.</b> Si el Tenant ya tiene una Empresa propia activa (la de
/// <see cref="DatosPruebaSeeder"/> en los Tenants de la demo, o la de una siembra anterior de esta misma rama), se
/// reutiliza esa: la siembra se monta encima de lo que hay, no lo duplica ni lo rechaza. El recuento del límite solo
/// se ejercita cuando de verdad hay que crearla.
/// </para>
///
/// <para>
/// <b>Frontera.</b> No toca RLS ni autorización: el Tenant es el del ámbito explícito que ya tiene abierto la siembra
/// (<see cref="AmbitoTenantExplicito"/>), el mismo que sella la fila y el que cuenta el límite.
/// </para>
/// </summary>
internal static class SiembraEmpresaPropia
{
    /// <summary>
    /// La Empresa propia activa del Tenant <paramref name="tenantId"/>, creada con <paramref name="razonSocial"/> y
    /// <paramref name="cif"/> si no tenía ninguna. Se llama dentro del <see cref="AmbitoTenantExplicito"/> de ese Tenant.
    /// </summary>
    internal static async Task<Empresa> AsegurarAsync(
        CaeManagerDbContext dbContext, Guid tenantId, string razonSocial, string cif, CancellationToken cancellationToken)
    {
        var existente = await BuscarPropiaAsync(dbContext, tenantId, cancellationToken);
        if (existente is not null)
            return existente;

        var limite = CrearLimite(dbContext, tenantId);
        return (await DarDeAltaAsync(dbContext, limite, tenantId, razonSocial, cif, cancellationToken)).Propia;
    }

    private static Task<Empresa?> BuscarPropiaAsync(CaeManagerDbContext dbContext, Guid tenantId, CancellationToken cancellationToken) =>
        dbContext.Empresas
            .Where(e => e.TenantId == tenantId && e.EsPropia && !e.EstaEliminado)
            .OrderBy(e => e.RazonSocial)
            .FirstOrDefaultAsync(cancellationToken);

    /// <summary>
    /// Solo para el Tenant TCE ya sembrado de cada demo Inbound. En la versión antigua el Cliente empresarial
    /// titular de los Centros ocupaba la razón social del Tenant TCE. Se conserva intacto, con todos sus vínculos.
    /// </summary>
    internal static async Task<bool> RepararTceInboundAsync(
        CaeManagerDbContext db, Guid tceId, string nombreTenant, string razonSocial, string razonSocialAlternativa,
        string cif, ILogger logger, CancellationToken cancellationToken)
    {
        bool Omitir(string motivo)
        {
            logger.LogWarning("No se repara la Empresa propia del Tenant TCE de la demo Inbound: {Motivo}.", motivo);
            return false;
        }

        if (db.TenantPropietarioId != tceId)
            return Omitir("el Tenant propietario del ámbito no coincide");
        var tenant = await db.Tenants.Where(t => t.Id == tceId)
            .Select(t => new { t.Nombre, t.DatosDemoCompletadosEnUtc }).SingleOrDefaultAsync(cancellationToken);
        if (tenant is null || tenant.Nombre != nombreTenant)
            return Omitir("no se encontró el Tenant con el nombre esperado");
        if (tenant.DatosDemoCompletadosEnUtc is null)
            return Omitir("falta el marcador de demo");

        // Las bajas siguen reservando ambos índices. Tampoco se repone una Empresa propia dada de baja a mano.
        var repositorio = new EmpresaRepository(db);
        var identidades = await repositorio.ListarIdentidadesIncluyendoBajasAsync(cancellationToken);
        if (await db.Empresas.AnyAsync(e => e.EsPropia, cancellationToken))
            return false;

        foreach (var baja in identidades.Where(e => e.EstaEliminado))
        {
            if (await repositorio.ObtenerDuplicadaPorRazonSocialAsync(baja.RazonSocial, null, cancellationToken) is { EsPropia: true })
                return Omitir("hay una Empresa propia dada de baja");
        }

        var nombre = identidades.Any(e => e.RazonSocial == razonSocial) ? razonSocialAlternativa : razonSocial;
        if (identidades.Any(e => e.Cif == cif))
            return Omitir("el CIF está ocupado");
        if (identidades.Any(e => e.RazonSocial == nombre))
            return Omitir("las dos razones sociales están ocupadas");

        var limite = CrearLimite(db, tceId);
        return (await DarDeAltaAsync(db, limite, tceId, nombre, cif, cancellationToken)).Creada;
    }

    private static ILimiteEmpresaPropia CrearLimite(CaeManagerDbContext dbContext, Guid tenantId)
    {
        var tenantActual = new TenantActualAmbiental { TenantId = tenantId };
        return new LimiteEmpresaPropia(
            dbContext, tenantActual, new AlertaOperativaInerte(),
            new CandadoEmpresaPropia(dbContext, new TransaccionDeComando(dbContext), tenantActual));
    }

    private static async Task<(Empresa Propia, bool Creada)> DarDeAltaAsync(
        CaeManagerDbContext dbContext, ILimiteEmpresaPropia limite, Guid tenantId, string razonSocial, string cif, CancellationToken cancellationToken)
    {
        Empresa? propia = null;
        var creada = false;
        var resultado = await limite.SerializarAsync(async c =>
        {
            // Otra pasada pudo completar el alta mientras esperábamos el candado.
            propia = await BuscarPropiaAsync(dbContext, tenantId, c);
            if (propia is not null)
                return Result.Exito();

            if (await limite.ComprobarAltaAsync(0, true, c) is { } error)
                return Result.Fallo(error);

            propia = new Empresa(razonSocial, cif);
            dbContext.Empresas.Add(propia);
            await dbContext.SaveChangesAsync(c);
            creada = true;
            return Result.Exito();
        }, cancellationToken);

        return resultado.EsFallido || propia is null
            ? throw new InvalidOperationException(
                $"No se pudo sembrar la Empresa propia «{razonSocial}»: {resultado.Error.Mensaje}")
            : (propia, creada);
    }
}
