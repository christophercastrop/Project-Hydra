using CaeManager.Application.Clientes;
using CaeManager.Application.Common;
using CaeManager.Domain.Common;

namespace CaeManager.Application.Integraciones;

/// <summary>
/// <see cref="ResponsableBuzonElegible"/> para quien va a guardar la asignación: retiene antes lo que da acceso a la cuenta
/// (<see cref="IBloqueoAccesoEfectivo.BloquearCuentaAsync"/>), así que la respuesta sigue siendo cierta al confirmar. Quien fuera
/// a desactivarla, cambiarle el rol o retirarle la cartera espera a que termine la transacción; si iba antes, aquí se espera
/// a que termine y se responde con lo que dejó.
/// </summary>
public class ElegibilidadRetenida(
    IDirectorioDestinosCartera directorioDestinos, IBloqueoAccesoEfectivo bloqueo, ResponsableBuzonElegible elegibilidad)
{
    /// <summary>Solo dentro de una transacción (<see cref="ITransaccionDeComando"/>), y en la misma en la que se guarda.</summary>
    /// <returns>
    /// <c>null</c> si puede atenderla; si no, por qué. O <see cref="BloqueoAccesoEfectivoErrores.EsperaAgotada"/>: alguien está
    /// cambiando su acceso, no se sabe si puede y hay que deshacer la transacción.
    /// </returns>
    public async Task<Result<MotivoResponsableNoElegible?>> EvaluarParaClienteEmpresarialAsync(
        Guid usuarioId, Guid? clienteEmpresarial, CancellationToken cancellationToken)
    {
        // De la cuenta solo se usa su Tenant, que no cambia: lo demás se lee después de retener.
        if (await directorioDestinos.ObtenerAsync(usuarioId, cancellationToken) is not { } destino)
            return MotivoResponsableNoElegible.NoAlcanzable;

        var retenido = await bloqueo.BloquearCuentaAsync(usuarioId, destino.TenantOrigenId ?? Guid.Empty, cancellationToken);
        if (retenido.EsFallido)
            return Result.Fallo<MotivoResponsableNoElegible?>(retenido.Error);

        return await elegibilidad.EvaluarParaClienteEmpresarialAsync(
            usuarioId, clienteEmpresarial, cancellationToken, retenido.Valor);
    }
}
