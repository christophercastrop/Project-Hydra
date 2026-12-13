using CaeManager.Application.Inbound.ReglasAviso;
using CaeManager.Domain.Inbound.Configuracion;
using CaeManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Infrastructure.Inbound.Persistence;

public sealed class ReglasAvisoInboundRepository(CaeManagerDbContext dbContext) : IReglasAvisoInboundRepository
{
    private readonly AvisosInboundRepository _avisos = new(dbContext);

    public IQueryable<CentroReglaAvisoDto> Centros => dbContext.Centros.AsNoTracking()
        .Where(c => !c.EstaEliminado)
        .Select(c => new CentroReglaAvisoDto { Id = c.Id, Nombre = c.Nombre });

    public IQueryable<ReglaAvisoTenantInbound> Reglas => dbContext.ReglasAvisoInbound.AsNoTracking();

    // El historial no expone las instantáneas de auditoría ni las filas de vínculos a Centros.
    public IQueryable<CambioReglaAvisoDto> Cambios => dbContext.RegistrosAuditoria.AsNoTracking()
        .Where(c => c.EntidadTipo == nameof(ReglaAvisoTenantInbound))
        .Select(c => new CambioReglaAvisoDto
        {
            Id = c.Id,
            ReglaId = c.EntidadId,
            FechaUtc = c.FechaUtc,
            Alta = c.Accion == "Creado",
        });

    public Task<ReglaAvisoTenantInbound?> ObtenerParaEditarAsync(Guid id, CancellationToken cancellationToken) =>
        _avisos.ObtenerReglaAsync(id, cancellationToken);

    public void Agregar(ReglaAvisoTenantInbound regla) => _avisos.Agregar(regla);
}
