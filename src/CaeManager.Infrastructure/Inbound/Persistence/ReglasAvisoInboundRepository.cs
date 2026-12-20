using System.Text.Json;
using CaeManager.Application.Inbound.Caducidades;
using CaeManager.Application.Inbound.ReglasAviso;
using CaeManager.Domain.Inbound.Configuracion;
using CaeManager.Infrastructure.Autorizacion;
using CaeManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Infrastructure.Inbound.Persistence;

public sealed class ReglasAvisoInboundRepository(CaeManagerDbContext dbContext) : IReglasAvisoInboundRepository
{
    private readonly AvisosInboundRepository _avisos = new(dbContext);

    public IQueryable<CentroReglaAvisoDto> Centros => dbContext.Centros.AsNoTracking()
        .Where(c => !c.EstaEliminado)
        .Select(c => new CentroReglaAvisoDto
        {
            Id = c.Id,
            Nombre = c.Nombre,
            CodigoCentro = c.CodigoCentro,
            Direccion = c.Direccion,
        });

    public IQueryable<ReglaAvisoTenantInbound> Reglas => dbContext.ReglasAvisoInbound.AsNoTracking();
    public IQueryable<AvisoProgramadoInbound> Avisos => dbContext.AvisosProgramados.AsNoTracking();

    public IQueryable<CentroAvisoAlInicioDto> CentrosConContrato(Guid tenantId, DateOnly hoy)
    {
        var centros = HechosAvisosInbound.ContratosVigentes(dbContext, tenantId, hoy)
            .Select(c => new { c.CentroId, c.ClienteEmpresarialId }).Distinct();
        return from c in dbContext.Centros.AsNoTracking()
               join origen in centros on c.Id equals origen.CentroId
               where c.TenantId == tenantId && !c.EstaEliminado
               select new CentroAvisoAlInicioDto
               {
                   Id = c.Id,
                   Nombre = c.Nombre,
                   ClienteEmpresarialId = origen.ClienteEmpresarialId,
               };
    }

    public async Task<Guid[]?> ClientesEmpresarialesDelDestinatarioAsync(
        Guid tenantId, Guid usuarioId, DateTimeOffset ahora, CancellationToken cancellationToken)
    {
        var cuentas = await DirectorioUsuariosTenant.DestinatariosInboundAsync(
            dbContext, tenantId, ahora, usuarioId, cancellationToken);
        // Solo una Asignación de Cartera universal acreditada deja la selección sin filtro.
        return cuentas.Any(c => c.ClienteEmpresarialId is null)
            ? null : cuentas.Select(c => c.ClienteEmpresarialId!.Value).ToArray();
    }

    public Task<bool> CaducidadesDelTenantActualAsync(CancellationToken cancellationToken) =>
        dbContext.TenantPropietarioId is { } id
            ? CaducidadesActivasAsync(id, cancellationToken) : Task.FromResult(false);

    public Task<bool> CaducidadesActivasAsync(Guid tenantId, CancellationToken cancellationToken) =>
        AvisosInboundRepository.CaducidadesActivasAsync(dbContext, tenantId, cancellationToken);

    public Task<Dictionary<Guid, List<HechoParaAvisoInbound>>> HechosDeCentrosAsync(
        Guid tenantId, IReadOnlyList<CentroDeAvisosInbound> centros, DateTime ahoraUtc, CancellationToken cancellationToken) =>
        HechosAvisosInbound.LeerLoteAsync(dbContext, tenantId, centros, ahoraUtc, cancellationToken);

    // El historial no expone las instantáneas de auditoría ni las filas de vínculos a Centros.
    public IQueryable<CambioReglaAvisoDto> Cambios => dbContext.RegistrosAuditoria.AsNoTracking()
        .Where(c => c.EntidadTipo == nameof(ReglaAvisoTenantInbound))
        .Select(c => new CambioReglaAvisoDto
        {
            Id = c.Id,
            ReglaId = c.EntidadId,
            FechaUtc = c.FechaUtc,
            Accion = Describir(c.Accion, c.DatosDespues),
        });

    // El alta incluye todos los campos. Una modificación solo contiene los que cambiaron.
    private static AccionReglaAviso Describir(string accion, string? despues)
    {
        if (despues is null)
            return AccionReglaAviso.Editar;

        using var documento = JsonDocument.Parse(despues);
        var datos = documento.RootElement;
        if (datos.TryGetProperty(nameof(ReglaAvisoTenantInbound.Retirada), out var retirada) && retirada.GetBoolean())
            return AccionReglaAviso.Retirar;
        if (accion == "Creado")
        {
            if (!datos.GetProperty(nameof(ReglaAvisoTenantInbound.DeSerie)).GetBoolean())
                return AccionReglaAviso.Crear;
            return datos.GetProperty(nameof(ReglaAvisoTenantInbound.Activa)).GetBoolean()
                ? AccionReglaAviso.Editar : AccionReglaAviso.Pausar;
        }
        if (datos.TryGetProperty(nameof(ReglaAvisoTenantInbound.Activa), out var activa))
            return activa.GetBoolean() ? AccionReglaAviso.Reanudar : AccionReglaAviso.Pausar;
        return AccionReglaAviso.Editar;
    }

    public Task<ReglaAvisoTenantInbound?> ObtenerParaEditarAsync(Guid id, CancellationToken cancellationToken) =>
        _avisos.ObtenerReglaAsync(id, cancellationToken);

    public void Agregar(ReglaAvisoTenantInbound regla) => _avisos.Agregar(regla);
}
