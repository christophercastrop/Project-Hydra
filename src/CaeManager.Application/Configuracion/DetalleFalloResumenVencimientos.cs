using System.Globalization;

namespace CaeManager.Application.Configuracion;

/// <summary>Formato del detalle de fallo del resumen diario que se guarda en Automatizaciones.</summary>
public static class DetalleFalloResumenVencimientos
{
    public const string CodigoEnvio = "AlertasVencimiento.EnvioFallido";
    public const string CodigoCiclo = "AlertasVencimiento.CicloFallido";
    public const string CodigoSinDestinatarios = "AlertasVencimiento.SinDestinatarios";

    public static string DeEnvios(Guid correlacion, int fallos) => Formatear(CodigoEnvio, correlacion, fallos);

    public static string DeCiclo(Guid correlacion) => Formatear(CodigoCiclo, correlacion, 1);

    private static string Formatear(string codigo, Guid correlacion, int fallos) =>
        FormattableString.Invariant($"{codigo} | {correlacion:N} | {fallos}");

    internal static string? ObtenerCodigoSeguro(string? detalle)
    {
        if (detalle == CodigoSinDestinatarios)
            return CodigoSinDestinatarios;

        // Los estados de versiones anteriores pueden contener direcciones o texto de excepciones.
        if (detalle?.Split(" | ") is not [var codigo, var token, var recuento]
            || codigo is not (CodigoEnvio or CodigoCiclo)
            || !Guid.TryParseExact(token, "N", out _)
            || !int.TryParse(recuento, NumberStyles.None, CultureInfo.InvariantCulture, out var fallos)
            || fallos <= 0)
            return null;

        return codigo;
    }
}
