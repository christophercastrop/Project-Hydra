using System.Globalization;
using CaeManager.Domain.Common;
using FluentAssertions;

namespace CaeManager.Domain.Tests.Common;

public class CalculadoraFranjaEnvioTests
{
    private static readonly TimeZoneInfo Madrid = TimeZoneInfo.FindSystemTimeZoneById("Europe/Madrid");
    private static readonly TimeOnly Apertura = new(7, 0);
    private static readonly TimeOnly Cierre = new(19, 0);
    private static readonly DayOfWeek[] DiasEntreSemana =
        [DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday, DayOfWeek.Friday];
    private static readonly CalendarioLaboralDestinatario EntreSemana = new(DiasEntreSemana, []);
    private static readonly CalendarioLaboralDestinatario DomingoYLunes = new([DayOfWeek.Sunday, DayOfWeek.Monday], []);

    [Theory]
    [InlineData("2026-07-14T04:59:59.9999999Z", "2026-07-14T05:00:00Z")]
    [InlineData("2026-07-14T05:00:00Z", "2026-07-14T05:00:00Z")]
    [InlineData("2026-07-14T16:59:59.9999999Z", "2026-07-14T16:59:59.9999999Z")]
    [InlineData("2026-07-14T17:00:00Z", "2026-07-15T05:00:00Z")]
    [InlineData("2026-07-14T17:00:00.0000001Z", "2026-07-15T05:00:00Z")]
    [InlineData("2026-07-14T12:15:00+05:00", "2026-07-14T07:15:00Z")]
    public void La_franja_local_incluye_la_apertura_y_excluye_el_cierre(string redaccion, string esperado)
    {
        var resultado = CalculadoraFranjaEnvio.Calcular(Instante(redaccion), Apertura, Cierre, EntreSemana, Madrid,
            "es-ES", enviarAhora: false);

        ComprobarResultado(resultado, esperado, "es-ES");
    }

    [Fact]
    public void El_siguiente_dia_se_cuenta_desde_la_fecha_local_del_destinatario()
    {
        // En Madrid ya son las 00:30 del miércoles 15 y la franja ha cerrado.
        var resultado = CalculadoraFranjaEnvio.Calcular(Instante("2026-07-14T22:30:00Z"), new(0, 0), new(0, 15),
            EntreSemana, Madrid, "es-ES", enviarAhora: false);

        ComprobarResultado(resultado, "2026-07-15T22:00:00Z", "es-ES");
    }

    [Fact]
    public void Una_redaccion_de_madrugada_en_miercoles_laborable_espera_a_la_apertura_del_mismo_dia()
    {
        // En Madrid son las 00:30 del miércoles 15 y la franja abre a las 07:00.
        var resultado = CalculadoraFranjaEnvio.Calcular(Instante("2026-07-14T22:30:00Z"), Apertura, Cierre,
            EntreSemana, Madrid, "es-ES", enviarAhora: false);

        ComprobarResultado(resultado, "2026-07-15T05:00:00Z", "es-ES");
    }

    [Fact]
    public void Una_redaccion_antes_de_la_apertura_en_festivo_espera_al_siguiente_dia_laborable()
    {
        var calendario = new CalendarioLaboralDestinatario(DiasEntreSemana, [new(2026, 7, 15)]);
        var resultado = CalculadoraFranjaEnvio.Calcular(Instante("2026-07-14T22:30:00Z"), Apertura, Cierre,
            calendario, Madrid, "es-ES", enviarAhora: false);

        ComprobarResultado(resultado, "2026-07-16T05:00:00Z", "es-ES");
    }

    [Theory]
    [InlineData("2026-07-16T17:00:00Z")]
    [InlineData("2026-07-17T10:00:00Z")]
    [InlineData("2026-07-18T10:00:00Z")]
    [InlineData("2026-07-19T10:00:00Z")]
    [InlineData("2026-07-20T10:00:00Z")]
    public void Salta_los_festivos_explicitos_y_los_dias_no_laborables(string redaccion)
    {
        var calendario = new CalendarioLaboralDestinatario(DiasEntreSemana, [new(2026, 7, 17), new(2026, 7, 20)]);
        var resultado = CalculadoraFranjaEnvio.Calcular(Instante(redaccion), Apertura, Cierre, calendario, Madrid,
            "en-GB", enviarAhora: false);

        ComprobarResultado(resultado, "2026-07-21T05:00:00Z", "en-GB");
    }

