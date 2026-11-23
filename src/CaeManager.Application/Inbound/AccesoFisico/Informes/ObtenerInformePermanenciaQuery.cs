using CaeManager.Application.Centros;
using CaeManager.Application.Common;
using CaeManager.Application.Empresas;
using CaeManager.Application.Inbound.AccesoFisico.Bitacora;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.AccesoFisico.Informes;

/// <param name="Desde">Primer día de negocio (hora peninsular) de la entrada, incluido.</param>
/// <param name="Hasta">Último día de negocio de la entrada, incluido.</param>
[AreaDelEncargo("ContratosAcceso")]
public record ObtenerInformePermanenciaQuery(
    DateOnly Desde, DateOnly Hasta, Guid? CentroId = null, Guid? EmpresaContratistaId = null)
    : IRequest<InformePermanenciaDto>;

/// <summary>
/// Resumen de permanencia de un Trabajador, una Empresa contratista o un Centro. <paramref name="Id"/> es nulo por Trabajador
/// (minimización: la bitácora tampoco lo expone). <paramref name="Frecuencia"/> es <paramref name="Dias"/> entre los días
/// laborables del rango, o nulo si el rango no tiene ninguno.
/// </summary>
public sealed record ResumenPermanenciaDto(
    Guid? Id, string? Nombre, int Dias, decimal? Frecuencia, TimeSpan Permanencia, int Ingresos, int IngresosSinSalida);

/// <param name="Desde">Primer día efectivo del informe: el pedido, salvo que el rango pasara de <see cref="ObtenerInformePermanenciaQueryHandler.DiasMaximos"/>.</param>
/// <param name="Hasta">Último día efectivo del informe.</param>
/// <param name="DiasLaborables">Días de lunes a viernes del rango, sin descontar festivos.</param>
public sealed record InformePermanenciaDto(
    DateOnly Desde, DateOnly Hasta, int DiasLaborables,
    IReadOnlyList<ResumenPermanenciaDto> PorTrabajador,
    IReadOnlyList<ResumenPermanenciaDto> PorEmpresaContratista,
    IReadOnlyList<ResumenPermanenciaDto> PorCentro)
{
    public static InformePermanenciaDto Vacio(DateOnly desde, DateOnly hasta) => new(desde, hasta, 0, [], [], []);
}

