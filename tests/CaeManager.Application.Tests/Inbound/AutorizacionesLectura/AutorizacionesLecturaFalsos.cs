using CaeManager.Application.Inbound.AutorizacionesLectura;
using CaeManager.Application.Common;
using CaeManager.Application.Tenants;
using CaeManager.Application.Tests.Integraciones;
using CaeManager.Domain.Inbound.AutorizacionesLectura;

namespace CaeManager.Application.Tests.Inbound.AutorizacionesLectura;

/// <summary>
/// Repositorio en memoria. Como el real, solo ve el Tenant actual: una autorización de otro Tenant
/// sencillamente no está en la lista (en la base la oculta RLS).
/// </summary>
public class AutorizacionLecturaRepositorioFalso : IAutorizacionLecturaRepository
{
    public List<AutorizacionLecturaDocumental> Autorizaciones { get; } = [];
    public List<AutorizacionLecturaTrabajador> Trabajadores { get; } = [];

    public Task<AutorizacionLecturaDocumental?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default) =>
        Task.FromResult(Autorizaciones.FirstOrDefault(a => a.Id == id));

    public Task<IReadOnlyList<AutorizacionLecturaTrabajador>> ObtenerTrabajadoresAsync(
        Guid autorizacionId, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<AutorizacionLecturaTrabajador>>(
            Trabajadores.Where(t => t.AutorizacionId == autorizacionId).ToList());

    public Task<bool> ExisteNoRevocadaAsync(Guid tenantDestinatarioId, Guid contratoAccesoId, CancellationToken cancellationToken = default) =>
        Task.FromResult(Autorizaciones.Any(a =>
            a.TenantDestinatarioId == tenantDestinatarioId && a.ContratoAccesoId == contratoAccesoId && !a.EstaRevocada));

    public void Agregar(AutorizacionLecturaDocumental autorizacion) => Autorizaciones.Add(autorizacion);

    public void AgregarTrabajador(AutorizacionLecturaTrabajador trabajador) => Trabajadores.Add(trabajador);

    public void RetirarTrabajador(AutorizacionLecturaTrabajador trabajador) => Trabajadores.Remove(trabajador);
}

public class AutorizacionesLecturaQueryContextFalso(AutorizacionLecturaRepositorioFalso repositorio) : IAutorizacionesLecturaQueryContext
{
    public IQueryable<AutorizacionLecturaDocumental> AutorizacionesLecturaDocumental =>
        new TestAsyncQueryable<AutorizacionLecturaDocumental>(repositorio.Autorizaciones.AsQueryable());

    public IQueryable<AutorizacionLecturaTrabajador> AutorizacionesLecturaTrabajadores =>
        new TestAsyncQueryable<AutorizacionLecturaTrabajador>(repositorio.Trabajadores.AsQueryable());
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

    public Task<bool> EsAdministradorEnBaseAsync(Guid usuarioId, Guid tenantId, CancellationToken cancellationToken = default)
    {
        Consultas++;
        return Task.FromResult(_administradores.Contains((usuarioId, tenantId)));
    }
}
