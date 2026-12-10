using Bunit;
using CaeManager.Application.Common;
using CaeManager.Application.Plantillas.Commands.CrearPlantillaDocumento;
using CaeManager.Application.Plantillas.Queries.ObtenerPlantillaDocumentoVersion;
using CaeManager.Domain.Common;
using CaeManager.Web.Features.Plantillas.Pages;
using FluentAssertions;
using Xunit;

namespace CaeManager.Web.Tests;

/// <summary>
/// Invariante de reserva del PDF retenido en el alta de una plantilla (<see cref="InvarianteReservaArchivoRetenido"/>): cada
/// salida del archivo —sustituirlo por otro válido, por uno ilegible, por uno pasado de tamaño o sin hueco; abrir una versión
/// existente; desmontar la página con el archivo retenido o con su lectura en vuelo; y publicar (Crear), con éxito o
/// fallido— deja la reserva del PDF devuelta, y al llamar a <c>CrearPlantillaDocumentoCommand</c> no queda retenida ninguna.
/// </summary>
public partial class ConfigurarPlantillaEditorGen2Tests
{
    private static long LongitudPdfDelAlta => PdfDeUnaPagina().Length;

    private static Task PulsarCrearAsync(IRenderedComponent<ConfigurarPlantilla> cut) =>
        Boton(cut, "Crear y configurar campos").ClickAsync(new Microsoft.AspNetCore.Components.Web.MouseEventArgs());

    [Fact]
    public async Task Invariante_sustituir_el_PDF_por_otro_valido_deja_retenido_solo_el_nuevo()
    {
        var cut = RenderizarAlta(new MediatorFalso());
        var longitud = LongitudPdfDelAlta;

        await InvarianteReservaArchivoRetenido.ComprobarSalidaAsync(
            _presupuesto, "sustituir el PDF por otro válido",
            () => ElegirArchivoAsync(cut, Pdf("uno.pdf")), longitud,
            () => ElegirArchivoAsync(cut, Pdf("dos.pdf")), quedaEsperado: longitud);

        Campo<string?>(cut, "_nombreArchivoSeleccionado").Should().Be("dos.pdf");
        await cut.Instance.DisposeAsync();
        _presupuesto.Reservado.Should().Be(0);
    }

    [Fact]
    public async Task Invariante_sustituir_el_PDF_por_uno_ilegible_deja_cero()
    {
        var cut = RenderizarAlta(new MediatorFalso());

        await InvarianteReservaArchivoRetenido.ComprobarSalidaAsync(
            _presupuesto, "sustituir el PDF por uno que no cuadra con lo declarado",
            () => ElegirArchivoAsync(cut, Pdf("uno.pdf")), LongitudPdfDelAlta,
            () => ElegirArchivoAsync(cut, new ArchivoNavegadorFalso("raro.pdf", PdfDeUnaPagina()) { TamanoDeclarado = 50 }));

        Campo<byte[]?>(cut, "_archivoSeleccionado").Should().BeNull();
        await cut.Instance.DisposeAsync();
    }

    [Fact]
    public async Task Invariante_sustituir_el_PDF_por_uno_por_encima_del_maximo_deja_cero()
    {
        var cut = RenderizarAlta(new MediatorFalso());

        await InvarianteReservaArchivoRetenido.ComprobarSalidaAsync(
            _presupuesto, "sustituir el PDF por uno por encima del máximo",
            () => ElegirArchivoAsync(cut, Pdf("uno.pdf")), LongitudPdfDelAlta,
            () => ElegirArchivoAsync(cut, new ArchivoNavegadorFalso("enorme.pdf", PdfDeUnaPagina())
            {
                TamanoDeclarado = LimitesArchivoSubido.TamanoMaximoBytes + 1L
            }));

        await cut.Instance.DisposeAsync();
    }

    [Fact]
    public async Task Invariante_sustituir_el_PDF_sin_hueco_para_el_nuevo_deja_solo_lo_ajeno()
    {
        var cut = RenderizarAlta(new MediatorFalso());
        var longitud = LongitudPdfDelAlta;
        var ajeno = _presupuesto.Maximo - 2 * longitud;
        ReservaMemoriaDocumentos? ocupado = null;

        try
        {
            await InvarianteReservaArchivoRetenido.ComprobarSalidaAsync(
                _presupuesto, "sustituir el PDF cuando el presupuesto no da para el nuevo",
                () => ElegirArchivoAsync(cut, Pdf("uno.pdf")), longitud,
                async () =>
                {
                    // Otra operación se queda con casi todo: el nuevo (cuatro veces su longitud) no cabe ni con el anterior suelto.
                    ocupado = await _presupuesto.ReservarAsync(ajeno);
                    await ElegirArchivoAsync(cut, Pdf("dos.pdf"));
                },
                quedaEsperado: ajeno);
        }
        finally
        {
            ocupado?.Dispose();
        }

        await cut.Instance.DisposeAsync();
        _presupuesto.Reservado.Should().Be(0);
    }

    [Fact]
    public async Task Invariante_desmontar_la_pagina_con_el_PDF_retenido_deja_cero()
    {
        var cut = RenderizarAlta(new MediatorFalso());

        await InvarianteReservaArchivoRetenido.ComprobarSalidaAsync(
            _presupuesto, "desmontar la página con el PDF retenido",
            () => ElegirArchivoAsync(cut, Pdf()), LongitudPdfDelAlta,
            async () => await cut.Instance.DisposeAsync());
    }

