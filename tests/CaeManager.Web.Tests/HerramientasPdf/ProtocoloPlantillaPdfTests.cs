using CaeManager.Application.Common;
using CaeManager.Domain.Common;
using CaeManager.Domain.Plantillas;
using CaeManager.Infrastructure.HerramientasPdf;
using FluentAssertions;
using Xunit;

namespace CaeManager.Web.Tests.HerramientasPdf;

/// <summary>Lo que va y viene al abrir una plantilla o convertir páginas: llega lo que salió, y lo que no cuadra no se acepta.</summary>
public class ProtocoloPlantillaPdfTests
{
    private static readonly byte[] Png = [0x89, (byte)'P', (byte)'N', (byte)'G', 1, 2, 3];

    private static readonly IReadOnlyList<TamanoPaginaPdf> Medidas = [new(595, 842), new(841.89, 595.28)];

    private static readonly IReadOnlyList<CampoAcroFormDetectado> Campos =
        [new("Razón social", 1, 1.5, 2.5, 3.5, 4.5), new("", 2, -1, 0, 7, 8)];

    private static readonly ResultadoRellenoPlantilla Relleno = new("%PDF-1.7 relleno"u8.ToArray(),
        [new(Guid.NewGuid(), null, []), new(Guid.NewGuid(), "sí", ["On", "Off"])]);

    private static readonly IReadOnlyList<Result<byte[]>> Paginas =
    [
        Result.Exito(Png),
        Result.Fallo<byte[]>(Error.Crear(ProtocoloPlantillaPdf.PaginaDemasiadoGrande, "Texto que no viaja")),
        Result.Fallo<byte[]>(Error.Crear(ProtocoloPlantillaPdf.FalloConversion, "Texto que no viaja")),
    ];

    private static readonly IReadOnlyList<ElementoRellenoPlantilla> Elementos =
    [
        new(TipoElementoPlantilla.Texto, "Razón social", 1, 1.5, 2.5, 3.5, 4.5, "Ñandú, S.L.", ElementoId: Guid.NewGuid()),
        new(TipoElementoPlantilla.Firma, null, 2, 0, 0, 10, 20, null, [1, 2, 3], Guid.NewGuid()),
        new(TipoElementoPlantilla.Checkbox, null, 3, 0, 0, 1, 1, "", []),
    ];

    private static readonly ProtocoloPlantillaPdf.Formulario Formulario = new(FormatoOrigenPlantilla.PdfVisual,
        [Elementos, [], [Elementos[0]]], new HashSet<Guid> { Guid.NewGuid(), Guid.NewGuid() }, PaginaTabla: 2, Repeticiones: 3);

    private static readonly ProtocoloPlantillaPdf.Firma Firma =
        new([1, 2, 3], null, "Ñíguez", "", new DateTime(2026, 7, 1, 10, 30, 0, DateTimeKind.Utc), "Teruel");

    private static byte[] Bytes(Action<Stream> escribir)
    {
        using var destino = new MemoryStream();
        escribir(destino);
        return destino.ToArray();
    }

    private static byte[] Bloque(string cual) => cual switch
    {
        "medidas" => Bytes(d => ProtocoloPlantillaPdf.EscribirMedidas(d, Result.Exito(Medidas))),
        "campos" => Bytes(d => ProtocoloPlantillaPdf.EscribirCampos(d, Result.Exito(Campos))),
        "relleno" => Bytes(d => ProtocoloPlantillaPdf.EscribirRelleno(d, Result.Exito(Relleno))),
        "paginas" => Bytes(d => ProtocoloPlantillaPdf.EscribirPaginas(d, Paginas)),
        "formularios" => Bytes(d => ProtocoloPlantillaPdf.EscribirFormularios(d, Result.Exito<IReadOnlyList<ResultadoRellenoPlantilla>>([Relleno, Relleno]))),
        "firmado" => Bytes(d => ProtocoloPlantillaPdf.EscribirFirmado(d, Result.Exito(Relleno.Pdf))),
        "parametros-formulario" => ProtocoloPlantillaPdf.ParametrosFormulario(Formulario),
        "parametros-firma" => ProtocoloPlantillaPdf.ParametrosFirma(Firma),
        "parametros-relleno" => ProtocoloPlantillaPdf.ParametrosRelleno(FormatoOrigenPlantilla.PdfVisual, Elementos),
        _ => ProtocoloPlantillaPdf.ParametrosRasterizado([4, 0, 9], 168),
    };

