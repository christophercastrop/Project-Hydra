using AngleSharp.Dom;
using Bunit;
using CaeManager.Application.Centros;
using CaeManager.Application.Centros.Queries.ObtenerCentrosParaSelector;
using CaeManager.Application.Clientes.Queries.ObtenerClientesParaSelector;
using CaeManager.Application.Common;
using CaeManager.Application.Empresas.Queries.ObtenerCentrosConActividadDeEmpresa;
using CaeManager.Application.Empresas.Queries.ObtenerEmpresasParaSelector;
using CaeManager.Application.Plantillas.Commands.GenerarDocumentoIndividual;
using CaeManager.Application.Plantillas.Commands.GuardarElementosPlantilla;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Plantillas;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Features.Plantillas.Pages;
using FluentAssertions;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using PdfSharp.Drawing;
using PdfSharp.Pdf;
using Xunit;

namespace CaeManager.Web.Tests;

/// <summary>
/// El selector de Centro solo ofrece los del propietario elegido, y el panel del campo permite llevarlo a otra página del PDF.
/// </summary>
public partial class ConfigurarPlantillaEditorGen2Tests
{
    // --------------------------------------------------- Centro del propietario

    private static readonly Guid PropietarioA = Guid.NewGuid();
    private static readonly Guid PropietarioB = Guid.NewGuid();
    private static readonly Guid CentroDeA = Guid.NewGuid();
    private static readonly Guid CentroDeB = Guid.NewGuid();
    private static readonly Guid CentroDondeASubcontrata = Guid.NewGuid();

    private static IElement Selector(IRenderedComponent<ConfigurarPlantilla> cut, string etiqueta) =>
        cut.FindAll("select").Single(s => s.PreviousElementSibling?.TextContent.Trim() == etiqueta);

    private static IEnumerable<string> CentrosOfrecidos(IRenderedComponent<ConfigurarPlantilla> cut) =>
        Selector(cut, "Centro (opcional)").QuerySelectorAll("option").Skip(1).Select(o => o.TextContent.Trim());

    private IRenderedComponent<ConfigurarPlantilla> GeneracionCon(AmbitoAplicacion ambito, out MediatorFalso mediador)
    {
        var esEmpresa = ambito == AmbitoAplicacion.Empresa;
        CentroSelectorDto Centro(Guid id, string nombre, Guid propietario, Guid? contratista = null) => new(
            id, nombre, "Titular", "Montajes SL",
            ClienteEmpresarialId: esEmpresa ? Guid.NewGuid() : propietario,
            EmpresaId: esEmpresa ? propietario : Guid.NewGuid(),
            ContratistaPrincipalId: contratista);

        mediador = new MediatorFalso
        {
            Version = Result.Exito(Detalle(_versionId, estado: EstadoConfiguracionPlantilla.Confirmada, ambito: ambito)),
            Retener = p => p switch
            {
                ObtenerCentrosParaSelectorQuery => Task.FromResult<object>((IReadOnlyList<CentroSelectorDto>)
                [
                    Centro(CentroDeA, "Planta Norte", PropietarioA),
                    Centro(CentroDeB, "Planta Sur", PropietarioB),
                    Centro(CentroDondeASubcontrata, "Planta Este", Guid.NewGuid(), contratista: esEmpresa ? null : PropietarioA),
                ]),
                ObtenerClientesParaSelectorQuery => Task.FromResult<object>(
                    (IReadOnlyList<ClienteSelectorDto>)[new(PropietarioA, "A"), new(PropietarioB, "B")]),
                ObtenerEmpresasParaSelectorQuery => Task.FromResult<object>(
                    (IReadOnlyList<EmpresaSelectorDto>)[new(PropietarioA, "A"), new(PropietarioB, "B")]),
                ObtenerCentrosConActividadDeEmpresaQuery { EmpresaId: var empresa } => Task.FromResult<object>((IReadOnlyList<CentroConActividadDto>)
                    (empresa == PropietarioA ? [new(CentroDondeASubcontrata, "Planta Este", "Titular", 3)] : [])),
                GenerarDocumentoIndividualCommand => Task.FromResult<object>(
                    Result.Exito(new GenerarDocumentoIndividualResultadoDto(Guid.NewGuid(), Guid.NewGuid(), []))),
                _ => null
            }
        };
        return Renderizar(mediador);
    }

