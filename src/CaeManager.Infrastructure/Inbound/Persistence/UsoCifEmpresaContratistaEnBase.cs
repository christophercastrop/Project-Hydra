using CaeManager.Application.Common;
using CaeManager.Application.Empresas;
using CaeManager.Application.Inbound.ContratosAcceso;
using CaeManager.Domain.Common;
using CaeManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Infrastructure.Inbound.Persistence;

/// <summary>
/// Inbound implementa el puerto del Núcleo <see cref="IUsoCifEmpresaContratista"/> con el criterio
/// <see cref="ContratoVinculadoSinFinalizar"/>. Lee con el DbContext del Tenant activo: el filtro global (Tenant y baja
/// lógica) y la RLS acotan los contratos y las participaciones a ese Tenant. No lee otro Tenant, no usa ninguna función
/// de la base con otros permisos y no abre otra identidad.
/// <para>
/// <b>Cambio de CIF bajo bloqueo</b> (<see cref="EjecutarConContratosBloqueadosAsync"/>). El vínculo por CIF
/// (<c>app_inbound_vincular_contrato_por_cif</c>, migración <c>AnadeVinculoContratoPorCifInbound</c>) bloquea el contrato con
/// FOR UPDATE antes de leer el CIF de su Empresa contratista, y el atajo «como en el contrato» escribe el contrato con un
/// UPDATE. Aquí, dentro de la transacción del cambio de CIF y antes de comprobar nada, se toman:
/// <list type="number">
/// <item>la fila de la Empresa con FOR UPDATE: un contrato de acceso o una participación nuevos de esa Empresa (FK
/// compuesta a <c>Empresas</c>, que toma FOR KEY SHARE) esperan a que el cambio confirme, así que no aparece un contrato
/// que el bloqueo siguiente no vea;</item>
/// <item>los contratos de acceso en que es Empresa contratista o tiene una participación, con FOR SHARE: un vínculo que
/// llegue después espera al COMMIT y entonces, en READ COMMITTED, lee el CIF nuevo; uno que llegó antes y aún no ha
/// confirmado hace esperar a este bloqueo, y la comprobación, con una instantánea posterior, lo ve.</item>
/// </list>
/// Sin cambiar el esquema ni la función del vínculo. Un vínculo y un cambio de CIF no se bloquean en orden inverso (el
/// vínculo no bloquea la Empresa), así que no hay interbloqueo entre ellos.
/// </para>
/// </summary>
public sealed class UsoCifEmpresaContratistaEnBase(CaeManagerDbContext dbContext, ITransaccionDeComando? transaccion = null)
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
        await dbContext.Database.ExecuteSqlAsync(
            $"""
            SELECT 1 FROM "ContratosAcceso" c
             WHERE c."EmpresaContratistaId" = {empresaId}
                OR c."Id" IN (SELECT p."ContratoAccesoId" FROM "ParticipacionesContratoAcceso" p WHERE p."EmpresaContratistaId" = {empresaId})
               FOR SHARE OF c
            """, cancellationToken);

        // Después de los bloqueos: en READ COMMITTED esta lectura toma una instantánea nueva y ve el vínculo que confirmó mientras esperaba.
        var bloqueado = await CifBloqueadoPorContratoVinculadoAsync(empresaId, cancellationToken);
        return await operacion(bloqueado, cancellationToken);
    }
}
