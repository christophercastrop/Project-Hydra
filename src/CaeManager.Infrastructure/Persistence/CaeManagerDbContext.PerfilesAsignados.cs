using CaeManager.Application.Common;
using CaeManager.Application.Inbound.PerfilesTrabajador;
using CaeManager.Infrastructure.Persistence.Interceptors;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Infrastructure.Inbound.Autorizacion;

namespace CaeManager.Infrastructure.Persistence;

public partial class CaeManagerDbContext : ILotePerfilesAsignados, IPlantillasDeProceso
{
    async Task<bool> IPlantillasDeProceso.EsProcesoAsync()
    {
        if (AmbitoActorAuditoria.TipoActorActual != TipoActor.Sistema)
            return false;

        // Al aplicar una decisión, el Actor Sistema conserva la identidad de quien decidió.
        var rls = _opciones.FindExtension<CoreOptionsExtension>()?.Interceptors?
            .OfType<TenantRlsConnectionInterceptor>().SingleOrDefault();
        return rls is not null && await rls.EsAmbitoSinUsuarioAsync();
    }

    Task<List<PlantillaDeProceso>> IPlantillasDeProceso.LeerPlantillasAsync(
        (Guid Contrato, Guid Trabajador)[] pares, CancellationToken ct)
    {
        if (AmbitoActorAuditoria.TipoActorActual != TipoActor.Sistema
            || AmbitoTenantExplicito.TenantIdActual is not { } tenant || tenant == Guid.Empty || TenantPropietarioId != tenant)
            throw new InvalidOperationException("Falta el ámbito explícito del Actor Sistema.");
        var contratos = pares.Select(p => p.Contrato).ToArray();
        var personas = pares.Select(p => p.Trabajador).ToArray();
        // Una invocación por lote. La función resuelve el Tenant del Actor Sistema por la firma.
        return Tenants.Where(t => t.Id == tenant)
            .SelectMany(t => CapasDeProceso(contratos, personas)).ToListAsync(ct);
    }

    private static IQueryable<PlantillaDeProceso> CapasDeProceso(Guid[] contratos, Guid[] trabajadores) =>
        throw new InvalidOperationException("El recálculo de Perfil solo se ejecuta en PostgreSQL.");

    private static void MapearPerfilesAsignados(ModelBuilder builder)
    {
        LecturaPerfilAsignadoEnBase.Mapear(builder);
        builder.Entity<PlantillaDeProceso>().HasNoKey().ToTable((string?)null);
        builder.HasDbFunction(() => CapasDeProceso(default!, default!)).HasSchema("public").HasName("app_inbound_capas_de_proceso");
    }

    async Task<IReadOnlyList<PerfilLeidoParaSimulacion>> ILotePerfilesAsignados.LeerPerfilesAsync(
        (Guid Contrato, Guid Trabajador)[] pares, CancellationToken ct)
    {
        // La traza se confirma con la lectura incluso si se revierte el comando que calcula la aptitud.
        await using var independiente = CrearContextoAparte();
        return await new LecturaPerfilAsignadoEnBase(independiente).LeerLoteAsync(pares, ct);
    }
}
