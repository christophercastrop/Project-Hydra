using CaeManager.Application.Common;
using CaeManager.Application.Tenants;
using CaeManager.Application.Usuarios;
using CaeManager.Domain.Plataforma;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Plataforma;

/// <summary>Id es el de la cuenta o el del vínculo que consume la función de revocación.
/// En este último caso se identifica también la organización que opera.</summary>
public sealed record DestinoDeSoporteDto(Guid Id, string Nombre, Guid? OperadorCaeTenantId)
{
    public int? Revocaciones { get; init; }
    public Guid Version { get; init; }
    public string? Rol { get; init; }
}
public sealed record DestinosDeSoporteDto(Guid TenantPropietarioId, string NombreTenant,
    IReadOnlyList<DestinoDeSoporteDto> Opciones);

/// <summary>La Sesión Privilegiada determina tanto el Tenant propietario como el acto.
/// Las coordenadas de la pantalla solo sirven para rechazar una vista desactualizada.</summary>
public interface IConsultaDestinosDeSoporte
{
    Task<DestinosDeSoporteDto?> ConsultarAsync(
        Guid sesionId, CapacidadPrivilegio capacidad, CancellationToken cancellationToken = default);
}

public sealed class ConsultaDestinosDeSoporte(
    ISesionPrivilegiadaActual sesionActual, ITenantActual tenantActual,
    ITenantsQueryContext tenants, IConcesionesAprovisionamientoQueryContext cuentas,
    PuertaAccesoDatos puerta) : IConsultaDestinosDeSoporte
{
    public Task<DestinosDeSoporteDto?> ConsultarAsync(
        Guid sesionId, CapacidadPrivilegio capacidad, CancellationToken cancellationToken = default) =>
        puerta.EjecutarAsync<DestinosDeSoporteDto?>(async () =>
        {
            if (await sesionActual.RevalidarAsync(cancellationToken) is not { } sesion
                || sesion.SesionId != sesionId || sesion.UsuarioSimuladoId is not null
                || sesion.Capacidad != capacidad
                || sesion.Capacidad is not (CapacidadPrivilegio.ConcesionAdministrador or CapacidadPrivilegio.RevocacionOperadorCaeExterno)
                || tenantActual.TenantId != sesion.TenantObjetivoId)
                return null;

            var id = sesion.TenantObjetivoId;
            var nombre = await tenants.Tenants.Where(t => t.Id == id)
                .Select(t => t.Nombre).SingleOrDefaultAsync(cancellationToken);
            if (nombre is null) return null;

            // No proyectar Activada. La cuenta puede estar pendiente y el rol de Soporte
            // TALVEG no debe consultar los accesos externos de Identity.
            var opciones = sesion.Capacidad == CapacidadPrivilegio.ConcesionAdministrador
                ? await cuentas.CuentasActivas
                    .Where(c => c.TenantId == id && c.Rol != null && c.Rol != AutoridadSobreCuentas.Administrador)
                    .OrderBy(c => c.Nombre).ThenBy(c => c.Id)
                    .Select(c => new DestinoDeSoporteDto(c.Id, c.Nombre, null)
                    {
                        Rol = c.Rol,
                        Version = VersionCuenta.DesdeSello(c.SelloDeConcurrencia)
                    })
                    .ToListAsync(cancellationToken)
                : await (from acceso in EstadoDeAccesoDelegado.Vinculos(tenants)
                         join organizacion in tenants.Tenants on acceso.OperadorTenantId equals organizacion.Id
                         where acceso.TenantPropietarioId == id && acceso.Activa && acceso.EsDeOperadorExterno
                         orderby organizacion.Nombre, acceso.Id
                         select new DestinoDeSoporteDto(acceso.Id, organizacion.Nombre, organizacion.Id)
                         {
                             Revocaciones = acceso.Revocaciones
                         })
                    .ToListAsync(cancellationToken);
            return new(id, nombre, opciones);
        }, cancellationToken);
}
