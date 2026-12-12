using CaeManager.Application.Common;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.RelacionesEmpresariales;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ContratosAcceso;

/// <summary>
/// Qué Empresas puede usar como Empresa contratista un Gestor CAE al guardar un contrato de acceso (B-06).
/// A-2 (DECISION_LOG, 2026-12-12, #567) permite mostrar en el selector de alta, con Asignación de Cartera de tipo lista,
/// solo la razón social, el CIF y el Id de selección de las Empresas contraparte libres y las de contratos visibles.
/// La consulta del selector aplica esa excepción de lectura sin ampliar la autorización de los comandos. Siempre entran las
/// Empresas contraparte libres: las que da de alta Inbound (<see cref="Empresa.CrearComoContraparte"/>), sin rol de Outbound en
/// la fila (ni Cliente empresarial ni Subcontrata) y sin ninguna Relación Empresarial, ni como proveedora ni como cliente,
/// vigente o cerrada. Además, según el papel y el alcance de quien mira:
/// <list type="bullet">
/// <item><b>Papel Inbound</b> (<see cref="PapelActivo.Inbound"/>, opción 2): el papel Inbound no abre los lectores de Outbound
/// del Tenant TCE (la regla de B-03 que sigue <c>AlcanceDatosService</c>), así que su cartera, aunque sea la del Tenant entero
/// (CHECK D-7), no se usa para listar Clientes empresariales ni Subcontratas de Outbound. Solo se añaden las Empresas que ya son
/// Empresa contratista de algún contrato de acceso no eliminado del Tenant, en cualquier estado (también cerrado o
/// cancelado: sigue siendo una Empresa contratista conocida del Tenant) y por cualquiera de sus participaciones (IN-44: activa,
/// retirada o anulada), cuyo Cliente empresarial está en su alcance
/// (<see cref="ContratoAccesoAutorizacion"/>, el mismo criterio con el que ve esos contratos). Una Empresa que es a la vez
/// Subcontrata de Outbound y Empresa contratista de un contrato entra por esto último.</item>
/// <item><b>Otro papel con el Tenant entero</b> (<see cref="IAlcanceDatosService.AlcanzaElTenantEnteroAsync"/>: acceso total
/// o Asignación de Cartera universal): todas las Empresas del Tenant, también las dadas de baja, que las listas explícitas de
/// una cartera universal no traen.</item>
/// <item><b>Otro papel con una cartera acotada</b> (opción (a)): las que su Asignación de Cartera ya le deja ver en Outbound:
/// Empresas, Clientes empresariales y Subcontratas visibles (<see cref="IAlcanceDatosService.ObtenerEmpresaIdsVisiblesAsync"/>,
/// <see cref="AlcanceDatosServiceExtensions.ClientesEmpresarialesVisiblesAsync"/> y
/// <see cref="IAlcanceDatosService.ObtenerSubcontrataIdsVisiblesAsync"/>). Una lista <c>null</c> sin el Tenant entero cuenta
/// como vacía: falla cerrado.</item>
/// </list>
/// Una contraparte libre no tiene rol de Outbound por ninguna de las dos vías con que hoy se reconoce: ni por la Relación
/// Empresarial (una cerrada también cuenta, para que una Subcontrata que dejó de trabajar para un Cliente empresarial fuera de
/// cartera no reaparezca como contraparte libre) ni por el discriminador de la fila (<c>EsCritico</c> o <c>NivelServicio</c>
/// no nulos), que es lo único que distingue un Cliente empresarial o una Subcontrata recién dados de alta, sin ninguna Relación
/// Empresarial, de una contraparte de Inbound (R2-01 de la auditoría multi-Tenant de Inbound del 2026-12-10). Es la misma
/// definición de Cliente empresarial y de Subcontrata con la que <c>AlcanceDatosService</c> arma la cartera del Tenant entero; la
/// lectura del discriminador es deuda de ADR-011 § 2.3, listada en el trinquete <c>RolDeEmpresaPorDiscriminadorNoCreceTests</c>,
/// y pasa al puerto de clasificación cuando exista. El Tenant lo deciden el filtro global de EF y la RLS de <c>Empresas</c>,
/// <c>RelacionesEmpresariales</c>, <c>ContratosAcceso</c> y <c>ParticipacionesContratoAcceso</c>; aquí no se ignora ningún
/// filtro.
/// </summary>
internal static class AlcanceEmpresasContratistas
{
    /// <summary>
    /// Las Empresas que, además de las contraparte libres, puede elegir quien mira, o <c>null</c> si no se recorta nada (otro
    /// papel con el Tenant entero).
    /// </summary>
    internal static async Task<IReadOnlyList<Guid>?> IdsElegiblesAsync(
        IAlcanceDatosService alcance, ICurrentUserService usuario, IQueryable<ContratoAcceso> contratos,
        CancellationToken cancellationToken)
    {
        if (await usuario.ObtenerPapelActivoAsync() == PapelActivo.Inbound)
        {
            var clientesVisibles = await alcance.ObtenerClienteIdsVisiblesAsync(cancellationToken);
            var visibles = clientesVisibles is null ? contratos : contratos.Where(c => clientesVisibles.Contains(c.ClienteEmpresarialId));
            // IN-44: las Empresas contratistas de un contrato son las de sus participaciones, también las retiradas y las
            // anuladas, como antes lo era la del contrato aunque se cerrase. La columna de compatibilidad del contrato no se
            // lee: la migración RepiteRellenoParticipacionesContratoAcceso garantiza que todo contrato tiene la suya.
            return await visibles.SelectMany(c => c.Participaciones).Select(p => p.EmpresaContratistaId).Distinct()
                .ToListAsync(cancellationToken);
        }

        if (await alcance.AlcanzaElTenantEnteroAsync(cancellationToken))
            return null;

        var empresas = await alcance.ObtenerEmpresaIdsVisiblesAsync(cancellationToken);
        var clientesEmpresariales = await alcance.ClientesEmpresarialesVisiblesAsync(cancellationToken);
        var subcontratas = await alcance.ObtenerSubcontrataIdsVisiblesAsync(cancellationToken);
        return [.. (empresas ?? []).Concat(clientesEmpresariales ?? []).Concat(subcontratas ?? []).Distinct()];
    }

