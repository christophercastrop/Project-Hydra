using CaeManager.Domain.Inbound.AutorizacionesLectura;
using CaeManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Infrastructure.Inbound.Persistence;

/// <summary>Autorizaciones de lectura del modelo anterior por contrato de acceso.</summary>
public class AutorizacionLecturaRepository(CaeManagerDbContext dbContext) : IAutorizacionLecturaRepository
{
    public async Task<IReadOnlyList<AutorizacionLecturaTrabajador>> ObtenerTrabajadoresAsync(
        Guid autorizacionId, CancellationToken cancellationToken = default) =>
        await dbContext.AutorizacionesLecturaTrabajadores
            .Where(t => t.AutorizacionId == autorizacionId)
            .ToListAsync(cancellationToken);

    public Task<bool> ExisteNoRevocadaAsync(Guid tenantDestinatarioId, Guid contratoAccesoId, CancellationToken cancellationToken = default) =>
        dbContext.AutorizacionesLecturaDocumental.AnyAsync(
            a => a.TenantDestinatarioId == tenantDestinatarioId && a.ContratoAccesoId == contratoAccesoId && a.RevocadaEnUtc == null,
            cancellationToken);

    public void Agregar(AutorizacionLecturaDocumental autorizacion) => dbContext.AutorizacionesLecturaDocumental.Add(autorizacion);

    public void AgregarTrabajador(AutorizacionLecturaTrabajador trabajador) => dbContext.AutorizacionesLecturaTrabajadores.Add(trabajador);
}
