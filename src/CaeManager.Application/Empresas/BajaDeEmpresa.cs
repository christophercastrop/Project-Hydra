using CaeManager.Application.Common;
using CaeManager.Domain.Common;
using CaeManager.Domain.Empresas;

namespace CaeManager.Application.Empresas;

/// <summary>
/// La baja de una Empresa, sea cual sea la pantalla desde la que se pida (Empresas, Clientes o Subcontratas, de una en una o en
/// lote). Las tres dan de baja la misma fila, así que comparten lo que la impide: una Empresa con Vehículos no se da de baja, ni
/// la Empresa propia mientras sea titular de Centros (issue 748).
/// <para>
/// El alta y la restauración de un Vehículo, el alta de un Centro propio y la restauración de cualquier Centro leen la Empresa y guardan bajo el candado de
/// <see cref="ILimiteEmpresaPropia.SerializarAsync"/>. La baja toma el mismo: si no, las dos podrían confirmar a la vez y dejar
/// un Vehículo o un Centro activos con su Empresa dada de baja.
/// </para>
/// </summary>
internal static class BajaDeEmpresa
{
    internal static readonly Error TieneCentros = Error.Crear(
        "Empresa.TieneCentrosPropios",
        "No puedes eliminar la empresa de tu organización mientras tenga centros. Da de baja sus centros primero.");

    /// <summary>Lo que se añade a la razón social en el resumen de un lote.</summary>
    internal const string MotivoVehiculosEnLote = "tiene vehículos.";

    /// <summary>
    /// Ejecuta <paramref name="baja"/> bajo el candado y con el alcance memorizado descartado, así que <paramref name="baja"/>
    /// tiene que releer la Empresa, comprobar la cartera y mirar lo que impide la baja ella misma.
    /// </summary>
    internal static Task<Result> EjecutarAsync(
        ILimiteEmpresaPropia empresaPropia, IInvalidadorAlcance invalidadorAlcance,
        Func<CancellationToken, Task<Result>> baja, CancellationToken cancellationToken) =>
        empresaPropia.SerializarAsync(ct =>
        {
            invalidadorAlcance.Invalidar();
            return baja(ct);
        }, cancellationToken);

    /// <summary>La misma ejecución para una baja en lote, que devuelve su resumen.</summary>
    internal static async Task<Result<T>> EjecutarLoteAsync<T>(
        ILimiteEmpresaPropia empresaPropia, IInvalidadorAlcance invalidadorAlcance,
        Func<CancellationToken, Task<Result<T>>> baja, CancellationToken cancellationToken)
    {
        Result<T>? detalle = null;
        var resultado = await EjecutarAsync(empresaPropia, invalidadorAlcance,
            async ct =>
            {
                detalle = await baja(ct);
                return detalle;
            }, cancellationToken);
        return resultado.EsExitoso ? detalle! : Result.Fallo<T>(resultado.Error);
    }

    /// <summary>Si la Empresa es la propia y todavía es titular de algún Centro activo.</summary>
    internal static async Task<bool> TieneCentrosAsync(
        Empresa empresa, IEmpresaRepository repositorio, CancellationToken cancellationToken) =>
        empresa.EsPropia && await repositorio.TieneCentrosComoTitularAsync(empresa.Id, cancellationToken);

    /// <summary>El error de una baja unitaria de una Empresa con Vehículos, con el nombre que le da cada pantalla.</summary>
    internal static Error TieneVehiculos(string prefijoCodigo, string nombreEnPantalla) => Error.Crear(
        $"{prefijoCodigo}.TieneVehiculos",
        $"No puedes eliminar {nombreEnPantalla} con vehículos. Elimina sus vehículos primero.");
}