    [Fact]
    public void El_calendario_conserva_los_dias_y_festivos_que_recibio()
    {
        var diasLaborables = new List<DayOfWeek> { DayOfWeek.Sunday, DayOfWeek.Monday };
        var festivos = new List<DateOnly> { new(2026, 7, 19) };
        var calendario = new CalendarioLaboralDestinatario(diasLaborables, festivos);
        diasLaborables.Clear();
        festivos.Clear();

        calendario.EsLaborable(new(2026, 7, 18)).Should().BeFalse();
        calendario.EsLaborable(new(2026, 7, 19)).Should().BeFalse();
        calendario.EsLaborable(new(2026, 7, 20)).Should().BeTrue();
    }

    [Fact]
    public void Usa_los_limites_y_la_zona_recibidos()
    {
        var redaccion = Instante("2026-07-17T13:15:00Z");
        var apertura = new TimeOnly(9, 0);
        var cierre = new TimeOnly(15, 0);

        var enUtc = CalculadoraFranjaEnvio.Calcular(redaccion, apertura, cierre, EntreSemana, TimeZoneInfo.Utc,
            "de-DE", enviarAhora: false);
        var enMadrid = CalculadoraFranjaEnvio.Calcular(redaccion, apertura, cierre, EntreSemana, Madrid,
            "de-DE", enviarAhora: false);

        ComprobarResultado(enUtc, "2026-07-17T13:15:00Z", "de-DE");
        ComprobarResultado(enMadrid, "2026-07-20T07:00:00Z", "de-DE");
    }

    [Theory]
    [InlineData("2026-07-16T21:15:00+02:00", "2026-07-16T19:15:00Z", "es-ES")]
    [InlineData("2026-07-17T12:30:00+02:00", "2026-07-17T10:30:00Z", "en-GB")]
    [InlineData("2026-07-18T03:30:00+02:00", "2026-07-18T01:30:00Z", "de-DE")]
    public void Enviar_ahora_conserva_el_instante_y_el_idioma_fuera_de_la_franja_o_en_dia_no_laborable(
        string redaccion, string esperado, string idiomaCorreo)
    {
        var calendario = new CalendarioLaboralDestinatario(DiasEntreSemana, [new(2026, 7, 17)]);
        var resultado = CalculadoraFranjaEnvio.Calcular(Instante(redaccion), Apertura, Cierre, calendario, Madrid,
            idiomaCorreo, enviarAhora: true);

        ComprobarResultado(resultado, esperado, idiomaCorreo);
    }

    [Theory]
    [InlineData("2026-03-27T18:00:00Z", "2026-03-30T05:00:00Z")]
    [InlineData("2026-10-23T17:00:00Z", "2026-10-26T06:00:00Z")]
    public void Aplica_el_desfase_de_la_fecha_elegida_al_cruzar_el_cambio_de_hora_de_Madrid(
        string redaccion, string esperado)
    {
        var resultado = CalculadoraFranjaEnvio.Calcular(Instante(redaccion), Apertura, Cierre, EntreSemana, Madrid,
            "es-ES", enviarAhora: false);

        ComprobarResultado(resultado, esperado, "es-ES");
    }

    [Fact]
    public void Si_la_apertura_es_inexistente_usa_el_primer_tick_valido_dentro_de_la_franja()
    {
        var apertura = new TimeOnly(2, 30).Add(TimeSpan.FromTicks(1));
        var cierre = new TimeOnly(3, 0).Add(TimeSpan.FromTicks(1));
        var resultado = CalculadoraFranjaEnvio.Calcular(Instante("2026-03-28T12:00:00Z"), apertura, cierre,
            DomingoYLunes, Madrid, "es-ES", enviarAhora: false);

        ComprobarResultado(resultado, "2026-03-29T01:00:00Z", "es-ES");
    }

    [Fact]
    public void Salta_el_dia_si_el_cambio_de_hora_deja_toda_la_franja_sin_instantes_validos()
    {
        var resultado = CalculadoraFranjaEnvio.Calcular(Instante("2026-03-28T12:00:00Z"), new(2, 30), new(3, 0),
            DomingoYLunes, Madrid, "es-ES", enviarAhora: false);

        ComprobarResultado(resultado, "2026-03-30T00:30:00Z", "es-ES");
    }

    [Fact]
    public void Una_apertura_repetida_usa_su_primera_ocurrencia()
    {
        var resultado = CalculadoraFranjaEnvio.Calcular(Instante("2026-10-24T12:00:00Z"), new(2, 30), new(3, 0),
            DomingoYLunes, Madrid, "es-ES", enviarAhora: false);

        ComprobarResultado(resultado, "2026-10-25T00:30:00Z", "es-ES");
    }

    [Theory]
    [InlineData(3, 0)]
    [InlineData(2, 45)]
    public void Una_redaccion_antes_de_la_segunda_apertura_espera_a_esa_ocurrencia(int horaCierre, int minutoCierre)
    {
        // Son las 02:15 de la segunda ocurrencia en Madrid.
        const string redaccion = "2026-10-25T01:15:00Z";
        var resultado = CalculadoraFranjaEnvio.Calcular(Instante(redaccion), new(2, 30), new(horaCierre, minutoCierre),
            DomingoYLunes, Madrid, "es-ES", enviarAhora: false);

        ComprobarResultado(resultado, "2026-10-25T01:30:00Z", "es-ES");
    }

