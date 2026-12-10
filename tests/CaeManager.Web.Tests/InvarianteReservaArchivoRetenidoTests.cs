using CaeManager.Application.Common;
using FluentAssertions;
using Xunit;

namespace CaeManager.Web.Tests;

/// <summary>
/// El instrumento de <see cref="InvarianteReservaArchivoRetenido"/> tiene que poder fallar: una página que no devuelve la
/// reserva, una que nunca retiene o un Command llamado con la reserva viva se tienen que ver, y una que cumple tiene que
/// pasar. Sin esto, el invariante de cada página podría pasar en vacío.
/// </summary>
public class InvarianteReservaArchivoRetenidoTests
{
    private readonly PresupuestoMemoriaDocumentos _presupuesto = InvarianteReservaArchivoRetenido.NuevoPresupuesto();

    /// <summary>Una «página» mínima: retiene una reserva al elegir y la devuelve (o no) al salir.</summary>
    private sealed class PaginaDeJuguete(PresupuestoMemoriaDocumentos presupuesto)
    {
        private ReservaMemoriaDocumentos? _reserva;

        public async Task ElegirAsync(long bytes) => _reserva = await presupuesto.ReservarAsync(bytes);

        public void SalirLiberando()
        {
            _reserva?.Dispose();
            _reserva = null;
        }

        public void SalirOlvidando() => _reserva = null;
    }

    [Fact]
    public async Task Una_salida_que_devuelve_la_reserva_pasa()
    {
        var pagina = new PaginaDeJuguete(_presupuesto);

        await InvarianteReservaArchivoRetenido.ComprobarSalidaAsync(
            _presupuesto, "desmontar", () => pagina.ElegirAsync(500), 500, () => { pagina.SalirLiberando(); return Task.CompletedTask; });
    }

    [Fact]
    public async Task Una_salida_que_sustituye_pasa_si_queda_solo_el_archivo_nuevo()
    {
        var pagina = new PaginaDeJuguete(_presupuesto);

        await InvarianteReservaArchivoRetenido.ComprobarSalidaAsync(
            _presupuesto, "sustituir", () => pagina.ElegirAsync(500), 500,
            async () =>
            {
                pagina.SalirLiberando();
                await pagina.ElegirAsync(300);
            },
            quedaEsperado: 300);
    }

    [Fact]
    public async Task Una_salida_que_olvida_la_reserva_hace_fallar_el_invariante()
    {
        var pagina = new PaginaDeJuguete(_presupuesto);

        var comprobacion = () => InvarianteReservaArchivoRetenido.ComprobarSalidaAsync(
            _presupuesto, "descartar", () => pagina.ElegirAsync(500), 500, () => { pagina.SalirOlvidando(); return Task.CompletedTask; });

        await comprobacion.Should().ThrowAsync<Exception>().WithMessage("*descartar*");
    }

    [Fact]
    public async Task Una_pagina_que_nunca_retiene_hace_fallar_la_precondicion_en_vez_de_pasar_en_vacio()
    {
        var comprobacion = () => InvarianteReservaArchivoRetenido.ComprobarSalidaAsync(
            _presupuesto, "desmontar", () => Task.CompletedTask, 500, () => Task.CompletedTask);

        await comprobacion.Should().ThrowAsync<Exception>().WithMessage("*pasaría en vacío*");
    }

    [Fact]
    public async Task Sin_retenido_esperado_positivo_no_hay_nada_que_observar()
    {
        var comprobacion = () => InvarianteReservaArchivoRetenido.ComprobarSalidaAsync(
            _presupuesto, "desmontar", () => Task.CompletedTask, 0, () => Task.CompletedTask);

        await comprobacion.Should().ThrowAsync<Exception>().WithMessage("*sin un archivo retenido*");
    }

    [Fact]
    public async Task Un_Command_llamado_con_la_reserva_viva_hace_fallar_el_invariante()
    {
        var observador = new InvarianteReservaArchivoRetenido.RetenidoEnLaLlamada(_presupuesto);
        using var reserva = await _presupuesto.ReservarAsync(500);

        observador.Observar();

        var afirmacion = () => observador.DebeSerCero("CrearAlgo");
        afirmacion.Should().Throw<Exception>().WithMessage("*CrearAlgo*");
    }

    [Fact]
    public void Un_Command_llamado_sin_reserva_pasa_y_sin_llamada_no_pasa_en_vacio()
    {
        var observador = new InvarianteReservaArchivoRetenido.RetenidoEnLaLlamada(_presupuesto);

        var sinLlamada = () => observador.DebeSerCero("CrearAlgo");
        sinLlamada.Should().Throw<Exception>().WithMessage("*sin llamada*");

        observador.Observar();
        observador.DebeSerCero("CrearAlgo");
    }

    [Fact]
    public async Task Un_Command_que_guarda_el_contenido_reservado_pasa_solo_con_la_reserva_exacta_del_archivo()
    {
        var observador = new InvarianteReservaArchivoRetenido.RetenidoEnLaLlamada(_presupuesto);

        var sinLlamada = () => observador.DebeSerSoloElArchivo("Publicar", 500);
        sinLlamada.Should().Throw<Exception>().WithMessage("*sin llamada*");

        using (await _presupuesto.ReservarAsync(500))
            observador.Observar();
        observador.DebeSerSoloElArchivo("Publicar", 500);

        // Sin la reserva del archivo falla, y con otra además de ella también.
        var sinReserva = new InvarianteReservaArchivoRetenido.RetenidoEnLaLlamada(_presupuesto);
        sinReserva.Observar();
        var soltada = () => sinReserva.DebeSerSoloElArchivo("Publicar", 500);
        soltada.Should().Throw<Exception>().WithMessage("*Publicar*");

        var conOtra = new InvarianteReservaArchivoRetenido.RetenidoEnLaLlamada(_presupuesto);
        using (await _presupuesto.ReservarAsync(600))
            conOtra.Observar();
        var deMas = () => conOtra.DebeSerSoloElArchivo("Publicar", 500);
        deMas.Should().Throw<Exception>().WithMessage("*Publicar*");
    }
}
