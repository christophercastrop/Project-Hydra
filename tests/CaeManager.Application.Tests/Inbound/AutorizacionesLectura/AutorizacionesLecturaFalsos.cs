using CaeManager.Application.Inbound.AutorizacionesLectura;
using CaeManager.Application.Inbound.AutorizacionesLectura.Queries.ObtenerRequerimientosTec;
using CaeManager.Application.Inbound.ConsentimientoLectura;
using CaeManager.Application.Common;
using CaeManager.Application.Tenants;
using CaeManager.Application.Tests.Integraciones;
using CaeManager.Domain.Inbound.AutorizacionesLectura;
using CaeManager.Domain.Inbound.ConsentimientoLectura;

namespace CaeManager.Application.Tests.Inbound.AutorizacionesLectura;

internal sealed class LectorRequerimientosTecFalso(IReadOnlyList<RequisitoTecDto> filas, Guid tenantTceId) : ILectorRequerimientosTec
{
    public int Llamadas { get; private set; }

    public HashSet<DocumentoParaOtroTec> ParaOtro { get; init; } = [];

    public Task<IReadOnlySet<DocumentoParaOtroTec>> DocumentosParaOtroAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlySet<DocumentoParaOtroTec>>(ParaOtro);

    public Task<IReadOnlyList<RequisitoTecDto>> RequisitosAsync(CancellationToken cancellationToken = default)
    {
        Llamadas++;
        return Task.FromResult(filas);
    }

    public async Task<T> ConRequisitosEnInstantaneaAsync<T>(
        IConsentimientoLecturaQueryContext contexto,
        LecturaRequerimientosTec<T> lectura,
        CancellationToken cancellationToken = default) =>
        await lectura(await RequisitosAsync(cancellationToken),
            filas.Select(f => f.ContratoAccesoId).Distinct().ToDictionary(id => id, _ => tenantTceId), contexto, cancellationToken);
}

/// <summary>
/// Repositorio en memoria. Como el real, solo ve el Tenant actual: una autorización de otro Tenant
/// sencillamente no está en la lista (en la base la oculta RLS).
/// </summary>
public class AutorizacionLecturaRepositorioFalso : IAutorizacionLecturaRepository
{
    public List<AutorizacionLecturaDocumental> Autorizaciones { get; } = [];
    public List<AutorizacionLecturaTrabajador> Trabajadores { get; } = [];

    public Task<IReadOnlyList<AutorizacionLecturaTrabajador>> ObtenerTrabajadoresAsync(
        Guid autorizacionId, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<AutorizacionLecturaTrabajador>>(
            Trabajadores.Where(t => t.AutorizacionId == autorizacionId).ToList());

    public Task<bool> ExisteNoRevocadaAsync(Guid tenantDestinatarioId, Guid contratoAccesoId, CancellationToken cancellationToken = default) =>
        Task.FromResult(Autorizaciones.Any(a =>
            a.TenantDestinatarioId == tenantDestinatarioId && a.ContratoAccesoId == contratoAccesoId && !a.EstaRevocada));

    public void Agregar(AutorizacionLecturaDocumental autorizacion) => Autorizaciones.Add(autorizacion);

    public void AgregarTrabajador(AutorizacionLecturaTrabajador trabajador) => Trabajadores.Add(trabajador);
}

public class AutorizacionesLecturaQueryContextFalso(AutorizacionLecturaRepositorioFalso repositorio) : IAutorizacionesLecturaQueryContext
{
    public IQueryable<AutorizacionLecturaDocumental> AutorizacionesLecturaDocumental =>
        new TestAsyncQueryable<AutorizacionLecturaDocumental>(repositorio.Autorizaciones.AsQueryable());

