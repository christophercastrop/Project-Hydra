using CaeManager.Application.Common;
using CaeManager.Application.Inbound.ContratosAcceso;
using CaeManager.Application.Tests.Integraciones;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using CaeManager.Domain.Inbound.ContratosAcceso;

namespace CaeManager.Application.Tests.Inbound.ContratosAcceso;

public class ContratoAccesoRepositorioFalso : IContratoAccesoRepository
{
    public List<ContratoAcceso> Contratos { get; } = [];

    public Task<ContratoAcceso?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default) =>
        Task.FromResult(Contratos.FirstOrDefault(c => c.Id == id && !c.EstaEliminado));

    public Task<ContratoAcceso?> ObtenerConParticipacionesPorIdAsync(Guid id, CancellationToken cancellationToken = default) =>
        ObtenerPorIdAsync(id, cancellationToken);

    public void Agregar(ContratoAcceso contrato) => Contratos.Add(contrato);
}

public class ContratosAccesoQueryContextFalso : IContratosAccesoQueryContext
{
    public List<ContratoAcceso> ListaContratos { get; } = [];
    public List<AsignacionTrabajadorContratoAcceso> AsignacionesIndividuales { get; } = [];

    public Task<IReadOnlyList<AsignacionIndividualConfirmada>> ListarAsignacionesConfirmadasAsync(
        Guid tenantTecId, Guid? centroId, Guid? trabajadorId, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<AsignacionIndividualConfirmada>>(AsignacionesIndividuales
            .Where(a => a.TenantId == tenantTecId && a.EstaVigente && a.Estado == EstadoAsignacionTrabajadorContrato.Confirmada
                && (centroId is null || a.CentroId == centroId) && (trabajadorId is null || a.TrabajadorId == trabajadorId))
            .Select(a => new AsignacionIndividualConfirmada(a.TrabajadorId, a.ContratoAccesoId, a.CentroId)).ToList());

    public AsignacionTrabajadorContratoAcceso SembrarAsignacion(
        ContratoAcceso contrato, Guid tenantTecId, Guid trabajadorId,
        EstadoAsignacionTrabajadorContrato estado = EstadoAsignacionTrabajadorContrato.Confirmada, Guid? centroId = null)
    {
        var centro = centroId ?? contrato.CentroId;
        var existente = AsignacionesIndividuales.SingleOrDefault(a => a.ContratoAccesoId == contrato.Id
            && a.CentroId == centro && a.TenantId == tenantTecId && a.TrabajadorId == trabajadorId);
        if (existente is not null)
            return existente;

        var asignacion = TenantDeEntidad.Fijar(AsignacionTrabajadorContratoAcceso.Asignar(
            Guid.NewGuid(), contrato.Id, centro, trabajadorId, Guid.NewGuid(), DateTime.UnixEpoch), tenantTecId);
        typeof(AsignacionTrabajadorContratoAcceso).GetProperty(nameof(AsignacionTrabajadorContratoAcceso.Estado))!.SetValue(asignacion, estado);
        AsignacionesIndividuales.Add(asignacion);
        return asignacion;
    }

    // El filtro global de soft delete lo pone el DbContext real; el doble lo reproduce para que las consultas se
    // prueben contra lo mismo que verían.
    public IQueryable<ContratoAcceso> ContratosAcceso =>
        new TestAsyncQueryable<ContratoAcceso>(ListaContratos.Where(c => !c.EstaEliminado).AsQueryable());

    public List<ActividadContrato> ListaActividades { get; } = [];

    public List<RiesgoContrato> ListaRiesgos { get; } = [];

    public IQueryable<ActividadContrato> ActividadesContrato => new TestAsyncQueryable<ActividadContrato>(ListaActividades.AsQueryable());

    public IQueryable<RiesgoContrato> RiesgosContrato => new TestAsyncQueryable<RiesgoContrato>(ListaRiesgos.AsQueryable());
}

public sealed class PoliticaNotaInternaFalsa(bool puedeLeer) : IPoliticaNotaInterna
{
    public Task<bool> PuedeLeerAsync(CancellationToken cancellationToken = default) => Task.FromResult(puedeLeer);

    public Task<bool> TieneAccesoTotalAlTenantAsync(CancellationToken cancellationToken = default) => Task.FromResult(false);
}

/// <summary>
/// Una cartera acotada (sin acceso total ni el Tenant entero) cuyas listas de Clientes empresariales, Empresas y Subcontratas
/// visibles vienen <c>null</c>: lo que <c>AlcanceEmpresasContratistas</c> tiene que tratar como vacío (falla cerrado).
/// </summary>
public sealed class CarteraAcotadaConListasNull()
    : CaeManager.Application.Tests.Clientes.AlcanceDatosServiceFalso(tieneAccesoTotal: false), IAlcanceDatosService
{
    public new Task<IReadOnlyList<Guid>?> ObtenerClienteIdsVisiblesAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<Guid>?>(null);

    public new Task<IReadOnlyList<Guid>?> ObtenerEmpresaIdsVisiblesAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<Guid>?>(null);

    public new Task<IReadOnlyList<Guid>?> ObtenerSubcontrataIdsVisiblesAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<Guid>?>(null);
}

public static class TenantDeEntidad
{
    /// <summary>Lo que estampa el interceptor de sellado al guardar: el doble no lo hace.</summary>
    public static T Fijar<T>(T entidad, Guid tenantId) where T : EntidadConTenant
    {
        typeof(EntidadConTenant).GetProperty(nameof(EntidadConTenant.TenantId))!.SetValue(entidad, tenantId);
        return entidad;
    }
}
