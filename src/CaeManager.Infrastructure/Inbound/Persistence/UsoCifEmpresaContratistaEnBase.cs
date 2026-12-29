using CaeManager.Application.Common;
using CaeManager.Application.Empresas;
using CaeManager.Application.Inbound.ConsentimientoLectura;
using CaeManager.Application.Inbound.ContratosAcceso;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using CaeManager.Infrastructure.Inbound.Autorizacion;
using CaeManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Infrastructure.Inbound.Persistence;

/// <summary>
/// Inbound implementa el puerto del Núcleo <see cref="IUsoCifEmpresaContratista"/> con el criterio
/// <see cref="ContratoVinculadoSinFinalizar"/>. Lee con el DbContext del Tenant activo: el filtro global (Tenant y baja
/// lógica) y la RLS acotan los contratos y las participaciones a ese Tenant, y no abre otra identidad. Los límites de los
/// contratos de acceso en que trabajan los Trabajadores de la Empresa se preguntan por
/// <see cref="LectorContratosVinculadosTecEnBase"/>, con las mismas funciones que al asignar.
/// <para>
/// <b>Cambio de CIF bajo bloqueo</b> (<see cref="EjecutarConContratosBloqueadosAsync"/>). El vínculo por CIF
/// (<c>app_inbound_vincular_contrato_por_cif</c>, migración <c>AnadeVinculoContratoPorCifInbound</c>) bloquea el contrato con
/// FOR UPDATE antes de leer el CIF. Antes de llamar a la función, el adaptador bloquea la Empresa contratista con
/// FOR SHARE y compara el CIF confirmado. El atajo toma el mismo bloqueo antes de releer la referencia y comprobar el CIF.
/// Aquí, dentro de la transacción del cambio de CIF y antes de comprobar nada, se toman:
/// <list type="number">
/// <item>la fila de la Empresa con FOR UPDATE: un contrato de acceso o una participación nuevos de esa Empresa (FK
/// compuesta a <c>Empresas</c>, que toma FOR KEY SHARE) esperan a que el cambio confirme, así que no aparece un contrato
/// que el bloqueo siguiente no vea;</item>
/// <item>los contratos de acceso en que es Empresa contratista o tiene una participación, con FOR SHARE: una llamada directa a la función que
/// llegue después espera al COMMIT y entonces, en READ COMMITTED, lee el CIF nuevo. Si llegó antes y aún no ha confirmado,
/// este bloqueo espera y la comprobación, con una instantánea posterior, ve el vínculo;</item>
/// <item>los Trabajadores de la Empresa con FOR NO KEY UPDATE, en orden de Id: una asignación suya, que los toma con FOR
/// SHARE antes de contar, espera al COMMIT y cuenta con el CIF nuevo;</item>
/// <item>el candado de cada contrato de acceso en que tienen una asignación viva, en orden de Id, el mismo que toma
/// asignar.</item>
/// </list>
/// El CIF decide contra qué límite del contrato cuenta un Trabajador, el de la Empresa contratista o el de una
/// subcontratista. Después de escribir se vuelven a contar y, si con el CIF nuevo se supera alguno, no se guarda nada. Eso
/// alcanza a los Trabajadores de este Tenant. El Tenant propietario del contrato no ve los de la Empresa contratista, así
/// que ahí no se cambia el CIF de una subcontratista activa mientras el contrato tenga algún límite
/// (<see cref="ContratoVinculadoSinFinalizar.ConSubcontratistaYLimite"/>).
/// Ambas vías de vínculo y el cambio de CIF empiezan por la Empresa, de modo que no invierten el orden de bloqueo.
/// Si el CIF cambió durante la espera, se exige confirmarlo de nuevo. Dos FOR SHARE son compatibles entre sí.
/// </para>
/// <para>
/// Con los bloqueos tomados invalida el alcance de datos (<see cref="IInvalidadorAlcance"/>, issue #2118): la espera puede
/// ser larga (cualquier transacción que inserte hijos de la Empresa la tiene con FOR KEY SHARE) y la operación vuelve a
/// comprobar la Asignación de Cartera sin la respuesta memoizada de antes de esperar.
/// </para>
/// <para>
/// Residual declarado: dos operaciones simultáneas con este cambio pueden cerrar un ciclo de bloqueos: una transacción que
/// actualice un contrato en que la Empresa participa y después inserte otro hijo de la Empresa, y la decisión sobre una
/// asignación de uno de sus Trabajadores, que bloquea primero el contrato. PostgreSQL deshace una (40P01). Si es este, la
/// estrategia de reintentos lo repetiría y el segundo intento se niega (500): repetir el cambio de CIF lo resuelve.
/// </para>
/// </summary>
public sealed class UsoCifEmpresaContratistaEnBase(
    CaeManagerDbContext dbContext, ITransaccionDeComando? transaccion = null, IInvalidadorAlcance? invalidadorAlcance = null)
    : IUsoCifEmpresaContratista
{
    public Task<bool> CifBloqueadoPorContratoVinculadoAsync(Guid empresaId, CancellationToken cancellationToken = default) =>
        dbContext.ContratosAcceso
            .AsNoTracking()
            .AnyAsync(ContratoVinculadoSinFinalizar.ConEmpresaContratista(empresaId), cancellationToken);

    public Task<Result> EjecutarConContratosBloqueadosAsync(
        Guid empresaId, Func<bool, CancellationToken, Task<Result>> operacion, CancellationToken cancellationToken = default)
    {
        // Un Command que ya abrió su transacción: los bloqueos duran lo que ella, y confirmar o deshacer es de quien la abrió.
        if (dbContext.Database.CurrentTransaction is not null)
            return BloquearYEjecutarAsync(empresaId, operacion, cancellationToken);

        // Sin reintento, como CandadoEmpresaPropia: quien llama trae la Empresa leída fuera de la transacción, y un intento
        // fallido vacía el contexto. Repetir la operación escribiría sobre una Empresa que ya no se rastrea.
        var intentos = 0;
        return (transaccion ?? new TransaccionDeComando(dbContext)).EjecutarAsync(ct =>
        {
            if (++intentos > 1)
                throw new InvalidOperationException(
                    "El cambio de CIF bajo bloqueo no se reintenta: el intento anterior descartó la Empresa rastreada.");
            return BloquearYEjecutarAsync(empresaId, operacion, ct);
        }, cancellationToken);
    }

    private async Task<Result> BloquearYEjecutarAsync(
        Guid empresaId, Func<bool, CancellationToken, Task<Result>> operacion, CancellationToken cancellationToken)
    {
        await dbContext.Database.ExecuteSqlAsync(
            $"""SELECT 1 FROM "Empresas" WHERE "Id" = {empresaId} FOR UPDATE""", cancellationToken);
        await BloqueoContratosAcceso.TomarAsync(dbContext, empresaId, null, cancellationToken);

        // Lo que la operación decida con la Asignación de Cartera, sin lo memoizado antes de la espera (issue #2118).
        invalidadorAlcance?.Invalidar();

        // Después de los bloqueos: en READ COMMITTED esta lectura toma una instantánea nueva y ve el vínculo que confirmó mientras esperaba.
        var bloqueado = await CifBloqueadoPorContratoVinculadoAsync(empresaId, cancellationToken);
        if (bloqueado)
            return await operacion(bloqueado, cancellationToken);
        if (await dbContext.ContratosAcceso.AsNoTracking()
                .AnyAsync(ContratoVinculadoSinFinalizar.ConSubcontratistaYLimite(empresaId), cancellationToken))
            return Result.Fallo(DuplicadosEmpresa.ErrorCifDeSubcontratistaConLimite());

        await dbContext.Database.ExecuteSqlAsync(
            $"""SELECT 1 FROM "Trabajadores" WHERE "EmpresaId" = {empresaId} OR "SubcontrataId" = {empresaId} ORDER BY "Id" FOR NO KEY UPDATE""",
            cancellationToken);
        var contratos = await ContratosConLimiteAsync(empresaId, cancellationToken);
        var resultado = await operacion(bloqueado, cancellationToken);
        if (resultado.EsFallido)
            return resultado;

        foreach (var (contratoId, trabajadores, superadoEnGeneral, centroDeBaja) in contratos)
        {
            var superados = await _limites.LimitesSuperadosAsync(contratoId, trabajadores, cancellationToken);
            // Seguir contando con la Empresa contratista no añade a nadie: no se rechaza por un límite que ya estaba superado.
            if (superados.Count > 0 && !(superadoEnGeneral && superados.All(s => !s.DeSubcontratista)))
                return Result.Fallo(DuplicadosEmpresa.ErrorCifSuperaLimite(centroDeBaja));
        }
        return resultado;
    }

    private readonly LectorContratosVinculadosTecEnBase _limites = new(dbContext);

    /// <summary>
    /// Los contratos de acceso con plazas que contar, también con su Centro de baja, y en los que hay Trabajadores de la Empresa,
    /// con esos Trabajadores y si el límite de la Empresa contratista ya estaba superado por ellos. Deja tomado el candado de cada uno.
    /// </summary>
    private async Task<List<(Guid ContratoId, Guid[] Trabajadores, bool SuperadoEnGeneral, bool CentroDeBaja)>> ContratosConLimiteAsync(
        Guid empresaId, CancellationToken cancellationToken)
    {
        var asignados = await (
            from a in dbContext.Set<AsignacionTrabajadorContratoAcceso>()
            join t in dbContext.Trabajadores on a.TrabajadorId equals t.Id
            where (t.EmpresaId == empresaId || t.SubcontrataId == empresaId) && t.AnonimizadoEnUtc == null
                && a.RetiradaEnUtc == null && a.Estado != EstadoAsignacionTrabajadorContrato.Rechazada
            select new { a.ContratoAccesoId, a.TrabajadorId }).ToListAsync(cancellationToken);

        var contratos = new List<(Guid, Guid[], bool, bool)>();
        foreach (var contrato in asignados.GroupBy(a => a.ContratoAccesoId).OrderBy(g => g.Key))
        {
            var plazas = await _limites.PlazasDelContratoAsync(contrato.Key, cancellationToken);
            if (plazas == PlazasDelContratoTec.NoCuentan)
                continue;
            var trabajadores = contrato.Select(a => a.TrabajadorId).Distinct().ToArray();
            var antes = await _limites.LimitesSuperadosAsync(contrato.Key, trabajadores, cancellationToken);
            contratos.Add((contrato.Key, trabajadores, antes.Any(s => !s.DeSubcontratista),
                plazas == PlazasDelContratoTec.CuentanConCentroDeBaja));
        }
        return contratos;
    }
}