    /// <summary>Recorta <paramref name="empresas"/> a las que puede elegir quien tiene los ids elegibles <paramref name="idsElegibles"/>.</summary>
    internal static IQueryable<Empresa> Acotar(
        IQueryable<Empresa> empresas, IQueryable<RelacionEmpresarial> relaciones, IReadOnlyList<Guid>? idsElegibles) =>
        idsElegibles is null
            ? empresas
            : empresas.Where(e => idsElegibles.Contains(e.Id)
                || (!e.EsPropia && e.EsCritico == null && e.NivelServicio == null
                    && !relaciones.Any(r => r.ProveedoraId == e.Id || r.ClienteId == e.Id)));

    /// <summary>
    /// El universo entre el que se elige la Empresa contratista de un alta: las Empresas contraparte (<c>EsPropia = false</c>)
    /// sin baja que deja <see cref="Acotar"/>. Solo el selector añade a los Ids de B-06 los permitidos por A-2.
    /// </summary>
    internal static IQueryable<Empresa> Elegibles(
        IQueryable<Empresa> empresas, IQueryable<RelacionEmpresarial> relaciones, IReadOnlyList<Guid>? idsElegibles) =>
        Acotar(empresas, relaciones, idsElegibles).Where(e => !e.EsPropia && !e.EstaEliminado);

    /// <summary>
    /// Si <paramref name="empresa"/> (también una dada de baja) es elegible con los ids elegibles <paramref name="idsElegibles"/>:
    /// la misma regla que <see cref="Acotar"/>, para una Empresa ya cargada.
    /// </summary>
    internal static async Task<bool> EsElegibleAsync(
        Empresa empresa, IReadOnlyList<Guid>? idsElegibles, IQueryable<RelacionEmpresarial> relaciones, CancellationToken cancellationToken)
    {
        if (idsElegibles is null || idsElegibles.Contains(empresa.Id))
            return true;

        return !empresa.EsPropia && empresa.EsCritico == null && empresa.NivelServicio == null
            && !await relaciones.AnyAsync(r => r.ProveedoraId == empresa.Id || r.ClienteId == empresa.Id, cancellationToken);
    }
}
