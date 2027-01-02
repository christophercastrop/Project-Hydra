using CaeManager.Domain.Common;

namespace CaeManager.Web.Features.Comunicaciones.Components;

internal static class FormatoFilaComunicaciones
{
    internal static string ObtenerIniciales(string remitente)
    {
        var local = remitente.Split('@')[0];
        return local.Length >= 2 ? local[..2].ToUpperInvariant() : local.ToUpperInvariant();
    }

    internal static string FormatearFechaRelativa(DateTime fechaUtc)
    {
        var transcurrido = DateTime.UtcNow - fechaUtc;

        if (transcurrido.TotalMinutes < 1) return "ahora";
        if (transcurrido.TotalMinutes < 60) return $"hace {(int)transcurrido.TotalMinutes} min";
        if (transcurrido.TotalHours < 24) return $"hace {(int)transcurrido.TotalHours} h";
        if (transcurrido.TotalDays < 30) return $"hace {(int)transcurrido.TotalDays} d";

        return fechaUtc.EnHoraPeninsular().ToString("dd/MM/yyyy");
    }
}
