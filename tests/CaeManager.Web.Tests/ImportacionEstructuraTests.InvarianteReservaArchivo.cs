using Bunit;
using CaeManager.Application.Common;
using CaeManager.Application.Importacion.Commands.EjecutarImportacionMaestra;
using CaeManager.Application.Importacion.Maestra;
using CaeManager.Application.Importacion.Queries;
using CaeManager.Domain.Common;
using FluentAssertions;
using Xunit;

namespace CaeManager.Web.Tests;

/// <summary>
/// Invariante de reserva del .xlsx retenido en el Importador de estructura (<see cref="InvarianteReservaArchivoRetenido"/>):
/// cada salida del archivo —sustituirlo por otro válido, por uno rechazado por extensión o por tamaño, o sin hueco; llegar a
/// la vista previa; cancelar el análisis y desmontar; desmontar con el archivo retenido; un análisis que falla por un motivo
/// ajeno al archivo— deja la reserva devuelta, y al llamar a la vista previa y a la escritura no queda retenida ninguna.
/// La reserva dura mientras un análisis en vuelo usa el contenido (el parseo no observa la cancelación): se comprueba con el
/// análisis retenido y soltado.
/// </summary>
public partial class ImportacionEstructuraTests
{
    [Fact]
    public async Task Invariante_sustituir_el_archivo_por_otro_valido_deja_retenido_solo_el_nuevo()
    {
        var (cut, _) = Renderizar();

        await InvarianteReservaArchivoRetenido.ComprobarSalidaAsync(
            _presupuesto, "sustituir el .xlsx por otro válido",
            () => Subir(cut, tamano: 1000), 1000,
            () => Subir(cut, "otra.xlsx", tamano: 300), quedaEsperado: 300);

        await DisposeComponentsAsync();
        _presupuesto.Reservado.Should().Be(0);
    }

    [Fact]
    public async Task Invariante_sustituir_el_archivo_por_uno_con_otra_extension_deja_cero()
    {
        var (cut, _) = Renderizar();

        await InvarianteReservaArchivoRetenido.ComprobarSalidaAsync(
            _presupuesto, "sustituir el .xlsx por un archivo que no es .xlsx",
            () => Subir(cut, tamano: 1000), 1000,
            () => Subir(cut, "otro.pdf", tamano: 300));

        await DisposeComponentsAsync();
    }

    [Fact]
    public async Task Invariante_sustituir_el_archivo_por_uno_por_encima_del_maximo_deja_cero()
    {
        var (cut, _) = Renderizar();

        await InvarianteReservaArchivoRetenido.ComprobarSalidaAsync(
            _presupuesto, "sustituir el .xlsx por uno por encima del máximo",
            () => Subir(cut, tamano: 1000), 1000,
            () => Subir(cut, "enorme.xlsx", tamano: LimitesArchivoSubido.TamanoMaximoBytes + 1L));

        await DisposeComponentsAsync();
    }

    [Fact]
    public async Task Invariante_sustituir_el_archivo_sin_hueco_para_el_nuevo_deja_solo_lo_ajeno()
    {
        var (cut, _) = Renderizar();
        var ajeno = _presupuesto.Maximo - 2 * 1000;
        ReservaMemoriaDocumentos? ocupado = null;

        try
        {
            await InvarianteReservaArchivoRetenido.ComprobarSalidaAsync(
                _presupuesto, "sustituir el .xlsx cuando el presupuesto no da para el nuevo",
                () => Subir(cut, tamano: 1000), 1000,
                async () =>
                {
                    // El nuevo reserva cuatro veces su tamaño: no cabe ni con el anterior suelto.
                    ocupado = await _presupuesto.ReservarAsync(ajeno);
                    await Subir(cut, "otra.xlsx", tamano: 1000);
                },
                quedaEsperado: ajeno);
        }
        finally
        {
            ocupado?.Dispose();
        }

        await DisposeComponentsAsync();
        _presupuesto.Reservado.Should().Be(0);
    }

    [Fact]
    public async Task Invariante_desmontar_la_pagina_con_el_archivo_retenido_deja_cero()
    {
        var (cut, _) = Renderizar();

        await InvarianteReservaArchivoRetenido.ComprobarSalidaAsync(
            _presupuesto, "desmontar la página con el .xlsx retenido",
            () => Subir(cut, tamano: 1000), 1000,
            () => DisposeComponentsAsync());
    }

