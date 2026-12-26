using CaeManager.Domain.Visitas;
using FluentAssertions;
using Xunit;

namespace CaeManager.Domain.Tests.Visitas;

public class CalculadoraAntelacionVisitaTests
{
    private const int HorasAviso = 48;
    private const int HorasCriticas = 24;
    private static readonly TimeOnly InicioJornada = new(8, 0);
    private static readonly TimeOnly FinJornada = new(18, 0);

    private static ResultadoAntelacion Calcular(DateTime entrada, DateTime solicitud, DateTime expedienteCompleto) =>
        CalculadoraAntelacionVisita.Calcular(entrada, solicitud, expedienteCompleto, HorasAviso, HorasCriticas, InicioJornada, FinJornada);

    /// <summary>
    /// El caso que motiva toda la matriz: el cliente avisa el lunes a las 09:00 de una
    /// entrada el jueves a las 08:00 (71h de margen aparente) pero no manda el último
    /// documento hasta el miércoles a las 17:00. El gestor tuvo 15h, no 71.
    /// </summary>
    [Fact]
    public void Separa_la_antelacion_nominal_de_la_efectiva_cuando_la_documentacion_llega_la_vispera()
    {
        var resultado = Calcular(
            entrada: new DateTime(2026, 8, 13, 6, 0, 0, DateTimeKind.Utc),
            solicitud: new DateTime(2026, 8, 10, 7, 0, 0, DateTimeKind.Utc),
            expedienteCompleto: new DateTime(2026, 8, 12, 15, 0, 0, DateTimeKind.Utc));

        resultado.NominalHoras.Should().Be(71m);
        resultado.EfectivaHoras.Should().Be(15m);
        resultado.BloqueadoPorClienteHoras.Should().Be(56m);
        resultado.Tramo.Should().Be(TramoAntelacion.Expres);
        resultado.Atribucion.Should().Be(AtribucionUrgencia.DocumentacionTardiaCliente);
    }

    [Fact]
    public void Clasifica_como_Estandar_y_sin_urgencia_cuando_todo_llego_con_margen()
    {
        var resultado = Calcular(
            entrada: new DateTime(2026, 8, 13, 9, 0, 0, DateTimeKind.Utc),
            solicitud: new DateTime(2026, 8, 5, 9, 0, 0, DateTimeKind.Utc),
            expedienteCompleto: new DateTime(2026, 8, 6, 9, 0, 0, DateTimeKind.Utc));

        resultado.Tramo.Should().Be(TramoAntelacion.Estandar);
        resultado.Atribucion.Should().Be(AtribucionUrgencia.SinUrgencia);
    }

    [Fact]
    public void Clasifica_como_Urgente_cuando_el_margen_efectivo_cae_entre_las_horas_criticas_y_las_de_aviso()
    {
        var resultado = Calcular(
            entrada: new DateTime(2026, 8, 13, 9, 0, 0, DateTimeKind.Utc),
            solicitud: new DateTime(2026, 8, 5, 9, 0, 0, DateTimeKind.Utc),
            expedienteCompleto: new DateTime(2026, 8, 11, 21, 0, 0, DateTimeKind.Utc));

        resultado.EfectivaHoras.Should().Be(36m);
        resultado.Tramo.Should().Be(TramoAntelacion.Urgente);
        resultado.Atribucion.Should().Be(AtribucionUrgencia.DocumentacionTardiaCliente);
    }

    [Fact]
    public void Imputa_al_aviso_tardio_cuando_es_la_propia_solicitud_la_que_llega_dentro_de_la_ventana()
    {
        var resultado = Calcular(
            entrada: new DateTime(2026, 8, 13, 9, 0, 0, DateTimeKind.Utc),
            solicitud: new DateTime(2026, 8, 12, 9, 0, 0, DateTimeKind.Utc),
            expedienteCompleto: new DateTime(2026, 8, 12, 9, 30, 0, DateTimeKind.Utc));

        resultado.NominalHoras.Should().Be(24m);
        resultado.Atribucion.Should().Be(AtribucionUrgencia.SolicitudTardiaCliente);
    }

    /// <summary>
    /// Documentación tardía solo tiene sentido como atribución si el aviso llegó con
    /// margen sobrado: si el propio aviso ya venía dentro de la ventana, la culpa es
    /// del aviso, no de los papeles.
    /// </summary>
    [Fact]
    public void No_imputa_a_la_documentacion_cuando_el_aviso_ya_venia_justo()
    {
        var resultado = Calcular(
            entrada: new DateTime(2026, 8, 13, 9, 0, 0, DateTimeKind.Utc),
            solicitud: new DateTime(2026, 8, 11, 15, 0, 0, DateTimeKind.Utc),
            expedienteCompleto: new DateTime(2026, 8, 13, 0, 0, 0, DateTimeKind.Utc));

        resultado.NominalHoras.Should().Be(42m);
        resultado.Atribucion.Should().Be(AtribucionUrgencia.SolicitudTardiaCliente);
    }