    [Theory]
    [InlineData(AmbitoAplicacion.Empresa, "Empresa", new[] { "Planta Norte — Montajes SL", "Planta Este — Montajes SL" })]
    [InlineData(AmbitoAplicacion.Cliente, "Cliente", new[] { "Planta Norte — Montajes SL", "Planta Este — Montajes SL" })]
    public async Task El_selector_de_Centro_solo_ofrece_los_del_propietario_elegido(
        AmbitoAplicacion ambito, string selectorPropietario, string[] deA)
    {
        var cut = GeneracionCon(ambito, out var mediador);

        CentrosOfrecidos(cut).Should().BeEmpty("sin propietario no hay de quién ofrecer Centros");
        cut.Markup.Should().Contain("Elige antes a quién pertenece el documento");

        await Selector(cut, selectorPropietario).ChangeAsync(new ChangeEventArgs { Value = PropietarioA.ToString() });
        CentrosOfrecidos(cut).Should().Equal(deA);
        cut.Markup.Should().NotContain("Elige antes a quién pertenece el documento");

        await Selector(cut, selectorPropietario).ChangeAsync(new ChangeEventArgs { Value = PropietarioB.ToString() });
        CentrosOfrecidos(cut).Should().Equal("Planta Sur — Montajes SL");
        mediador.Enviadas.OfType<ObtenerCentrosParaSelectorQuery>().Should().OnlyContain(q => q.ConContratistaPrincipal);
    }

    [Theory]
    [InlineData(AmbitoAplicacion.Empresa, "Empresa")]
    [InlineData(AmbitoAplicacion.Cliente, "Cliente")]
    public async Task Cambiar_de_propietario_vacia_el_Centro_y_no_se_envia_el_anterior(AmbitoAplicacion ambito, string selectorPropietario)
    {
        var cut = GeneracionCon(ambito, out var mediador);
        await Selector(cut, selectorPropietario).ChangeAsync(new ChangeEventArgs { Value = PropietarioA.ToString() });
        await Selector(cut, "Centro (opcional)").ChangeAsync(new ChangeEventArgs { Value = CentroDeA.ToString() });

        await Selector(cut, selectorPropietario).ChangeAsync(new ChangeEventArgs { Value = PropietarioB.ToString() });
        await Boton(cut, "Generar documento").ClickAsync(new MouseEventArgs());

        var enviado = mediador.Enviadas.OfType<GenerarDocumentoIndividualCommand>().Should().ContainSingle().Subject;
        enviado.OwnerId.Should().Be(PropietarioB);
        enviado.CentroId.Should().BeNull("el Centro elegido era del propietario anterior");
    }

    [Fact]
    public async Task Si_no_se_pueden_leer_los_Centros_donde_trabaja_la_Empresa_se_avisa_y_quedan_los_suyos()
    {
        var cut = GeneracionCon(AmbitoAplicacion.Empresa, out var mediador);
        var responder = mediador.Retener!;
        mediador.Retener = p => p is ObtenerCentrosConActividadDeEmpresaQuery
            ? Task.FromException<object>(new InvalidOperationException("fallo simulado"))
            : responder(p);

        await Selector(cut, "Empresa").ChangeAsync(new ChangeEventArgs { Value = PropietarioA.ToString() });

        CentrosOfrecidos(cut).Should().Equal("Planta Norte — Montajes SL");
        Toasts.Mensajes.Should().ContainSingle().Which.Tono.Should().Be(TonoToast.Error);
    }

    // --------------------------------------------------------- Página del campo

    /// <summary>PDF de dos páginas: la primera, la de siempre; la segunda, de 200 × 200 puntos.</summary>
    private sealed class AlmacenamientoDeDosPaginas : IFileStorageService
    {
        public Task<string> GuardarAsync(Stream contenido, string nombreArchivoOriginal, CancellationToken cancellationToken = default) =>
            Task.FromResult("blob-plantilla");

        public Task<Stream> AbrirAsync(string identificador, CancellationToken cancellationToken = default)
        {
            using var documento = new PdfDocument();
            documento.AddPage();
            var segunda = documento.AddPage();
            segunda.Width = XUnit.FromPoint(200);
            segunda.Height = XUnit.FromPoint(200);
            using var salida = new MemoryStream();
            documento.Save(salida);
            return Task.FromResult<Stream>(new MemoryStream(salida.ToArray()));
        }

