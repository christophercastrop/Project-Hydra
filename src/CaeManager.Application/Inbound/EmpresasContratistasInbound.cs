using CaeManager.Application.Common;
using CaeManager.Domain.Empresas;

namespace CaeManager.Application.Inbound;

internal static class EmpresasContratistasInbound
{
    // R1-06: con papel Inbound basta el contrato visible (Q25). En origen la lectura de Empresas
    // limita la razón social y el CIF, nunca las filas del contrato ni sus recuentos.
    public static async Task<IQueryable<Empresa>> ParaPresentacionAsync(
        IQueryable<Empresa> empresas, IAlcanceDatosService alcanceDatos, ICurrentUserService usuario,
        CancellationToken cancellationToken)
    {
        empresas = empresas.Where(e => !e.EstaEliminado);
        if (await IdsPresentablesAsync(alcanceDatos, usuario, cancellationToken) is { } visibles)
            empresas = empresas.Where(e => visibles.Contains(e.Id));

        return empresas;
    }

    // La misma regla de ámbito para quien ya tiene la razón social y el CIF copiados (la copia de una evidencia Inbound,
    // A-2): null, ninguna Empresa contratista queda fuera por ámbito; si no, solo se nombran las de la lista.
    public static async Task<IReadOnlyList<Guid>?> IdsPresentablesAsync(
        IAlcanceDatosService alcanceDatos, ICurrentUserService usuario, CancellationToken cancellationToken) =>
        await usuario.ObtenerPapelActivoAsync() != PapelActivo.Inbound
            ? await alcanceDatos.ObtenerEmpresaIdsVisiblesAsync(cancellationToken)
            : null;
}
