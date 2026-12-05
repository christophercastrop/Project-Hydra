using System.Text.Json;
using CaeManager.Application.Inbound.Caducidades;
using CaeManager.Application.Inbound.ConfiguracionTenant;
using CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Application.Inbound.ContratosAcceso.Informes;
using CaeManager.Application.Tests.BandejaSalida;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Documentos;
using CaeManager.Application.Tests.Inbound.ContratosAcceso;
using CaeManager.Application.Tests.Inbound.Requisitos;
using CaeManager.Application.Tests.Integraciones;
using CaeManager.Application.Tests.Plantillas;
using CaeManager.Application.Tests.TiposDocumento;
using CaeManager.Application.BandejaSalida;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.Configuracion;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Domain.Trabajadores;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Inbound.Caducidades;

/// <summary>
/// Regla de fechas y emisión idempotente de las caducidades de Inbound (IN-42). Qué está vigente lo decide
/// <c>ValoradorRequisitoInbound</c>, el mismo de los demás informes; aquí se prueban la frontera del día, los plazos de 30, 15 y
/// 7 días, el interruptor C-1 y que repetir la pasada no duplica. Los datos son ficticios.
/// </summary>
public class CaducidadesInboundTests
{
    // Sábado 05/12/2026.
    private static readonly DateOnly Hoy = new(2026, 12, 5);
    private static readonly DateTime AhoraUtc = new(2026, 12, 5, 8, 0, 0, DateTimeKind.Utc);

    private readonly Guid _tenantContratista = Guid.NewGuid();
    private readonly Guid _usuario = Guid.NewGuid();
    private readonly ContratosAccesoQueryContextFalso _contratos = new();
    private readonly TiposDocumentoQueryContextFalso _tipos = new();
    private readonly PlantillaRequisitosRepositorioFalso _plantillas = new();
    private readonly List<EvidenciaInbound> _evidencias = [];
    private readonly List<ConfiguracionInboundTenant> _configuraciones = [];
    private readonly BandejaSalidaFalsa _bandeja = new();
    private readonly UnitOfWorkFalso _unidad = new();
    private readonly ContratoAcceso _contrato;
    private readonly PlantillaRequisitos _plantilla;
    private readonly TipoDocumento _seguro;

    public CaducidadesInboundTests()
    {
        var cliente = Guid.NewGuid();
        var centro = Guid.NewGuid();
        _contrato = ContratoAcceso.Crear(cliente, centro, Guid.NewGuid(), new DateOnly(2026, 1, 1), null, null);
        _contrato.VincularTenantContratista(_tenantContratista);
        _contratos.ListaContratos.Add(_contrato);
        _seguro = Tipo("Seguro de responsabilidad civil", AmbitoAplicacion.Empresa, GrupoTipoDocumento.SegurosYMutua);
        _plantilla = PlantillaRequisitos.ParaCentro(centro);
        Requisito(_seguro, ModoVigenciaRequisito.LaPoneElDocumento, null);
        _plantillas.Plantillas.Add(_plantilla);
    }

    // ── Regla de fechas ─────────────────────────────────────────────────────────

    [Theory]
    [InlineData(30, OlaAvisoVencimientoInbound.Dias30)]
    [InlineData(15, OlaAvisoVencimientoInbound.Dias15)]
    [InlineData(7, OlaAvisoVencimientoInbound.Dias7)]
    public void Al_dia_y_con_el_vencimiento_a_30_15_o_7_dias_toca_por_vencer_con_su_ola(int dias, OlaAvisoVencimientoInbound ola)
    {
        var caducidad = ReglaCaducidadInbound.Clasificar(
            EstadoAptitudInbound.Apto, null, Hoy.AddDays(dias), noAplica: false, loFijaOtroContrato: false, Hoy);

        caducidad.Should().Be(new CaducidadInbound(TipoCaducidadInbound.PorVencer, ola, EnTolerancia: false));
    }

