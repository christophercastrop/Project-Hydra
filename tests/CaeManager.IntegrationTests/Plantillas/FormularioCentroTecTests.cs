using System.Security.Cryptography;
using CaeManager.Application.Inbound.FormulariosCentro;
using CaeManager.Domain.Plantillas;
using CaeManager.Infrastructure.Inbound.FormulariosCentro;
using CaeManager.IntegrationTests.DocumentosIa;
using CaeManager.Web.Reportes;
using FluentAssertions;
using PdfSharp.Drawing;
using PdfSharp.Fonts;
using PdfSharp.Pdf;
using PdfSharp.Pdf.IO;
using Xunit;
using Fuente = CaeManager.Application.Inbound.FormulariosCentro.FuenteFormularioCentro;

namespace CaeManager.IntegrationTests.Plantillas;

public class FormularioCentroTecTests
{
    private readonly PreparadorFormularioCentroTec _motor = new(new CompositorFormularioCentroEnProcesoAparte(LectorPdfDePruebas.Crear()));
    private readonly DatosFormularioTec _datos;
    private readonly Guid[] _seleccion;
    private readonly byte[] _pdf;
    private readonly FormularioCentroTec _plantilla;
    private readonly CampoFormularioCentro _nombre = Campo(Fuente.TrabajadorNombre, 2, 20, 100);
    private readonly CampoFormularioCentro _puesto = Campo(Fuente.TrabajadorPuesto, 2, 240, 100) with { Obligatorio = true, Abierto = true };

    private static CampoFormularioCentro Campo(Fuente fuente, int pagina, double x, double y) =>
        new(Guid.NewGuid(), fuente, TipoElementoPlantilla.Texto, pagina, x, y, 170, 15);

    public FormularioCentroTecTests()
    {
        GlobalFontSettings.FontResolver ??= new EmbeddedFontResolver();
        var tec = Guid.NewGuid();
        var contrato = Guid.NewGuid();
        var empresa = Guid.NewGuid();
        var personas = new[] { "Ana", "Bruno", "Celia", "Diego", "Elena" }.Select(nombre =>
            new AsignadoFormularioTec(tec, contrato, empresa, Guid.NewGuid(), nombre, null, null)).ToList();
        _seleccion = personas.Select(p => p.TrabajadorId).ToArray();
        _datos = new(tec, contrato, empresa, "Montajes", "B10380194", "Delta Sur", "Teruel", null,
            "T-24", new DateOnly(2020, 1, 1), null, null, null, null, null, personas);
        using var documento = new PdfDocument();
        foreach (var titulo in new[] { "Portada", "Listado", "Cierre" })
        {
            using var g = XGraphics.FromPdfPage(documento.AddPage());
            g.DrawString(titulo, new XFont(EmbeddedFontResolver.NombreFuente, 10), XBrushes.Black, new XPoint(20, 30));
        }
        using var salida = new MemoryStream();
        documento.Save(salida);
        _pdf = salida.ToArray();
        _plantilla = new(tec, contrato, empresa, Guid.NewGuid(), "es", EstadoConfiguracionPlantilla.Confirmada,
            FormatoOrigenPlantilla.PdfVisual, Convert.ToHexString(SHA256.HashData(_pdf)),
            [Campo(Fuente.EmpresaRazonSocial, 1, 20, 50), Campo(Fuente.CentroNombre, 2, 20, 50), Campo(Fuente.ContratoReferencia, 3, 20, 50)],
            new(2, 2, 25, [_nombre, _puesto]));
    }

    private IAsyncEnumerable<CopiaFormularioTec> Generar(FormularioCentroTec? plantilla = null, DatosFormularioTec? datos = null,
        byte[]? pdf = null, Dictionary<CasillaFormularioTec, string>? cambios = null) =>
        _motor.GenerarAsync(plantilla ?? _plantilla, pdf ?? _pdf, datos ?? _datos, _seleccion, cambios ?? [], default);

    [Fact]
    public async Task La_tabla_repite_solo_su_pagina_respeta_filas_y_desplaza_el_cierre()
    {
        var copia = await Generar(cambios: new() { [new(_puesto.Id, _seleccion[2])] = "Electricista" }).SingleAsync();
        copia.ObligatoriosVacios.Should().HaveCount(4).And.NotContain(new CasillaFormularioTec(_puesto.Id, _seleccion[2]));
        using var pdf = UglyToad.PdfPig.PdfDocument.Open(copia.Relleno.Pdf);
        pdf.NumberOfPages.Should().Be(5);
        pdf.GetPage(1).Text.Should().Contain("Montajes");
        pdf.GetPage(2).Text.Should().Contain("Ana").And.Contain("Bruno").And.NotContain("Celia");
        pdf.GetPage(3).Text.Should().Contain("Celia").And.Contain("Electricista").And.Contain("Diego").And.NotContain("Ana");
        pdf.GetPage(4).Text.Should().Contain("Elena").And.NotContain("Bruno").And.NotContain("Electricista");
        foreach (var pagina in new[] { 2, 3, 4 })
            pdf.GetPage(pagina).Text.Should().Contain("Teruel").And.Contain("Listado");
        pdf.GetPage(5).Text.Should().Contain("T-24").And.Contain("Cierre");
    }

