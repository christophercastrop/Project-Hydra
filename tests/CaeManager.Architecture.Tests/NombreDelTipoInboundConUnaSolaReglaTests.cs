using System.Text.RegularExpressions;
using FluentAssertions;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// El Tenant TEC y el Tenant TCE emparejan sus tipos de documento por el nombre con una sola regla, <c>NombreTipoDocumento</c>. Si un
/// sitio la escribe por su cuenta, cada lado puede decidir una cosa distinta del mismo documento. Los que emparejan se
/// enumeran; en ellos, y en cualquier otro fichero de Inbound que nombre tipos, no se comparan nombres a mano.
/// </summary>
public class NombreDelTipoInboundConUnaSolaReglaTests
{
    private const string Regla = "NombreTipoDocumento.cs";

    private static readonly string[] Emparejan =
    [
        "CatalogoValidacionInbound.cs", "CotejoOficialSombraInbound.cs", "CriterioSubidaRequerimientoTec.cs",
        "ObtenerHistorialDocumentalTecQuery.cs", "ObtenerRequerimientosTecQuery.cs", "RegistrarLoteInbound.cs",
        "SubirDocumentoRequerimientoTecCommand.cs",
    ];

    // Igualdad, string.Equals, string.Compare, Equals, Contains o agrupación sobre el nombre de un tipo sin el comparador.
    // Detecta las formas corrientes, no cualquier rodeo: la lista de quien empareja es la otra mitad de la prueba.
    private const string Nombre = @"(\b(t|x|tipo|vigente)\.Nombre|\w\.TipoDocumentoNombre)\b(\.(Trim|ToUpper|ToLower|ToUpperInvariant|ToLowerInvariant)\(\))*";

    private static readonly Regex AMano = new(
        $@"{Nombre}\s*(==|!=)(?!\s*null)|(==|!=)\s*[\w.]*{Nombre}|{Nombre}\.(Equals|CompareTo)\("
        + $@"|string\.(Equals|Compare)\([^;]*?{Nombre}|(?<!nombresTipo)\.Contains\({Nombre}\)"
        + $@"|(GroupBy|ToLookup|DistinctBy)\(\w+ => {Nombre}(?!\s*,\s*NombreTipoDocumento\.Comparador)"
        + $@"|ToDictionary\(\w+ => {Nombre}(?![^;]*?NombreTipoDocumento\.Comparador)",
        RegexOptions.Singleline);

    [Theory]
    [InlineData("tipos.Where(t => t.Nombre == nombre)", true)]
    [InlineData("string.Equals(tipo.Nombre, nombre, StringComparison.Ordinal)", true)]
    [InlineData("string.Equals(t.Nombre.Trim(), listado.TipoDocumentoNombre.Trim(),\n StringComparison.OrdinalIgnoreCase)", true)]
    [InlineData("if (fila.TipoDocumentoNombre != otro)", true)]
    [InlineData("if (otro == fila.TipoDocumentoNombre)", true)]
    [InlineData("tipos.ToLookup(t => t.Nombre, StringComparer.Ordinal);", true)]
    [InlineData("tipos.Where(t => nombres.Contains(t.Nombre))\n .Select(x)", true)]
    [InlineData("x.Nombre == nombre", true)]
    [InlineData("t.Nombre.Equals(nombre)", true)]
    [InlineData("t.Nombre.ToUpper() == nombre", true)]
    [InlineData("string.Compare(t.Nombre, nombre)", true)]
    [InlineData("tipos.GroupBy(t => t.Nombre).ToDictionary(n => n.Key, n => n.Single(), NombreTipoDocumento.Comparador);", true)]
    [InlineData("tipos.ToLookup(t => t.Nombre, NombreTipoDocumento.Comparador);", false)]
    [InlineData("NombreTipoDocumento.Corresponden(t.Nombre, fila.TipoDocumentoNombre)", false)]
    public void El_detector_distingue_la_regla_escrita_a_mano(string codigo, bool esperado) =>
        AMano.IsMatch(codigo).Should().Be(esperado);

    [Fact]
    public void Los_nombres_de_tipo_de_documento_se_emparejan_solo_con_la_regla_compartida()
    {
        var ficheros = Directory.EnumerateFiles(
                Path.Combine(RaizDelRepositorio(), "src", "CaeManager.Application", "Inbound"), "*.cs", SearchOption.AllDirectories)
            .Where(f => Path.GetFileName(f) != Regla)
            .Select(f => (Key: Path.GetFileName(f), Value: File.ReadAllText(f))).ToList();

        ficheros.Where(f => f.Value.Contains("NombreTipoDocumento.", StringComparison.Ordinal)).Select(f => f.Key)
            .Should().BeEquivalentTo(Emparejan, "quien empareja nombres de tipo está en esta lista y usa la regla compartida");
        ficheros.Where(f => f.Value.Contains("TipoDocumento", StringComparison.Ordinal) && AMano.IsMatch(f.Value)).Select(f => f.Key)
            .Should().BeEmpty("los nombres de tipo se comparan con NombreTipoDocumento");
    }

    private static string RaizDelRepositorio()
    {
        var directorio = new DirectoryInfo(AppContext.BaseDirectory);
        while (directorio is not null && !File.Exists(Path.Combine(directorio.FullName, "CaeManager.slnx")))
            directorio = directorio.Parent;
        return directorio?.FullName ?? throw new InvalidOperationException("No se encuentra la raíz del repositorio.");
    }
}