    [Fact]
    public async Task Invariante_desmontar_la_pagina_con_la_lectura_en_vuelo_deja_cero()
    {
        var cut = RenderizarAlta(new MediatorFalso());
        var retener = new TaskCompletionSource();
        Task? lenta = null;

        try
        {
            await InvarianteReservaArchivoRetenido.ComprobarSalidaAsync(
                _presupuesto, "desmontar la página con la lectura del PDF en vuelo",
                () =>
                {
                    lenta = ElegirArchivoAsync(cut, new ArchivoNavegadorFalso("lenta.pdf", PdfDeUnaPagina()) { Retener = retener });
                    return Task.CompletedTask;
                },
                4 * LongitudPdfDelAlta,
                async () =>
                {
                    await cut.Instance.DisposeAsync();

                    // La puerta del flujo sigue CERRADA: la lectura solo puede terminar si la página le pasó su token
                    // (_ciclo.Token) y el desmontaje lo canceló. Con plazo: si no lo hizo, el test falla en vez de colgarse.
                    await lenta!.WaitAsync(TimeSpan.FromSeconds(10));
                });
        }
        finally
        {
            // Solo ahora se abre la puerta: abrirla antes dejaría que la lectura tardía terminara sola y se descartara.
            retener.TrySetResult();
        }
    }

    [Fact]
    public async Task Invariante_abrir_una_version_existente_suelta_el_PDF_elegido_en_el_alta()
    {
        // Una carga que falla (no una ausencia, que pintaría FichaNoEncontrada y pide ITenantActual): sin páginas del editor.
        var mediador = new MediatorFalso
        {
            Version = Result.Fallo<PlantillaDocumentoVersionDetalleDto>(Error.Crear("Plantilla.Prueba", "Fallo de prueba que no es una ausencia."))
        };
        var cut = RenderizarAlta(mediador);

        await InvarianteReservaArchivoRetenido.ComprobarSalidaAsync(
            _presupuesto, "abrir una versión existente con un PDF elegido en el alta",
            () => ElegirArchivoAsync(cut, Pdf()), LongitudPdfDelAlta,
            () =>
            {
                // El editor no monta páginas y lo único reservado sería el PDF del alta.
                cut.Render(p => p.Add(c => c.PlantillaDocumentoVersionId, _versionId));
                cut.WaitForAssertion(() => mediador.Veces<ObtenerPlantillaDocumentoVersionQuery>().Should().Be(1));
                return Task.CompletedTask;
            });

        Campo<byte[]?>(cut, "_archivoSeleccionado").Should().BeNull();
        await cut.Instance.DisposeAsync();
    }

    [Fact]
    public async Task Invariante_crear_la_plantilla_llama_al_Command_sin_reserva_del_PDF_y_no_deja_retenido_el_archivo()
    {
        var observado = new InvarianteReservaArchivoRetenido.RetenidoEnLaLlamada(_presupuesto);
        var mediador = new MediatorFalso
        {
            Retener = p =>
            {
                if (p is not CrearPlantillaDocumentoCommand) return null;
                observado.Observar();
                return Task.FromResult<object>(Creada());
            }
        };
        var cut = RenderizarAlta(mediador);

        await InvarianteReservaArchivoRetenido.ComprobarSalidaAsync(
            _presupuesto, "crear la plantilla",
            async () =>
            {
                await ElegirArchivoAsync(cut, Pdf());
                CompletarAlta(cut);
            },
            LongitudPdfDelAlta,
            () => PulsarCrearAsync(cut),
            // Lo único que queda son las páginas del editor recién abierto: el PDF del alta ya vive en el servidor.
            quedaEsperado: 4 * sizeof(char));

        observado.DebeSerCero(nameof(CrearPlantillaDocumentoCommand));
        Campo<byte[]?>(cut, "_archivoSeleccionado").Should().BeNull();
        await cut.Instance.DisposeAsync();
        _presupuesto.Reservado.Should().Be(0);
    }

    [Fact]
    public async Task Invariante_crear_la_plantilla_que_falla_llama_al_Command_sin_reserva_y_vuelve_a_retener_solo_una_vez()
    {
        var observado = new InvarianteReservaArchivoRetenido.RetenidoEnLaLlamada(_presupuesto);
        var mediador = new MediatorFalso
        {
            Retener = p =>
            {
                if (p is not CrearPlantillaDocumentoCommand) return null;
                observado.Observar();
                return Task.FromResult<object>(Result.Fallo<CrearPlantillaDocumentoResultadoDto>(Error.Crear("Plantilla.Prueba", "Fallo de prueba.")));
            }
        };
        var cut = RenderizarAlta(mediador);
        var longitud = LongitudPdfDelAlta;

        await InvarianteReservaArchivoRetenido.ComprobarSalidaAsync(
            _presupuesto, "crear la plantilla y que el servidor la rechace",
            async () =>
            {
                await ElegirArchivoAsync(cut, Pdf());
                CompletarAlta(cut);
            },
            longitud,
            () => PulsarCrearAsync(cut),
            // El PDF vuelve a retenerse (el formulario sigue ofreciendo Crear), pero una sola vez.
            quedaEsperado: longitud);

        observado.DebeSerCero(nameof(CrearPlantillaDocumentoCommand));
        await cut.Instance.DisposeAsync();
        _presupuesto.Reservado.Should().Be(0, "desmontar la página tras el intento fallido suelta el PDF que volvió a retenerse");
    }
}
