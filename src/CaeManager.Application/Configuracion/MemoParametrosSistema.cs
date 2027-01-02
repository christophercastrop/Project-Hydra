using CaeManager.Application.Common;
using CaeManager.Application.TiposDocumento;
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
/// parámetros: por <see cref="IParametroSistemaRepository"/> dentro de un Command, o por la función SQL
/// <c>app_cambiar_segundo_factor_tenant_por_plataforma</c> de <c>AjusteSegundoFactorPorPlataforma</c>, que también
/// se llama desde un Command; fuera de un Command solo escribe la siembra al arrancar, sin circuito. La envoltura
/// transaccional de los Commands (<see cref="ITransaccionDeComando"/>) la descarta además al empezar cada intento: un
/// reintento tras un fallo transitorio no reutiliza lo leído en el intento deshecho. Un cambio hecho desde otro circuito
/// se ve en este como mucho a los 10 s.
/// </para>
///
/// <para>
/// <b>Alcance.</b> Leen por aquí las Queries de Inicio y del marco y <c>CalculoEstadoCentroService</c>, y con él todos sus
/// consumidores (fichas, reclamaciones). El cálculo del estado materializado (<c>RecalculoEstadoMaterializadoService</c>)
/// también lee por aquí, pero descarta el memo al empezar cada conjunto: sus umbrales y los del estado de Centro y de los
/// pares salen de una sola lectura, hecha ya bajo los cerrojos del recálculo, nunca de una entrada anterior. El resto de
/// lecturas de la fila (<c>CalculoEstadoDocumentalService</c>, las Queries de ficha) siguen yendo a la base: durante esos
/// 10 s, tras un cambio desde otro circuito, una pantalla puede mezclar el umbral memoizado con el nuevo.
/// </para>
///
/// Sin usuario o sin Tenant de origen (trabajos en segundo plano, siembra) o sin <see cref="ICurrentUserService"/> y
/// <see cref="ITenantActual"/> registrados (tests que componen solo Application), no memoiza: lee en cada llamada, como antes.
/// </summary>
public sealed class MemoParametrosSistema(
    ICurrentUserService? currentUser = null, ITenantActual? tenantActual = null, TimeProvider? reloj = null,
    ITiposDocumentoQueryContext? tipos = null)
    : MemoPorContexto<ParametrosVigencia>(reloj)
{
    /// <summary>La fila del Tenant efectivo, memoizada si hay contexto que la identifique; si no, leída ahora.</summary>
    public async Task<ParametroSistema> ObtenerAsync(IConfiguracionQueryContext contexto, CancellationToken cancellationToken) =>
        (await ObtenerVigenciaAsync(contexto, tipos, cancellationToken)).Sistema;

    internal async Task<ParametrosVigencia> ObtenerVigenciaAsync(
        IConfiguracionQueryContext contexto, ITiposDocumentoQueryContext? catalogo, CancellationToken cancellationToken)
    {
        catalogo ??= contexto as ITiposDocumentoQueryContext;
        if (currentUser is not null && tenantActual is not null
            && tenantActual.TenantId is { } tenantId
            && await ClaveContextoMemo.ResolverAsync(currentUser, tenantActual) is { } clave
            && clave.TenantEfectivo == tenantId)
            return await ObtenerOCalcularAsync(
                clave, ct => ParametrosVigencia.LeerAsync(contexto.ParametrosSistema.Where(p => p.TenantId == tenantId), tipos ?? catalogo, ct),
                cancellationToken);

        return await ParametrosVigencia.LeerAsync(contexto.ParametrosSistema, tipos ?? catalogo, cancellationToken);
    }
}

/// <summary>Los umbrales y los tipos de vigencia mensual del mismo Tenant propietario, leídos en una sola consulta.</summary>
public sealed class ParametrosVigencia(ParametroSistema sistema, Guid[] mensuales)
{
    public ParametroSistema Sistema => sistema;
    public int UmbralRojoDias => sistema.UmbralRojoDias;
    public int UmbralAmbarDias => sistema.UmbralAmbarDias;
    internal Guid[] Mensuales { get; } = mensuales;
    private readonly HashSet<Guid> _tipos = [.. mensuales];

    public int? Tolerancia(Guid tipoDocumentoId) => _tipos.Contains(tipoDocumentoId) ? sistema.ToleranciaMensualDias : null;

    internal DateOnly InicioTolerancia(DateOnly hoy) =>
        DateOnly.FromDayNumber(Math.Max(0, hoy.DayNumber - sistema.ToleranciaMensualDias));

    internal static async Task<ParametrosVigencia> LeerAsync(
        IQueryable<ParametroSistema> filas, ITiposDocumentoQueryContext? tipos, CancellationToken cancellationToken)
    {
        var parametros = filas.AsNoTracking();
        if (tipos is null)
            return new ParametrosVigencia(await parametros.SingleAsync(cancellationToken), []);

        var catalogo = tipos.TiposDocumento.Where(t => t.VigenciaMeses == 1);
        var datos = await parametros.Select(p => new
        {
            Sistema = p,
            Mensuales = catalogo.Where(t => t.TenantId == p.TenantId).Select(t => t.Id).ToArray()
        }).SingleAsync(cancellationToken);
        return new ParametrosVigencia(datos.Sistema, datos.Mensuales);
    }
}

/// <summary>Punto único de lectura de <see cref="ParametroSistema"/> para quien recibe el memo como opcional.</summary>
public static class LecturaParametrosSistema
{
    /// <summary>Para lecturas que ya proyectan los meses de vigencia de cada tipo documental.</summary>
    internal static async Task<int> LeerToleranciaMensualAsync(
        this ITiposDocumentoQueryContext tipos, bool hayMensuales, IConfiguracionQueryContext? configuracion,
        CancellationToken cancellationToken, MemoParametrosSistema? memo = null)
    {
        if (!hayMensuales) return 0;
        var contexto = configuracion ?? tipos as IConfiguracionQueryContext;
        return contexto is null
            ? ParametroSistema.ToleranciaMensualPorDefecto
            : (await contexto.LeerParametrosSistemaAsync(memo, cancellationToken)).ToleranciaMensualDias;
    }

    public static Task<ParametrosVigencia> LeerVigenciaAsync(
        this IConfiguracionQueryContext contexto, ITiposDocumentoQueryContext? tipos, CancellationToken cancellationToken,
        MemoParametrosSistema? memo = null) =>
        memo is null
            ? ParametrosVigencia.LeerAsync(contexto.ParametrosSistema, tipos ?? contexto as ITiposDocumentoQueryContext, cancellationToken)
            : memo.ObtenerVigenciaAsync(contexto, tipos, cancellationToken);

    /// <summary>
    /// Con <paramref name="memo"/>, la lectura memoizada del ámbito; sin él (handlers construidos a mano), la consulta de
    /// siempre. Devuelve una instancia sin seguimiento que puede compartirse entre llamadas: solo se lee.
    /// </summary>
    public static Task<ParametroSistema> LeerParametrosSistemaAsync(
        this IConfiguracionQueryContext contexto, MemoParametrosSistema? memo, CancellationToken cancellationToken) =>
        memo is null ? contexto.ParametrosSistema.SingleAsync(cancellationToken) : memo.ObtenerAsync(contexto, cancellationToken);
}
