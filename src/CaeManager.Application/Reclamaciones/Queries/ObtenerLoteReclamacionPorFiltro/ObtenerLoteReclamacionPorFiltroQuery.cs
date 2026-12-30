using CaeManager.Application.Documentos;
using CaeManager.Application.Contactos;
using CaeManager.Application.Reclamaciones.Commands.PrepararVistaPreviaReclamacion;
using CaeManager.Application.Reclamaciones.Queries.ObtenerLoteReclamacion;
using CaeManager.Application.Reclamaciones.Queries.ObtenerLoteReclamacionEmpresa;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using MediatR;

namespace CaeManager.Application.Reclamaciones.Queries.ObtenerLoteReclamacionPorFiltro;

/// <summary>
/// Traduce un <see cref="FiltroLoteDocumental"/> (selector tipo × ámbito,
/// DEC-7) a lotes reclamables agrupados por titular — la pieza que conecta
/// SelectorLoteDocumental con el envío real. Un dispatcher fino por ámbito,
/// no una reimplementación: cada ámbito ya tiene (o tendrá) su propia query
/// de resolución con el join correcto, esta solo homogeneiza la forma de
/// salida para que el llamador no necesite saber qué ámbito está mirando.
///
/// Trabajador y Empresa son los dos ámbitos con camino de reclamación
/// construido (DEC-11: primero el camino, después la superficie). Cliente,
/// Vehículo y Proyecto siguen lanzando <see cref="NotSupportedException"/> a
/// propósito: SelectorLoteDocumental.AmbitosDisponibles es quien decide qué
/// ámbitos ofrece cada pantalla, así que ese caso solo se alcanza si un
/// llamador ofrece un ámbito que no debería — fallar alto y claro es
/// preferible a devolver una lista vacía que se confunda con "sin
/// pendientes".
/// </summary>
/// <param name="PorEmpresaEmpleadora">
/// Solo para Ambito=Trabajador: «Gestionar» reclama los documentos de un Trabajador de Empresa a la Empresa que lo emplea,
/// por Delegación (<see cref="ReclamacionEmpresaEmpleadoraService"/>), en vez de al Cliente del Centro. Lo de un Trabajador de
/// Subcontrata sigue yendo al Cliente. Falso por defecto: quien no lo pide ve lo de siempre (lotes por Cliente). «Gestionar», Alertas, la pestaña Reclamaciones y el Calendario lo piden.
/// </param>
[AreaDelEncargo("Reclamaciones")]
public record ObtenerLoteReclamacionPorFiltroQuery(FiltroLoteDocumental Filtro, bool IncluirPendientesSinFecha = false, bool PorEmpresaEmpleadora = false)
    : IRequest<IReadOnlyList<LoteReclamacionAgrupadoDto>>
{
    public Guid? CentroId { get; init; }
}