    [Theory]
    [InlineData(31)]
    [InlineData(29)]
    [InlineData(16)]
    [InlineData(14)]
    [InlineData(8)]
    [InlineData(6)]
    [InlineData(1)]
    [InlineData(0)]
    public void Al_dia_y_fuera_de_las_olas_no_toca_nada_y_el_dia_del_vencimiento_todavia_vale(int dias)
    {
        ReglaCaducidadInbound.Clasificar(
            EstadoAptitudInbound.Apto, null, Hoy.AddDays(dias), noAplica: false, loFijaOtroContrato: false, Hoy).Should().BeNull();
    }

    [Fact]
    public void El_dia_siguiente_al_vencimiento_toca_caducado_fuera_de_tolerancia()
    {
        ReglaCaducidadInbound.Clasificar(
                EstadoAptitudInbound.NoApto, CausaNoAptitudInbound.Vencido, Hoy.AddDays(-1), noAplica: false, loFijaOtroContrato: false, Hoy)
            .Should().Be(new CaducidadInbound(TipoCaducidadInbound.Caducado, null, EnTolerancia: false));
    }

    [Fact]
    public void Vencido_dentro_de_su_tolerancia_toca_caducado_marcado()
    {
        ReglaCaducidadInbound.Clasificar(
                EstadoAptitudInbound.EnTolerancia, null, Hoy.AddDays(-3), noAplica: false, loFijaOtroContrato: false, Hoy)
            .Should().Be(new CaducidadInbound(TipoCaducidadInbound.Caducado, null, EnTolerancia: true));
    }

    [Theory]
    [InlineData(CausaNoAptitudInbound.SinDocumentoValidado)]
    [InlineData(CausaNoAptitudInbound.SinFechaDeVencimiento)]
    [InlineData(CausaNoAptitudInbound.NoAcreditado)]
    public void Un_no_apto_por_otra_causa_que_el_vencimiento_no_caduca(CausaNoAptitudInbound causa)
    {
        ReglaCaducidadInbound.Clasificar(
            EstadoAptitudInbound.NoApto, causa, Hoy.AddDays(-10), noAplica: false, loFijaOtroContrato: false, Hoy).Should().BeNull();
    }

    [Fact]
    public void Un_requisito_con_no_aplica_no_caduca_ni_avisa_aunque_traiga_una_fecha_pasada_o_proxima()
    {
        // Q11 (DECISION_LOG): el «No aplica» vale desde que se marca y un requisito marcado no caduca.
        foreach (var dias in new[] { -30, 7, 30 })
        {
            ReglaCaducidadInbound.Clasificar(
                EstadoAptitudInbound.Apto, null, Hoy.AddDays(dias), noAplica: true, loFijaOtroContrato: false, Hoy).Should().BeNull();
        }
    }

    [Fact]
    public void Un_estado_fijado_por_otro_contrato_o_sin_fecha_no_emite()
    {
        ReglaCaducidadInbound.Clasificar(
            EstadoAptitudInbound.NoApto, CausaNoAptitudInbound.Vencido, Hoy.AddDays(-1), noAplica: false, loFijaOtroContrato: true, Hoy)
            .Should().BeNull();
        ReglaCaducidadInbound.Clasificar(
            EstadoAptitudInbound.Apto, null, null, noAplica: false, loFijaOtroContrato: false, Hoy).Should().BeNull();
    }

    [Fact]
    public void Las_olas_son_las_del_selector_de_reclamacion()
    {
        OlasAvisoVencimientoInbound.Dias.Should().BeEquivalentTo(
            new[] { 30, 15, 7 }, "son los valores de OlaAvisoVencimientoInbound, los de IN-52a");
    }

    // ── Claves ──────────────────────────────────────────────────────────────────