    [Theory]
    [InlineData(1, 7)]
    [InlineData(8, 6)]
    public void La_apertura_peninsular_cuenta_como_jornada_y_los_margenes_se_miden_en_UTC(int mes, int horaUtc)
    {
        var dia = new DateOnly(2026, mes, 13);
        var visita = new Visita(Guid.NewGuid(), dia, dia, notas: null);
        var aperturaUtc = new DateTime(2026, mes, 13, horaUtc, 0, 0, DateTimeKind.Utc);
        var entrada = visita.ObtenerFechaHoraEntrada(InicioJornada);

        var resultado = Calcular(entrada, aperturaUtc.AddHours(-72), aperturaUtc.AddHours(-48));

        entrada.Kind.Should().Be(DateTimeKind.Utc);
        resultado.NominalHoras.Should().Be(72m);
        resultado.EfectivaHoras.Should().Be(48m);
        resultado.Tramo.Should().Be(TramoAntelacion.Estandar);
    }

    // De madrugada el día UTC aún es el anterior: la entrada sigue siendo la del día y la hora de Madrid.
    [Theory]
    [InlineData(1, 15, 0, 30, 14, 23, 30)]
    [InlineData(8, 13, 1, 30, 12, 23, 30)]
    [InlineData(8, 13, 5, 0, 13, 3, 0)]
    public void Una_visita_de_madrugada_cuenta_desde_su_hora_de_Madrid_y_es_expres(
        int mes, int dia, int hora, int minuto, int diaUtc, int horaUtc, int minutoUtc)
    {
        var fecha = new DateOnly(2026, mes, dia);
        var entrada = new Visita(Guid.NewGuid(), fecha, fecha, notas: null, OrigenVisita.Correo, new TimeOnly(hora, minuto))
            .ObtenerFechaHoraEntrada(InicioJornada);

        var resultado = Calcular(entrada, entrada.AddHours(-120), entrada.AddHours(-100));

        entrada.Should().Be(new DateTime(2026, mes, diaUtc, horaUtc, minutoUtc, 0, DateTimeKind.Utc));
        resultado.EfectivaHoras.Should().Be(100m);
        resultado.Tramo.Should().Be(TramoAntelacion.Expres, "nadie está en jornada a esa hora");
    }

    // 29 de marzo: de las 02:00 se pasa a las 03:00. 25 de octubre: las 02:00-03:00 se repiten.
    [Theory]
    [InlineData(3, 29, 1, 30, 0, 30)]
    [InlineData(3, 29, 2, 0, 1, 0)]
    [InlineData(3, 29, 2, 30, 1, 30)]
    [InlineData(3, 29, 3, 0, 1, 0)]
    [InlineData(10, 25, 1, 30, -1, 30)]
    [InlineData(10, 25, 2, 30, 1, 30)]
    [InlineData(10, 25, 3, 0, 2, 0)]
    public void La_madrugada_del_cambio_de_hora_siempre_da_un_instante(int mes, int dia, int hora, int minuto, int horaUtc, int minutoUtc)
    {
        var fecha = new DateOnly(2026, mes, dia);
        var visita = new Visita(Guid.NewGuid(), fecha, fecha, notas: null, OrigenVisita.Correo, new TimeOnly(hora, minuto));

        visita.ObtenerFechaHoraEntrada(InicioJornada).Should().Be(
            new DateTime(2026, mes, dia, 0, minutoUtc, 0, DateTimeKind.Utc).AddHours(horaUtc));
    }

    [Fact]
    public void La_entrada_tras_el_cambio_de_hora_se_clasifica_por_las_horas_transcurridas()
    {
        var dia = new DateOnly(2026, 3, 29);
        var visita = new Visita(Guid.NewGuid(), dia, dia, notas: null, OrigenVisita.Correo, new TimeOnly(8, 30));
        var solicitud = new DateTime(2026, 3, 26, 7, 30, 0, DateTimeKind.Utc);
        var completo = new DateTime(2026, 3, 28, 7, 30, 0, DateTimeKind.Utc);

        var resultado = Calcular(visita.ObtenerFechaHoraEntrada(InicioJornada), solicitud, completo);

        resultado.NominalHoras.Should().Be(71m);
        resultado.EfectivaHoras.Should().Be(23m);
        resultado.Tramo.Should().Be(TramoAntelacion.Expres);
    }

