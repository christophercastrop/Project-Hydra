using CaeManager.Application.Common;
using CaeManager.Application.Inbound.ContratosAcceso.Queries;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ContarAsignacionesPendientes;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerContratosAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerDatosDeFilasContratoAcceso;
using MediatR;

namespace CaeManager.Web.Features.Inbound.ContratosAcceso.Servicios;

/// <summary>
/// Un contrato de acceso con los nombres que su DTO no trae (solo lleva identificadores). Un nombre nulo significa que la
/// Query de origen no lo devolvió al usuario (fuera de su alcance o no disponible): la pantalla lo dice, no lo inventa.
/// </summary>
public sealed record ContratoAccesoFila(
    ContratoAccesoDto Contrato, string? EmpresaNombre, string? EmpresaCif, string? CentroNombre, string? ClienteNombre)
{
    public IReadOnlyList<EmpresaParaBusquedaDto> EmpresasParaBusqueda { get; init; } = [];

    /// <summary>Solo con <see cref="ResolutorContratosAcceso.ResolverConParticipantesAsync"/>: por Id de Participación.</summary>
    public IReadOnlyDictionary<Guid, string>? NombresPorParticipacion { get; init; }

    /// <summary>
    /// Solo en el listado (<see cref="ResolutorContratosAcceso.AnadirAsignacionesPorDecidirAsync"/>). Cero también cuando
    /// quien mira no puede recibir la cifra o no se pudo leer: la fila no avisa.
    /// </summary>
    public int AsignacionesPorDecidir { get; init; }
}

/// <summary>
/// Completa las filas con una lectura por lote dentro del ámbito efectivo de Inbound.
/// </summary>
public sealed class ResolutorContratosAcceso(IMediator mediator, ILogger<ResolutorContratosAcceso>? logger = null)
{
    private static readonly TimeSpan EsperaMaximaDelRecuento = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Cuántas asignaciones de Trabajadores esperan decisión en cada contrato, con una sola consulta. Es un aviso añadido:
    /// si el recuento falla, las filas vuelven como llegaron.
    /// </summary>
    public async Task<IReadOnlyList<ContratoAccesoFila>> AnadirAsignacionesPorDecidirAsync(
        IReadOnlyList<ContratoAccesoFila> filas, CancellationToken cancellationToken = default)
    {
        if (filas.Count == 0)
            return filas;

        IReadOnlyDictionary<Guid, int>? pendientes;
        try
        {
            using var tope = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            tope.CancelAfter(EsperaMaximaDelRecuento);
            pendientes = await mediator.Send(new ContarAsignacionesPendientesPorContratoQuery(), tope.Token);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger?.LogWarning("El listado de contratos sale sin el aviso de asignaciones por decidir. {Diagnostico}",
                DiagnosticoExcepcion.Describir(ex));
            return filas;
        }

        return pendientes is null
            ? filas
            : filas.Select(f => f with { AsignacionesPorDecidir = pendientes.GetValueOrDefault(f.Contrato.Id) }).ToList();
    }

    public async Task<IReadOnlyList<ContratoAccesoFila>> CompletarPaginaAsync(
        IReadOnlyList<ContratoAccesoFila> filas, CancellationToken cancellationToken = default)
    {
        if (filas.Count == 0)
            return [];

        var consulta = new ObtenerContratosAccesoQuery { IdsPagina = filas.Select(f => f.Contrato.Id).ToList() };
        var contratos = (await mediator.Send(consulta, cancellationToken)).ToDictionary(c => c.Id);
        // Conserva el orden de la pantalla y omite contratos que hayan dejado de ser visibles.
        return filas.Where(f => contratos.ContainsKey(f.Contrato.Id))
            .Select(f => f with { Contrato = contratos[f.Contrato.Id] }).ToList();
    }

    public Task<IReadOnlyList<ContratoAccesoFila>> ResolverAsync(
        IReadOnlyList<ContratoAccesoDto> contratos, CancellationToken cancellationToken = default) =>
        ResolverAsync(contratos, incluirEmpresasParaBusqueda: false, cancellationToken);

    public async Task<IReadOnlyList<ContratoAccesoFila>> ResolverAsync(
        IReadOnlyList<ContratoAccesoDto> contratos, bool incluirEmpresasParaBusqueda, CancellationToken cancellationToken = default)
    {
        if (contratos.Count == 0)
            return [];

        var ids = contratos.Select(c => c.Id).Distinct().ToList();
        var consulta = new ObtenerDatosDeFilasContratoAccesoQuery(ids) { IncluirEmpresasParaBusqueda = incluirEmpresasParaBusqueda };
        var datosPorContrato = (await mediator.Send(consulta, cancellationToken))
            .ToDictionary(d => d.ContratoAccesoId);

        return contratos.Select(c => Fila(c, datosPorContrato.GetValueOrDefault(c.Id))).ToList();
    }

    /// <summary>Como <see cref="ResolverAsync(IReadOnlyList{ContratoAccesoDto}, CancellationToken)"/>, con el nombre de cada Empresa participante visible.</summary>
    public async Task<IReadOnlyList<ContratoAccesoFila>> ResolverConParticipantesAsync(
        IReadOnlyList<ContratoAccesoDto> contratos, CancellationToken cancellationToken = default)
    {
        if (contratos.Count == 0)
            return [];

        var consulta = new ObtenerDatosDeFilasContratoAccesoQuery(contratos.Select(c => c.Id).Distinct().ToList())
        {
            IncluirNombresDeParticipaciones = true
        };
        var datosPorContrato = (await mediator.Send(consulta, cancellationToken)).ToDictionary(d => d.ContratoAccesoId);

        return contratos.Select(c =>
        {
            var datos = datosPorContrato.GetValueOrDefault(c.Id);
            return Fila(c, datos) with { NombresPorParticipacion = datos?.NombresPorParticipacion };
        }).ToList();
    }

    /// <summary>Sin datos de presentación la ficha se abre igual, sin nombres, como la lista.</summary>
    public async Task<(ContratoAccesoFila Fila, IReadOnlyDictionary<Guid, string>? NombresPorParticipacion)> ResolverFichaAsync(
        ContratoAccesoDto contrato, CancellationToken cancellationToken = default)
    {
        var consulta = new ObtenerDatosDeFilasContratoAccesoQuery([contrato.Id]) { IncluirNombresDeParticipaciones = true };
        var datos = (await mediator.Send(consulta, cancellationToken)).SingleOrDefault(d => d.ContratoAccesoId == contrato.Id);
        return (Fila(contrato, datos), datos?.NombresPorParticipacion);
    }

    private static ContratoAccesoFila Fila(ContratoAccesoDto contrato, DatosFilaContratoAccesoDto? datos) =>
        new(contrato, datos?.EmpresaNombre, datos?.EmpresaCif, datos?.CentroNombre, datos?.ClienteEmpresarialNombre)
        {
            EmpresasParaBusqueda = datos?.EmpresasParaBusqueda ?? []
        };
}
