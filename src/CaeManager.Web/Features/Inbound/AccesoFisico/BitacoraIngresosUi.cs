using System.Globalization;
using CaeManager.Application.Inbound.AccesoFisico.Bitacora;
using CaeManager.Application.Inbound.AccesoFisico.Informes;
using CaeManager.Domain.Common;
using CaeManager.Web.Features.Inbound.AccesoFisico.Recursos;
using Microsoft.Extensions.Localization;

namespace CaeManager.Web.Features.Inbound.AccesoFisico;

/// <summary>
/// Cómo se escribe un ingreso de la bitácora (tarjeta 43), el mismo en la pantalla, en el CSV y en el Excel: fecha y horas en
/// hora peninsular, y la permanencia como «8 h 05». Sin salida no hay horas.
/// </summary>
public static class BitacoraIngresosUi
{
    public static string Fecha(DateTime instanteUtc) =>
        instanteUtc.EnHoraPeninsular().ToString("dd/MM/yyyy", CultureInfo.InvariantCulture);

    public static string Hora(DateTime instanteUtc)
    {
        var local = instanteUtc.EnHoraPeninsular();
        // En otoño dos instantes distintos se leen como las 02:30. El desfase sale del instante original.
        return DiaDeNegocio.Zona.IsAmbiguousTime(local)
            ? new DateTimeOffset(local, local - instanteUtc).ToString("HH:mm 'UTC'zzz", CultureInfo.InvariantCulture)
            : local.ToString("HH:mm", CultureInfo.InvariantCulture);
    }

    public static string? Salida(IngresoBitacoraDto ingreso)
    {
        if (ingreso.SalidaUtc is not { } salida)
            return null;
        return DiaDeNegocio.De(salida) == DiaDeNegocio.De(ingreso.EntradaUtc)
            ? Hora(salida)
            : $"{Fecha(salida)} {Hora(salida)}";
    }

    internal enum EstadoRango { Valido, Incompleto, Invertido, DemasiadoAmplio }

    internal static EstadoRango ValidarRango(DateOnly? desde, DateOnly? hasta, bool resumen)
    {
        if (!ObtenerBitacoraIngresosQuery.RangoCompleto(desde, hasta))
            return EstadoRango.Incompleto;
        if (desde > hasta)
            return EstadoRango.Invertido;
        // El informe de permanencia recorta el periodo y comunica los días efectivos.
        return !resumen && ObtenerBitacoraIngresosQuery.RangoDemasiadoAmplio(desde, hasta)
            ? EstadoRango.DemasiadoAmplio : EstadoRango.Valido;
    }

    public static string? Horas(IngresoBitacoraDto ingreso) =>
        ingreso.SalidaUtc is { } salida ? Duracion(salida - ingreso.EntradaUtc) : null;

    public static string Duracion(TimeSpan duracion) =>
        string.Create(CultureInfo.InvariantCulture, $"{(int)duracion.TotalHours} h {duracion.Minutes:00}");

    /// <summary>Un día de los filtros en la URL de la exportación (<c>yyyy-MM-dd</c>).</summary>
    public static string Dia(DateOnly dia) => dia.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    /// <summary>Un día de los filtros tal como se lee en pantalla (<c>dd/MM/yyyy</c>), el mismo formato que la columna Fecha.</summary>
    public static string DiaLegible(DateOnly dia) => dia.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture);

    /// <summary>Frecuencia del informe de permanencia (días entre laborables) como porcentaje entero; puede pasar de 100 %.</summary>
    public static string Frecuencia(decimal? frecuencia) =>
        frecuencia is { } f ? string.Create(CultureInfo.InvariantCulture, $"{Math.Round(f * 100, MidpointRounding.AwayFromZero):0} %") : "—";

    /// <summary>Horas totales de un resumen; sin ningún ingreso con salida no hay horas.</summary>
    public static string HorasTotales(ResumenPermanenciaDto resumen) => resumen.Ingresos > 0 ? Duracion(resumen.Permanencia) : "—";

    /// <summary>
    /// Media de horas por día con presencia (la «Media por día» de la maqueta). Solo existe por Trabajador: en una Empresa contratista
    /// o en un Centro, <c>Permanencia / Dias</c> con los días en que hubo presencia de alguien sumaría las horas de varios
    /// Trabajadores el mismo día (decisión del módulo: 240 h por día en un Centro con 30 Trabajadores no es la media de nadie), así
    /// que ahí es «—». Sin ingresos con salida tampoco hay media.
    /// </summary>
    public static string MediaPorDia(ResumenPermanenciaDto resumen, Agrupacion agrupacion) =>
        agrupacion == Agrupacion.Trabajador && resumen.Ingresos > 0 && resumen.Dias > 0 ? Duracion(resumen.Permanencia / resumen.Dias) : "—";

    /// <summary>Cómo se agrupa el resumen de permanencia: por Trabajador, por Empresa contratista o por Centro.</summary>
    public enum Agrupacion { Trabajador, Empresa, Centro }

    /// <summary>La agrupación de un criterio en texto (<c>trabajador</c>, <c>empresa</c>, <c>centro</c>); lo desconocido es Trabajador.</summary>
    public static Agrupacion LeerAgrupacion(string? valor) =>
        Enum.TryParse<Agrupacion>(valor, ignoreCase: true, out var agrupacion) && Enum.IsDefined(agrupacion) ? agrupacion : Agrupacion.Trabajador;

    /// <summary>La clave de texto de la columna que nombra a cada fila del resumen (la misma que la de la bitácora).</summary>
    public static string ClaveColumna(Agrupacion agrupacion) => agrupacion switch
    {
        Agrupacion.Empresa => "ColEmpresa",
        Agrupacion.Centro => "ColCentro",
        _ => "ColTrabajador",
    };

    public static IReadOnlyList<ResumenPermanenciaDto> Resumenes(InformePermanenciaDto informe, Agrupacion agrupacion) => agrupacion switch
    {
        Agrupacion.Empresa => informe.PorEmpresaContratista,
        Agrupacion.Centro => informe.PorCentro,
        _ => informe.PorTrabajador,
    };

    /// <summary>
    /// Las Empresas contratistas y los Centros que distinguen a un Trabajador de otro con su mismo nombre, o nulo si nadie más se
    /// llama igual en el informe. Si coinciden también en eso, las últimas cifras de su documento. La comparten la tabla y el PDF.
    /// </summary>
    public static string? Procedencia(ResumenPermanenciaDto resumen, IStringLocalizer<TextosBitacoraIngresos> textos) =>
        resumen.Procedencia is { } p
            ? $"{Lista(p.EmpresasContratistas, textos["EmpresaNoDisponible"].Value)} · {Lista(p.Centros, textos["CentroNoDisponible"].Value)}"
                + (p.UltimasCifrasDocumento is { } cifras ? $" · {textos["DocumentoAcabadoEn", cifras].Value}" : string.Empty)
            : null;

    private static string Lista(IReadOnlyList<string?> nombres, string noDisponible) =>
        string.Join(", ", nombres.Select(n => n ?? noDisponible).Distinct());

    public static DateOnly? LeerDia(string? valor) =>
        DateOnly.TryParseExact(valor, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var dia) ? dia : null;
}