    [Fact]
    public async Task Invariante_llegar_a_la_vista_previa_y_confirmar_llaman_a_los_Commands_sin_reserva_del_archivo()
    {
        var enLaPrevia = new InvarianteReservaArchivoRetenido.RetenidoEnLaLlamada(_presupuesto);
        var enLaEscritura = new InvarianteReservaArchivoRetenido.RetenidoEnLaLlamada(_presupuesto);
        var servidor = new Servidor
        {
            RetenerPrevia = () =>
            {
                enLaPrevia.Observar();
                return Task.CompletedTask;
            },
            RetenerEscritura = () =>
            {
                enLaEscritura.Observar();
                return Task.CompletedTask;
            }
        };
        var (cut, _) = Renderizar(servidor);

        await InvarianteReservaArchivoRetenido.ComprobarSalidaAsync(
            _presupuesto, "analizar el archivo y llegar a la vista previa",
            () => Subir(cut, tamano: 1000), 1000,
            async () =>
            {
                await Pulsar(Primario(cut));
                Fase(cut).Should().Be("Validacion");
                await Pulsar(Primario(cut));
                Fase(cut).Should().Be("VistaPrevia");
            });

        enLaPrevia.DebeSerCero(nameof(PrevisualizarImportacionMaestraCommand));

        await Pulsar(Primario(cut));
        Fase(cut).Should().Be("Informe");
        enLaEscritura.DebeSerCero(nameof(EjecutarImportacionMaestraCommand));
        _presupuesto.Reservado.Should().Be(0);
    }

    [Fact]
    public async Task Invariante_cancelar_el_analisis_y_desmontar_devuelve_la_reserva_cuando_el_analisis_deja_de_usar_el_contenido()
    {
        var puerta = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var (cut, _) = Renderizar(new Servidor { RetenerAnalisis = () => puerta.Task });

        try
        {
            await InvarianteReservaArchivoRetenido.ComprobarSalidaAsync(
                _presupuesto, "cancelar el análisis y desmontar la página",
                () => Subir(cut, tamano: 1000), 1000,
                async () =>
                {
                    var analisis = Pulsar(Primario(cut));
                    Fase(cut).Should().Be("Analizando");

                    await Pulsar(Boton(cut, "Cancelar análisis"));
                    await DisposeComponentsAsync();

                    // El parseo sigue usando el contenido: mientras tanto la reserva sigue viva, a propósito.
                    _presupuesto.Reservado.Should().Be(1000, "el análisis en vuelo todavía usa el contenido");

                    puerta.TrySetResult();
                    await analisis.WaitAsync(TimeSpan.FromSeconds(10));
                });
        }
        finally
        {
            puerta.TrySetResult();
        }
    }

    [Fact]
    public async Task Invariante_un_analisis_que_falla_por_un_motivo_ajeno_al_archivo_lo_conserva_y_desmontar_lo_libera()
    {
        var servidor = new Servidor
        {
            RespuestaAnalisis = Result.Fallo<PlanImportacionMaestraDto>(Error.Crear("Importacion.Prueba", "Fallo de prueba que no es del archivo."))
        };
        var (cut, _) = Renderizar(servidor);

        await InvarianteReservaArchivoRetenido.ComprobarSalidaAsync(
            _presupuesto, "un análisis que falla por un motivo ajeno al archivo",
            () => Subir(cut, tamano: 1000), 1000,
            async () =>
            {
                await Pulsar(Primario(cut));

                // El análisis se ejecutó de verdad (un clic sin efecto también dejaría 1000 retenidos) y la página volvió a la
                // subida con el archivo a mano para reintentar.
                servidor.De<AnalizarPlantillaMaestraQuery>().Should().ContainSingle("el clic tiene que lanzar el análisis");
                Fase(cut).Should().Be("Subir");
                cut.FindAll("[data-testid='est-archivo-listo']").Should().ContainSingle("el archivo sigue elegido");
                Primario(cut).HasAttribute("disabled").Should().BeFalse("se puede reintentar sin volver a subirlo");
            },
            // El archivo sigue retenido para reintentar sin volver a subirlo: es deliberado y lo suelta la salida siguiente.
            quedaEsperado: 1000);

        await DisposeComponentsAsync();
        _presupuesto.Reservado.Should().Be(0, "desmontar la página suelta el archivo que se conservó para reintentar");
    }
}
