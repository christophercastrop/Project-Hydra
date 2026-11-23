using System.Globalization;
using CaeManager.Application.Inbound.AccesoFisico.Bitacora;
using CaeManager.Domain.Common;

namespace CaeManager.Web.Features.Inbound.AccesoFisico;

/// <summary>
/// Cómo se escribe un ingreso de la bitácora (tarjeta 43), el mismo en la pantalla, en el CSV y en el Excel: fecha y horas en
/// hora peninsular, y la permanencia como «8 h 05». Sin salida no hay horas.
/// </summary>
public static class BitacoraIngresosUi
{
    public static string Fecha(DateTime instanteUtc) =>
        instanteUtc.EnHoraPeninsular().ToString("dd/MM/yyyy", CultureInfo.InvariantCulture);

    public static string Hora(DateTime instanteUtc) =>
        instanteUtc.EnHoraPeninsular().ToString("HH:mm", CultureInfo.InvariantCulture);

    public static string? Horas(IngresoBitacoraDto ingreso) =>
        ingreso.SalidaUtc is { } salida ? Duracion(salida - ingreso.EntradaUtc) : null;

    public static string Duracion(TimeSpan duracion) =>
        string.Create(CultureInfo.InvariantCulture, $"{(int)duracion.TotalHours} h {duracion.Minutes:00}");

    /// <summary>Un día de los filtros en la URL de la exportación (<c>yyyy-MM-dd</c>).</summary>
    public static string Dia(DateOnly dia) => dia.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    /// <summary>Un día de los filtros tal como se lee en pantalla (<c>dd/MM/yyyy</c>), el mismo formato que la columna Fecha.</summary>
    public static string DiaLegible(DateOnly dia) => dia.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture);

    public static DateOnly? LeerDia(string? valor) =>
        DateOnly.TryParseExact(valor, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var dia) ? dia : null;
}