    /// <summary>Más copias de las que se mandan de una vez: llegan todas, en su orden y cada una con su Trabajador.</summary>
    [Fact]
    public async Task Un_lote_que_no_cabe_en_una_peticion_se_compone_entero_y_en_orden()
    {
        var personas = Enumerable.Range(0, PreparadorFormularioCentroTec.CopiasPorPeticion + 5)
            .Select(i => _datos.Asignados[0] with { TrabajadorId = Guid.NewGuid(), Nombre = $"Persona{i:000}" }).ToList();
        var individual = _plantilla with { Tabla = null, Campos = [_nombre] };

        var copias = await _motor.GenerarAsync(individual, _pdf, _datos with { Asignados = personas },
            personas.Select(p => p.TrabajadorId).ToArray(), new Dictionary<CasillaFormularioTec, string>(), default).ToListAsync();

        copias.Select(c => c.Trabajadores.Single()).Should().Equal(personas.Select(p => p.TrabajadorId));
        for (var i = 0; i < copias.Count; i++)
        {
            using var pdf = UglyToad.PdfPig.PdfDocument.Open(copias[i].Relleno.Pdf);
            pdf.GetPage(2).Text.Should().Contain($"Persona{i:000}");
        }
    }

    [Fact]
    public async Task Las_copias_individuales_aislan_los_datos_y_conservan_el_original_verificado()
    {
        var individual = _plantilla with { Tabla = null, Campos = [_nombre, _puesto] };
        var i = 0;
        await foreach (var copia in Generar(individual))
        {
            Array.Clear(_pdf);
            using var pdf = UglyToad.PdfPig.PdfDocument.Open(copia.Relleno.Pdf);
            var texto = pdf.GetPage(2).Text;
            copia.Trabajadores.Should().Equal(_seleccion[i]);
            texto.Should().Contain(_datos.Asignados[i].Nombre);
            foreach (var otra in _datos.Asignados.Where(a => a.TrabajadorId != _seleccion[i]))
                texto.Should().NotContain(otra.Nombre);
            i++;
        }
        i.Should().Be(5);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AcroForm_respeta_el_bloqueo_del_campo_y_rechaza_reutilizar_una_copia_con_datos(bool abierto)
    {
        var original = RellenadorPlantillaPdfServiceTests.CrearPdfConCampoAcroForm("Nombre");
        var acro = _plantilla with
        {
            Tabla = null,
            Formato = FormatoOrigenPlantilla.PdfConCampos,
            HuellaSha256 = Convert.ToHexString(SHA256.HashData(original)),
            Campos = [_nombre with { Pagina = 1, NombreAcroForm = "Nombre", Abierto = abierto }],
        };
        var copia = (await Generar(acro, pdf: original).FirstAsync()).Relleno.Pdf;
        using var lectura = PdfReader.Open(new MemoryStream(copia), PdfDocumentOpenMode.Modify);
        var campo = lectura.AcroForm.Fields["Nombre"]!;
        campo.Elements.GetString("/V").Should().Be("Ana");
        (campo.Elements.GetInteger("/Ff") & 1).Should().Be(abierto ? 0 : 1);
        var usada = acro with { HuellaSha256 = Convert.ToHexString(SHA256.HashData(copia)) };
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await Generar(usada, pdf: copia).FirstAsync());
    }

    [Fact]
    public async Task Antes_de_la_primera_copia_se_rechazan_ambitos_mezclados_y_cambios_no_autorizados()
    {
        var filas = _datos.Asignados.ToArray();
        var ultima = filas[^1];
        foreach (var otra in new[] { ultima with { EmpresaId = Guid.NewGuid() }, ultima with { ContratoId = Guid.NewGuid() },
                     ultima with { TenantTecId = Guid.NewGuid() }, ultima with { TrabajadorId = _seleccion[0] } })
        {
            filas[^1] = otra;
            await Assert.ThrowsAsync<InvalidOperationException>(async () => await Generar(datos: _datos with { Asignados = filas }).FirstAsync());
        }
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await Generar(_plantilla with { Estado = EstadoConfiguracionPlantilla.Borrador }).FirstAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await Generar(_plantilla with { ContratoId = Guid.NewGuid() }).FirstAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await Generar(cambios: new() { [new(_nombre.Id, _seleccion[0])] = "Otro" }).FirstAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await Generar(cambios: new() { [new(_puesto.Id, Guid.NewGuid())] = "Otro" }).FirstAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await Generar(pdf: [1, 2, 3]).FirstAsync());
    }

    [Fact]
    public async Task La_tabla_no_mezcla_datos_de_empresa_con_filas_ni_deja_que_el_texto_invada_otro_campo()
    {
        var solapado = Campo(Fuente.EmpresaCif, 2, 20, 125);
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await Generar(_plantilla with { Campos = [solapado] }).SingleAsync());
        var corta = _plantilla.Tabla! with { Paso = 2, Columnas = [_nombre with { Alto = 2 }] };
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await Generar(_plantilla with { Tabla = corta }).SingleAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await Generar(cambios: new() { [new(_puesto.Id, _seleccion[0])] = new string('W', 120) }).SingleAsync());
    }

    [Fact]
    public async Task Una_columna_no_puede_invadir_la_fila_siguiente_ni_salir_del_PDF()
    {
        foreach (var campo in new[] { _puesto with { Y = 125 }, _puesto with { X = 10000 }, _puesto with { Y = double.NaN } })
        {
            var tabla = _plantilla.Tabla! with { Columnas = [_nombre, campo] };
            await Assert.ThrowsAsync<InvalidOperationException>(async () => await Generar(_plantilla with { Tabla = tabla }).FirstAsync());
        }
    }
}
