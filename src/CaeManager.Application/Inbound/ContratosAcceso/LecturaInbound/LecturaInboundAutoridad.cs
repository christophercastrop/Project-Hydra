using CaeManager.Application.Common;
using CaeManager.Domain.Inbound.ContratosAcceso;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ContratosAcceso.LecturaInbound;

/// <summary>
/// Autoridad del usuario dentro del Tenant del Cliente empresarial antes de leer Documentos de otro Tenant por un contrato
/// de acceso: el contrato tiene que verse con <see cref="ContratoAccesoAutorizacion"/> (cartera sobre su Cliente
/// empresarial) y el usuario tiene que tener un rol que valida, los de
/// <see cref="AutorizacionEscrituraBehavior{TRequest, TResponse}.RolesConEscritura"/>: Consulta y Cliente no validan
/// Documentos y tampoco abren los de otro Tenant, porque cada apertura deja traza en el Tenant propietario. Lo que no pasa
/// responde «no encontrado», sin decir cuál de las dos condiciones falla ni si el contrato existe.
/// <see cref="PuedeLeerAsync"/> decide un contrato; <see cref="LegiblesAsync"/>, la misma regla para una lista en la consulta
/// (la cola de validación). Quien cambie una tiene que cambiar la otra.
/// </summary>
public static class LecturaInboundAutoridad
{
    public static async Task<bool> PuedeLeerAsync(
        Guid contratoAccesoId,
        IContratosAccesoQueryContext contratosContext,
        IAlcanceDatosService alcanceDatos,
        ICurrentUserService currentUser,
        CancellationToken cancellationToken)
    {
        if (!await TieneRolQueValidaAsync(currentUser))
            return false;

        var clienteEmpresarialId = await contratosContext.ContratosAcceso
            .Where(c => c.Id == contratoAccesoId)
            .Select(c => (Guid?)c.ClienteEmpresarialId)
            .FirstOrDefaultAsync(cancellationToken);

        return clienteEmpresarialId is { } cliente
               && await ContratoAccesoAutorizacion.VisibleAsync(cliente, alcanceDatos, cancellationToken);
    }

    /// <summary>
    /// <see cref="PuedeLeerAsync"/> para una lista (H-5): de <paramref name="contratos"/>, los que el usuario puede leer, con
    /// la misma regla (el rol que valida y <see cref="ContratoAccesoAutorizacion.VisiblesAsync"/>) resuelta en la consulta y
    /// no contrato a contrato. Sin el rol, ninguno.
    /// </summary>
    public static async Task<IQueryable<ContratoAcceso>> LegiblesAsync(
        IQueryable<ContratoAcceso> contratos,
        IAlcanceDatosService alcanceDatos,
        ICurrentUserService currentUser,
        CancellationToken cancellationToken)
    {
        if (!await TieneRolQueValidaAsync(currentUser))
            return contratos.Where(_ => false);

        return await ContratoAccesoAutorizacion.VisiblesAsync(contratos, alcanceDatos, cancellationToken);
    }

    private static async Task<bool> TieneRolQueValidaAsync(ICurrentUserService currentUser)
    {
        var rol = await currentUser.ObtenerRolEfectivoAsync();
        return rol is not null && AutorizacionEscrituraBehavior<object, object>.RolesConEscritura.Contains(rol);
    }
}
