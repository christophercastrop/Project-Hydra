using CaeManager.Application.Common;
using CaeManager.Application.Plataforma;
using CaeManager.Application.Tenants;
using CaeManager.Application.Tenants.Encargo;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Tenants.Queries.EsAdministradorPlataforma;

/// <summary>
/// Expone al Web si el usuario actual tiene una concesión <b>global</b> de
/// <c>AdminPlataforma</c> vigente. Las altas comprueban además que el Tenant activo
/// sea el Tenant de origen de la cuenta y rechazan la Sesión Privilegiada.
///
/// <para>
/// Hasta A3 el criterio era pertenecer al tenant marcado como plataforma, y
/// <c>AbrirAccesoSoporteCommand</c> lo compartía. Ya no: la autoridad salió
/// del rasgo del tenant y pasó a la capacidad concedida, pero solo para las
/// operaciones que A3 migró. El acceso de soporte sigue resolviéndose con
/// <c>Tenant.EsPlataforma</c> hasta el bloque que lo traslade, así que
/// <b>ya no hay paridad con él</b> y no debe citarse aquí como equivalente.
/// </para>
///
/// <para>
/// Por defecto la respuesta sale de <see cref="MemoAdministradorPlataforma"/> (hasta
/// <see cref="MemoPorContexto.Caducidad"/> de antigüedad dentro del ámbito): basta para mostrar u ocultar
/// controles, porque cada operación de plataforma vuelve a comprobar la concesión. Quien decide con ella una
/// lectura que no autoriza por sí misma pide <paramref name="LecturaVigente"/>: lee la concesión vigente y no
/// toca el memo.
/// </para>
/// </summary>
/// <param name="LecturaVigente">Leer la concesión de la base aunque el ámbito tenga la respuesta memoizada.</param>
[AreaDelEncargo("Tenants")]
public record EsAdministradorPlataformaQuery(bool LecturaVigente = false) : IRequest<bool>;

public class EsAdministradorPlataformaQueryHandler(IAutorizacionAdminPlataforma autorizacion, ICurrentUserService currentUserService,
    ITenantActual? tenantActual = null, MemoAdministradorPlataforma? memo = null)
    : IRequestHandler<EsAdministradorPlataformaQuery, bool>
{
    public async Task<bool> Handle(EsAdministradorPlataformaQuery request, CancellationToken cancellationToken)
    {
        if (memo is not null && tenantActual is not null && !request.LecturaVigente
            && await ClaveContextoMemo.ResolverAsync(currentUserService, tenantActual) is { } clave)
            return await memo.ObtenerOCalcularAsync(clave, CalcularAsync, cancellationToken);

        return await CalcularAsync(cancellationToken);
    }

    private async Task<bool> CalcularAsync(CancellationToken cancellationToken)
    {
        // La consulta solo informa de la capacidad global. Cada alta revalida la capacidad y el contexto.
        var usuarioId = await currentUserService.ObtenerUsuarioActualIdAsync();
        if (usuarioId is null) return false;

        return await autorizacion.PuedeGlobalmenteAsync(usuarioId.Value, cancellationToken);
    }
}

/// <summary>
/// Señal de interfaz Scoped, con la caducidad e invalidación de las lecturas del layout.
/// No sustituye la comprobación vigente de capacidad que realiza cada operación de plataforma.
/// La concesión global no depende de la Sesión Privilegiada (IAutorizacionAdminPlataforma).
/// </summary>
public sealed class MemoAdministradorPlataforma(TimeProvider? reloj = null) : MemoPorContexto<bool>(reloj);