    [Fact]
    public void La_clave_es_determinista_distingue_ola_y_fecha_y_cabe_en_la_columna()
    {
        var contrato = Guid.NewGuid();
        var tipo = Guid.NewGuid();
        var vence = new DateOnly(2027, 1, 4);

        var a = ClavesDeCaducidadInbound.De(contrato, null, tipo, vence, OlaAvisoVencimientoInbound.Dias30, revelaSalud: false);

        a.Should().Be(ClavesDeCaducidadInbound.De(contrato, null, tipo, vence, OlaAvisoVencimientoInbound.Dias30, false));
        a.Should().NotBe(ClavesDeCaducidadInbound.De(contrato, null, tipo, vence, OlaAvisoVencimientoInbound.Dias15, false));
        a.Should().NotBe(ClavesDeCaducidadInbound.De(contrato, null, tipo, vence.AddDays(1), OlaAvisoVencimientoInbound.Dias30, false));
        a.Should().NotBe(ClavesDeCaducidadInbound.De(contrato, Guid.NewGuid(), tipo, vence, OlaAvisoVencimientoInbound.Dias30, false));
        a.Length.Should().BeLessThan(200);
    }

    [Fact]
    public void La_clave_de_un_tipo_que_revela_salud_no_lleva_la_fecha_en_claro()
    {
        var vence = new DateOnly(2027, 1, 4);

        var clave = ClavesDeCaducidadInbound.De(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), vence, null, revelaSalud: true);

