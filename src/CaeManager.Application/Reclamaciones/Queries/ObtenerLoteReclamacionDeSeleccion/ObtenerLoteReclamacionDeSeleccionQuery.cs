using CaeManager.Application.Reclamaciones.Queries.ObtenerLoteReclamacion;
using CaeManager.Application.Reclamaciones.Queries.ObtenerLoteReclamacionEmpresa;
using CaeManager.Application.Reclamaciones.Queries.ObtenerLoteReclamacionPorFiltro;
using CaeManager.Application.Tenants.Encargo;
using FluentValidation;
using MediatR;

namespace CaeManager.Application.Reclamaciones.Queries.ObtenerLoteReclamacionDeSeleccion;

/// <summary>
/// Los lotes de reclamación de las filas marcadas en un listado (Trabajadores, Empresas, Centros o Clientes empresariales), uno
/// por destinatario, listos para revisarse en el cajón. No tiene reglas propias: compone las consultas de lote, que aplican el
/// alcance de quien mira, y reparte lo de cada Trabajador con <see cref="ReclamacionEmpresaEmpleadoraService"/>.
///
/// <para>
/// De una Empresa marcada salen sus documentos y los de los Trabajadores que emplea, lo mismo que en su ficha
/// (<c>ObtenerReclamacionPreventivaEmpresaQuery</c>). Una selección vacía no devuelve ningún lote y un identificador repetido
/// cuenta una vez.
/// </para>
/// </summary>
[AreaDelEncargo("Reclamaciones")]
public record ObtenerLoteReclamacionDeSeleccionQuery(OrigenSeleccionReclamacion Origen, IReadOnlyList<Guid> Ids)
    : IRequest<IReadOnlyList<LoteReclamacionAgrupadoDto>>;

public class ObtenerLoteReclamacionDeSeleccionQueryValidator : AbstractValidator<ObtenerLoteReclamacionDeSeleccionQuery>
{
    /// <summary>La página más larga de un listado: la selección vive dentro de una página. Cuenta todo lo pedido, repetidos incluidos.</summary>
    public const int MaximoDeFilas = 100;

    public ObtenerLoteReclamacionDeSeleccionQueryValidator()
    {
        RuleFor(q => q.Origen).IsInEnum();
        RuleFor(q => q.Ids).NotNull();
        RuleFor(q => q.Ids)
            .Must(ids => ids.Count <= MaximoDeFilas)
            .When(q => q.Ids is not null)
            .WithMessage($"No se pueden reclamar más de {MaximoDeFilas} filas a la vez.");
    }
}

public class ObtenerLoteReclamacionDeSeleccionQueryHandler(IMediator mediator, ReclamacionEmpresaEmpleadoraService empresaEmpleadora)
    : IRequestHandler<ObtenerLoteReclamacionDeSeleccionQuery, IReadOnlyList<LoteReclamacionAgrupadoDto>>
{
    public async Task<IReadOnlyList<LoteReclamacionAgrupadoDto>> Handle(
        ObtenerLoteReclamacionDeSeleccionQuery request, CancellationToken cancellationToken)
    {
        var seleccion = new SeleccionDeReclamacion(request.Origen, [.. request.Ids.Distinct()]);
        if (seleccion.Ids.Count == 0)
            return [];

        var deTrabajadores = await empresaEmpleadora.ReagruparAsync(
            await mediator.Send(new ObtenerLoteReclamacionQuery(IncluirPendientesSinFecha: true) { Seleccion = seleccion }, cancellationToken),
            centroId: null,
            cancellationToken);

        if (request.Origen != OrigenSeleccionReclamacion.Empresas)
            return [.. deTrabajadores.LotesEmpresaEmpleadora, .. deTrabajadores.LotesCliente.Select(LoteReclamacionAgrupadoDto.De)];

        var deEmpresas = await mediator.Send(
            new ObtenerLoteReclamacionEmpresaQuery(IncluirPendientesSinFecha: true, EmpresaIds: seleccion.Ids), cancellationToken);

        // Los correos de una misma Empresa, seguidos: primero el de sus documentos y después los de sus Trabajadores, como en su ficha.
        return [.. deEmpresas.Select(LoteReclamacionAgrupadoDto.De)
            .Concat(deTrabajadores.LotesEmpresaEmpleadora)
            .GroupBy(l => l.TitularId)
            .SelectMany(l => l)];
    }
}