    public IQueryable<AutorizacionLecturaTrabajador> AutorizacionesLecturaTrabajadores =>
        new TestAsyncQueryable<AutorizacionLecturaTrabajador>(repositorio.Trabajadores.AsQueryable());
}

/// <summary>
/// Las tablas del Tenant TEC de B-09b en memoria, con solo las asignaciones a contrato de acceso y Centro (C4) que se
/// añaden; el resto, vacío. Como el real, solo ve el Tenant actual (en la base lo hacen el filtro de Tenant y RLS).
/// </summary>
public sealed class AsignacionesContratoQueryContextFalso : IConsentimientoLecturaQueryContext
{
    public List<AsignacionTrabajadorContratoAcceso> Asignaciones { get; } = [];

    public IQueryable<DocumentoDelRegistroTec> DocumentosDelRegistro => throw new NotSupportedException();
    public IQueryable<EmpresaAutorizanteTec> EmpresasAutorizantes => throw new NotSupportedException();

    // En producción la decisión del Tenant TCE la escribe la función de la base.
    public void FijarEstado(Guid contratoId, Guid trabajadorId, EstadoAsignacionTrabajadorContrato estado)
    {
        var asignacion = Asignaciones.Single(a => a.ContratoAccesoId == contratoId && a.TrabajadorId == trabajadorId);
        typeof(AsignacionTrabajadorContratoAcceso).GetProperty(nameof(AsignacionTrabajadorContratoAcceso.Estado))!
            .SetValue(asignacion, estado);
    }

    public List<ConsentimientoLecturaDocumental> Consentimientos { get; } = [];

    public IQueryable<ConsentimientoLecturaDocumental> ConsentimientosLecturaDocumental =>
        new TestAsyncQueryable<ConsentimientoLecturaDocumental>(Consentimientos.AsQueryable());

    public IQueryable<ContinuacionSinAutorizacion> ContinuacionesSinAutorizacion =>
        new TestAsyncQueryable<ContinuacionSinAutorizacion>(Enumerable.Empty<ContinuacionSinAutorizacion>().AsQueryable());

    public IQueryable<RevocacionLecturaTenantTce> RevocacionesLecturaTenantTce =>
        new TestAsyncQueryable<RevocacionLecturaTenantTce>(Enumerable.Empty<RevocacionLecturaTenantTce>().AsQueryable());

    public IQueryable<ConfirmacionTenantTce> ConfirmacionesTenantTce =>
        new TestAsyncQueryable<ConfirmacionTenantTce>(Enumerable.Empty<ConfirmacionTenantTce>().AsQueryable());

    public IQueryable<AsignacionTrabajadorContratoAcceso> AsignacionesTrabajadorContratoAcceso =>
        new TestAsyncQueryable<AsignacionTrabajadorContratoAcceso>(Asignaciones.AsQueryable());

    public IQueryable<AccesoLecturaInbound> AccesosLecturaInbound =>
        new TestAsyncQueryable<AccesoLecturaInbound>(Enumerable.Empty<AccesoLecturaInbound>().AsQueryable());
}

public sealed class TenantActualFijo(Guid? tenantId) : ITenantActual
{
    public Guid? TenantId => tenantId;
}

/// <summary>
/// La base de cuentas en memoria (B9-2): solo es Administrador del Tenant la cuenta que se registra como tal en ese
/// Tenant. Cuenta las preguntas, para comprobar que quien ya falla antes no llega a consultarla.
/// </summary>
public sealed class AdministradoresDelTenantFalsos : IAdministradorDelTenantPropietario
{
    private readonly HashSet<(Guid UsuarioId, Guid TenantId)> _administradores = [];

    public int Consultas { get; private set; }

    public AdministradoresDelTenantFalsos Con(Guid usuarioId, Guid tenantId)
    {
        _administradores.Add((usuarioId, tenantId));
        return this;
    }

    /// <summary>La cuenta pierde el rol o se desactiva, como si otra petición lo acabara de guardar.</summary>
    public void Retirar(Guid usuarioId, Guid tenantId) => _administradores.Remove((usuarioId, tenantId));

    public Task<bool> EsAdministradorEnBaseAsync(Guid usuarioId, Guid tenantId, CancellationToken cancellationToken = default)
    {
        Consultas++;
        return Task.FromResult(_administradores.Contains((usuarioId, tenantId)));
    }
}
