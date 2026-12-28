using CaeManager.Application.Common;
using CaeManager.Application.Inbound.ConsentimientoLectura;
using CaeManager.Domain.Common;
using CaeManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Infrastructure.Inbound.Persistence;

/// <summary>
/// <see cref="IBloqueoTrabajadoresAsignables"/> con el patrón de <see cref="BloqueoEmpresaContratistaDelAtajoEnBase"/>: dentro
/// de la transacción de la asignación (o de la ya abierta) y antes de que la operación lea nada, las filas de los Trabajadores
/// pedidos con FOR SHARE, en orden de Id para que dos asignaciones con Trabajadores comunes los tomen en el mismo orden.
/// <para>
/// FOR SHARE y no FOR UPDATE: dos asignaciones de los mismos Trabajadores a contratos distintos no se esperan entre sí, y el FOR
/// KEY SHARE que toma la FK de la asignación nueva tampoco espera. Sí esperan, en los dos sentidos, las actualizaciones de la
/// fila del Trabajador: la baja lógica (<c>EliminarTrabajadorCommand</c>), la anonimización y cualquier otra edición.
/// </para>
/// <para>
/// Lee con el DbContext del Tenant activo: la RLS acota las filas bloqueadas a ese Tenant (un Id de otro Tenant no bloquea nada
/// y la relectura de la operación lo rechaza). Sin cambiar el esquema ni ninguna función de la base, y sin otra identidad. La
/// operación solo se repite si su intento no llegó a confirmarse (<see cref="ITransaccionDeComando.EjecutarConRecuperacionAsync"/>):
/// entonces vuelve a leer, con el contexto ya vacío.
/// </para>
/// </summary>
public sealed class BloqueoTrabajadoresAsignablesEnBase(CaeManagerDbContext dbContext, ITransaccionDeComando? transaccion = null)
    : IBloqueoTrabajadoresAsignables
{
    public Task<Result> EjecutarConTrabajadoresBloqueadosAsync(
        IReadOnlyCollection<Guid> trabajadorIds, Func<CancellationToken, Task<Result>> operacion, CancellationToken cancellationToken = default)
    {
        // Un Command que ya abrió su transacción: el bloqueo dura lo que ella, y confirmar o deshacer es de quien la abrió.
        if (dbContext.Database.CurrentTransaction is not null)
            return BloquearYEjecutarAsync(trabajadorIds, operacion, cancellationToken);

        return (transaccion ?? new TransaccionDeComando(dbContext)).EjecutarConRecuperacionAsync(
            ct => BloquearYEjecutarAsync(trabajadorIds, operacion, ct), cancellationToken);
    }

    private async Task<Result> BloquearYEjecutarAsync(
        IReadOnlyCollection<Guid> trabajadorIds, Func<CancellationToken, Task<Result>> operacion, CancellationToken cancellationToken)
    {
        var ids = trabajadorIds.Distinct().ToArray();
        await dbContext.Database.ExecuteSqlAsync(
            $"""SELECT 1 FROM "Trabajadores" WHERE "Id" = ANY({ids}) ORDER BY "Id" FOR SHARE""", cancellationToken);

        // Después del bloqueo: en READ COMMITTED, cada lectura de la operación toma una instantánea posterior a la espera.
        return await operacion(cancellationToken);
    }
}
