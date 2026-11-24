using CaeManager.Application.Common;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.RelacionesEmpresariales;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ContratosAcceso;

/// <summary>
/// Qué Empresas puede elegir o reutilizar como Empresa contratista un Gestor CAE en el alta de un contrato de acceso (B-06,
/// opción (a) de la subcoordinadora de Inbound, 2026-11-24). Sin recorte de cartera (alcance <c>null</c> en
/// <see cref="IAlcanceDatosService"/>) o con la Asignación de Cartera del Tenant entero (listas explícitas con todas las
/// Empresas), todas las Empresas del Tenant. Con una cartera acotada, solo:
/// <list type="bullet">
/// <item>las que su Asignación de Cartera ya le deja ver en Outbound: Empresas, Clientes empresariales y Subcontratas visibles
/// (<see cref="IAlcanceDatosService.ObtenerEmpresaIdsVisiblesAsync"/>,
/// <see cref="AlcanceDatosServiceExtensions.ClientesEmpresarialesVisiblesAsync"/> y
/// <see cref="IAlcanceDatosService.ObtenerSubcontrataIdsVisiblesAsync"/>);</item>
/// <item>las Empresas contraparte sin ninguna Relación Empresarial, ni como proveedora ni como cliente, vigente o cerrada: las
/// que da de alta Inbound (<see cref="Empresa.CrearComoContraparte"/>) y no cuelgan de ningún Cliente empresarial.</item>
/// </list>
/// El papel se lee en la Relación Empresarial y no en la nulidad de <c>EsCritico</c> o <c>NivelServicio</c>
/// (ADR-011 § 2.3; trinquete <c>RolDeEmpresaPorDiscriminadorNoCreceTests</c>). Una relación cerrada también cuenta como rol, para
/// que una Subcontrata que dejó de trabajar para un Cliente empresarial fuera de cartera no reaparezca como contraparte libre. Lo que
/// esta regla no ve: un Cliente empresarial sin ninguna Relación Empresarial (recién dado de alta y sin Subcontratas ni Empresa
/// propia que trabaje para él) cuenta como contraparte sin rol. El Tenant lo deciden el filtro global de EF y la RLS de
/// <c>Empresas</c> y <c>RelacionesEmpresariales</c>; aquí no se ignora ningún filtro.
/// </summary>
internal static class AlcanceEmpresasContratistas
{
    /// <summary>
    /// Las Empresas que la Asignación de Cartera deja ver, o <c>null</c> si el alcance no recorta nada. Falla cerrado: solo es
    /// <c>null</c> si las tres listas lo son.
    /// </summary>
    internal static async Task<IReadOnlyList<Guid>?> IdsDeCarteraAsync(IAlcanceDatosService alcance, CancellationToken cancellationToken)
    {
        var empresas = await alcance.ObtenerEmpresaIdsVisiblesAsync(cancellationToken);
        var clientesEmpresariales = await alcance.ClientesEmpresarialesVisiblesAsync(cancellationToken);
        var subcontratas = await alcance.ObtenerSubcontrataIdsVisiblesAsync(cancellationToken);
        if (empresas is null && clientesEmpresariales is null && subcontratas is null)
            return null;

        return [.. (empresas ?? []).Concat(clientesEmpresariales ?? []).Concat(subcontratas ?? []).Distinct()];
    }

    /// <summary>Recorta <paramref name="empresas"/> a las que puede elegir quien tiene la cartera <paramref name="idsDeCartera"/>.</summary>
    internal static IQueryable<Empresa> Acotar(
        IQueryable<Empresa> empresas, IQueryable<RelacionEmpresarial> relaciones, IReadOnlyList<Guid>? idsDeCartera) =>
        idsDeCartera is null
            ? empresas
            : empresas.Where(e => idsDeCartera.Contains(e.Id)
                || (!e.EsPropia && !relaciones.Any(r => r.ProveedoraId == e.Id || r.ClienteId == e.Id)));

    /// <summary>
    /// Si <paramref name="empresa"/> (también una dada de baja, que las listas de cartera no traen) es elegible con el alcance
    /// actual: la misma regla que <see cref="Acotar"/>, para una Empresa ya cargada.
    /// </summary>
    internal static async Task<bool> EsElegibleAsync(
        Empresa empresa, IQueryable<RelacionEmpresarial> relaciones, IAlcanceDatosService alcance, CancellationToken cancellationToken)
    {
        var idsDeCartera = await IdsDeCarteraAsync(alcance, cancellationToken);
        if (idsDeCartera is null || idsDeCartera.Contains(empresa.Id))
            return true;

        return !empresa.EsPropia
            && !await relaciones.AnyAsync(r => r.ProveedoraId == empresa.Id || r.ClienteId == empresa.Id, cancellationToken);
    }
}
