using CaeManager.Application.CapacidadesTenant;
using CaeManager.Application.Common;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using MediatR;

namespace CaeManager.Application.Usuarios.Queries.ObtenerCuentaUsuario;

/// <summary>
/// La cuenta que /usuarios abre para editar (P1-I2: antes la página la leía con
/// <c>UserManager.FindByIdAsync</c>, que no filtra por Tenant). Misma autoridad que
/// los Commands que la editan (<see cref="AutoridadSobreCuentas"/>).
///
/// <para>
/// Propiedad, no visibilidad: la fila de un Operador CAE externo delegado aparece
/// en la lista, pero abrir su ficha desde aquí sería editar la cuenta de otra
/// organización. Para ella el error es <c>Usuarios.NoEncontrado</c>; para una
/// cuenta que ya no existe, <c>Usuarios.CuentaInexistente</c>, que pide recargar.
/// </para>
/// </summary>
[AreaDelEncargo("Usuarios")]
public record ObtenerCuentaUsuarioQuery(Guid UsuarioId) : IRequest<Result<CuentaUsuario>>
{
    public bool IncluirPermisoDerechos { get; init; }
}

public class ObtenerCuentaUsuarioQueryHandler(
    IGestionCuentasUsuario cuentas,
    ICurrentUserService currentUserService,
    IAutoridadCapacidadesTenant? autoridad = null)
    : IRequestHandler<ObtenerCuentaUsuarioQuery, Result<CuentaUsuario>>
{
    public async Task<Result<CuentaUsuario>> Handle(ObtenerCuentaUsuarioQuery request, CancellationToken cancellationToken)
    {
        if (!await AutoridadSobreCuentas.PuedeGestionarCuentasAsync(currentUserService))
            return Result.Fallo<CuentaUsuario>(AutoridadSobreCuentas.SinAutoridad);

        var cuenta = await cuentas.ObtenerAsync(request.UsuarioId, cancellationToken);
        if (cuenta is null)
            return Result.Fallo<CuentaUsuario>(AutoridadSobreCuentas.CuentaInexistente);

        if (!cuenta.EsPropiaDelTenantActual)
            return Result.Fallo<CuentaUsuario>(AutoridadSobreCuentas.NoEncontrado);

        // Administrar cuentas por encargo no da acceso a las concesiones del Tenant propietario.
        var permiso = request.IncluirPermisoDerechos && autoridad is not null
            ? await autoridad.ConsultarPermisoDerechosAsync(cuenta.Id, cancellationToken)
            : null;
        return Result.Exito(cuenta with { PermisoDerechos = permiso });
    }
}
