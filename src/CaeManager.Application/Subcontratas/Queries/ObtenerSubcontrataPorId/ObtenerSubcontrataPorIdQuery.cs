using CaeManager.Application.Auditoria;
using CaeManager.Application.Common;
using CaeManager.Application.Empresas;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Subcontratas;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Subcontratas.Queries.ObtenerSubcontrataPorId;

[AreaDelEncargo("Subcontratas")]
public record ObtenerSubcontrataPorIdQuery(Guid Id) : IRequest<SubcontrataDetalleDto?>;

/// <param name="Notas">
/// La «Nota interna» de la ficha 360 (<c>Empresa.Notas</c>). Solo viaja para el equipo del Tenant propietario
/// (<see cref="PoliticaNotaInterna.RolesQueVenLaNotaInterna"/>) o una Sesión Privilegiada de acceso total; para cualquier otro caso es <c>null</c>.
/// </param>
/// <param name="NotaInternaVisible">
/// Si quien pregunta es del equipo y por tanto la ficha debe pintar la tarjeta «Nota interna» (aunque esté vacía).
/// Con <c>false</c> la ficha no la pinta: <c>Notas</c> nulo no distingue «sin nota» de «no te la enseño».
/// </param>
public record SubcontrataDetalleDto(
    Guid Id, string RazonSocial, string? Cif, DateTime CreadoEnUtc, IReadOnlyList<Guid> ClienteIds, IReadOnlyList<Guid> EmpresaIds,
    Guid Version, NivelServicioSubcontrata NivelServicio, string? Notas, bool NotaInternaVisible)
{
    /// <summary>Nombres de las Empresas propias incluidas en <see cref="EmpresaIds"/>.</summary>
    public IReadOnlyDictionary<Guid, string> NombresEmpresasPropias { get; init; } = new Dictionary<Guid, string>();
}

/// <summary>
/// Ambos ejes salen de Relaciones Empresariales vigentes con contrapartes activas. <c>ClienteIds</c>
/// contiene los Clientes empresariales visibles y <c>EmpresaIds</c> las Empresas propias dentro del ámbito
/// de gestión o, para el Usuario de Cliente, del ámbito de lectura. El formulario envía por separado
/// las contrapartes que mostró marcadas para delimitar las bajas por ausencia de <c>EditarSubcontrataCommand</c>.
///
/// <para>
/// <b>Nota interna: el corte es de aquí, no de la página.</b> La subcontrata la lee también el rol Cliente (usuario
/// de un Cliente, que la tiene en su cartera de lectura), y la nota es del equipo del Tenant propietario. La decisión
/// es <see cref="IPoliticaNotaInterna"/>, la misma para todas las fichas 360: al equipo y a una Sesión Privilegiada con
/// acceso total al Tenant le llega la nota; a cualquier otro —Cliente, sin rol, uno futuro— le responde
/// <c>Notas = null</c> y <c>NotaInternaVisible = false</c>.
/// </para>
/// </summary>
public class ObtenerSubcontrataPorIdQueryHandler(
    IEmpresasQueryContext empresasContext, IAlcanceDatosService alcanceDatos, IPoliticaNotaInterna politicaNotaInterna)
    : IRequestHandler<ObtenerSubcontrataPorIdQuery, SubcontrataDetalleDto?>, IVisibilidadFichaDeAuditoria
{
    string IVisibilidadFichaDeAuditoria.EntidadTipo => "Subcontrata";

    // El historial reutiliza los filtros de la ficha, sin otra lectura del discriminador.
    async Task<bool> IVisibilidadFichaDeAuditoria.EsVisibleAsync(Guid entidadId, CancellationToken cancellationToken) =>
        await Handle(new ObtenerSubcontrataPorIdQuery(entidadId), cancellationToken) is not null;

    public async Task<SubcontrataDetalleDto?> Handle(ObtenerSubcontrataPorIdQuery request, CancellationToken cancellationToken)
    {
        if (!await alcanceDatos.SubcontrataVisibleAsync(request.Id, cancellationToken)) return null;

        var subcontrata = await empresasContext.Empresas
            .Where(e => e.Id == request.Id)
            .Select(e => new { e.Id, e.RazonSocial, e.Cif, e.CreadoEnUtc, e.Version, e.NivelServicio, e.Notas })
            .FirstOrDefaultAsync(cancellationToken);

        if (subcontrata is null || subcontrata.NivelServicio is null) return null;

        var relacionesVigentes = empresasContext.RelacionesEmpresariales
            .Where(r => r.ProveedoraId == request.Id && r.VigenciaHasta == null);

        var contrapartesClienteEmpresarial = empresasContext.Empresas.Where(e => e.EsCritico != null);
        var clientesEmpresarialesVisibles = await alcanceDatos.ClientesEmpresarialesVisiblesAsync(cancellationToken);
        if (clientesEmpresarialesVisibles is not null)
            contrapartesClienteEmpresarial = contrapartesClienteEmpresarial.Where(e => clientesEmpresarialesVisibles.Contains(e.Id));

        var clienteIds = await relacionesVigentes
            .Join(contrapartesClienteEmpresarial, r => r.ClienteId, e => e.Id, (r, e) => e.Id)
            .ToListAsync(cancellationToken);

        var contrapartesEmpresaPropia = empresasContext.Empresas.Where(e => e.EsPropia);
        var empresasVisibles = await alcanceDatos.OperaDesdeElLadoDeGestionAsync(cancellationToken)
            ? await alcanceDatos.ObtenerEmpresaIdsParaGestionAsync(cancellationToken)
            : await alcanceDatos.ObtenerEmpresaIdsVisiblesAsync(cancellationToken);
        if (empresasVisibles is not null)
            contrapartesEmpresaPropia = contrapartesEmpresaPropia.Where(e => empresasVisibles.Contains(e.Id));

        var nombresEmpresasPropias = await relacionesVigentes
            .Join(contrapartesEmpresaPropia, r => r.ClienteId, e => e.Id, (r, e) => new { e.Id, e.RazonSocial })
            .Distinct()
            .ToDictionaryAsync(e => e.Id, e => e.RazonSocial, cancellationToken);

        var veLaNota = await politicaNotaInterna.PuedeLeerAsync(cancellationToken);

        // El texto persistido que el enum no reconoce se proyecta como Gestionada, el valor por defecto de ADR-005.
        var nivelServicio = Enum.TryParse<NivelServicioSubcontrata>(subcontrata.NivelServicio, out var nivel)
            ? nivel
            : NivelServicioSubcontrata.Gestionada;

        return new SubcontrataDetalleDto(
            subcontrata.Id, subcontrata.RazonSocial, subcontrata.Cif, subcontrata.CreadoEnUtc, clienteIds, nombresEmpresasPropias.Keys.ToList(),
            subcontrata.Version, nivelServicio,
            Notas: veLaNota ? subcontrata.Notas : null, NotaInternaVisible: veLaNota)
        {
            NombresEmpresasPropias = nombresEmpresasPropias
        };
    }
}