/// <param name="TitularId">
/// A quién se le envía la reclamación — para Ambito=Trabajador sin EmpresaEmpleadora es el Cliente
/// dueño del Centro donde está asignado cada Trabajador (mismo criterio que
/// ObtenerLoteReclamacionQuery hoy), NO el Trabajador mismo: un lote agrupa
/// varios documentos de varios trabajadores en un único correo por Cliente.
/// FiltroLoteDocumental.EntidadId, cuando Ambito=Trabajador, es el
/// TrabajadorId elegido en el selector (filtra QUÉ documentos entran, no A
/// QUIÉN se le envían) — puede seguir resolviendo a varios Clientes distintos
/// si ese Trabajador tiene Asignaciones activas en Centros de más de uno.
///
/// Para Ambito=Empresa, EntidadId y TitularId coinciden. El Centro elegido
/// acota los plazos, y la Empresa sigue siendo la destinataria.
/// Por eso el llamador NO puede tratar
/// TitularId como un ClienteId: es el Ambito de este mismo DTO el que dice a
/// qué comando de envío corresponde (EnviarReclamacionCommand para Cliente,
/// EnviarReclamacionEmpresaCommand para Empresa).
/// </param>
/// <param name="EmpresaEmpleadora">
/// Informado = lote de documentos de Trabajador reclamado a la Empresa que los emplea (TitularId es esa Empresa) y,
/// dentro de ella, a la Delegación que dice; se envía con <c>EnviarReclamacionEmpresaEmpleadoraCommand</c>, nunca por Ambito.
/// </param>
public record LoteReclamacionAgrupadoDto(
    Guid TitularId,
    string TitularNombre,
    AmbitoAplicacion Ambito,
    DateTime? UltimaReclamacionFechaUtc,
    IReadOnlyList<DocumentoReclamableDto> Documentos,
    Guid? UltimaReclamacionConversacionId,
    IReadOnlyList<DestinatarioAgendaDto>? Destinatarios,
    IReadOnlyList<DocumentoPendienteDto>? PendientesSinFecha = null,
    DestinoEmpresaEmpleadoraDto? EmpresaEmpleadora = null)
{
    /// <inheritdoc cref="LoteReclamacionClienteDto.CentrosParaPlazos"/>
    public IReadOnlyList<Guid>? CentrosParaPlazos { get; init; }

    /// <summary>Solo una selección que contiene líneas de Trabajador puede conservar el destino de la Empresa empleadora.</summary>
    public LoteReclamacionAgrupadoDto Recortar(IReadOnlyCollection<Guid> documentos, IReadOnlyCollection<string>? pendientes = null)
    {
        var filas = Documentos.Where(d => documentos.Contains(d.DocumentoId)).ToList();
        var sinFecha = (PendientesSinFecha ?? []).Where(p => pendientes?.Contains(p.Clave) == true).ToList();
        var soloEmpresa = EmpresaEmpleadora is not null && filas.Count + sinFecha.Count > 0
            && filas.All(d => d.TrabajadorId is null) && sinFecha.All(p => p.TrabajadorId is null);
        return this with
        {
            Documentos = filas,
            PendientesSinFecha = sinFecha,
            Ambito = soloEmpresa ? AmbitoAplicacion.Empresa : Ambito,
            EmpresaEmpleadora = soloEmpresa ? null : EmpresaEmpleadora,
            Destinatarios = null
        };
    }

    public PrepararVistaPreviaReclamacionCommand VistaPrevia(Guid? centroId = null) =>
        new(Ambito, TitularId, [.. Documentos.Select(d => d.DocumentoId)],
            [.. (PendientesSinFecha ?? []).Select(p => p.ComoPedido())],
            EmpresaEmpleadora is { } destino ? new(destino.DelegacionEmpresaId, true) : null)
        {
            CentroId = centroId,
            CentrosParaPlazos = this.CentrosParaPlazos
        };

    // Pertenece a esta revisión de la tarjeta. Al consultar otro lote se empieza sin exclusiones.
    private IReadOnlyCollection<Guid> ContactosExcluidos { get; init; } = [];

    /// <summary>Un contacto desmarcado o ya atendido puede salir de la agenda y volver al cambiar los tipos.</summary>
    public (LoteReclamacionAgrupadoDto Lote, HashSet<Guid> Marcados) RevisarAgenda(
        IReadOnlyCollection<Guid> marcados, IReadOnlyList<DestinatarioAgendaDto> actuales)
    {
        var excluidos = ContactosExcluidos.Concat((Destinatarios ?? []).Select(d => d.ContactoId)).Except(marcados).ToHashSet();
        var revisado = this with { Destinatarios = actuales, ContactosExcluidos = excluidos };
        return (revisado, actuales.Select(d => d.ContactoId).Where(id => !excluidos.Contains(id)).ToHashSet());
    }

    /// <inheritdoc cref="LoteReclamacionClienteDto.PlazosDe"/>
    public IReadOnlyList<PlazoReclamado> PlazosDe(IReadOnlyCollection<Guid> documentoIds) =>
        DocumentoReclamableDto.PlazosDe(Documentos, documentoIds);

    /// <summary>El idioma del envío depende solo de los contactos seleccionados en el lote.</summary>
    public IdiomaPreferido IdiomaDe(IReadOnlyCollection<Guid> contactoIds) =>
        IdiomaReclamacion.DelGrupo((Destinatarios ?? []).Where(d => contactoIds.Contains(d.ContactoId)));

    /// <summary>En el lote recortado para la revisión solo quedan los destinatarios elegidos.</summary>
    public IdiomaPreferido IdiomaDeDestinatarios() => IdiomaReclamacion.DelGrupo(Destinatarios ?? []);

    /// <summary>
    /// Identifica el lote en pantalla. El titular no basta: la Empresa empleadora puede tener un lote por Delegación y otro
    /// para su agenda, y un Cliente y una Empresa distintos nunca comparten Id pero sí el ámbito del DTO.
    /// </summary>
    /// <summary>Lo que se pinta como título de la tarjeta: la Empresa y, si el lote va a una Delegación, cuál (dos tarjetas de una misma Empresa no deben llamarse igual).</summary>
    public string TituloVisible => EmpresaEmpleadora?.DelegacionEmpresaNombre is { } delegacion ? $"{TitularNombre} · {delegacion}" : TitularNombre;

    public string Clave => EmpresaEmpleadora is { } destino
        ? $"empleadora:{TitularId:N}:{destino.DelegacionEmpresaId?.ToString("N") ?? "agenda"}"
        : $"{Ambito}:{TitularId:N}";

    /// <summary>El lote de documentos de Trabajador que se reclama a su Cliente empresarial.</summary>
    internal static LoteReclamacionAgrupadoDto De(LoteReclamacionClienteDto lote) => new(
        lote.ClienteId, lote.RazonSocialCliente, AmbitoAplicacion.Trabajador,
        lote.UltimaReclamacionFechaUtc, lote.Documentos, lote.UltimaReclamacionConversacionId, lote.Destinatarios, lote.PendientesSinFecha)
    {
        CentrosParaPlazos = lote.CentrosParaPlazos
    };

    /// <summary>El lote de documentos de una Empresa, que se reclama a ella misma.</summary>
    internal static LoteReclamacionAgrupadoDto De(LoteReclamacionEmpresaDto lote) => new(
        lote.EmpresaId, lote.RazonSocialEmpresa, AmbitoAplicacion.Empresa,
        lote.UltimaReclamacionFechaUtc, lote.Documentos, lote.UltimaReclamacionConversacionId, lote.Destinatarios, lote.PendientesSinFecha)
    {
        CentrosParaPlazos = lote.CentrosParaPlazos
    };
}

