using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.AccesoFisico;
using CaeManager.Infrastructure.EstadoMaterializado;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace CaeManager.Infrastructure.Persistence;

public partial class CaeManagerDbContext
{
    // Las entradas pueden coexistir. La baja individual y la de lote esperan a que se confirmen, o ganan
    // el cerrojo y la entrada ve la baja al releer. El orden de los cerrojos de un lote lo fija BloquearAsync.
    internal Task BloquearVigenciaDeCentrosAsync(IReadOnlyCollection<Guid> ids, bool paraEntrada,
        CancellationToken cancellationToken = default)
    {
        var tenantId = TenantPropietarioId ?? throw new InvalidOperationException("Falta el Tenant propietario del Centro.");
        var claves = ids.Select(id => $"inbound.vigencia_centro:{tenantId}:{id}").ToArray();
        return CerrojosEstadoMaterializado.BloquearAsync(this, claves, compartido: paraEntrada, cancellationToken);
    }

    internal async Task ConVigenciaDeCentrosAsync(
        IReadOnlyCollection<Guid> ids, bool paraEntrada, Func<CancellationToken, Task> guardar, CancellationToken cancellationToken)
    {
        var iniciado = false;
        Exception? falloOriginal = null;
        await new TransaccionDeComando(this).EjecutarAsync(async ct =>
        {
            // El lote ya se preparó antes de abrir la transacción. Tras un rollback el contexto se limpia:
            // solo se puede repetir el comando completo, nunca confirmar un guardado vacío.
            if (iniciado)
                throw new InvalidOperationException("El guardado de acceso al Centro requiere repetir el comando completo.", falloOriginal);
            iniciado = true;
            if (paraEntrada && Database.CurrentTransaction!.GetDbTransaction().IsolationLevel != System.Data.IsolationLevel.ReadCommitted)
                throw new InvalidOperationException("La vigencia del Centro requiere READ COMMITTED.");

            await BloquearVigenciaDeCentrosAsync(ids, paraEntrada);
            if (paraEntrada && await Centros.CountAsync(c => ids.Contains(c.Id) && !c.EstaEliminado, ct) != ids.Count)
            {
                ConcurrenciaContexto.DescartarLoteFallido(this);
                throw new EntradaEnCentroDeBajaException();
            }

            await guardar(ct);
            return Result.Exito();
        }, cancellationToken, confirmarOConservarEfectos: null, alFallar: ex => falloOriginal ??= ex);
    }
}