        public Task EliminarAsync(string identificador, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    [Fact]
    public async Task Con_un_PDF_de_varias_paginas_el_campo_se_lleva_a_otra_se_pinta_en_ella_y_se_guarda()
    {
        var mediador = new MediatorFalso { Version = Result.Exito(Detalle(_versionId)) };
        Registrar(mediador);
        Services.AddScoped<IFileStorageService, AlmacenamientoDeDosPaginas>();
        var cut = Render<ConfigurarPlantilla>(p => p.Add(c => c.PlantillaDocumentoVersionId, _versionId));
        cut.WaitForAssertion(() => cut.FindAll(".editor-plantilla-pagina").Should().HaveCount(2));

        await CajaDe(cut, "Razón social").ClickAsync(new MouseEventArgs());
        cut.FindAll("label").Select(l => l.TextContent.Trim()).Should().Contain("Página");
        var pagina = Selector(cut, "Página");
        pagina.GetAttribute("value").Should().Be("1");
        pagina.QuerySelectorAll("option").Select(o => o.TextContent.Trim()).Should().Equal("Página 1 de 2", "Página 2 de 2");
        await pagina.ChangeAsync(new ChangeEventArgs { Value = "2" });

        var hojas = cut.FindAll(".editor-plantilla-pagina");
        hojas[0].QuerySelectorAll(".editor-plantilla-caja").Should().BeEmpty();
        hojas[1].QuerySelectorAll(".editor-plantilla-caja").Should().ContainSingle()
            .Which.GetAttribute("aria-pressed").Should().Be("true", "el campo movido sigue seleccionado");

        await Boton(cut, "Guardar cambios").ClickAsync(new MouseEventArgs());
        var guardado = mediador.Enviadas.OfType<GuardarElementosPlantillaCommand>().Should().ContainSingle()
            .Which.Elementos.Should().ContainSingle().Subject;
        guardado.Pagina.Should().Be(2);
        (guardado.X, guardado.Y).Should().Be((0d, 128d), "la caja de 200 puntos de ancho cabe entera en la página de 200 × 200");
    }

    [Fact]
    public async Task Con_un_PDF_de_una_pagina_no_se_ofrece_elegir_pagina()
    {
        var cut = Renderizar(new MediatorFalso { Version = Result.Exito(Detalle(_versionId)) });

        await CajaDe(cut, "Razón social").ClickAsync(new MouseEventArgs());

        cut.FindAll("label").Select(l => l.TextContent.Trim()).Should().Contain("Etiqueta").And.NotContain("Página");
    }

    // ------------------------------------------------- Posición y tamaño sin puntero

    private static IElement Medida(IRenderedComponent<ConfigurarPlantilla> cut, string etiqueta) =>
        cut.Find("#" + cut.FindAll(".editor-plantilla-medidas label").Single(l => l.TextContent.Trim() == etiqueta).GetAttribute("for"));

    [Fact]
    public async Task La_caja_se_mueve_y_cambia_de_tamano_escribiendo_y_se_guarda()
    {
        var mediador = new MediatorFalso { Version = Result.Exito(Detalle(_versionId)) };
        var cut = Renderizar(mediador);
        await CajaDe(cut, "Razón social").ClickAsync(new MouseEventArgs());

        foreach (var (etiqueta, valor) in new[] { ("Desde la izquierda", "31.5"), ("Desde arriba", "42"), ("Ancho", "120"), ("Alto", "18") })
            await Medida(cut, etiqueta).ChangeAsync(new ChangeEventArgs { Value = valor });

        CajaDe(cut, "Razón social").GetAttribute("style").Should().Be("left:31.5px;top:42px;width:120px;height:18px");
        CajaDe(cut, "Razón social").GetAttribute("aria-pressed").Should().Be("true");
        await cut.SalirYComprobarQuePreguntaAsync(Navegacion);
        await Boton(cut, "Guardar cambios").ClickAsync(new MouseEventArgs());
        var guardado = mediador.Enviadas.OfType<GuardarElementosPlantillaCommand>().Should().ContainSingle()
            .Which.Elementos.Should().ContainSingle().Subject;
        (guardado.X, guardado.Y, guardado.Ancho, guardado.Alto).Should().Be((31.5, 42d, 120d, 18d));
    }

    /// <summary>La hoja de la segunda página mide 200 × 200 y la caja llega a ella en X = 0 y con 200 de ancho.</summary>
    [Theory]
    [InlineData("Desde arriba", "9999", "178")]
    [InlineData("Alto", "9999", "72")]
    [InlineData("Desde arriba", "-5", "0")]
    [InlineData("Ancho", "1", "15")]
    [InlineData("Alto", "1", "12")]
    [InlineData("Ancho", "", "200")]
    [InlineData("Ancho", "NaN", "200")]
    public async Task Un_valor_fuera_de_la_hoja_o_no_numerico_se_ajusta_y_el_campo_lo_muestra(string etiqueta, string valor, string queda)
    {
        var mediador = new MediatorFalso { Version = Result.Exito(Detalle(_versionId)) };
        Registrar(mediador);
        Services.AddScoped<IFileStorageService, AlmacenamientoDeDosPaginas>();
        var cut = Render<ConfigurarPlantilla>(p => p.Add(c => c.PlantillaDocumentoVersionId, _versionId));
        cut.WaitForAssertion(() => cut.FindAll(".editor-plantilla-pagina").Should().HaveCount(2));
        await CajaDe(cut, "Razón social").ClickAsync(new MouseEventArgs());
        await Selector(cut, "Página").ChangeAsync(new ChangeEventArgs { Value = "2" });

        await Medida(cut, etiqueta).ChangeAsync(new ChangeEventArgs { Value = valor });

        Medida(cut, etiqueta).GetAttribute("value").Should().Be(queda);
    }
}
