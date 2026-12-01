using CaeManager.Application.Common;
using CaeManager.Domain.Configuracion;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Configuracion;

/// <summary>
/// Memoización Scoped de la fila de <see cref="ParametroSistema"/> del Tenant efectivo (<see cref="MemoPorContexto{TValor}"/>).
/// Una visita a Inicio la leía una vez por cada Query y por cada paso del cálculo del estado de Centro (KPI, visitas,
/// desglose, cola de Mi trabajo, alertas), siempre la misma fila.
///
/// <para>
/// <b>Por Tenant.</b> La fila es por Tenant propietario (<see cref="CaeManager.Domain.Common.EntidadConTenant"/>, filtro global y RLS
/// por <c>app.tenant_id</c>). La clave es <see cref="ClaveContextoMemo"/>, que lleva el Tenant efectivo y el ámbito de Tenant
/// explícito: otro Tenant beneficiario activo en el mismo circuito, o un fan-out con <c>AmbitoTenantExplicito</c>, es otra
/// entrada. La lectura memoizada nombra además el Tenant de la clave en la consulta, así que nunca guarda bajo la clave de
/// un Tenant la fila de otro aunque la selección cambie entre resolver la clave y consultar (entonces no hay fila y falla).
/// </para>
///
/// <para>
/// <b>Vigencia.</b> La de <see cref="MemoPorContexto.Caducidad"/> (10 s desde que empezó la lectura), y
/// <c>InvalidacionAlcanceBehavior</c> la descarta antes y después de cada Command, entre ellos los que escriben estos
/// parámetros (todos pasan por <see cref="IParametroSistemaRepository"/> dentro de un Command). Un cambio hecho desde otro
/// circuito se ve en este como mucho a los 10 s.
/// </para>
///
/// Sin usuario o sin Tenant de origen (trabajos en segundo plano, siembra) o sin <see cref="ICurrentUserService"/> y
/// <see cref="ITenantActual"/> registrados (tests que componen solo Application), no memoiza: lee en cada llamada, como antes.
/// </summary>
public sealed class MemoParametrosSistema(
    ICurrentUserService? currentUser = null, ITenantActual? tenantActual = null, TimeProvider? reloj = null)
    : MemoPorContexto<ParametroSistema>(reloj)
{
    /// <summary>La fila del Tenant efectivo, memoizada si hay contexto que la identifique; si no, leída ahora.</summary>
    public async Task<ParametroSistema> ObtenerAsync(IConfiguracionQueryContext contexto, CancellationToken cancellationToken)
    {
        if (currentUser is not null && tenantActual is not null
            && tenantActual.TenantId is { } tenantId
            && await ClaveContextoMemo.ResolverAsync(currentUser, tenantActual) is { } clave
            && clave.TenantEfectivo == tenantId)
            return await ObtenerOCalcularAsync(
                clave, ct => contexto.ParametrosSistema.Where(p => p.TenantId == tenantId).SingleAsync(ct), cancellationToken);

        return await contexto.ParametrosSistema.SingleAsync(cancellationToken);
    }
}

/// <summary>Punto único de lectura de <see cref="ParametroSistema"/> para quien recibe el memo como opcional.</summary>
public static class LecturaParametrosSistema
{
    /// <summary>
    /// Con <paramref name="memo"/>, la lectura memoizada del ámbito; sin él (handlers construidos a mano), la consulta de
    /// siempre. Devuelve una instancia sin seguimiento que puede compartirse entre llamadas: solo se lee.
    /// </summary>
    public static Task<ParametroSistema> LeerParametrosSistemaAsync(
        this IConfiguracionQueryContext contexto, MemoParametrosSistema? memo, CancellationToken cancellationToken) =>
        memo is null ? contexto.ParametrosSistema.SingleAsync(cancellationToken) : memo.ObtenerAsync(contexto, cancellationToken);
}