    [Fact]
    public void Una_entrada_fuera_de_la_jornada_es_expres_aunque_hubiera_margen_de_sobra()
    {
        var resultado = Calcular(
            entrada: new DateTime(2026, 8, 13, 4, 0, 0, DateTimeKind.Utc),
            solicitud: new DateTime(2026, 8, 1, 9, 0, 0, DateTimeKind.Utc),
            expedienteCompleto: new DateTime(2026, 8, 2, 9, 0, 0, DateTimeKind.Utc));

        resultado.Tramo.Should().Be(TramoAntelacion.Expres);

        // La atribución mira el margen, no la hora: nadie hizo nada mal, la entrada
        // simplemente cae fuera de horario.
        resultado.Atribucion.Should().Be(AtribucionUrgencia.SinUrgencia);
    }

    [Fact]
    public void Nunca_emite_RetrasoGestor_porque_no_hay_dato_del_cierre_de_la_gestion()
    {
        var resultado = Calcular(
            entrada: new DateTime(2026, 8, 13, 9, 0, 0, DateTimeKind.Utc),
            solicitud: new DateTime(2026, 8, 1, 9, 0, 0, DateTimeKind.Utc),
            expedienteCompleto: new DateTime(2026, 8, 2, 9, 0, 0, DateTimeKind.Utc));

        resultado.Atribucion.Should().NotBe(AtribucionUrgencia.RetrasoGestor);
    }
}

public class VisitaFechaHoraEntradaTests
{
    private static readonly DateOnly Jueves = new(2026, 8, 13);

    [Fact]
    public void Usa_la_hora_estimada_cuando_el_cliente_la_indico()
    {
        var visita = new Visita(Guid.NewGuid(), Jueves, Jueves, notas: null, OrigenVisita.Correo, new TimeOnly(6, 30));

        visita.ObtenerFechaHoraEntrada(new TimeOnly(8, 0))
            .Should().Be(new DateTime(2026, 8, 13, 4, 30, 0, DateTimeKind.Utc));
    }

    [Fact]
    public void Cae_en_la_apertura_de_la_jornada_cuando_la_visita_no_trae_hora()
    {
        var visita = new Visita(Guid.NewGuid(), Jueves, Jueves, notas: null);

        visita.ObtenerFechaHoraEntrada(new TimeOnly(8, 0))
            .Should().Be(new DateTime(2026, 8, 13, 6, 0, 0, DateTimeKind.Utc));
    }

    [Fact]
    public void El_sello_del_expediente_es_de_un_solo_sentido()
    {
        var visita = new Visita(Guid.NewGuid(), Jueves, Jueves, notas: null, OrigenVisita.Correo);
        visita.RegistrarOrigenSolicitud(Guid.NewGuid(), new DateTime(2026, 8, 10, 9, 0, 0, DateTimeKind.Utc));

        var primera = new ResultadoAntelacion(71m, 15m, 56m, TramoAntelacion.Expres, AtribucionUrgencia.DocumentacionTardiaCliente);
        var segunda = new ResultadoAntelacion(1m, 1m, 0m, TramoAntelacion.Estandar, AtribucionUrgencia.SinUrgencia);

        visita.MarcarExpedienteCompleto(new DateTime(2026, 8, 12, 17, 0, 0, DateTimeKind.Utc), primera).Should().BeTrue();
        visita.MarcarExpedienteCompleto(new DateTime(2026, 8, 12, 18, 0, 0, DateTimeKind.Utc), segunda).Should().BeFalse();

        visita.AntelacionEfectivaHoras.Should().Be(15m);
        visita.Atribucion.Should().Be(AtribucionUrgencia.DocumentacionTardiaCliente);
    }

    [Fact]
    public void No_sella_una_visita_sin_solicitud_de_origen_porque_no_hay_nada_que_medir()
    {
        var visita = new Visita(Guid.NewGuid(), Jueves, Jueves, notas: null);

        visita.MarcarExpedienteCompleto(DateTime.UtcNow, new ResultadoAntelacion(1m, 1m, 0m, TramoAntelacion.Estandar, AtribucionUrgencia.SinUrgencia))
            .Should().BeFalse();
        visita.FechaHoraExpedienteCompletoUtc.Should().BeNull();
    }

    [Fact]
    public void El_origen_de_la_solicitud_no_se_reasigna()
    {
        var visita = new Visita(Guid.NewGuid(), Jueves, Jueves, notas: null, OrigenVisita.Correo);
        var primeraConversacion = Guid.NewGuid();

        visita.RegistrarOrigenSolicitud(primeraConversacion, new DateTime(2026, 8, 10, 9, 0, 0, DateTimeKind.Utc));
        visita.RegistrarOrigenSolicitud(Guid.NewGuid(), new DateTime(2026, 8, 12, 9, 0, 0, DateTimeKind.Utc));

        visita.ConversacionOrigenId.Should().Be(primeraConversacion);
        visita.FechaHoraSolicitudUtc.Should().Be(new DateTime(2026, 8, 10, 9, 0, 0, DateTimeKind.Utc));
    }
}
