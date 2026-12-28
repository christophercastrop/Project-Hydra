using CaeManager.Domain.Common;

namespace CaeManager.Application.Common;

/// <summary>
/// La transacción de los Commands que dan algo que otra persona puede retirar enseguida: un rol, una cuenta activa, una
/// cartera, una responsabilidad, una delegación.
///
/// Repetirlos tras perder la respuesta de un COMMIT ya confirmado volvería a dar lo que otra persona haya retirado entre
/// medias. Van con <see cref="ITransaccionDeComando.EjecutarConRecuperacionAsync"/> y, si ni así se sabe qué pasó, devuelven
/// <see cref="ConfirmacionIncierta"/>: la pantalla lo enseña como cualquier otro fallo y nadie lo repite sin mirar.
/// <c>OperacionesQueConcedenTests</c> exige clasificar cada uso nuevo de la transacción sin recuperación.
/// </summary>
public static class ConcesionConRecuperacion
{
    public static readonly Error ConfirmacionIncierta = Error.Crear(
        "Comando.ConfirmacionIncierta",
        "No pudimos confirmar si el cambio se guardó. Recarga la página y comprueba cómo ha quedado antes de repetirlo.");

    public static async Task<Result> EjecutarConcesionAsync(
        this ITransaccionDeComando transaccion, Func<CancellationToken, Task<Result>> operacion,
        CancellationToken cancellationToken = default)
    {
        try
        {
            return await transaccion.EjecutarConRecuperacionAsync(operacion, cancellationToken);
        }
        catch (ConfirmacionDeComandoInciertaException)
        {
            return Result.Fallo(ConfirmacionIncierta);
        }
    }
}
