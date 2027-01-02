using CaeManager.Domain.Documentos;
using FluentAssertions;
using Xunit;

namespace CaeManager.Domain.Tests.Documentos;

public class CalculadoraEstadoDocumentoTests
{
    private static readonly DateOnly Hoy = new(2026, 7, 15);
    private const int UmbralAmbarDias = 30;
    private const int UmbralRojoDias = 15;

    private static EstadoDocumento Calcular(VigenciaDocumento vigencia) =>
        CalculadoraEstadoDocumento.Calcular(vigencia, Hoy, UmbralAmbarDias, UmbralRojoDias);

    [Theory]
    [InlineData(-20, 7, EstadoDocumento.Vigente, 1)]
    [InlineData(-1, 7, EstadoDocumento.Vigente, 1)]
    [InlineData(0, 7, EstadoDocumento.Vigente, 1)]
    [InlineData(1, 7, EstadoDocumento.EnToleranciaMensual, 8)]
    [InlineData(7, 7, EstadoDocumento.EnToleranciaMensual, 8)]
    [InlineData(8, 7, EstadoDocumento.Vencido, null)]
    [InlineData(8, 10, EstadoDocumento.EnToleranciaMensual, 11)]
    [InlineData(11, 10, EstadoDocumento.Vencido, null)]
    public void Mensual_sin_preaviso_y_con_dos_fronteras(int dia, int dias, EstadoDocumento estado, int? cambio)
    {
        var vigencia = VigenciaDocumento.VenceEl(Hoy);
        var fecha = Hoy.AddDays(dia);

        CalculadoraEstadoDocumento.Calcular(vigencia, fecha, 30, 15, dias).Should().Be(estado);
        FronteraEstadoDocumento.ProximoCambio(vigencia, fecha, 30, 15, dias)
            .Should().Be(cambio is { } desplazamiento ? Hoy.AddDays(desplazamiento) : null);
    }

    [Fact]
    public void El_plazo_mensual_no_inventa_fechas_ni_desborda_el_calendario()
    {
        CalculadoraEstadoDocumento.Calcular(VigenciaDocumento.SinConfirmar, Hoy, 30, 15, 7).Should().Be(EstadoDocumento.SinConfirmar);
        CalculadoraEstadoDocumento.Calcular(VigenciaDocumento.NoCaduca, Hoy, 30, 15, 7).Should().Be(EstadoDocumento.SinCaducidad);
        FronteraEstadoDocumento.ProximoCambio(VigenciaDocumento.VenceEl(DateOnly.MaxValue), Hoy, 30, 15, 7).Should().BeNull();
        FronteraEstadoDocumento.ProximoCambio(VigenciaDocumento.VenceEl(Hoy), Hoy.AddDays(1), 30, 15, int.MaxValue).Should().BeNull();
    }

    [Fact]
    public void Retorna_SinCaducidad_solo_cuando_se_confirmo_que_no_caduca()
    {
        Calcular(VigenciaDocumento.NoCaduca).Should().Be(EstadoDocumento.SinCaducidad);
    }

    [Fact]
    public void Retorna_SinConfirmar_cuando_nadie_ha_anotado_el_vencimiento()
    {
        // Los dos sin fecha, y estados distintos: la ausencia de fecha no
        // se lee como «no caduca».
        Calcular(VigenciaDocumento.SinConfirmar).Should().Be(EstadoDocumento.SinConfirmar);
        Calcular(default).Should().Be(EstadoDocumento.SinConfirmar, "el valor por defecto no afirma nada");
    }

    [Fact]
    public void Retorna_Vencido_cuando_la_fecha_de_vencimiento_ya_paso()
    {
        Calcular(VigenciaDocumento.VenceEl(Hoy.AddDays(-1))).Should().Be(EstadoDocumento.Vencido);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(15)]
    public void Retorna_Urgente_dentro_del_umbral_rojo(int diasRestantes)
    {
        Calcular(VigenciaDocumento.VenceEl(Hoy.AddDays(diasRestantes))).Should().Be(EstadoDocumento.Urgente);
    }

    [Theory]
    [InlineData(16)]
    [InlineData(30)]
    public void Retorna_Proximo_entre_el_umbral_rojo_y_el_ambar(int diasRestantes)
    {
        Calcular(VigenciaDocumento.VenceEl(Hoy.AddDays(diasRestantes))).Should().Be(EstadoDocumento.Proximo);
    }