        clave.Should().StartWith("S:").And.NotContain("20270104");
        clave.Length.Should().BeLessThan(200);
    }

    // ── Emisión ─────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Con_la_cadena_apagada_no_emite_nada_aunque_haya_documentos_vencidos()
    {
        Dar(_seguro, venc: Hoy.AddDays(-20));

        var resultado = await Emitir();

        resultado.CadenaApagada.Should().BeTrue();
        _bandeja.Registrados.Should().BeEmpty();
        _unidad.VecesGuardado.Should().Be(0);
    }

    [Theory]
    [InlineData(ModoCadena.Activa)]
    [InlineData(ModoCadena.SoloProponer)]
    public async Task Con_la_cadena_encendida_emite_el_por_vencer_con_su_ola(ModoCadena modo)
    {
        Encender(modo);
        Dar(_seguro, venc: Hoy.AddDays(15));

        var resultado = await Emitir();

        resultado.Should().Be(new ResultadoEmisionCaducidades(false, 0, 1, 0));
        var evento = _bandeja.Registrados.Should().ContainSingle().Subject.Evento.Should().BeOfType<DocumentoPorVencer>().Subject;
        evento.Ola.Should().Be(OlaAvisoVencimientoInbound.Dias15);
        evento.Vencimiento.Should().Be(Hoy.AddDays(15));
        evento.ContratoAccesoId.Should().Be(_contrato.Id);
        evento.TipoDocumentoId.Should().Be(_seguro.Id);
        evento.Sujeto.Should().Be(SujetoDelRequisitoInbound.EmpresaContratista);
        evento.Tipo.Should().Be("Inbound.DocumentoPorVencer");
    }

    [Fact]
    public async Task Repetir_la_pasada_el_mismo_dia_no_duplica_los_hechos()
    {
        Encender(ModoCadena.Activa);
        Dar(_seguro, venc: Hoy.AddDays(7));
        var formacion = Tipo("Carné de operador", AmbitoAplicacion.Empresa, GrupoTipoDocumento.HabilitacionesYOficios);
        Requisito(formacion, ModoVigenciaRequisito.LaPoneElDocumento, null);
        Dar(formacion, venc: Hoy.AddDays(-2));

        var primera = await Emitir();
        var segunda = await Emitir();

        primera.Should().Be(new ResultadoEmisionCaducidades(false, 1, 1, 0));
        segunda.Should().Be(new ResultadoEmisionCaducidades(false, 0, 0, 2), "los dos hechos ya estaban en la bandeja");
        _bandeja.Registrados.Should().HaveCount(2);
    }

    [Fact]
    public async Task El_caducado_se_emite_una_sola_vez_aunque_el_servicio_corra_otros_dias()
    {
        Encender(ModoCadena.Activa);
        Dar(_seguro, venc: Hoy.AddDays(-1));

        await Emitir(Hoy);
        await Emitir(Hoy.AddDays(1));
        await Emitir(Hoy.AddDays(30));

        var caducado = _bandeja.Registrados.Should().ContainSingle().Subject.Evento.Should().BeOfType<DocumentoCaducado>().Subject;
        caducado.Vencimiento.Should().Be(Hoy.AddDays(-1));
        caducado.EnTolerancia.Should().BeFalse();
    }

    [Fact]
    public async Task Frontera_del_dia_el_dia_del_vencimiento_no_emite_y_al_siguiente_caduca()
    {
        Encender(ModoCadena.Activa);
        Dar(_seguro, venc: Hoy);

        (await Emitir(Hoy)).Should().Be(new ResultadoEmisionCaducidades(false, 0, 0, 0));
        (await Emitir(Hoy.AddDays(1))).Should().Be(new ResultadoEmisionCaducidades(false, 1, 0, 0));
    }

    [Fact]
    public async Task Un_documento_renovado_que_vuelve_a_vencer_emite_otro_hecho()
    {
        Encender(ModoCadena.Activa);
        Dar(_seguro, venc: Hoy.AddDays(-1));
        await Emitir();
        Dar(_seguro, venc: Hoy.AddDays(30));

        // El valorador se queda con el mejor documento: el renovado, que ahora avisa a 30 días.
        var resultado = await Emitir();

        resultado.PorVencer.Should().Be(1);
        _bandeja.Registrados.Select(r => r.Evento.GetType()).Should().BeEquivalentTo(
            new[] { typeof(DocumentoCaducado), typeof(DocumentoPorVencer) });
    }

    [Fact]
    public async Task Un_tipo_que_revela_salud_emite_sin_fecha_ni_ola_y_con_la_clave_con_huella()
    {
        Encender(ModoCadena.Activa);
        var aptitud = Tipo("Certificado de aptitud", AmbitoAplicacion.Empresa, GrupoTipoDocumento.VigilanciaDeLaSalud,
            SensibilidadDocumental.CategoriaEspecialSalud);
        aptitud.EstablecerSoloConclusionAptitud(true);
        Requisito(aptitud, ModoVigenciaRequisito.Fija, 12);
        Dar(_seguro, venc: Hoy.AddDays(100));
        Dar(aptitud, emision: Hoy.AddMonths(-12).AddDays(-3), conclusion: ConclusionAptitud.Apto);

        await Emitir();

        var caducado = _bandeja.Registrados.Select(r => r.Evento).OfType<DocumentoCaducado>().Should().ContainSingle().Subject;
        caducado.Vencimiento.Should().BeNull();
        caducado.ClaveIdempotencia.Should().StartWith("S:");
        JsonSerializer.Serialize(caducado, caducado.GetType()).Should()
            .Contain("\"Vencimiento\":null", "el payload no lleva la fecha de un tipo que revela salud");
        JsonSerializer.Serialize(caducado, caducado.GetType()).Should().NotContain("Clave");
    }

    [Fact]
    public async Task Un_contrato_que_no_cuenta_hoy_no_emite()
    {
        Encender(ModoCadena.Activa);
        Dar(_seguro, venc: Hoy.AddDays(-5));
        _contrato.Suspender();

        (await Emitir()).Should().Be(new ResultadoEmisionCaducidades(false, 0, 0, 0));
    }

    // ── Preparación ─────────────────────────────────────────────────────────────

    private Task<ResultadoEmisionCaducidades> Emitir(DateOnly? dia = null) =>
        new EmisorCaducidadesInbound(
            new ConfiguracionQueryContextFalso(_configuraciones), _contratos, new EvidenciasQueryContextFalso(_evidencias),
            new PlantillasRequisitosQueryContextFalso(_plantillas), _tipos, new ClavesDeBandejaFalsas(_bandeja), _bandeja, _unidad)
            .EmitirAsync(dia ?? Hoy, CancellationToken.None);

    private void Encender(ModoCadena modo)
    {
        var configuracion = ConfiguracionInboundTenant.PorOmision();
        configuracion.CambiarModo(CadenaInbound.DocumentoCaducado, modo, _usuario, AhoraUtc);
        _configuraciones.Add(configuracion);
    }

    private TipoDocumento Tipo(
        string nombre, AmbitoAplicacion ambito, GrupoTipoDocumento grupo,
        SensibilidadDocumental sensibilidad = SensibilidadDocumental.SinDatosPersonales)
    {
        var tipo = new TipoDocumento(nombre, 12, aplicaVencimientoAutomatico: true, orden: 1, ambito, sensibilidad: sensibilidad);
        tipo.EstablecerGrupo(grupo);
        _tipos.ListaTiposDocumento.Add(tipo);
        return tipo;
    }

    private void Requisito(TipoDocumento tipo, ModoVigenciaRequisito modo, int? meses) =>
        _plantilla.AnadirRequisito(tipo, requisitoBase: null, new AtributosRequisito(
            OrigenRequisito.PropioTenant, modo, meses, null, true, null, DestinatarioRequisito.Todos, TiposContratacion.Todos, [],
            AmbitoDocumentoRequisito.GeneralTec));

    private void Dar(TipoDocumento tipo, DateOnly? venc = null, DateOnly? emision = null, ConclusionAptitud? conclusion = null) =>
        _evidencias.Add(EvidenciaInbound.Registrar(
            new EvidenciaInbound.Procedencia(_contrato.Id, _tenantContratista, Guid.NewGuid(), Guid.NewGuid()),
            tipo.Id, new EvidenciaInbound.Sujeto(null, "Montajes Moncayo S.L.", null),
            emision ?? new DateOnly(2026, 1, 1), venc, soloConclusionAptitud: conclusion is not null, conclusion,
            conclusion is null ? new EvidenciaInbound.ArchivoCopiado($"{Guid.NewGuid():N}/copia.pdf", new string('a', 64)) : null,
            _usuario, AhoraUtc));

    private sealed class ConfiguracionQueryContextFalso(List<ConfiguracionInboundTenant> configuraciones) : IConfiguracionInboundQueryContext
    {
        public IQueryable<ConfiguracionInboundTenant> ConfiguracionesInboundTenant =>
            new TestAsyncQueryable<ConfiguracionInboundTenant>(configuraciones.AsQueryable());

        public IQueryable<CambioConfiguracionInbound> CambiosConfiguracionInbound =>
            new TestAsyncQueryable<CambioConfiguracionInbound>(new List<CambioConfiguracionInbound>().AsQueryable());
    }

    private sealed class EvidenciasQueryContextFalso(List<EvidenciaInbound> evidencias) : IEvidenciasInboundQueryContext
    {
        public IQueryable<EvidenciaInbound> EvidenciasInbound => new TestAsyncQueryable<EvidenciaInbound>(evidencias.AsQueryable());
    }

    /// <summary>Las claves que la bandeja falsa ya tiene: lo mismo que lee el índice único de la real.</summary>
    private sealed class ClavesDeBandejaFalsas(BandejaSalidaFalsa bandeja) : IClavesDeBandejaSalida
    {
        public Task<IReadOnlySet<string>> YaRegistradasAsync(
            string tipo, IReadOnlyCollection<string> claves, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlySet<string>>(bandeja.Registrados
                .Where(r => r.Evento.Tipo == tipo && claves.Contains(r.Evento.ClaveIdempotencia))
                .Select(r => r.Evento.ClaveIdempotencia).ToHashSet());
    }
}
