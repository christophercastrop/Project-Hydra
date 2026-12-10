using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using FluentAssertions;
using Xunit;

namespace CaeManager.Domain.Tests.Documentos;

/// <summary>
/// Una ArchivoUrl hecha solo de espacios, de cualquier categoría Unicode, no es un archivo: el Documento nace sin archivo
/// (<c>null</c>) por cualquiera de sus cinco factorías y por la renovación. Antes se guardaba tal cual, y quien decide con
/// <c>string.IsNullOrWhiteSpace</c> de .NET (que sí cubre Unicode) se saltaba la verificación mientras Npgsql, que lo
/// traduce a <c>btrim</c> (solo espacios ASCII), lo contaba como Documento con archivo. Cada caso de «solo espacios» lleva
/// su control positivo: una clave normal se conserva intacta.
/// </summary>
public class DocumentoArchivoUrlEspaciosTests
{
    private static readonly DateOnly Hoy = DiaDeNegocio.Hoy();
    private static readonly VigenciaDocumento Vigencia = VigenciaDocumento.VenceEl(Hoy.AddYears(1));

    public static TheoryData<string> Ambitos => ["Trabajador", "Cliente", "Empresa", "Vehiculo", "Proyecto"];

    // U+00A0 espacio de no separación, U+2007 espacio de cifra, U+202F espacio fino de no separación, U+3000 espacio
    // ideográfico; y mezclas con espacios, tabulador y saltos ASCII.
    public static TheoryData<string> SoloEspacios =>
    [
        " ",
        " ",
        " ",
        "　",
        "   ",
        "   　\t\r\n ",
        "   ",
        "",
    ];

    private static Documento Nuevo(string ambito, string? archivoUrl) => ambito switch
    {
        "Trabajador" => Documento.DeTrabajador(Guid.NewGuid(), Guid.NewGuid(), Hoy, Vigencia, archivoUrl),
        "Cliente" => Documento.DeCliente(Guid.NewGuid(), Guid.NewGuid(), Hoy, Vigencia, archivoUrl),
        "Empresa" => Documento.DeEmpresa(Guid.NewGuid(), Guid.NewGuid(), Hoy, Vigencia, archivoUrl),
        "Vehiculo" => Documento.DeVehiculo(Guid.NewGuid(), Guid.NewGuid(), Hoy, Vigencia, archivoUrl),
        _ => Documento.DeProyecto(Guid.NewGuid(), Guid.NewGuid(), Hoy, Vigencia, archivoUrl),
    };

    [Theory]
    [MemberData(nameof(Ambitos))]
    public void Una_clave_normal_se_conserva_intacta_en_las_cinco_factorias(string ambito)
    {
        var documento = Nuevo(ambito, "tenant/archivo.pdf");

        documento.ArchivoUrl.Should().Be("tenant/archivo.pdf", "control: solo las claves de solo-espacios se normalizan");
    }

    [Theory]
    [MemberData(nameof(SoloEspacios))]
    public void Una_clave_de_solo_espacios_nace_sin_archivo_en_el_Trabajador(string archivoUrl)
    {
        Documento.DeTrabajador(Guid.NewGuid(), Guid.NewGuid(), Hoy, Vigencia, archivoUrl).ArchivoUrl
            .Should().BeNull();
    }

    [Theory]
    [MemberData(nameof(Ambitos))]
    public void Una_clave_de_espacio_de_no_separacion_nace_sin_archivo_en_cada_ambito(string ambito)
    {
        Nuevo(ambito, " ").ArchivoUrl.Should().BeNull();
    }

    [Theory]
    [MemberData(nameof(Ambitos))]
    public void Una_clave_mezcla_de_espacios_Unicode_y_ASCII_nace_sin_archivo_en_cada_ambito(string ambito)
    {
        Nuevo(ambito, "    　 ").ArchivoUrl.Should().BeNull();
    }

    [Fact]
    public void Una_clave_nula_sigue_naciendo_sin_archivo()
    {
        Nuevo("Trabajador", null).ArchivoUrl.Should().BeNull();
    }

    [Theory]
    [InlineData(" ")]
    [InlineData("   　 ")]
    public void La_renovacion_con_una_clave_de_solo_espacios_nace_sin_archivo(string archivoUrl)
    {
        var anterior = Documento.DeEmpresa(Guid.NewGuid(), Guid.NewGuid(), Hoy, Vigencia, "anterior.pdf");

        var nuevo = anterior.NuevoDelMismoTitular(Hoy, Vigencia, archivoUrl, null, AutorVersionDocumento.Desconocido);

        nuevo.ArchivoUrl.Should().BeNull();
        anterior.ArchivoUrl.Should().Be("anterior.pdf", "el vigente no se toca");
    }

    [Fact]
    public void La_renovacion_con_una_clave_normal_la_conserva()
    {
        var anterior = Documento.DeEmpresa(Guid.NewGuid(), Guid.NewGuid(), Hoy, Vigencia, "anterior.pdf");

        var nuevo = anterior.NuevoDelMismoTitular(Hoy, Vigencia, "nuevo.pdf", null, AutorVersionDocumento.Desconocido);

        nuevo.ArchivoUrl.Should().Be("nuevo.pdf");
    }

    [Theory]
    [InlineData(" ")]
    [InlineData("　")]
    [InlineData("   ")]
    public void Adjuntar_una_clave_de_solo_espacios_se_rechaza_y_no_toca_el_archivo(string archivoUrl)
    {
        var documento = Documento.DeEmpresa(Guid.NewGuid(), Guid.NewGuid(), Hoy, Vigencia, "actual.pdf");

        var adjuntar = () => documento.AdjuntarArchivo(archivoUrl);

        adjuntar.Should().Throw<ArgumentException>();
        documento.ArchivoUrl.Should().Be("actual.pdf");
    }
}
