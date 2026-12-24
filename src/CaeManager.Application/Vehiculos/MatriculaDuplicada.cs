using CaeManager.Application.Common;
using CaeManager.Domain.Common;
using CaeManager.Domain.Vehiculos;

namespace CaeManager.Application.Vehiculos;

/// <summary>
/// La respuesta de un alta o una edición cuya matrícula ya consta en el Tenant propietario. La papelera solo se nombra a
/// quien alcanza ese Vehículo eliminado (<see cref="IAlcanceDatosService.VehiculoEliminadoVisibleAsync"/>, el criterio de
/// su restauración); a los demás se les da el mismo mensaje que con un Vehículo activo. Nunca lleva el nombre ni la Empresa
/// titular.
/// <para>Quien llama comprueba antes su propio alcance: aquí no se autoriza nada.</para>
/// </summary>
internal static class MatriculaDuplicada
{
    private static readonly Error Duplicada =
        Error.Crear("Vehiculo.MatriculaDuplicada", "Ya existe un vehículo con este número de placa.");

    private static readonly Error EnPapelera =
        Error.Crear("Vehiculo.MatriculaDuplicada", "Ya existe un Vehículo con esa matrícula en la papelera. Restáuralo.");

    /// <summary>El error si la matrícula consta, o <c>null</c> si está libre.</summary>
    internal static async Task<Error?> ComprobarAsync(
        IVehiculoRepository vehiculos, IAlcanceDatosService alcance, string numeroPlaca, Guid? excluirId, CancellationToken cancellationToken) =>
        await vehiculos.ExisteConMatriculaAsync(numeroPlaca, excluirId, cancellationToken)
            ? Duplicada
            : await EnPapeleraAsync(vehiculos, alcance, numeroPlaca, cancellationToken);

    /// <summary>
    /// El error cuando el índice único rechazó el guardado (<see cref="IdentidadDuplicadaException"/>): el mismo que habría
    /// dado la comprobación previa.
    /// </summary>
    internal static async Task<Error> TrasChoqueAsync(
        IVehiculoRepository vehiculos, IAlcanceDatosService alcance, string numeroPlaca, CancellationToken cancellationToken) =>
        await EnPapeleraAsync(vehiculos, alcance, numeroPlaca, cancellationToken) ?? Duplicada;

    private static async Task<Error?> EnPapeleraAsync(
        IVehiculoRepository vehiculos, IAlcanceDatosService alcance, string numeroPlaca, CancellationToken cancellationToken)
    {
        if (await vehiculos.ObtenerTitularEnPapeleraAsync(numeroPlaca, cancellationToken) is not { } titular)
            return null;
        return await alcance.VehiculoEliminadoVisibleAsync(titular.EmpresaId, titular.SubcontrataId, cancellationToken)
            ? EnPapelera
            : Duplicada;
    }
}
