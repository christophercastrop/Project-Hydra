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
        if (await usuario.ObtenerPapelActivoAsync() != PapelActivo.Inbound
            && await alcanceDatos.ObtenerEmpresaIdsVisiblesAsync(cancellationToken) is { } visibles)
            empresas = empresas.Where(e => visibles.Contains(e.Id));

        return empresas;
    }
}
