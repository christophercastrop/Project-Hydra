using CaeManager.Domain.BandejaSalida;
using FluentAssertions;
using Xunit;

namespace CaeManager.Domain.Tests.BandejaSalida;

public class EventoBandejaSalidaTests
{
    private static readonly DateTime Ahora = new(2026, 12, 2, 10, 0, 0, DateTimeKind.Utc);
    private static readonly TimeSpan Plazo = TimeSpan.FromMinutes(5);

    private static EventoBandejaSalida Nuevo(string clave = "clave") =>
        EventoBandejaSalida.Registrar("Inbound.Prueba", 1, Guid.NewGuid(), """{"ContratoAccesoId":"x"}""", clave, Ahora);

    [Fact]
    public void Registrar_lo_deja_pendiente_y_reclamable_desde_que_ocurre()
    {
        var evento = Nuevo();

        evento.Estado.Should().Be(EstadoEventoBandejaSalida.Pendiente);
        evento.Intentos.Should().Be(0);
        evento.SiguienteIntentoEnUtc.Should().Be(Ahora);
        evento.ReclamadoHastaUtc.Should().BeNull();
        evento.DespachadoEnUtc.Should().BeNull();
        evento.UltimoError.Should().BeNull();
        evento.EsReclamableEn(Ahora).Should().BeTrue();
        evento.EsReclamableEn(Ahora.AddTicks(-1)).Should().BeFalse("no antes de su siguiente intento");
    }

    [Theory]
    [InlineData("", (short)1, "{}", "k")]
    [InlineData("   ", (short)1, "{}", "k")]
    [InlineData("Inbound.Prueba", (short)0, "{}", "k")]
    [InlineData("Inbound.Prueba", (short)-1, "{}", "k")]
    [InlineData("Inbound.Prueba", (short)1, "[]", "k")]
    [InlineData("Inbound.Prueba", (short)1, "\"texto\"", "k")]
    [InlineData("Inbound.Prueba", (short)1, "no es json", "k")]
    [InlineData("Inbound.Prueba", (short)1, "", "k")]
    [InlineData("Inbound.Prueba", (short)1, "{}", "")]
    [InlineData("Inbound.Prueba", (short)1, "{}", "  ")]
    public void Registrar_rechaza_lo_que_rechazan_los_CHECK(string tipo, short version, string payload, string clave)
    {
        var registrar = () => EventoBandejaSalida.Registrar(tipo, version, Guid.NewGuid(), payload, clave, Ahora);

        registrar.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Registrar_rechaza_agregado_vacio_y_textos_mas_largos_que_su_columna()
    {
        FluentActions.Invoking(() => EventoBandejaSalida.Registrar("Inbound.Prueba", 1, Guid.Empty, "{}", "k", Ahora))
            .Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => EventoBandejaSalida.Registrar(
                new string('t', EventoBandejaSalida.LongitudMaximaTipo + 1), 1, Guid.NewGuid(), "{}", "k", Ahora))
            .Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => EventoBandejaSalida.Registrar(
                "Inbound.Prueba", 1, Guid.NewGuid(), "{}", new string('k', EventoBandejaSalida.LongitudMaximaClaveIdempotencia + 1), Ahora))
            .Should().Throw<ArgumentException>();