    private static bool SeAcepta(string cual, byte[] bloque) => cual switch
    {
        "medidas" => ProtocoloPlantillaPdf.LeerMedidas(bloque) is not null,
        "campos" => ProtocoloPlantillaPdf.LeerCampos(bloque) is not null,
        "relleno" => ProtocoloPlantillaPdf.LeerRelleno(bloque) is not null,
        "paginas" => ProtocoloPlantillaPdf.LeerPaginas(bloque, pedidas: 3) is not null,
        "formularios" => ProtocoloPlantillaPdf.LeerFormularios(bloque, pedidas: 2) is not null,
        "firmado" => ProtocoloPlantillaPdf.LeerFirmado(bloque, maximo: 1000) is not null,
        "parametros-formulario" => ProtocoloPlantillaPdf.LeerParametrosFormulario(bloque) is not null,
        "parametros-firma" => ProtocoloPlantillaPdf.LeerParametrosFirma(bloque) is not null,
        "parametros-relleno" => ProtocoloPlantillaPdf.LeerParametrosRelleno(bloque) is not null,
        _ => ProtocoloPlantillaPdf.LeerParametrosRasterizado(bloque) is not null,
    };

    [Fact]
    public void Llega_lo_mismo_que_salio()
    {
        ProtocoloPlantillaPdf.LeerMedidas(Bloque("medidas"))!.Valor.Should().Equal(Medidas);
        ProtocoloPlantillaPdf.LeerCampos(Bloque("campos"))!.Valor.Should().Equal(Campos);
        ProtocoloPlantillaPdf.LeerRelleno(Bloque("relleno"))!.Valor.Should().BeEquivalentTo(Relleno, o => o.WithStrictOrdering());
        ProtocoloPlantillaPdf.LeerFormularios(Bloque("formularios"), pedidas: 2)!.Valor.Should().BeEquivalentTo([Relleno, Relleno], o => o.WithStrictOrdering());
        ProtocoloPlantillaPdf.LeerFirmado(Bloque("firmado"), maximo: 1000)!.Valor.Should().Equal(Relleno.Pdf);
        ProtocoloPlantillaPdf.LeerParametrosFormulario(Bloque("parametros-formulario")).Should().BeEquivalentTo(Formulario, o => o.WithStrictOrdering());
        ProtocoloPlantillaPdf.LeerParametrosFirma(Bloque("parametros-firma")).Should().BeEquivalentTo(Firma);
        var paginas = ProtocoloPlantillaPdf.LeerPaginas(Bloque("paginas"), pedidas: 3)!.Valor;
        paginas[0].Valor.Should().Equal(Png);
        paginas.Skip(1).Select(p => p.Error.Codigo).Should().Equal(ProtocoloPlantillaPdf.PaginaDemasiadoGrande, ProtocoloPlantillaPdf.FalloConversion);
        paginas.Skip(1).Should().OnlyContain(p => !p.Error.Mensaje.Contains("no viaja"));

        var relleno = ProtocoloPlantillaPdf.LeerParametrosRelleno(Bloque("parametros-relleno"))!.Value;
        relleno.Formato.Should().Be(FormatoOrigenPlantilla.PdfVisual);
        relleno.Elementos.Should().BeEquivalentTo(Elementos, o => o.WithStrictOrdering());
        var rasterizado = ProtocoloPlantillaPdf.LeerParametrosRasterizado(Bloque("parametros-rasterizado"))!.Value;
        rasterizado.Indices.Should().Equal(4, 0, 9);
        rasterizado.AnchoPixeles.Should().Be(168);
        ProtocoloPlantillaPdf.LeerParametrosRasterizado(ProtocoloPlantillaPdf.ParametrosRasterizado([0], null))!.Value.AnchoPixeles.Should().BeNull();
    }

    [Theory]
    [InlineData("medidas")]
    [InlineData("campos")]
    [InlineData("relleno")]
    [InlineData("paginas")]
    [InlineData("formularios")]
    [InlineData("firmado")]
    [InlineData("parametros-formulario")]
    [InlineData("parametros-firma")]
    [InlineData("parametros-relleno")]
    [InlineData("parametros-rasterizado")]
    public void Cortado_en_cualquier_punto_o_con_algo_detras_no_se_acepta(string cual)
    {
        var entero = Bloque(cual);

        SeAcepta(cual, entero).Should().BeTrue();
        for (var i = 0; i < entero.Length; i++)
            SeAcepta(cual, entero[..i]).Should().BeFalse("solo llegaron {0} de {1} bytes", i, entero.Length);
        SeAcepta(cual, [.. entero, 0]).Should().BeFalse();
    }