    [Fact]
    public void Retorna_Vigente_por_encima_del_umbral_ambar()
    {
        Calcular(VigenciaDocumento.VenceEl(Hoy.AddDays(31))).Should().Be(EstadoDocumento.Vigente);
    }

    [Theory]
    [InlineData(EstadoVigenciaDocumento.SinConfirmar, EstadoDocumento.SinConfirmar)]
    [InlineData(EstadoVigenciaDocumento.NoCaduca, EstadoDocumento.SinCaducidad)]
    public void La_sobrecarga_por_columnas_distingue_los_dos_sin_fecha(EstadoVigenciaDocumento estado, EstadoDocumento esperado)
    {
        CalculadoraEstadoDocumento.Calcular(estado, null, Hoy, UmbralAmbarDias, UmbralRojoDias).Should().Be(esperado);
    }

    [Fact]
    public void La_sobrecarga_por_columnas_revienta_ante_una_fila_incoherente()
    {
        var calcular = () => CalculadoraEstadoDocumento.Calcular(
            EstadoVigenciaDocumento.SinConfirmar, Hoy.AddDays(10), Hoy, UmbralAmbarDias, UmbralRojoDias);

        calcular.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void Calcula_fecha_de_vencimiento_sumando_los_meses_de_vigencia()
    {
        var vencimiento = CalculadoraEstadoDocumento.CalcularFechaVencimiento(new DateOnly(2026, 3, 3), 12);

        vencimiento.Should().Be(new DateOnly(2027, 3, 3));
    }

    [Fact]
    public void No_calcula_fecha_de_vencimiento_cuando_no_hay_vigencia_en_meses()
    {
        var vencimiento = CalculadoraEstadoDocumento.CalcularFechaVencimiento(new DateOnly(2026, 3, 3), null);

        vencimiento.Should().BeNull();
    }

    // --- ResolverVigencia: la única regla de todos los productores ---

    [Theory]
    [InlineData("2026-09-01", "2026-09-01")] // la escrita llega antes
    [InlineData("2027-03-02", "2027-03-02")] // un día antes
    [InlineData("2027-03-03", "2027-03-03")] // el mismo día
    [InlineData("2027-03-04", "2027-03-03")] // un día después: la calculada es el máximo
    [InlineData("2030-01-01", "2027-03-03")] // la escrita llega después
    [InlineData(null, "2027-03-03")] // sin fecha escrita
    public void Resolver_con_vencimiento_automatico_vence_en_la_fecha_que_llegue_antes(string? escrita, string esperada)
    {
        var vigencia = CalculadoraEstadoDocumento.ResolverVigencia(
            aplicaVencimientoAutomatico: true, vigenciaMeses: 12, fechaEmision: new DateOnly(2026, 3, 3),
            fechaVencimientoManual: Fecha(escrita), noCaducaConfirmado: false);

        vigencia.Should().Be(VigenciaDocumento.VenceEl(Fecha(esperada)!.Value));
    }

    [Fact]
    public void Resolver_automatico_compara_con_el_fin_de_mes_ya_ajustado()
    {
        var vigencia = CalculadoraEstadoDocumento.ResolverVigencia(
            aplicaVencimientoAutomatico: true, vigenciaMeses: 1, fechaEmision: new DateOnly(2026, 1, 31),
            fechaVencimientoManual: new DateOnly(2026, 3, 1), noCaducaConfirmado: false);

        vigencia.Should().Be(VigenciaDocumento.VenceEl(new DateOnly(2026, 2, 28)));
    }

    [Fact]
    public void Resolver_automatico_sin_meses_vence_en_la_fecha_escrita()
    {
        var vigencia = CalculadoraEstadoDocumento.ResolverVigencia(
            aplicaVencimientoAutomatico: true, vigenciaMeses: null, fechaEmision: Hoy,
            fechaVencimientoManual: Hoy.AddDays(90), noCaducaConfirmado: false);

        vigencia.Should().Be(VigenciaDocumento.VenceEl(Hoy.AddDays(90)));
    }

    [Theory]
    [InlineData("2026-09-01", 12, "2026-09-01")] // anterior a la calculada: es propia del documento
    [InlineData("2027-03-03", 12, null)] // la calculada
    [InlineData("2030-01-01", 12, "2030-01-01")] // posterior: el plazo se acortó, pero sigue siendo un límite
    [InlineData(null, 12, null)]
    [InlineData("2026-09-01", null, "2026-09-01")] // sin meses no hay calculada
    public void La_fecha_propia_es_la_guardada_solo_si_no_es_la_calculada(string? guardada, int? meses, string? esperada)
    {
        CalculadoraEstadoDocumento.FechaVencimientoPropia(new DateOnly(2026, 3, 3), Fecha(guardada), meses)
            .Should().Be(Fecha(esperada));
    }

    [Theory]
    [InlineData("2027-03-03", "2026-03-05", null, true)] // la calculada
    [InlineData("2028-03-03", "2026-03-05", null, true)] // calculada con un plazo más largo: no llega antes
    [InlineData("2026-09-01", "2026-03-05", null, false)] // escrita, antes que la calculada
    [InlineData("2028-03-03", "2027-04-01", null, false)] // límite que solo cuenta con la emisión leída
    [InlineData("2027-03-03", "2026-03-05", "2026-10-01", false)] // la lectura trae uno anterior
    [InlineData("2027-03-03", "2026-03-05", "2027-03-05", true)]
    [InlineData("2027-03-03", null, "2026-10-01", true)] // sin emisión leída no hay nada que aplicar
    [InlineData(null, "2026-03-05", null, true)]
    public void La_vigencia_la_fija_el_plazo_si_ningun_vencimiento_llega_antes(
        string? guardada, string? emisionLeida, string? vencimientoLeido, bool esperado)
    {
        CalculadoraEstadoDocumento.LaVigenciaLaFijaElPlazo(
                new DateOnly(2026, 3, 3), Fecha(guardada), Fecha(emisionLeida), Fecha(vencimientoLeido), vigenciaMeses: 12)
            .Should().Be(esperado);
    }

    private static DateOnly? Fecha(string? iso) =>
        iso is null ? null : DateOnly.ParseExact(iso, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);

    [Fact]
    public void Resolver_automatico_sin_meses_queda_sin_confirmar_aunque_se_marque_no_caduca()
    {
        var vigencia = CalculadoraEstadoDocumento.ResolverVigencia(
            aplicaVencimientoAutomatico: true, vigenciaMeses: null, fechaEmision: Hoy,
            fechaVencimientoManual: null, noCaducaConfirmado: true);

        vigencia.Should().Be(VigenciaDocumento.SinConfirmar);
    }

    [Fact]
    public void Resolver_manual_con_fecha_vence_esa_fecha()
    {
        var vigencia = CalculadoraEstadoDocumento.ResolverVigencia(
            aplicaVencimientoAutomatico: false, vigenciaMeses: 12, fechaEmision: Hoy,
            fechaVencimientoManual: Hoy.AddDays(90), noCaducaConfirmado: false);

        vigencia.Should().Be(VigenciaDocumento.VenceEl(Hoy.AddDays(90)));
    }

    [Fact]
    public void Resolver_manual_sin_fecha_y_confirmado_no_caduca()
    {
        var vigencia = CalculadoraEstadoDocumento.ResolverVigencia(
            aplicaVencimientoAutomatico: false, vigenciaMeses: null, fechaEmision: Hoy,
            fechaVencimientoManual: null, noCaducaConfirmado: true);

        vigencia.Should().Be(VigenciaDocumento.NoCaduca);
    }

    [Fact]
    public void Resolver_manual_sin_fecha_ni_confirmacion_queda_sin_confirmar_y_nunca_no_caduca()
    {
        var vigencia = CalculadoraEstadoDocumento.ResolverVigencia(
            aplicaVencimientoAutomatico: false, vigenciaMeses: null, fechaEmision: Hoy,
            fechaVencimientoManual: null, noCaducaConfirmado: false);

        vigencia.Should().Be(VigenciaDocumento.SinConfirmar);
    }

    [Fact]
    public void Resolver_rechaza_fecha_manual_y_no_caduca_a_la_vez()
    {
        var resolver = () => CalculadoraEstadoDocumento.ResolverVigencia(
            aplicaVencimientoAutomatico: false, vigenciaMeses: null, fechaEmision: Hoy,
            fechaVencimientoManual: Hoy.AddDays(90), noCaducaConfirmado: true);

        resolver.Should().Throw<ArgumentException>();
    }
}