/// <summary>
/// Informe de permanencia del Tenant TCE (AF-11, tarjeta 43): por Trabajador, por Empresa contratista y por Centro, días,
/// frecuencia y horas (DECISION_LOG, «Inferencias pendientes de Chris», tarjeta 43). El universo es exactamente el de la
/// bitácora (<see cref="ObtenerBitacoraIngresosQueryHandler.UniversoVisibleAsync"/>): mismo emparejado de entrada y salida,
/// mismos filtros y misma Asignación de Cartera, con <see cref="CapacidadInbound.LeerInbound"/> (el rol de control de acceso no
/// la tiene). Sin la capacidad, el informe sale vacío.
///
/// <para>
/// <b>Definiciones.</b> Solo cuentan los ingresos con salida: los «Sin salida» no suman días ni horas y se anotan aparte
/// (<see cref="ResumenPermanenciaDto.IngresosSinSalida"/>). Un ingreso pertenece al día de negocio (hora peninsular) de su
/// <b>entrada</b>, como en el filtro de fechas de la bitácora: una permanencia que cruza la medianoche cuenta un día y todas sus
/// horas. <i>Días</i> son los días distintos con algún ingreso del grupo (no jornadas por Trabajador), y <i>horas</i> la suma de
/// salida menos entrada de sus ingresos. <i>Frecuencia</i> es días entre los días laborables del rango; un día con presencia en
/// fin de semana suma a los días pero no a los laborables, así que la frecuencia puede pasar de 1.
/// </para>
/// </summary>
public class ObtenerInformePermanenciaQueryHandler(
    IBitacoraAccesoQueryContext bitacora,
    IContratosAccesoQueryContext contratos,
    ICentrosQueryContext centros,
    IEmpresasQueryContext empresas,
    IAlcanceDatosService alcanceDatos,
    IAutorizacionInbound autorizacionInbound)
    : IRequestHandler<ObtenerInformePermanenciaQuery, InformePermanenciaDto>
{
    /// <summary>
    /// Tope del rango en días (un año bisiesto); si se pasa, se recorta por el inicio. Acota los días, no las filas: el informe
    /// agrega en memoria los ingresos del rango, y un techo de filas o la agregación en SQL queda como mejora.
    /// </summary>
    public const int DiasMaximos = 366;

    public async Task<InformePermanenciaDto> Handle(ObtenerInformePermanenciaQuery request, CancellationToken cancellationToken)
    {
        // El rango efectivo es puro: se calcula antes de la puerta para que la denegación diga el mismo rango que diría el informe.
        var (desde, hasta) = (request.Desde, request.Hasta);
        if (hasta >= desde && hasta.DayNumber - desde.DayNumber >= DiasMaximos)
            desde = DateOnly.FromDayNumber(hasta.DayNumber - DiasMaximos + 1);

        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.LeerInbound, cancellationToken) || hasta < desde)
            return InformePermanenciaDto.Vacio(desde, hasta);

        var consulta = new ObtenerBitacoraIngresosQuery(
            request.CentroId, request.EmpresaContratistaId, Desde: desde, Hasta: hasta, ConRecuentos: false);
        var universo = await ObtenerBitacoraIngresosQueryHandler.UniversoVisibleAsync(
            bitacora, contratos, centros, empresas, alcanceDatos, consulta, cancellationToken);
        var ingresos = await universo.ToListAsync(cancellationToken);

        var laborables = DiasLaborables(desde, hasta);
        return new InformePermanenciaDto(
            desde, hasta, laborables,
            Resumir(ingresos, i => (i.TenantOrigenId, i.TrabajadorOrigenId), i => (null, i.Trabajador), laborables),
            Resumir(ingresos, i => i.EmpresaContratistaId, i => (i.EmpresaContratistaId, i.EmpresaContratista), laborables),
            Resumir(ingresos, i => i.CentroId, i => (i.CentroId, i.Centro), laborables));
    }

    /// <summary>Lunes a viernes, sin descontar festivos (el criterio de <c>CalculosCuadro.DiasLaborables</c>).</summary>
    internal static int DiasLaborables(DateOnly desde, DateOnly hasta)
    {
        var total = 0;
        for (var dia = desde.DayNumber; dia <= hasta.DayNumber; dia++)
            if (DateOnly.FromDayNumber(dia).DayOfWeek is >= DayOfWeek.Monday and <= DayOfWeek.Friday)
                total++;
        return total;
    }

    // shortcut: interpretación provisional (a) de la tarjeta 43, pendiente de Chris; cambiar aquí si elige (b) días naturales o (c) festivos del Centro
    /// <summary>
    /// Frecuencia de un grupo: días con presencia entre días laborables del rango; nula si el rango no tiene laborables. Un día
    /// con presencia en fin de semana suma al numerador y no al denominador, así que puede pasar de 1.
    /// </summary>
    internal static decimal? CalcularFrecuencia(int diasConPresencia, int diasLaborables) =>
        diasLaborables > 0 ? (decimal)diasConPresencia / diasLaborables : null;

    // Orden total: dos filas que empatan en todo son indistinguibles (el Trabajador no lleva Id), así que su orden no se nota.
    private static List<ResumenPermanenciaDto> Resumir<TClave>(
        List<IngresoBitacoraDto> ingresos, Func<IngresoBitacoraDto, TClave> clave,
        Func<IngresoBitacoraDto, (Guid? Id, string? Nombre)> quien, int laborables) where TClave : notnull =>
        ingresos.GroupBy(clave)
            .Select(grupo =>
            {
                var conSalida = grupo.Where(i => i.SalidaUtc is not null).ToList();
                var dias = conSalida.Select(i => DiaDeNegocio.De(i.EntradaUtc)).Distinct().Count();
                var (id, nombre) = quien(grupo.MaxBy(i => i.EntradaUtc)!);
                return new ResumenPermanenciaDto(
                    id, nombre, dias, CalcularFrecuencia(dias, laborables),
                    conSalida.Aggregate(TimeSpan.Zero, (suma, i) => suma + (i.SalidaUtc!.Value - i.EntradaUtc)),
                    conSalida.Count, grupo.Count() - conSalida.Count);
            })
            .OrderBy(r => r.Nombre ?? string.Empty, StringComparer.InvariantCultureIgnoreCase).ThenBy(r => r.Id)
            .ThenByDescending(r => r.Dias).ThenByDescending(r => r.Permanencia)
            .ThenByDescending(r => r.Ingresos).ThenByDescending(r => r.IngresosSinSalida)
            .ToList();
}