    [Theory]
    [InlineData("2026-10-25T00:45:00Z")]
    [InlineData("2026-10-25T01:45:00Z")]
    public void Una_redaccion_en_cualquiera_de_las_dos_ocurrencias_conserva_su_instante(string redaccion)
    {
        var resultado = CalculadoraFranjaEnvio.Calcular(Instante(redaccion), new(2, 30), new(3, 0),
            DomingoYLunes, Madrid, "es-ES", enviarAhora: false);

        ComprobarResultado(resultado, redaccion, "es-ES");
    }

    [Theory]
    [InlineData(7)]
    [InlineData(6)]
    public void Rechaza_un_cierre_igual_o_anterior_a_la_apertura(int horaCierre)
    {
        var calcular = () => CalculadoraFranjaEnvio.Calcular(Instante("2026-07-14T10:00:00Z"), Apertura,
            new(horaCierre, 0), EntreSemana, Madrid, "es-ES", enviarAhora: false);

        calcular.Should().Throw<ArgumentException>().WithParameterName("cierre");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    public void Exige_un_idioma_explicito_incluso_al_enviar_ahora(string? idiomaCorreo)
    {
        var calcular = () => CalculadoraFranjaEnvio.Calcular(Instante("2026-07-14T10:00:00Z"), Apertura, Cierre,
            EntreSemana, Madrid, idiomaCorreo!, enviarAhora: true);

        calcular.Should().Throw<ArgumentException>().WithParameterName("idiomaCorreo");
    }

    [Fact]
    public void Exige_calendario_y_zona_horaria_explicitos()
    {
        var redaccion = Instante("2026-07-14T10:00:00Z");
        var sinCalendario = () => CalculadoraFranjaEnvio.Calcular(redaccion, Apertura, Cierre, null!, Madrid,
            "es-ES", enviarAhora: false);
        var sinZona = () => CalculadoraFranjaEnvio.Calcular(redaccion, Apertura, Cierre, EntreSemana, null!,
            "es-ES", enviarAhora: false);

        sinCalendario.Should().Throw<ArgumentNullException>().WithParameterName("calendario");
        sinZona.Should().Throw<ArgumentNullException>().WithParameterName("zonaHorariaDestinatario");
    }

    [Fact]
    public void Exige_dias_laborables_validos_y_una_lista_explicita_de_festivos()
    {
        var diasNulos = () => new CalendarioLaboralDestinatario(null!, []);
        var sinDias = () => new CalendarioLaboralDestinatario([], []);
        var diaInvalido = () => new CalendarioLaboralDestinatario([DayOfWeek.Monday, (DayOfWeek)7], []);
        var sinFestivos = () => new CalendarioLaboralDestinatario(DiasEntreSemana, null!);

        diasNulos.Should().Throw<ArgumentNullException>().WithParameterName("diasLaborables");
        sinDias.Should().Throw<ArgumentException>().WithParameterName("diasLaborables");
        diaInvalido.Should().Throw<ArgumentException>().WithParameterName("diasLaborables");
        sinFestivos.Should().Throw<ArgumentNullException>().WithParameterName("festivos");
    }

    [Fact]
    public void Informa_si_no_existe_una_fecha_futura_representable()
    {
        var calcular = () => CalculadoraFranjaEnvio.Calcular(Instante("9999-12-31T19:00:00Z"), Apertura, Cierre,
            EntreSemana, TimeZoneInfo.Utc, "es-ES", enviarAhora: false);

        calcular.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void Informa_si_la_conversion_a_Madrid_agota_el_rango_de_fechas()
    {
        var calcular = () => CalculadoraFranjaEnvio.Calcular(DateTimeOffset.MaxValue.AddMinutes(-30), Apertura,
            Cierre, EntreSemana, Madrid, "es-ES", enviarAhora: false);

        calcular.Should().ThrowExactly<InvalidOperationException>();
    }

    private static DateTimeOffset Instante(string valor) => DateTimeOffset.Parse(valor, CultureInfo.InvariantCulture);

    private static void ComprobarResultado(ResultadoFranjaEnvio resultado, string esperado, string idiomaCorreo)
    {
        resultado.EnviarDesdeUtc.Should().Be(Instante(esperado));
        resultado.EnviarDesdeUtc.Offset.Should().Be(TimeSpan.Zero);
        resultado.IdiomaCorreo.Should().Be(idiomaCorreo);
    }
}
