using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using CaeManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Infrastructure.Inbound.Persistence;

public sealed class RegistroSombraInbound(CaeManagerDbContext dbContext) : IRegistroSombraInbound
{
    public async Task GuardarAsync(ObservacionSombraInbound propuesta, string referenciaAutorizada, CancellationToken ct)
    {
        if (dbContext.Database.CurrentTransaction is null || !propuesta.OcultaAlGestorCae || propuesta.Modelo is not null)
            throw new InvalidOperationException("La propuesta ciega requiere el bloqueo del original y un método determinista.");

        await dbContext.Database.ExecuteSqlAsync($"""
            SELECT public.app_inbound_registrar_sombra(
                {propuesta.ContratoAccesoId}, {propuesta.DocumentoOrigenId}, {referenciaAutorizada}, {propuesta.TenantOrigenId},
                {propuesta.TipoDocumentoId}, {propuesta.HuellaOriginalSha256}, {propuesta.FechaEmision}, {propuesta.FechaVencimiento}::date,
                {propuesta.VersionReglas}, {propuesta.Motivo.ToString()})
            """, ct);
    }
}
