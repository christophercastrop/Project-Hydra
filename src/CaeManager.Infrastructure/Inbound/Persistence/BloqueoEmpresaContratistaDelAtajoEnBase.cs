using CaeManager.Application.Common;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.VincularTenantContratista;
using CaeManager.Domain.Common;
using CaeManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Infrastructure.Inbound.Persistence;

/// <summary>
/// <see cref="IBloqueoEmpresaContratistaDelAtajo"/> con el patrón de <see cref="UsoCifEmpresaContratistaEnBase"/>: dentro de
/// la transacción del atajo (o de la ya abierta) y antes de que la operación lea nada, la fila de la Empresa contratista con
/// FOR SHARE. El cambio de CIF la toma con FOR UPDATE, así que uno espera al COMMIT del otro.
/// <para>
/// FOR SHARE y no FOR UPDATE: dos atajos sobre contratos de la misma Empresa no se esperan entre sí, y el FOR KEY SHARE que
/// toma la FK de un contrato o una participación nuevos tampoco espera. Sí esperan, en los dos sentidos, las
/// actualizaciones de la fila de la Empresa (el cambio de CIF y cualquier otra edición).
/// </para>
/// <para>
/// Lee con el DbContext del Tenant activo: la RLS acota la fila bloqueada a ese Tenant. Sin cambiar el esquema ni ninguna
/// función de la base, y sin otra identidad. El atajo bloquea la Empresa y después escribe su contrato; el cambio de CIF
/// bloquea la Empresa y después sus contratos: los dos empiezan por la Empresa, así que no se cruzan en orden inverso.
/// </para>
/// <para>
/// Se puede reintentar (estrategia de ejecución): la operación del atajo vuelve a leer el contrato, la cartera y la
/// referencia en cada intento, y <see cref="TransaccionDeComando"/> vacía el contexto si un intento falla.
/// </para>
/// </summary>
public sealed class BloqueoEmpresaContratistaDelAtajoEnBase(CaeManagerDbContext dbContext, ITransaccionDeComando? transaccion = null)
    : IBloqueoEmpresaContratistaDelAtajo
{
    public Task<bool> CoincideCifAsync(Guid empresaContratistaId, string cifConfirmado, CancellationToken cancellationToken) =>
        dbContext.Empresas.AnyAsync(e => e.Id == empresaContratistaId && e.Cif != null && e.Cif == cifConfirmado, cancellationToken);

    public Task<Result> EjecutarConEmpresaBloqueadaAsync(
        Guid empresaContratistaId, Func<CancellationToken, Task<Result>> operacion, CancellationToken cancellationToken = default)
    {
        // Un Command que ya abrió su transacción: el bloqueo dura lo que ella, y confirmar o deshacer es de quien la abrió.
        if (dbContext.Database.CurrentTransaction is not null)
            return BloquearYEjecutarAsync(empresaContratistaId, operacion, cancellationToken);

        return (transaccion ?? new TransaccionDeComando(dbContext)).EjecutarAsync(
            ct => BloquearYEjecutarAsync(empresaContratistaId, operacion, ct), cancellationToken);
    }

    private async Task<Result> BloquearYEjecutarAsync(
        Guid empresaContratistaId, Func<CancellationToken, Task<Result>> operacion, CancellationToken cancellationToken)
    {
        await dbContext.Database.ExecuteSqlAsync(
            $"""SELECT 1 FROM "Empresas" WHERE "Id" = {empresaContratistaId} FOR SHARE""", cancellationToken);

        // Después del bloqueo: en READ COMMITTED, cada lectura de la operación toma una instantánea posterior a la espera.
        return await operacion(cancellationToken);
    }
}
