using CaeManager.Application.Centros;
using CaeManager.Application.Common;
using CaeManager.Application.Empresas;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso;
using CaeManager.Application.Tenants.Encargo;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.AccesoFisico.Bitacora;

/// <summary>
/// Las entradas sin salida anteriores al periodo que enseña la bitácora, para que su recuento no se lea como si fuera el total.
/// Mira los <see cref="DiasAtras"/> días anteriores a «Desde», no todo el histórico.
/// </summary>
/// <param name="Listado">
/// La consulta del listado, con sus filtros de Centro, Empresa contratista y Trabajador. De sus fechas solo cuenta «Desde»; la
/// página no cuenta.
/// </param>
/// <param name="ConEntradas">Trae además las <see cref="MaximoDeEntradas"/> más recientes. Sin él, solo el recuento.</param>
[AreaDelEncargo("ContratosAcceso")]
public record ObtenerEntradasSinSalidaAnterioresQuery(ObtenerBitacoraIngresosQuery Listado, bool ConEntradas = false)
    : IRequest<EntradasSinSalidaAnterioresDto>
{
    public const int DiasAtras = ObtenerBitacoraIngresosQuery.DiasMaximos;
    public const int MaximoDeEntradas = 50;
}

public sealed record EntradasSinSalidaAnterioresDto(int Total, IReadOnlyList<IngresoBitacoraDto> Entradas)
{
    public static readonly EntradasSinSalidaAnterioresDto Vacio = new(0, []);
}

/// <summary>Sin las dos fechas del listado no hay un periodo del que ser anterior.</summary>
public class ObtenerEntradasSinSalidaAnterioresQueryValidator : AbstractValidator<ObtenerEntradasSinSalidaAnterioresQuery>
{
    public ObtenerEntradasSinSalidaAnterioresQueryValidator()
    {
        RuleFor(q => q.Listado)
            .Must(l => ObtenerBitacoraIngresosQuery.RangoCompleto(l.Desde, l.Hasta))
            .WithName("Desde")
            .WithMessage("Indica las fechas Desde y Hasta.");
    }
}

/// <summary>
/// La misma lectura que el listado (<see cref="ObtenerBitacoraIngresosQueryHandler.UniversoVisibleAsync"/>): la misma Asignación
/// de Cartera, los mismos filtros y la misma definición de «Sin salida», con otras fechas. Pide
/// <see cref="CapacidadInbound.LeerInbound"/>; sin ella sale vacía, como la bitácora.
/// </summary>
public class ObtenerEntradasSinSalidaAnterioresQueryHandler(
    IBitacoraAccesoQueryContext bitacora,
    IContratosAccesoQueryContext contratos,
    ICentrosQueryContext centros,
    IEmpresasQueryContext empresas,
    IAlcanceDatosService alcanceDatos,
    IAutorizacionInbound autorizacionInbound,
    ICurrentUserService usuario)
    : IRequestHandler<ObtenerEntradasSinSalidaAnterioresQuery, EntradasSinSalidaAnterioresDto>
{
    public async Task<EntradasSinSalidaAnterioresDto> Handle(
        ObtenerEntradasSinSalidaAnterioresQuery request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.LeerInbound, cancellationToken)
            || request.Listado.Desde is not { } desde || desde == DateOnly.MinValue)
            return EntradasSinSalidaAnterioresDto.Vacio;

        var anteriores = request.Listado with
        {
            Desde = DateOnly.FromDayNumber(Math.Max(0, desde.DayNumber - ObtenerEntradasSinSalidaAnterioresQuery.DiasAtras)),
            Hasta = desde.AddDays(-1),
            SoloOpciones = false,
        };
        var (universo, _) = await ObtenerBitacoraIngresosQueryHandler.UniversoVisibleAsync(
            bitacora, contratos, centros, empresas, alcanceDatos, usuario, anteriores, cancellationToken);
        var sinSalida = universo.Where(i => i.SalidaUtc == null);

        var total = await sinSalida.CountAsync(cancellationToken);
        if (!request.ConEntradas || total == 0)
            return new EntradasSinSalidaAnterioresDto(total, []);

        var entradas = await sinSalida
            .OrderByDescending(i => i.EntradaUtc).ThenByDescending(i => i.EntradaId)
            .Take(ObtenerEntradasSinSalidaAnterioresQuery.MaximoDeEntradas)
            .ToListAsync(cancellationToken);
        return new EntradasSinSalidaAnterioresDto(total, entradas);
    }
}