internal static class BloqueoContratosAcceso
{
    /// <summary>
    /// El carné (<c>CredencialAccesoRepository.ConVigenciaBloqueadaAsync</c>): FOR SHARE del contrato de la instantánea y de
    /// todos los del Tenant TCE en los que el Trabajador tiene una evidencia en cualquier estado (A-3). Con
    /// <paramref name="incluirTodosLosDelTenantTec"/>, también de todos los vinculados al Tenant TEC: la lectura de
    /// Asignaciones confirmadas filtra por vigencia y no deja descubrir antes del bloqueo cuál la recuperará al renovarse.
    /// Solo lo pide revocar por fin de la relación, para no hacer esperar a las demás operaciones del carné. Confirmar una
    /// asignación en cualquiera de ellos toma FOR NO KEY UPDATE del contrato y espera al COMMIT. Después, FOR SHARE de los
    /// Centros de esos contratos, que espera a la baja lógica (un UPDATE) y la hace esperar (A-4). Siempre en ese orden,
    /// contratos y luego Centros, y por Id. Residuo declarado: un contrato puede empezar a sostener la credencial durante la
    /// espera sin un bloqueo que choque con FOR SHARE si se valida una evidencia suya que estaba Rechazada (solo bloquea el
    /// Documento), si se registra y acepta en él una evidencia nueva o si se da de alta una Participación (el INSERT solo
    /// toma FOR KEY SHARE del contrato). Equivale al orden «regenerar y después validar», no a una anomalía de serialización.
    /// </summary>
    internal static async Task TomarDelCarneAsync(
        CaeManagerDbContext dbContext, Guid contratoId, Guid tenantOrigenId, Guid trabajadorId, bool incluirTodosLosDelTenantTec,
        CancellationToken cancellationToken)
    {
        await dbContext.Database.ExecuteSqlAsync(
            $"""
            SELECT 1 FROM "ContratosAcceso" c
             WHERE c."Id" = {contratoId}
                OR ({incluirTodosLosDelTenantTec} AND c."TenantContratistaId" = {tenantOrigenId})
                OR c."Id" IN (SELECT e."ContratoAccesoId" FROM "EvidenciasInbound" e
                               WHERE e."TenantOrigenId" = {tenantOrigenId} AND e."TrabajadorOrigenId" = {trabajadorId})
             ORDER BY c."Id"
               FOR SHARE OF c
            """, cancellationToken);
        await dbContext.Database.ExecuteSqlAsync(
            $"""
            SELECT 1 FROM "Centros" ce
             WHERE ce."Id" IN (SELECT c."CentroId" FROM "ContratosAcceso" c
                                WHERE c."Id" = {contratoId}
                                   OR ({incluirTodosLosDelTenantTec} AND c."TenantContratistaId" = {tenantOrigenId})
                                   OR c."Id" IN (SELECT e."ContratoAccesoId" FROM "EvidenciasInbound" e
                                                  WHERE e."TenantOrigenId" = {tenantOrigenId} AND e."TrabajadorOrigenId" = {trabajadorId}))
             ORDER BY ce."Id"
               FOR SHARE OF ce
            """, cancellationToken);
    }

    // El cambio de CIF protege todos los contratos de la Empresa.
    internal static async Task TomarAsync(
        CaeManagerDbContext dbContext, Guid? empresaId, Guid? contratoId, CancellationToken cancellationToken)
    {
        await dbContext.Database.ExecuteSqlAsync(
            $"""
            SELECT 1 FROM "ContratosAcceso" c
             WHERE c."Id" = {contratoId}
                OR c."EmpresaContratistaId" = {empresaId}
                OR c."Id" IN (SELECT p."ContratoAccesoId" FROM "ParticipacionesContratoAcceso" p WHERE p."EmpresaContratistaId" = {empresaId})
               FOR SHARE OF c
            """, cancellationToken);
    }
}