public class ObtenerLoteReclamacionPorFiltroQueryHandler(IMediator mediator, ReclamacionEmpresaEmpleadoraService empresaEmpleadora)
    : IRequestHandler<ObtenerLoteReclamacionPorFiltroQuery, IReadOnlyList<LoteReclamacionAgrupadoDto>>
{
    public async Task<IReadOnlyList<LoteReclamacionAgrupadoDto>> Handle(
        ObtenerLoteReclamacionPorFiltroQuery request, CancellationToken cancellationToken)
    {
        var filtro = request.Filtro;

        return filtro.Ambito switch
        {
            AmbitoAplicacion.Trabajador => await ResolverTrabajadorAsync(filtro, request.CentroId, request.IncluirPendientesSinFecha, request.PorEmpresaEmpleadora, cancellationToken),
            AmbitoAplicacion.Empresa => await ResolverEmpresaAsync(mediator, filtro, request.CentroId, request.IncluirPendientesSinFecha, cancellationToken),
            _ => throw new NotSupportedException(
                $"Todavía no hay camino de reclamación para el ámbito {filtro.Ambito} — no lo ofrezcas en SelectorLoteDocumental.AmbitosDisponibles.")
        };
    }

    private async Task<IReadOnlyList<LoteReclamacionAgrupadoDto>> ResolverTrabajadorAsync(
        FiltroLoteDocumental filtro, Guid? centroId, bool incluirPendientes, bool porEmpresaEmpleadora, CancellationToken cancellationToken)
    {
        var lotes = await mediator.Send(
            new ObtenerLoteReclamacionQuery(
                CentroId: centroId, TrabajadorId: filtro.EntidadId,
                TipoDocumentoIds: filtro.TipoDocumentoIds.Count > 0 ? filtro.TipoDocumentoIds : null,
                IncluirPendientesSinFecha: incluirPendientes),
            cancellationToken);

        IReadOnlyList<LoteReclamacionAgrupadoDto> aEmpresas = [];
        if (porEmpresaEmpleadora)
        {
            var reagrupados = await empresaEmpleadora.ReagruparAsync(lotes, centroId, cancellationToken);
            aEmpresas = reagrupados.LotesEmpresaEmpleadora;
            lotes = reagrupados.LotesCliente;
        }

        return [.. aEmpresas, .. lotes.Select(LoteReclamacionAgrupadoDto.De)];
    }

    private static async Task<IReadOnlyList<LoteReclamacionAgrupadoDto>> ResolverEmpresaAsync(
        IMediator mediator, FiltroLoteDocumental filtro, Guid? centroId, bool incluirPendientes, CancellationToken cancellationToken)
    {
        var lotes = await mediator.Send(
            new ObtenerLoteReclamacionEmpresaQuery(
                EmpresaId: filtro.EntidadId,
                TipoDocumentoIds: filtro.TipoDocumentoIds.Count > 0 ? filtro.TipoDocumentoIds : null,
                IncluirPendientesSinFecha: incluirPendientes)
            { CentroId = centroId },
            cancellationToken);

        return [.. lotes.Select(LoteReclamacionAgrupadoDto.De)];
    }
}