        EventoBandejaSalida.Registrar(new string('t', EventoBandejaSalida.LongitudMaximaTipo), 1, Guid.NewGuid(), "{}",
            new string('k', EventoBandejaSalida.LongitudMaximaClaveIdempotencia), Ahora).Should().NotBeNull("el límite cabe");
    }

    [Fact]
    public void Un_reclamo_vigente_lo_aparta_y_uno_vencido_deja_volver_a_reclamarlo()
    {
        var evento = Nuevo();

        evento.Reclamar(Ahora, Plazo);

        evento.ReclamadoHastaUtc.Should().Be(Ahora + Plazo);
        evento.EsReclamableEn(Ahora + Plazo - TimeSpan.FromTicks(1)).Should().BeFalse();
        FluentActions.Invoking(() => evento.Reclamar(Ahora.AddMinutes(1), Plazo)).Should().Throw<InvalidOperationException>();

        evento.EsReclamableEn(Ahora + Plazo).Should().BeTrue("el reclamo vencido no protege nada");
        evento.Reclamar(Ahora + Plazo, Plazo);
        evento.ReclamadoHastaUtc.Should().Be(Ahora + Plazo + Plazo);
    }

    [Fact]
    public void Reclamar_exige_un_plazo_positivo()
    {
        FluentActions.Invoking(() => Nuevo().Reclamar(Ahora, TimeSpan.Zero)).Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void Despachar_fija_la_fecha_y_libera_el_reclamo_y_solo_desde_pendiente()
    {
        var evento = Nuevo();
        evento.Reclamar(Ahora, Plazo);

        evento.MarcarDespachado(Ahora.AddSeconds(3));

        evento.Estado.Should().Be(EstadoEventoBandejaSalida.Despachado);
        evento.DespachadoEnUtc.Should().Be(Ahora.AddSeconds(3), "CHECK: Despachado si y solo si DespachadoEnUtc");
        evento.ReclamadoHastaUtc.Should().BeNull();
        evento.EsReclamableEn(Ahora.AddDays(1)).Should().BeFalse();
        FluentActions.Invoking(() => evento.MarcarDespachado(Ahora)).Should().Throw<InvalidOperationException>();
        FluentActions.Invoking(() => evento.RegistrarFallo("X", Ahora)).Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void Cada_fallo_gasta_un_intento_libera_el_reclamo_y_espera_el_doble_hasta_Fallido()
    {
        var evento = Nuevo();
        var esperas = new List<TimeSpan>();

        for (var intento = 1; intento < EventoBandejaSalida.MaximoIntentos; intento++)
        {
            evento.Reclamar(evento.SiguienteIntentoEnUtc, Plazo);
            var momento = evento.SiguienteIntentoEnUtc.AddSeconds(1);
            evento.RegistrarFallo("Suscriptor A: InvalidOperationException", momento);

            evento.Intentos.Should().Be(intento);
            evento.Estado.Should().Be(EstadoEventoBandejaSalida.Pendiente);
            evento.ReclamadoHastaUtc.Should().BeNull();
            evento.DespachadoEnUtc.Should().BeNull("un fallo no toca la fecha de despacho");
            esperas.Add(evento.SiguienteIntentoEnUtc - momento);
        }

        esperas.Should().Equal(TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(4), TimeSpan.FromMinutes(8), TimeSpan.FromMinutes(16));

        evento.RegistrarFallo("Suscriptor A: InvalidOperationException", Ahora.AddDays(1));

        evento.Intentos.Should().Be(EventoBandejaSalida.MaximoIntentos);
        evento.Estado.Should().Be(EstadoEventoBandejaSalida.Fallido);
        evento.DespachadoEnUtc.Should().BeNull();
        evento.EsReclamableEn(Ahora.AddYears(1)).Should().BeFalse("un Fallido se queda en la tabla, fuera del despacho");
    }

    [Fact]
    public void Sin_suscriptor_se_aplaza_sin_gastar_intento_y_espera_cada_vez_mas_hasta_una_hora()
    {
        var evento = Nuevo();
        var esperas = new List<TimeSpan>();
        var momento = Ahora.AddSeconds(5);

        for (var vuelta = 0; vuelta < 8; vuelta++)
        {
            evento.Reclamar(momento, Plazo);
            evento.AplazarPorFaltaDeSuscriptor(momento);

            evento.Estado.Should().Be(EstadoEventoBandejaSalida.Pendiente);
            evento.Intentos.Should().Be(0);
            evento.ReclamadoHastaUtc.Should().BeNull("se suelta para que lo tome otra versión");
            evento.DespachadoEnUtc.Should().BeNull();
            evento.AplazadoSinSuscriptor.Should().BeTrue();
            evento.EsReclamableEn(momento).Should().BeFalse("si no hubiera espera, daría vueltas sin pausa");
            esperas.Add(evento.SiguienteIntentoEnUtc - momento);
            momento = evento.SiguienteIntentoEnUtc;
        }

        esperas.Should().BeInAscendingOrder();
        esperas[0].Should().Be(EventoBandejaSalida.EsperaBaseTrasFallo);
        esperas[^1].Should().Be(EventoBandejaSalida.EsperaMaximaTrasFallo);
    }

    [Fact]
    public void Un_aplazado_agota_el_plazo_en_Fallido_y_nunca_en_Despachado()
    {
        var limite = Ahora + EventoBandejaSalida.PlazoMaximoSinSuscriptor;
        var evento = Nuevo();
        evento.AplazarPorFaltaDeSuscriptor(Ahora);

        evento.AplazarPorFaltaDeSuscriptor(limite.AddTicks(-1));
        evento.Estado.Should().Be(EstadoEventoBandejaSalida.Pendiente);

        evento.Reclamar(evento.SiguienteIntentoEnUtc, Plazo);
        evento.AplazarPorFaltaDeSuscriptor(evento.SiguienteIntentoEnUtc);

        evento.Estado.Should().Be(EstadoEventoBandejaSalida.Fallido);
        evento.DespachadoEnUtc.Should().BeNull();
        evento.ReclamadoHastaUtc.Should().BeNull();
        evento.UltimoError.Should().Be(EventoBandejaSalida.SinSuscriptor);
        evento.Intentos.Should().Be(0);
        FluentActions.Invoking(() => evento.AplazarPorFaltaDeSuscriptor(limite.AddDays(1))).Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void Un_evento_antiguo_que_nunca_se_aplazo_tiene_al_menos_una_espera()
    {
        var evento = Nuevo();
        var trasUnaParadaLarga = Ahora + EventoBandejaSalida.PlazoMaximoSinSuscriptor + TimeSpan.FromDays(1);

        evento.AplazarPorFaltaDeSuscriptor(trasUnaParadaLarga);

        evento.Estado.Should().Be(EstadoEventoBandejaSalida.Pendiente);
        evento.SiguienteIntentoEnUtc.Should().Be(trasUnaParadaLarga + EventoBandejaSalida.EsperaMaximaTrasFallo);
    }

    [Fact]
    public void Un_aplazado_que_encuentra_suscriptor_se_despacha_o_gasta_sus_intentos_como_cualquier_otro()
    {
        var despachado = Nuevo();
        despachado.AplazarPorFaltaDeSuscriptor(Ahora);
        despachado.MarcarDespachado(Ahora.AddMinutes(2));
        despachado.Estado.Should().Be(EstadoEventoBandejaSalida.Despachado);
        FluentActions.Invoking(() => despachado.AplazarPorFaltaDeSuscriptor(Ahora)).Should().Throw<InvalidOperationException>();

        var fallido = Nuevo();
        fallido.AplazarPorFaltaDeSuscriptor(Ahora);
        fallido.RegistrarFallo("Suscriptor A: InvalidOperationException", Ahora.AddMinutes(2));
        fallido.Intentos.Should().Be(1);
        fallido.AplazadoSinSuscriptor.Should().BeFalse("ya tiene quien lo atienda: vuelve al orden normal");
    }

    [Fact]
    public void El_ultimo_error_guarda_solo_la_clasificacion_saneada_en_una_linea_y_recortada()
    {
        var evento = Nuevo();

        evento.RegistrarFallo("Suscriptor\r\n\tA:\u0000   X" + new string('z', 1000), Ahora);

        evento.UltimoError.Should().StartWith("Suscriptor A: X");
        evento.UltimoError!.Length.Should().Be(EventoBandejaSalida.LongitudMaximaUltimoError);
        evento.UltimoError.Should().NotContainAny("\r", "\n", "\t", "\u0000");
    }

    [Fact]
    public void El_recorte_del_ultimo_error_no_parte_un_par_surrogado()
    {
        var evento = Nuevo();
        // 499 caracteres y después un emoji (dos unidades UTF-16): solo cabe su mitad alta, así que no entra entero.
        var clasificacion = new string('a', EventoBandejaSalida.LongitudMaximaUltimoError - 1) + "\U0001F600" + "b";

        evento.RegistrarFallo(clasificacion, Ahora);

        evento.UltimoError.Should().Be(new string('a', EventoBandejaSalida.LongitudMaximaUltimoError - 1));
        char.IsHighSurrogate(evento.UltimoError![^1]).Should().BeFalse();

        var conEmojiQueCabe = Nuevo();
        conEmojiQueCabe.RegistrarFallo(new string('a', EventoBandejaSalida.LongitudMaximaUltimoError - 2) + "\U0001F600b", Ahora);
        conEmojiQueCabe.UltimoError.Should().EndWith("\U0001F600", "un par que cabe entero se conserva");
    }

    [Fact]
    public void Un_fallo_sin_clasificar_se_rechaza()
    {
        FluentActions.Invoking(() => Nuevo().RegistrarFallo(" ", Ahora)).Should().Throw<ArgumentException>();
    }
}

public class ProcesamientoEventoBandejaSalidaTests
{
    private static readonly DateTime Ahora = new(2026, 12, 2, 10, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Registrar_guarda_el_evento_el_suscriptor_y_el_momento()
    {
        var eventoId = Guid.NewGuid();

        var marca = ProcesamientoEventoBandejaSalida.Registrar(eventoId, "Inbound.Suscriptor", Ahora);

        marca.EventoId.Should().Be(eventoId);
        marca.Suscriptor.Should().Be("Inbound.Suscriptor");
        marca.ProcesadoEnUtc.Should().Be(Ahora);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Registrar_rechaza_un_suscriptor_sin_nombre(string suscriptor)
    {
        FluentActions.Invoking(() => ProcesamientoEventoBandejaSalida.Registrar(Guid.NewGuid(), suscriptor, Ahora))
            .Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Registrar_rechaza_evento_vacio_y_nombre_mas_largo_que_su_columna()
    {
        FluentActions.Invoking(() => ProcesamientoEventoBandejaSalida.Registrar(Guid.Empty, "s", Ahora))
            .Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => ProcesamientoEventoBandejaSalida.Registrar(
                Guid.NewGuid(), new string('s', ProcesamientoEventoBandejaSalida.LongitudMaximaSuscriptor + 1), Ahora))
            .Should().Throw<ArgumentException>();
    }
}