    [Theory]
    [InlineData("medidas")]
    [InlineData("campos")]
    [InlineData("relleno")]
    [InlineData("paginas")]
    public void Un_numero_de_elementos_fuera_de_su_tope_no_reserva_nada(string cual)
    {
        var antes = GC.GetAllocatedBytesForCurrentThread();

        SeAcepta(cual, [0, .. BitConverter.GetBytes(int.MaxValue)]).Should().BeFalse();
        SeAcepta(cual, [0, .. BitConverter.GetBytes(-1)]).Should().BeFalse();

        (GC.GetAllocatedBytesForCurrentThread() - antes).Should().BeLessThan(1024 * 1024);
    }

    /// <summary>Quien pide vuelve a pedir desde la primera que falta: sin ninguna, o con más de las pedidas, no avanzaría bien.</summary>
    [Fact]
    public void Las_paginas_son_al_menos_una_y_no_mas_de_las_pedidas()
    {
        ProtocoloPlantillaPdf.LeerPaginas(Bytes(d => ProtocoloPlantillaPdf.EscribirPaginas(d, [])), pedidas: 3).Should().BeNull();
        ProtocoloPlantillaPdf.LeerPaginas(Bloque("paginas"), pedidas: 2).Should().BeNull();
        ProtocoloPlantillaPdf.LeerFormularios(Bytes(d => ProtocoloPlantillaPdf.EscribirFormularios(d, Result.Exito<IReadOnlyList<ResultadoRellenoPlantilla>>([]))),
            pedidas: 2).Should().BeNull();
        ProtocoloPlantillaPdf.LeerFormularios(Bloque("formularios"), pedidas: 1).Should().BeNull();
    }

    /// <summary>Lo que sale va a un documento que se guarda, a un &lt;img&gt; y a los estilos de la página.</summary>
    [Fact]
    public void Lo_que_no_es_lo_que_dice_ser_no_se_acepta()
    {
        ProtocoloPlantillaPdf.LeerPaginas(Bytes(d => ProtocoloPlantillaPdf.EscribirPaginas(d, [Result.Exito("<svg/>"u8.ToArray())])), pedidas: 1)
            .Should().BeNull();
        ProtocoloPlantillaPdf.LeerRelleno(Bytes(d => ProtocoloPlantillaPdf.EscribirRelleno(d,
            Result.Exito(new ResultadoRellenoPlantilla("<html>"u8.ToArray(), []))))).Should().BeNull();
        ProtocoloPlantillaPdf.LeerFirmado(Bytes(d => ProtocoloPlantillaPdf.EscribirFirmado(d, Result.Exito("<html>"u8.ToArray()))), 1000).Should().BeNull();
        ProtocoloPlantillaPdf.LeerFirmado(Bloque("firmado"), maximo: 5).Should().BeNull("pasa de lo que cabe");
        ProtocoloPlantillaPdf.LeerMedidas(Bytes(d => ProtocoloPlantillaPdf.EscribirMedidas(d,
            Result.Exito<IReadOnlyList<TamanoPaginaPdf>>([new(double.NaN, 842)])))).Should().BeNull();
        ProtocoloPlantillaPdf.LeerCampos(Bytes(d => ProtocoloPlantillaPdf.EscribirCampos(d,
            Result.Exito<IReadOnlyList<CampoAcroFormDetectado>>([new("NIF", 1, 0, double.PositiveInfinity, 1, 1)])))).Should().BeNull();
    }

    [Fact]
    public void Un_fallo_llega_con_su_codigo_y_sin_el_texto_de_origen()
    {
        var respuesta = Bytes(d => ProtocoloPlantillaPdf.EscribirMedidas(d,
            Result.Fallo<IReadOnlyList<TamanoPaginaPdf>>(Error.Crear(ErroresPlantillaPdf.ArchivoNoValido, "Texto que no viaja"))));

        var leida = ProtocoloPlantillaPdf.LeerMedidas(respuesta)!;
        leida.Error.Should().Be(Error.Crear(ErroresPlantillaPdf.ArchivoNoValido, ErroresPlantillaPdf.MensajeArchivoNoValido));
        ProtocoloPlantillaPdf.LeerMedidas(new byte[] { 1, 200 }).Should().BeNull();
    }
}
