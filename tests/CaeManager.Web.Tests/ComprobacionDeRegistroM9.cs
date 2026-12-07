using System.Text.RegularExpressions;
using CaeManager.Web.Tests.Email;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace CaeManager.Web.Tests;

internal static class ComprobacionDeRegistroM9
{
    internal const string CorreoDePrueba = "persona@ejemplo.test";

    internal static RegistroQueCapturaTodo<T> CapturarRegistroM9<T>(this IServiceCollection servicios)
    {
        var registro = new RegistroQueCapturaTodo<T>();
        servicios.AddSingleton<ILogger<T>>(registro);
        return registro;
    }

    internal static void ComprobarDiagnostico<T>(
        this RegistroQueCapturaTodo<T> registro, LogLevel nivel, Type tipoExcepcion, string textoFijo, params string[] campos)
    {
        registro.DebeEstarLimpioDeDatosPersonales(CorreoDePrueba, "ArchivoUrl=");
        var diagnosticoEsperado = $@"\bDiagnostico={Regex.Escape(tipoExcepcion.Name)}(?=\s|$)";
        registro.Entradas.Should().Contain(entrada => entrada.Nivel == nivel
            && entrada.Contenido.StartsWith(textoFijo, StringComparison.Ordinal)
            && Regex.IsMatch(entrada.Contenido, diagnosticoEsperado)
            && campos.All(campo => entrada.Contenido.Contains(campo, StringComparison.Ordinal)));
    }
}
