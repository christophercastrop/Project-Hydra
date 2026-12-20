using CaeManager.Application.Common;
using CaeManager.Domain.Common;
using CaeManager.Domain.Empresas;

namespace CaeManager.Application.Empresas;

/// <summary>
/// La baja de la Empresa propia del Tenant propietario, sea cual sea la pantalla desde la que se pida (Empresas, Clientes o
/// Subcontratas, de una en una o en lote). Es la titular de los Centros propios (issue 748), y su alta la lee y guarda bajo el
/// candado de <see cref="ILimiteEmpresaPropia.SerializarAsync"/>: la baja toma el mismo, porque si no las dos podrían confirmar
/// a la vez y dejar un Centro activo con su Empresa titular dada de baja.
/// </summary>
internal static class BajaDeEmpresaPropia
{
    internal static readonly Error TieneCentros = Error.Crear(
        "Empresa.TieneCentrosPropios",
        "No puedes eliminar la empresa de tu organización mientras tenga centros. Da de baja sus centros primero.");

    /// <summary>
    /// Ejecuta <paramref name="baja"/> tal cual solo si todas las Empresas se encuentran y ninguna es la propia; si no, bajo el
    /// candado. Una que no aparece también lo toma: puede ser la propia en la Papelera, y otra persona restaurarla antes de que
    /// <paramref name="baja"/> la relea. Bajo el candado descarta el alcance memorizado, así que <paramref name="baja"/> tiene que releer la Empresa y comprobar la cartera ella misma.
    /// </summary>
    internal static async Task<Result> EjecutarAsync(
        IReadOnlyCollection<Guid> empresaIds, IEmpresaRepository repositorio, ILimiteEmpresaPropia empresaPropia,
        IInvalidadorAlcance invalidadorAlcance, Func<CancellationToken, Task<Result>> baja, CancellationToken cancellationToken)
    {
        // No ser la Empresa propia no cambia nunca (Empresa.EsPropia), así que se puede mirar antes de esperar el candado.
        var ningunaEsPropia = true;
        foreach (var id in empresaIds)
            ningunaEsPropia = ningunaEsPropia && await repositorio.ObtenerPorIdAsync(id, cancellationToken) is { EsPropia: false };
        if (ningunaEsPropia)
            return await baja(cancellationToken);

        return await empresaPropia.SerializarAsync(ct =>
        {
            invalidadorAlcance.Invalidar();
            return baja(ct);
        }, cancellationToken);
    }

    /// <summary>La misma ejecución para una baja en lote, que devuelve su resumen.</summary>
    internal static async Task<Result<T>> EjecutarLoteAsync<T>(
        IReadOnlyCollection<Guid> empresaIds, IEmpresaRepository repositorio, ILimiteEmpresaPropia empresaPropia,
        IInvalidadorAlcance invalidadorAlcance, Func<CancellationToken, Task<Result<T>>> baja, CancellationToken cancellationToken)
    {
        Result<T>? detalle = null;
        var resultado = await EjecutarAsync(empresaIds, repositorio, empresaPropia, invalidadorAlcance,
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
}
