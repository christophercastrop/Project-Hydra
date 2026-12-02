using System.Text.RegularExpressions;
using FluentAssertions;
using Xunit;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// Q25, opción B (DECISION_LOG Q25; «Solo Inbound», Chris 2026-11-30): en Inbound la Asignación de Cartera marca la
/// responsabilidad y la cola por defecto, no un límite de autorización. Ni la vía de Operación Inbound de
/// <c>TenantsBeneficiariosAutorizados</c> (selector y revalidación) ni <c>AlcanceDatosService</c> (alcance de datos y lente
/// de demo Gestor) leen la Asignación de Cartera para el servicio Inbound. Si alguien la volviera a cruzar, el Gestor CAE
/// con papel Inbound perdería el Tenant TCE que su Operador CAE opera, o lo ganaría por una cartera sin operación.
///
/// <para>
/// Mide el texto de <c>src</c> sin comentarios. Las pruebas de comportamiento que lo acompañan
/// (<c>ViaDeOperacionInboundTests.La_via_Inbound_no_lee_ninguna_Asignacion_de_Cartera</c> y
/// <c>AlcanceConPapelInboundTests</c>, con un contexto sin servidor) observan la ejecución; esta fija la forma, para que
/// un cambio futuro no vuelva a abrir la puerta sin que nadie lo decida. Solo ve el literal `AsignacionesCartera` dentro
/// de los miembros nombrados y la forma de `ObtenerCarteraAsync`: una llamada indirecta a la lectura de cartera desde la
/// rama Inbound del alcance la detectan las pruebas de comportamiento, no esta.
/// </para>
/// </summary>
public class CarteraInboundNoAutorizaTests
{
    private static readonly Regex Comentario = new(@"//[^\n]*|/\*[\s\S]*?\*/", RegexOptions.Compiled);

    private static string RaizDelRepositorio()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "src")))
            dir = dir.Parent;
        dir.Should().NotBeNull("control: el escaneo encuentra src");
        return dir!.FullName;
    }

    private static string CodigoSinComentarios(params string[] ruta)
    {
        var fichero = Path.Combine([RaizDelRepositorio(), "src", .. ruta]);
        File.Exists(fichero).Should().BeTrue($"control: {fichero} existe");
        return Comentario.Replace(File.ReadAllText(fichero), string.Empty);
    }

    /// <summary>
    /// El texto de un miembro: desde su declaración hasta la siguiente declaración de miembro del mismo nivel (cuatro
    /// espacios de sangría y un modificador de acceso) o el final de la clase.
    /// </summary>
    internal static string Miembro(string codigo, string nombre)
    {
        var inicio = Regex.Match(codigo, $@"\n    (?:public|private|internal)\s[^\n]*?\b{Regex.Escape(nombre)}\s*\(");
        inicio.Success.Should().BeTrue($"control: el instrumento encuentra {nombre}");
        var resto = codigo[(inicio.Index + 1)..];
        var siguiente = Regex.Match(resto[1..], @"\n    (?:public|private|internal|protected)\s|\n}");
        return siguiente.Success ? resto[..(siguiente.Index + 1)] : resto;
    }

    private static string TenantsBeneficiariosAutorizados() =>
        CodigoSinComentarios("CaeManager.Application", "Tenants", "TenantsBeneficiariosAutorizados.cs");

    private static string AlcanceDatosService() =>
        CodigoSinComentarios("CaeManager.Infrastructure", "Autorizacion", "AlcanceDatosService.cs");

    [Theory]
    [InlineData("OperacionesInboundQueAutorizan")]
    [InlineData("OperacionesInboundPorPerfil")]
    [InlineData("OperacionesInboundVigentesDeLaOrganizacion")]
    [InlineData("OperacionInboundQueAutorizaAsync")]
    public void La_via_de_Operacion_Inbound_no_lee_la_Asignacion_de_Cartera(string miembro)
    {
        Miembro(TenantsBeneficiariosAutorizados(), miembro).Should().NotContain("AsignacionesCartera",
            "en Inbound el Gestor CAE entra por la Asignación de Operación de su Operador CAE, sin cartera (Q25, opción B)");
    }

    [Fact]
    public void El_alcance_de_datos_solo_lee_carteras_bajo_operaciones_Outbound()
    {
        var codigo = AlcanceDatosService();

        codigo.Should().NotContain("OperacionesInboundAmparadas", "el alcance no une carteras con operaciones Inbound");
        codigo.Should().NotContain("AmparadasSegunServicio");
        codigo.Should().NotContain("FuncionAmparoInbound");

        var cartera = Miembro(codigo, "ObtenerCarteraAsync");
        Regex.IsMatch(cartera, @"ObtenerCarteraAsync\s*\([^)]*\bServicioCae\b").Should().BeFalse(
            "la lectura de cartera no recibe el servicio: solo hay cartera de Outbound");
        cartera.Should().Contain("o.Servicio == ServicioCae.Outbound");
        cartera.Should().NotContain("ServicioCae.Inbound");
    }

    /// <summary>Control del instrumento: ve una lectura de cartera donde sí la hay y delimita los miembros.</summary>
    [Fact]
    public void El_instrumento_ve_la_lectura_de_cartera()
    {
        Miembro(TenantsBeneficiariosAutorizados(), "CarterasPorOperacionDeLaOrganizacion").Should().Contain("AsignacionesCartera");
        Miembro(AlcanceDatosService(), "ObtenerCarteraAsync").Should().Contain("AsignacionesCartera");

        const string codigo = "\n    public static int A(int x) => x;\n    private static int B(int y) => y;\n}";
        Miembro(codigo, "A").Should().Contain("A(").And.NotContain("B(");
        Miembro(codigo, "B").Should().Contain("B(").And.NotContain("A(");
    }
}
