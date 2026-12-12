using System.Text.Json;
using CaeManager.Application.Inbound.Caducidades;
using CaeManager.Application.Inbound.ConfiguracionTenant;
using CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;
using CaeManager.Application.Inbound.ContratosAcceso.Cumplimiento;
using CaeManager.Application.Inbound.ContratosAcceso.Eventos;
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
using CaeManager.Domain.Inbound.CatalogoBase;
using CaeManager.Domain.Inbound.Configuracion;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.Cumplimiento;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Domain.Trabajadores;
using FluentAssertions;
using Microsoft.Extensions.Logging;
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
    private readonly PlantillasRequisitosQueryContextFalso _plantillasConsulta;
    private readonly List<EvidenciaInbound> _evidencias = [];
    private readonly List<ConfiguracionInboundTenant> _configuraciones = [];
    private readonly BandejaSalidaFalsa _bandeja = new();
    private readonly UnitOfWorkFalso _unidad = new();
    private readonly ContratoAcceso _contrato;
    private readonly PlantillaRequisitos _plantilla;
    private readonly TipoDocumento _seguro;

    public CaducidadesInboundTests()
    {
        _plantillasConsulta = new PlantillasRequisitosQueryContextFalso(_plantillas);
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
    [InlineData(29, OlaAvisoVencimientoInbound.Dias30)]
    [InlineData(16, OlaAvisoVencimientoInbound.Dias30)]
    [InlineData(15, OlaAvisoVencimientoInbound.Dias15)]
    [InlineData(14, OlaAvisoVencimientoInbound.Dias15)]
    [InlineData(8, OlaAvisoVencimientoInbound.Dias15)]
    [InlineData(7, OlaAvisoVencimientoInbound.Dias7)]
    [InlineData(6, OlaAvisoVencimientoInbound.Dias7)]
    [InlineData(1, OlaAvisoVencimientoInbound.Dias7)]
    public void Al_dia_y_con_el_vencimiento_a_30_dias_o_menos_toca_por_vencer_con_la_ola_mas_pequena_que_lo_cubre(
        int dias, OlaAvisoVencimientoInbound ola)
    {
        var caducidad = ReglaCaducidadInbound.Clasificar(
            EstadoAptitudInbound.Apto, null, Hoy.AddDays(dias), noAplica: false, loFijaOtroContrato: false, Hoy);

        caducidad.Should().Be(new CaducidadInbound(TipoCaducidadInbound.PorVencer, ola, EnTolerancia: false));
    }

    [Theory]
    [InlineData(100)]
    [InlineData(45)]
    [InlineData(31)]
    [InlineData(0)]
    public void Al_dia_a_mas_de_30_dias_no_toca_nada_y_el_dia_del_vencimiento_todavia_vale(int dias)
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

        var porVencer30 = new CaducidadInbound(TipoCaducidadInbound.PorVencer, OlaAvisoVencimientoInbound.Dias30, false);
        var porVencer15 = new CaducidadInbound(TipoCaducidadInbound.PorVencer, OlaAvisoVencimientoInbound.Dias15, false);
        var a = ClavesDeCaducidadInbound.De(contrato, null, tipo, vence, porVencer30);

        a.Should().Be(ClavesDeCaducidadInbound.De(contrato, null, tipo, vence, porVencer30));
        a.Should().NotBe(ClavesDeCaducidadInbound.De(contrato, null, tipo, vence, porVencer15));
        a.Should().NotBe(ClavesDeCaducidadInbound.De(contrato, null, tipo, vence.AddDays(1), porVencer30));
        a.Should().NotBe(ClavesDeCaducidadInbound.De(contrato, Guid.NewGuid(), tipo, vence, porVencer30));
        a.Length.Should().BeLessThan(200);
    }

    [Fact]
    public void La_clave_de_un_caducado_distingue_la_fase_de_tolerancia_de_la_de_fuera()
    {
        var contrato = Guid.NewGuid();
        var tipo = Guid.NewGuid();
        var vence = new DateOnly(2027, 1, 4);

        var enTolerancia = ClavesDeCaducidadInbound.De(
            contrato, null, tipo, vence, new CaducidadInbound(TipoCaducidadInbound.Caducado, null, EnTolerancia: true));
        var fuera = ClavesDeCaducidadInbound.De(
            contrato, null, tipo, vence, new CaducidadInbound(TipoCaducidadInbound.Caducado, null, EnTolerancia: false));

        enTolerancia.Should().NotBe(fuera);
        fuera.Length.Should().BeLessThan(200);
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

    [Theory]
    [InlineData(-3)]   // caducó hace 3 días: sin salud sería un DocumentoCaducado
    [InlineData(10)]   // vence dentro de 10 días: sin salud sería un DocumentoPorVencer de la ola de 15
    [InlineData(30)]
    public async Task Un_tipo_que_revela_salud_no_emite_ningun_hecho_ni_caducado_ni_por_vencer(int diasHastaElVencimiento)
    {
        // Art. 9 RGPD, falla cerrado: que el hecho exista ya delataría la conclusión médica. Pendiente de decisión de producto
        // (hecho neutro).
        Encender(ModoCadena.Activa);
        var pilar = Guid.NewGuid();
        var aptitud = Tipo("Certificado de aptitud", AmbitoAplicacion.Trabajador, GrupoTipoDocumento.VigilanciaDeLaSalud,
            SensibilidadDocumental.CategoriaEspecialSalud);
        aptitud.EstablecerSoloConclusionAptitud(true);
        Requisito(aptitud, ModoVigenciaRequisito.Fija, 12);
        // Control positivo: un tipo sin salud, en el mismo contrato y de otro Trabajador, caducado, sí emite.
        var formacion = Tipo("Carné de operador", AmbitoAplicacion.Trabajador, GrupoTipoDocumento.HabilitacionesYOficios,
            SensibilidadDocumental.DatosPersonales);
        Requisito(formacion, ModoVigenciaRequisito.LaPoneElDocumento, null);
        Dar(_seguro, venc: Hoy.AddDays(100));
        Dar(formacion, venc: Hoy.AddDays(-2), trabajador: pilar);
        // Fija 12 meses: vence emision + 12 meses.
        Dar(aptitud, emision: Hoy.AddMonths(-12).AddDays(diasHastaElVencimiento), conclusion: ConclusionAptitud.Apto, trabajador: pilar);

        var resultado = await Emitir();

        resultado.Should().Be(new ResultadoEmisionCaducidades(false, 1, 0, 0), "solo el carné sin salud caducó");
        var emitido = _bandeja.Registrados.Should().ContainSingle().Subject.Evento.Should().BeOfType<DocumentoCaducado>().Subject;
        emitido.TipoDocumentoId.Should().Be(formacion.Id, "ninguno de los hechos es del certificado de aptitud");
    }

    // ── Olas recuperables ───────────────────────────────────────────────────────

    [Fact]
    public async Task Un_dia_saltado_emite_la_ola_que_lo_cubre_una_sola_vez_y_el_dia_siguiente_no_la_repite()
    {
        Encender(ModoCadena.Activa);
        Dar(_seguro, venc: Hoy.AddDays(6)); // el servicio no corrió el día en que faltaban 7

        (await Emitir(Hoy)).Should().Be(new ResultadoEmisionCaducidades(false, 0, 1, 0));
        (await Emitir(Hoy.AddDays(1))).Should().Be(new ResultadoEmisionCaducidades(false, 0, 0, 1), "faltan 5: la misma ola de 7");

        var evento = _bandeja.Registrados.Should().ContainSingle().Subject.Evento.Should().BeOfType<DocumentoPorVencer>().Subject;
        evento.Ola.Should().Be(OlaAvisoVencimientoInbound.Dias7);
        evento.Vencimiento.Should().Be(Hoy.AddDays(6));
    }

    [Fact]
    public async Task Un_documento_validado_despues_de_la_pasada_emite_su_ola_y_las_siguientes_olas_siguen_emitiendo()
    {
        Encender(ModoCadena.Activa);
        (await Emitir(Hoy)).Should().Be(new ResultadoEmisionCaducidades(false, 0, 0, 0), "todavía no hay documento validado");
        Dar(_seguro, venc: Hoy.AddDays(28)); // se valida cuando ya pasó el día de la ola de 30

        (await Emitir(Hoy)).Should().Be(new ResultadoEmisionCaducidades(false, 0, 1, 0));
        (await Emitir(Hoy.AddDays(1))).Should().Be(new ResultadoEmisionCaducidades(false, 0, 0, 1), "faltan 27: la misma ola de 30");
        (await Emitir(Hoy.AddDays(13))).Should().Be(new ResultadoEmisionCaducidades(false, 0, 1, 0), "faltan 15: ola nueva");
        (await Emitir(Hoy.AddDays(14))).Should().Be(new ResultadoEmisionCaducidades(false, 0, 0, 1));

        _bandeja.Registrados.Select(r => ((DocumentoPorVencer)r.Evento).Ola).Should().BeEquivalentTo(
            new[] { OlaAvisoVencimientoInbound.Dias30, OlaAvisoVencimientoInbound.Dias15 });
    }

    [Fact]
    public async Task A_mas_de_30_dias_no_emite_nada()
    {
        Encender(ModoCadena.Activa);
        Dar(_seguro, venc: Hoy.AddDays(31));

        (await Emitir()).Should().Be(new ResultadoEmisionCaducidades(false, 0, 0, 0));
    }

    // ── Fin de la tolerancia ────────────────────────────────────────────────────

    [Fact]
    public async Task Con_tolerancia_emite_un_caducado_al_vencer_y_otro_fuera_de_tolerancia_al_acabar_esta()
    {
        Encender(ModoCadena.Activa);
        var carne = Tipo("Carné de operador", AmbitoAplicacion.Empresa, GrupoTipoDocumento.HabilitacionesYOficios);
        Requisito(carne, ModoVigenciaRequisito.LaPoneElDocumento, null, tolerancia: 5);
        Dar(carne, venc: Hoy);

        (await Emitir(Hoy)).Should().Be(new ResultadoEmisionCaducidades(false, 0, 0, 0), "el día del vencimiento todavía vale");
        (await Emitir(Hoy.AddDays(1))).Should().Be(new ResultadoEmisionCaducidades(false, 1, 0, 0));
        (await Emitir(Hoy.AddDays(5))).Should().Be(new ResultadoEmisionCaducidades(false, 0, 0, 1), "último día de tolerancia: nada nuevo");
        (await Emitir(Hoy.AddDays(6))).Should().Be(new ResultadoEmisionCaducidades(false, 1, 0, 0), "acabó la tolerancia");
        (await Emitir(Hoy.AddDays(7))).Should().Be(new ResultadoEmisionCaducidades(false, 0, 0, 1));

        var caducados = _bandeja.Registrados.Select(r => r.Evento).OfType<DocumentoCaducado>().ToList();
        caducados.Select(c => c.EnTolerancia).Should().Equal(true, false);
        caducados.Select(c => c.ClaveIdempotencia).Distinct().Should().HaveCount(2, "cada fase tiene su propia clave");
        caducados.Should().OnlyContain(c => c.Vencimiento == Hoy);
    }

    [Fact]
    public async Task Pasar_directamente_a_fuera_de_tolerancia_emite_solo_el_de_fuera()
    {
        Encender(ModoCadena.Activa);
        var carne = Tipo("Carné de operador", AmbitoAplicacion.Empresa, GrupoTipoDocumento.HabilitacionesYOficios);
        Requisito(carne, ModoVigenciaRequisito.LaPoneElDocumento, null, tolerancia: 5);
        Dar(carne, venc: Hoy);

        // El servicio estuvo parado durante toda la tolerancia.
        (await Emitir(Hoy.AddDays(9))).Should().Be(new ResultadoEmisionCaducidades(false, 1, 0, 0));

        _bandeja.Registrados.Should().ContainSingle().Subject.Evento.Should().BeOfType<DocumentoCaducado>()
            .Which.EnTolerancia.Should().BeFalse();
    }

    [Fact]
    public async Task Sin_tolerancia_un_unico_caducado_fuera_de_tolerancia()
    {
        Encender(ModoCadena.Activa);
        Dar(_seguro, venc: Hoy.AddDays(-1));

        await Emitir(Hoy);
        await Emitir(Hoy.AddDays(1));

        _bandeja.Registrados.Should().ContainSingle().Subject.Evento.Should().BeOfType<DocumentoCaducado>()
            .Which.EnTolerancia.Should().BeFalse();
    }

    // ── «No aplica» persistido (ExcepcionRequisito) ─────────────────────────────

    [Fact]
    public async Task Un_No_aplica_persistido_vale_solo_desde_que_se_marca_y_no_retira_lo_ya_emitido()
    {
        // DECISION_LOG Q11: el «No aplica» vale desde que se marca; un requisito marcado no caduca ni avisa.
        Encender(ModoCadena.Activa);
        var carne = Tipo("Carné de operador", AmbitoAplicacion.Empresa, GrupoTipoDocumento.HabilitacionesYOficios);
        var requisito = Requisito(carne, ModoVigenciaRequisito.LaPoneElDocumento, null);
        Dar(carne, venc: Hoy.AddDays(10));
        Dar(_seguro, venc: Hoy.AddDays(100));

        // Antes de marcarlo avisa (vence dentro de 10 días: ola de 15).
        (await Emitir(Hoy)).Should().Be(new ResultadoEmisionCaducidades(false, 0, 1, 0));

        var marcadoEl = Hoy.AddDays(1);
        _plantillasConsulta.Excepciones.Add(ExcepcionRequisito.Marcar(
            _contrato.Id, requisito, sujetoId: null, "Lo cubre la obra principal", "Ana Ruiz", "Directora de PRL", Guid.NewGuid(),
            _usuario, vigenteDesde: marcadoEl, vigenteHasta: null, hoy: marcadoEl));

        // El día antes de que valga no cambia nada (ya estaba emitido); desde que se marca, ni caduca ni avisa.
        (await Emitir(Hoy)).Should().Be(new ResultadoEmisionCaducidades(false, 0, 0, 1));
        (await Emitir(Hoy.AddDays(8))).Should().Be(new ResultadoEmisionCaducidades(false, 0, 0, 0), "faltan 2 días: avisaría la ola de 7");
        (await Emitir(Hoy.AddDays(11))).Should().Be(new ResultadoEmisionCaducidades(false, 0, 0, 0), "vencido: caducaría");

        _bandeja.Registrados.Should().ContainSingle("lo emitido antes de marcarlo no se retira");
    }

    [Fact]
    public async Task Un_contrato_que_no_cuenta_hoy_no_emite()
    {
        Encender(ModoCadena.Activa);
        Dar(_seguro, venc: Hoy.AddDays(-5));
        _contrato.Suspender();

        (await Emitir()).Should().Be(new ResultadoEmisionCaducidades(false, 0, 0, 0));
    }

    [Fact]
    public async Task El_suscriptor_materializa_el_caducado_y_repetir_el_mismo_evento_no_duplica_el_historial()
    {
        Encender(ModoCadena.Activa);
        Dar(_seguro, venc: Hoy.AddDays(-1));
        await Emitir(Hoy);
        var hecho = _bandeja.Registrados.Should().ContainSingle().Subject.Evento;
        var evento = new EventoBandejaSalidaLeido(Guid.NewGuid(), hecho.Tipo, hecho.VersionEsquema, hecho.AgregadoId, "{}", AhoraUtc);
        var contexto = new CumplimientoFalso();
        var suscriptor = CrearSuscriptor(contexto);

        foreach (var entrega in new[] { evento, evento })
        {
            if (suscriptor.Atiende(entrega.Tipo))
                await suscriptor.ProcesarAsync(entrega, CancellationToken.None);
        }

        contexto.Actuales.Should().ContainSingle().Which.Estado.Should().Be(nameof(EstadoAptitudInbound.NoApto));
        var cambio = contexto.Historial.Should().ContainSingle().Which;
        cambio.Causa.Should().Be(nameof(CausaNoAptitudInbound.Vencido));
        cambio.FechaEfecto.Should().Be(DiaDeNegocio.Hoy(new RelojCumplimiento()));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Las_validaciones_del_lunes_y_del_martes_procesadas_el_miercoles_no_acreditan_su_dia_sino_el_miercoles(
        bool martesPrimero)
    {
        var lunes = Hoy.AddDays(2);
        var martes = lunes.AddDays(1);
        var miercoles = martes.AddDays(1);
        var otroTipo = Tipo("Licencia", AmbitoAplicacion.Empresa, GrupoTipoDocumento.HabilitacionesYOficios);
        Requisito(otroTipo, ModoVigenciaRequisito.LaPoneElDocumento, null);
        var contexto = new CumplimientoFalso();
        await CrearSuscriptor(contexto).ProcesarAsync(new(Guid.NewGuid(), RecalcularCumplimientoInbound.TipoEstable,
            1, _contrato.Id, "{}", AhoraUtc), CancellationToken.None);

        Dar(_seguro, venc: miercoles.AddDays(10), validadaEnUtc: DiaDeNegocio.InicioEnUtc(lunes));
        var avisoDeB = Aviso(contexto, _evidencias[^1], aceptada: true);
        Dar(otroTipo, venc: miercoles.AddDays(10), validadaEnUtc: DiaDeNegocio.InicioEnUtc(martes));
        var avisoDeA = Aviso(contexto, _evidencias[^1], aceptada: true);
        var suscriptor = CrearSuscriptor(contexto, DiaDeNegocio.InicioEnUtc(miercoles));
        var entregas = martesPrimero ? new[] { avisoDeA, avisoDeB } : new[] { avisoDeB, avisoDeA };

        await suscriptor.ProcesarAsync(entregas[0], CancellationToken.None);
        contexto.Actuales.Should().OnlyContain(f => f.Estado == nameof(EstadoAptitudInbound.Apto));
        contexto.CambioAFecha(otroTipo.Id, lunes)!.Estado.Should().Be(nameof(EstadoAptitudInbound.NoApto));
        if (!martesPrimero)
            contexto.CambioAFecha(otroTipo.Id, miercoles)!.FechaEfecto.Should().Be(miercoles);

        await suscriptor.ProcesarAsync(entregas[1], CancellationToken.None);
        // Solo degradar (#393): una validación procesada tarde no acredita su día; el Apto se fecha el día de proceso.
        foreach (var tipo in new[] { _seguro.Id, otroTipo.Id })
        {
            foreach (var dia in new[] { lunes, martes })
                contexto.CambioAFecha(tipo, dia)!.Estado.Should().Be(nameof(EstadoAptitudInbound.NoApto), $"el {dia} es anterior al proceso");
            var acreditacion = contexto.CambioAFecha(tipo, miercoles)!;
            (acreditacion.Estado, acreditacion.FechaEfecto).Should().Be((nameof(EstadoAptitudInbound.Apto), miercoles));
        }
        contexto.Historial.Should().NotContain(c => c.FechaEfecto < miercoles && c.Estado == nameof(EstadoAptitudInbound.Apto));
    }

    [Fact]
    public async Task El_rechazo_del_lunes_sigue_en_el_historial_si_ya_se_proceso_la_revalidacion_del_martes()
    {
        var lunes = Hoy.AddDays(2);
        var martes = lunes.AddDays(1);
        var contexto = new CumplimientoFalso();
        Dar(_seguro, venc: martes.AddDays(10));
        var evidencia = _evidencias.Single();
        await CrearSuscriptor(contexto).ProcesarAsync(Aviso(contexto, evidencia, aceptada: true), CancellationToken.None);
        evidencia.Rechazar(CausaRechazoAcreditacion.DatosErroneos, "Motivo de prueba", _usuario,
            DiaDeNegocio.InicioEnUtc(martes).AddMinutes(-1));
        var rechazo = Aviso(contexto, evidencia, aceptada: false);
        evidencia.Validar(_usuario, DiaDeNegocio.InicioEnUtc(martes));
        var revalidacion = Aviso(contexto, evidencia, aceptada: true);
        var suscriptor = CrearSuscriptor(contexto, DiaDeNegocio.InicioEnUtc(martes.AddDays(1)));

        await suscriptor.ProcesarAsync(revalidacion, CancellationToken.None);
        await suscriptor.ProcesarAsync(rechazo, CancellationToken.None);
        await suscriptor.ProcesarAsync(rechazo, CancellationToken.None);

        var cambio = contexto.CambioAFecha(_seguro.Id, lunes)!;
        (cambio.Estado, cambio.Causa, cambio.FechaEfecto).Should()
            .Be((nameof(EstadoAptitudInbound.NoApto), nameof(CausaNoAptitudInbound.SinDocumentoValidado), lunes));
        // La revalidación del martes se procesa el miércoles: no acredita el martes, su Apto se fecha el miércoles.
        contexto.CambioAFecha(_seguro.Id, martes)!.Estado.Should().Be(nameof(EstadoAptitudInbound.NoApto));
        var acreditacion = contexto.CambioAFecha(_seguro.Id, martes.AddDays(1))!;
        (acreditacion.Estado, acreditacion.FechaEfecto).Should().Be((nameof(EstadoAptitudInbound.Apto), martes.AddDays(1)));
        contexto.Actuales.Should().ContainSingle().Which.Estado.Should().Be(nameof(EstadoAptitudInbound.Apto));
        contexto.Historial.Should().ContainSingle(c => c.FechaEfecto == lunes);
    }

    [Fact]
    public async Task Un_rechazo_tras_una_validacion_del_mismo_dia_corrige_el_cierre_del_lunes()
    {
        var lunes = Hoy.AddDays(2);
        var martes = lunes.AddDays(1);
        var inicioDelLunes = DiaDeNegocio.InicioEnUtc(lunes);
        var inicioDelMartes = DiaDeNegocio.InicioEnUtc(martes);
        var contexto = new CumplimientoFalso();
        Dar(_seguro, venc: martes.AddDays(10), validadaEnUtc: inicioDelLunes);
        var evidencia = _evidencias.Single();
        await CrearSuscriptor(contexto, inicioDelLunes).ProcesarAsync(Aviso(contexto, evidencia, aceptada: true), CancellationToken.None);
        evidencia.Rechazar(CausaRechazoAcreditacion.DatosErroneos, "Motivo de prueba", _usuario, inicioDelMartes.AddMinutes(-1));

        await CrearSuscriptor(contexto, inicioDelMartes).ProcesarAsync(Aviso(contexto, evidencia, aceptada: false), CancellationToken.None);

        var lunesAlCierre = contexto.CambioAFecha(_seguro.Id, lunes)!;
        (lunesAlCierre.Estado, lunesAlCierre.Causa).Should()
            .Be((nameof(EstadoAptitudInbound.NoApto), nameof(CausaNoAptitudInbound.SinDocumentoValidado)));
    }

    [Fact]
    public async Task Un_rechazo_con_ticks_truncados_validado_el_mismo_dia_y_procesado_al_dia_siguiente_se_registra_en_su_dia()
    {
        var lunes = Hoy.AddDays(2);
        var martes = lunes.AddDays(1);
        var contexto = new CumplimientoFalso();
        // La fila nace sin evidencia; la validación del lunes no llega a procesarse antes que su rechazo.
        await CrearSuscriptor(contexto).ProcesarAsync(new(Guid.NewGuid(), RecalcularCumplimientoInbound.TipoEstable, 1, _contrato.Id,
            "{}", AhoraUtc), CancellationToken.None);
        Dar(_seguro, venc: martes.AddDays(10), validadaEnUtc: DiaDeNegocio.InicioEnUtc(lunes).AddHours(8));
        var evidencia = _evidencias.Single();
        var rechazo = DiaDeNegocio.InicioEnUtc(lunes).AddHours(9);
        evidencia.Rechazar(CausaRechazoAcreditacion.DatosErroneos, "Motivo de prueba", _usuario, rechazo.AddTicks(7));
        var aviso = Aviso(contexto, evidencia, aceptada: false);
        // Simula el mismo rechazo releído de una columna timestamptz, mientras el JSON conserva los ticks.
        typeof(EvidenciaInbound).GetProperty(nameof(EvidenciaInbound.RechazadaEnUtc))!.SetValue(evidencia, rechazo);

        await CrearSuscriptor(contexto, DiaDeNegocio.InicioEnUtc(martes).AddHours(9)).ProcesarAsync(aviso, CancellationToken.None);

        // La evidencia rechazada no cuenta ningún día: el lunes conserva el «No apto» grabado el sábado y nada lo acredita.
        contexto.CambioAFecha(_seguro.Id, lunes)!.Estado.Should().Be(nameof(EstadoAptitudInbound.NoApto));
        contexto.Historial.Should().NotContain(c => c.Estado == nameof(EstadoAptitudInbound.Apto));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Un_aviso_v1_atrasado_de_un_rechazo_degrada_su_dia_y_solo_se_registra_como_incierto_si_no_es_recuperable(
        bool ambiguo, bool publicadoTrasMedianoche)
    {
        var lunes = Hoy.AddDays(2);
        var martes = lunes.AddDays(1);
        var instante = DiaDeNegocio.InicioEnUtc(martes).AddMinutes(-2);
        Dar(_seguro, venc: martes.AddDays(10));
        if (ambiguo)
            Dar(_seguro, venc: martes.AddDays(10));
        var contexto = new CumplimientoFalso();
        await CrearSuscriptor(contexto).ProcesarAsync(new(Guid.NewGuid(), RecalcularCumplimientoInbound.TipoEstable, 1, _contrato.Id,
            "{}", AhoraUtc), CancellationToken.None);
        contexto.CambioAFecha(_seguro.Id, lunes)!.Estado.Should().Be(nameof(EstadoAptitudInbound.Apto));
        _evidencias[0].Rechazar(CausaRechazoAcreditacion.DatosErroneos, "Motivo de prueba", _usuario, instante);
        if (ambiguo)
            _evidencias[1].Rechazar(CausaRechazoAcreditacion.DatosErroneos, "Motivo de prueba", _usuario, instante.AddMinutes(-1));
        var publicacion = instante.AddMinutes(publicadoTrasMedianoche ? 3 : 1);
        var antiguo = contexto.Registrar(new EventoBandejaSalidaLeido(Guid.NewGuid(), RecalcularCumplimientoInbound.TipoPorVeredicto,
            1, _contrato.Id, JsonSerializer.Serialize(new { ContratoAccesoId = _contrato.Id }), publicacion));
        var registro = new RegistroFalso();

        await CrearSuscriptor(contexto, DiaDeNegocio.InicioEnUtc(martes).AddMinutes(2), registro).ProcesarAsync(antiguo, CancellationToken.None);

        contexto.CambioAFecha(_seguro.Id, lunes.AddDays(-1))!.Estado.Should().Be(nameof(EstadoAptitudInbound.Apto));
        contexto.CambioAFecha(_seguro.Id, lunes)!.Estado.Should().Be(nameof(EstadoAptitudInbound.NoApto),
            "el rechazo del lunes, recuperado o supuesto, desmiente el Apto grabado");
        // Solo el aviso cuyo rechazo no se identifica con certeza se revalora a ciegas y queda registrado.
        registro.Entradas.Where(e => e.Nivel == LogLevel.Warning).Should().HaveCount(ambiguo ? 1 : 0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Un_rechazo_del_lunes_despachado_tras_el_recalculo_del_martes_que_aun_lo_veia_aceptado_deja_el_martes_no_apto(
        bool recuentoPrimero)
    {
        var lunes = Hoy.AddDays(2);
        var martes = lunes.AddDays(1);
        var miercoles = martes.AddDays(1);
        var contexto = new CumplimientoFalso();
        Dar(_seguro, venc: miercoles.AddDays(10));
        var evidencia = _evidencias.Single();
        // El rechazo del lunes aún no está confirmado: el primer recálculo del contrato, el martes, lee la evidencia aceptada.
        var nueveDelMartes = DiaDeNegocio.InicioEnUtc(martes).AddHours(9);
        await CrearSuscriptor(contexto, nueveDelMartes).ProcesarAsync(new(Guid.NewGuid(), RecalcularCumplimientoInbound.TipoEstable,
            1, _contrato.Id, "{}", nueveDelMartes), CancellationToken.None);
        contexto.CambioAFecha(_seguro.Id, martes)!.Estado.Should().Be(nameof(EstadoAptitudInbound.Apto));
        evidencia.Rechazar(CausaRechazoAcreditacion.DatosErroneos, "Motivo de prueba", _usuario,
            DiaDeNegocio.InicioEnUtc(lunes).AddHours(10));
        var rechazo = Aviso(contexto, evidencia, aceptada: false);
        var recuento = new EventoBandejaSalidaLeido(Guid.NewGuid(), RecalcularCumplimientoInbound.TipoEstable, 1,
            _contrato.Id, "{}", DiaDeNegocio.InicioEnUtc(miercoles));
        var suscriptor = CrearSuscriptor(contexto, DiaDeNegocio.InicioEnUtc(miercoles).AddHours(9));

        foreach (var evento in recuentoPrimero ? new[] { recuento, rechazo } : new[] { rechazo, recuento })
            await suscriptor.ProcesarAsync(evento, CancellationToken.None);

        // La fila nace el martes: el lunes no tiene nada grabado y no se escribe (ni se sube ni se inventa).
        contexto.CambioAFecha(_seguro.Id, lunes).Should().BeNull();
        foreach (var dia in new[] { martes, miercoles })
            contexto.CambioAFecha(_seguro.Id, dia)!.Estado.Should().Be(nameof(EstadoAptitudInbound.NoApto), $"el {dia} ya estaba rechazada");
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Un_aviso_v1_cuyo_rechazo_ya_no_se_identifica_no_deja_apto_su_dia_y_queda_registrado(
        bool avisoV1Primero, bool otroVeredictoDelLunes)
    {
        var lunes = Hoy.AddDays(2);
        var martes = lunes.AddDays(1);
        var miercoles = martes.AddDays(1);
        var jueves = miercoles.AddDays(1);
        var contexto = new CumplimientoFalso();
        Dar(_seguro, venc: jueves.AddDays(10));
        var evidencia = _evidencias.Single();
        await CrearSuscriptor(contexto).ProcesarAsync(Aviso(contexto, evidencia, aceptada: true), CancellationToken.None);
        // El rechazo del lunes se registró con un aviso v1. La revalidación del martes y el rechazo del miércoles sobrescriben
        // los instantes de la evidencia antes de que se despache, así que ya no se sabe qué veredicto lo originó. Con otro
        // veredicto del lunes, ese es el único candidato del día y adivinarlo dejaría el lunes del seguro en Apto.
        if (otroVeredictoDelLunes)
        {
            var licencia = Tipo("Licencia", AmbitoAplicacion.Empresa, GrupoTipoDocumento.HabilitacionesYOficios);
            Requisito(licencia, ModoVigenciaRequisito.LaPoneElDocumento, null);
            Dar(licencia, venc: jueves.AddDays(10), validadaEnUtc: DiaDeNegocio.InicioEnUtc(lunes).AddHours(8));
        }
        var diezDelLunes = DiaDeNegocio.InicioEnUtc(lunes).AddHours(10);
        evidencia.Rechazar(CausaRechazoAcreditacion.DatosErroneos, "Motivo de prueba", _usuario, diezDelLunes);
        var avisoV1 = contexto.Registrar(new EventoBandejaSalidaLeido(Guid.NewGuid(), RecalcularCumplimientoInbound.TipoPorVeredicto, 1,
            _contrato.Id, JsonSerializer.Serialize(new { ContratoAccesoId = _contrato.Id }), diezDelLunes));
        evidencia.Validar(_usuario, DiaDeNegocio.InicioEnUtc(martes).AddHours(10));
        var revalidacion = Aviso(contexto, evidencia, aceptada: true);
        evidencia.Rechazar(CausaRechazoAcreditacion.DatosErroneos, "Motivo de prueba", _usuario,
            DiaDeNegocio.InicioEnUtc(miercoles).AddHours(10));
        var rechazo = Aviso(contexto, evidencia, aceptada: false);
        var registro = new RegistroFalso();
        var suscriptor = CrearSuscriptor(contexto, DiaDeNegocio.InicioEnUtc(jueves).AddHours(9), registro);

        foreach (var evento in avisoV1Primero ? new[] { avisoV1, revalidacion, rechazo } : new[] { revalidacion, rechazo, avisoV1 })
            await suscriptor.ProcesarAsync(evento, CancellationToken.None);

        // La revalidación del martes se despacha el jueves, cuando la evidencia ya vuelve a estar rechazada: no acredita el
        // martes (contaría como pronto el jueves, día de su proceso) y el rechazo del miércoles la deja sin contar ningún día.
        foreach (var dia in new[] { lunes, martes, miercoles, jueves })
            contexto.CambioAFecha(_seguro.Id, dia)!.Estado.Should().Be(nameof(EstadoAptitudInbound.NoApto), $"el {dia}");
        var filaDelSeguro = contexto.Actuales.Single(f => f.TipoDocumentoId == _seguro.Id);
        contexto.Historial.Should().NotContain(c => c.EstadoCumplimientoId == filaDelSeguro.Id && c.FechaEfecto >= lunes
            && c.Estado == nameof(EstadoAptitudInbound.Apto));
        var aviso = registro.Entradas.Should().ContainSingle().Which;
        aviso.Nivel.Should().Be(LogLevel.Warning);
        aviso.Datos.Should().Contain(new KeyValuePair<string, object?>("ContratoAccesoId", _contrato.Id))
            .And.Contain(new KeyValuePair<string, object?>("Desde", lunes))
            .And.Contain(new KeyValuePair<string, object?>("EventoId", avisoV1.Id));
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task Un_aviso_v1_sin_veredicto_recuperable_no_cambia_la_fecha_del_vencimiento_por_tiempo(
        bool avisoV1Primero, bool ambiguo)
    {
        var lunes = Hoy.AddDays(2);
        var martes = lunes.AddDays(1);
        var jueves = martes.AddDays(2);
        Dar(_seguro, venc: lunes);
        if (ambiguo)
            Dar(_seguro, venc: lunes, validadaEnUtc: AhoraUtc.AddMinutes(1));
        var contexto = new CumplimientoFalso();
        // Ambiguo: dos veredictos locales del día del aviso. Si no, el aviso v1 llega del veredicto de un reconocimiento
        // médico de otro Trabajador en otro contrato del Centro, registrado el martes: aquí no hay ningún veredicto ese día.
        var avisoV1 = contexto.Registrar(new EventoBandejaSalidaLeido(Guid.NewGuid(), RecalcularCumplimientoInbound.TipoPorVeredicto, 1,
            _contrato.Id, "{}", ambiguo ? AhoraUtc.AddMinutes(2) : DiaDeNegocio.InicioEnUtc(martes).AddHours(9)));
        var recuento = new EventoBandejaSalidaLeido(Guid.NewGuid(), RecalcularCumplimientoInbound.TipoEstable, 1,
            _contrato.Id, "{}", DiaDeNegocio.InicioEnUtc(martes));
        // La bandeja de salida se detiene de martes a jueves y despacha los dos avisos el jueves, en cualquier orden.
        var suscriptor = CrearSuscriptor(contexto, DiaDeNegocio.InicioEnUtc(jueves));

        foreach (var evento in avisoV1Primero ? new[] { avisoV1, recuento } : new[] { recuento, avisoV1 })
            await suscriptor.ProcesarAsync(evento, CancellationToken.None);

        var cambio = contexto.Historial.Should().ContainSingle().Which;
        (cambio.Causa, cambio.FechaEfecto).Should().Be((nameof(CausaNoAptitudInbound.Vencido), martes));
    }

    [Fact]
    public async Task Una_renovacion_posterior_del_contrato_no_cambia_la_fecha_del_vencimiento_por_tiempo()
    {
        var lunes = Hoy.AddDays(2);
        var martes = lunes.AddDays(1);
        var jueves = martes.AddDays(2);
        Dar(_seguro, venc: lunes);
        _contrato.Actualizar(jueves.AddDays(30), null, _usuario, DiaDeNegocio.InicioEnUtc(martes.AddDays(1)));
        _contrato.HistorialVigencia.Should().NotBeEmpty();
        var contexto = new CumplimientoFalso();
        var recuento = new EventoBandejaSalidaLeido(Guid.NewGuid(), RecalcularCumplimientoInbound.TipoEstable, 1,
            _contrato.Id, "{}", DiaDeNegocio.InicioEnUtc(jueves));

        await CrearSuscriptor(contexto, DiaDeNegocio.InicioEnUtc(jueves)).ProcesarAsync(recuento, CancellationToken.None);

        var cambio = contexto.Historial.Should().ContainSingle().Which;
        (cambio.Causa, cambio.FechaEfecto).Should().Be((nameof(CausaNoAptitudInbound.Vencido), martes));
    }

    [Theory]
    [InlineData("fin pactado")]
    [InlineData("retirada")]
    public async Task El_primer_aviso_atrasado_no_acredita_el_pasado_aunque_el_contrato_y_la_participacion_contaran(string finDeVigencia)
    {
        var ultimoDia = Hoy.AddDays(2);
        var primerDiaFuera = ultimoDia.AddDays(1);
        var despacho = primerDiaFuera.AddDays(2);
        var participacion = _contrato.Participaciones.Single();
        switch (finDeVigencia)
        {
            case "fin pactado":
                _contrato.Actualizar(ultimoDia, null, _usuario, AhoraUtc);
                break;
            case "retirada":
                participacion = _contrato.AnadirParticipacion(Guid.NewGuid(), Hoy);
                typeof(ParticipacionContratoAcceso).GetProperty(nameof(ParticipacionContratoAcceso.TenantContratistaId))!
                    .SetValue(participacion, Guid.NewGuid());
                _contrato.RetirarParticipacionPorId(participacion.Id, primerDiaFuera, _usuario, DiaDeNegocio.InicioEnUtc(primerDiaFuera));
                break;
        }

        var contexto = new CumplimientoFalso();
        Dar(_seguro, venc: ultimoDia, validadaEnUtc: DiaDeNegocio.InicioEnUtc(ultimoDia));
        var suscriptor = CrearSuscriptor(contexto, DiaDeNegocio.InicioEnUtc(despacho));
        await suscriptor.ProcesarAsync(Aviso(contexto, _evidencias.Single(), aceptada: true), CancellationToken.None);

        // Solo degradar (#393): el día de la validación ya pasó, así que no se acredita ni nace la fila, y hoy la participación
        // ya no cuenta.
        contexto.Actuales.Where(f => f.ParticipacionId == participacion.Id).Should().BeEmpty();
        contexto.Historial.Should().NotContain(c => c.Estado == nameof(EstadoAptitudInbound.Apto) && c.FechaEfecto < despacho);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Un_aviso_procesado_tras_la_finalizacion_no_acredita_ni_el_dia_del_cierre_real(bool cierreProcesadoAntes)
    {
        // Como la aptitud (ContratosQueCuentanAsync), desde que se finaliza un contrato no cuenta, tampoco el día del cierre real.
        var cierreReal = Hoy.AddDays(2);
        var despacho = cierreReal.AddDays(3);
        _contrato.Finalizar(cierreReal, Hoy);
        var contexto = new CumplimientoFalso();
        Dar(_seguro, venc: despacho.AddDays(10), validadaEnUtc: DiaDeNegocio.InicioEnUtc(cierreReal));
        var suscriptor = CrearSuscriptor(contexto, DiaDeNegocio.InicioEnUtc(despacho));
        var cierre = new EventoBandejaSalidaLeido(Guid.NewGuid(), ContratoAccesoFinalizado.TipoEstable,
            1, _contrato.Id, "{}", AhoraUtc);
        var aviso = Aviso(contexto, _evidencias.Single(), aceptada: true);

        foreach (var evento in cierreProcesadoAntes ? new[] { cierre, aviso } : new[] { aviso, cierre })
            await suscriptor.ProcesarAsync(evento, CancellationToken.None);

        contexto.Historial.Should().NotContain(c => c.Estado != null);
        contexto.Actuales.Should().NotContain(f => f.Estado != null);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task La_finalizacion_retira_la_proyeccion_el_dia_del_hecho_y_no_la_retrofecha_al_cierre_real(bool hechoALas2330Utc)
    {
        // Entre el cierre real y la finalización el contrato seguía Activo y la aptitud lo contaba. Las 23:30 UTC de la
        // víspera ya son el día de la finalización en Madrid.
        var cierreReal = Hoy.AddDays(2);
        var finalizacion = cierreReal.AddDays(3);
        var contexto = new CumplimientoFalso();
        Dar(_seguro, venc: finalizacion.AddDays(30), validadaEnUtc: DiaDeNegocio.InicioEnUtc(cierreReal));
        await CrearSuscriptor(contexto, DiaDeNegocio.InicioEnUtc(cierreReal))
            .ProcesarAsync(Aviso(contexto, _evidencias.Single(), aceptada: true), CancellationToken.None);

        _contrato.Finalizar(cierreReal, finalizacion);
        var instanteDelHecho = hechoALas2330Utc
            ? finalizacion.AddDays(-1).ToDateTime(new TimeOnly(23, 30), DateTimeKind.Utc)
            : DiaDeNegocio.InicioEnUtc(finalizacion).AddHours(10);
        DiaDeNegocio.De(instanteDelHecho).Should().Be(finalizacion);
        var cierre = new EventoBandejaSalidaLeido(Guid.NewGuid(), ContratoAccesoFinalizado.TipoEstable,
            1, _contrato.Id, "{}", instanteDelHecho);
        await CrearSuscriptor(contexto, DiaDeNegocio.InicioEnUtc(finalizacion.AddDays(2))).ProcesarAsync(cierre, CancellationToken.None);

        var fila = contexto.Actuales.Should().ContainSingle().Which;
        fila.Estado.Should().BeNull();
        contexto.Historial.OrderBy(c => c.FechaEfecto).Select(c => (c.Estado, c.FechaEfecto)).Should().Equal(
            (nameof(EstadoAptitudInbound.Apto), cierreReal), (null, finalizacion));
        // La consulta a fecha muestra lo que se conserva (A1, #393): el Apto entre el cierre real y la finalización.
        var participacion = _contrato.Participaciones.Single().Id;
        var hoy = finalizacion.AddDays(2);
        ((await ConsultarAsync(contexto, participacion, _seguro.Id, cierreReal.AddDays(1), hoy))?.Estado).Should()
            .Be(EstadoAptitudInbound.Apto, "hasta la finalización el contrato contaba");
        (await ConsultarAsync(contexto, participacion, _seguro.Id, finalizacion, hoy)).Should().BeNull();
    }

    [Fact]
    public async Task El_hecho_de_la_finalizacion_lleva_a_su_dia_la_retirada_que_otro_aviso_fecho_el_dia_en_que_la_observo()
    {
        var acreditacion = Hoy.AddDays(1);
        var finalizacion = acreditacion.AddDays(2);
        var observacion = finalizacion.AddDays(2);
        var contexto = new CumplimientoFalso();
        Dar(_seguro, venc: observacion.AddDays(30), validadaEnUtc: DiaDeNegocio.InicioEnUtc(acreditacion));
        await CrearSuscriptor(contexto, DiaDeNegocio.InicioEnUtc(acreditacion))
            .ProcesarAsync(Aviso(contexto, _evidencias.Single(), aceptada: true), CancellationToken.None);
        _contrato.Finalizar(finalizacion, finalizacion);
        var recuento = new EventoBandejaSalidaLeido(Guid.NewGuid(), RecalcularCumplimientoInbound.TipoEstable,
            1, _contrato.Id, "{}", DiaDeNegocio.InicioEnUtc(observacion));
        var hecho = new EventoBandejaSalidaLeido(Guid.NewGuid(), ContratoAccesoFinalizado.TipoEstable,
            1, _contrato.Id, "{}", DiaDeNegocio.InicioEnUtc(finalizacion).AddHours(10));
        var suscriptor = CrearSuscriptor(contexto, DiaDeNegocio.InicioEnUtc(observacion));

        await suscriptor.ProcesarAsync(recuento, CancellationToken.None);
        contexto.CambioAFecha(_seguro.Id, finalizacion)!.Estado.Should().Be(nameof(EstadoAptitudInbound.Apto));
        await suscriptor.ProcesarAsync(hecho, CancellationToken.None);

        contexto.CambioAFecha(_seguro.Id, finalizacion.AddDays(-1))!.Estado.Should().Be(nameof(EstadoAptitudInbound.Apto));
        foreach (var dia in new[] { finalizacion, observacion })
            (contexto.CambioAFecha(_seguro.Id, dia)?.Estado).Should().BeNull();
        contexto.Actuales.Should().ContainSingle().Which.Estado.Should().BeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Un_rechazo_despachado_tras_la_finalizacion_no_deja_apto_su_dia_ni_los_siguientes(bool hechoPrimero)
    {
        // El seguro se valida el día 1, el Tenant TCE lo rechaza el día 3 y el contrato se finaliza el día 4. La bandeja de
        // salida, detenida desde el día 3, despacha el día 6 el rechazo, el recuento y el hecho de la finalización.
        var dia1 = Hoy.AddDays(1);
        var dia3 = dia1.AddDays(2);
        var dia4 = dia3.AddDays(1);
        var dia6 = dia4.AddDays(2);
        var otroTipo = Tipo("Licencia", AmbitoAplicacion.Empresa, GrupoTipoDocumento.HabilitacionesYOficios);
        Requisito(otroTipo, ModoVigenciaRequisito.LaPoneElDocumento, null);
        var contexto = new CumplimientoFalso();
        Dar(_seguro, venc: dia6.AddDays(30), validadaEnUtc: DiaDeNegocio.InicioEnUtc(dia1));
        var seguro = _evidencias[^1];
        Dar(otroTipo, venc: dia6.AddDays(30), validadaEnUtc: DiaDeNegocio.InicioEnUtc(dia1));
        await CrearSuscriptor(contexto, DiaDeNegocio.InicioEnUtc(dia1).AddHours(1))
            .ProcesarAsync(Aviso(contexto, seguro, aceptada: true), CancellationToken.None);
        contexto.Actuales.Should().HaveCount(2).And.OnlyContain(f => f.Estado == nameof(EstadoAptitudInbound.Apto));

        seguro.Rechazar(CausaRechazoAcreditacion.DatosErroneos, "Motivo de prueba", _usuario,
            DiaDeNegocio.InicioEnUtc(dia3).AddHours(10));
        var rechazo = Aviso(contexto, seguro, aceptada: false);
        var recuento = new EventoBandejaSalidaLeido(Guid.NewGuid(), RecalcularCumplimientoInbound.TipoEstable,
            1, _contrato.Id, "{}", DiaDeNegocio.InicioEnUtc(dia3));
        _contrato.Finalizar(dia4, dia4);
        var hecho = new EventoBandejaSalidaLeido(Guid.NewGuid(), ContratoAccesoFinalizado.TipoEstable,
            1, _contrato.Id, "{}", DiaDeNegocio.InicioEnUtc(dia4).AddHours(10));
        var suscriptor = CrearSuscriptor(contexto, DiaDeNegocio.InicioEnUtc(dia6));

        foreach (var evento in hechoPrimero ? new[] { hecho, recuento, rechazo } : new[] { rechazo, recuento, hecho })
            await suscriptor.ProcesarAsync(evento, CancellationToken.None);

        contexto.CambioAFecha(_seguro.Id, dia3.AddDays(-1))!.Estado.Should().Be(nameof(EstadoAptitudInbound.Apto));
        // El rechazo degrada su día (la ventana del contrato lo incluye) y la finalización retira desde el día del hecho.
        contexto.CambioAFecha(_seguro.Id, dia3)!.Estado.Should().Be(nameof(EstadoAptitudInbound.NoApto));
        foreach (var dia in new[] { dia4, dia6 })
            (contexto.CambioAFecha(_seguro.Id, dia)?.Estado).Should().BeNull();
        // Solo se degrada lo que el rechazo cambia.
        contexto.CambioAFecha(otroTipo.Id, dia3)!.Estado.Should().Be(nameof(EstadoAptitudInbound.Apto));
        (contexto.CambioAFecha(otroTipo.Id, dia4)?.Estado).Should().BeNull();
        contexto.Actuales.Should().OnlyContain(f => f.Estado == null);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Un_rechazo_que_retira_tambien_retira_el_apto_grabado_despues_sin_conocerlo(bool hechoPrimero)
    {
        // El rechazo del día 3 aún no está confirmado cuando el primer recálculo del contrato, el día 4, graba Apto. El
        // contrato se finaliza el día 5 y la bandeja de salida despacha el día 6 el rechazo y el hecho de la finalización.
        var dia3 = Hoy.AddDays(2);
        var dia4 = dia3.AddDays(1);
        var dia5 = dia4.AddDays(1);
        var dia6 = dia5.AddDays(1);
        var contexto = new CumplimientoFalso();
        Dar(_seguro, venc: dia6.AddDays(30));
        var seguro = _evidencias.Single();
        var nueveDelDia4 = DiaDeNegocio.InicioEnUtc(dia4).AddHours(9);
        await CrearSuscriptor(contexto, nueveDelDia4).ProcesarAsync(new(Guid.NewGuid(), RecalcularCumplimientoInbound.TipoEstable,
            1, _contrato.Id, "{}", nueveDelDia4), CancellationToken.None);
        contexto.CambioAFecha(_seguro.Id, dia4)!.Estado.Should().Be(nameof(EstadoAptitudInbound.Apto));

        seguro.Rechazar(CausaRechazoAcreditacion.DatosErroneos, "Motivo de prueba", _usuario,
            DiaDeNegocio.InicioEnUtc(dia3).AddHours(10));
        var rechazo = Aviso(contexto, seguro, aceptada: false);
        _contrato.Finalizar(dia5, dia5);
        var hecho = new EventoBandejaSalidaLeido(Guid.NewGuid(), ContratoAccesoFinalizado.TipoEstable,
            1, _contrato.Id, "{}", DiaDeNegocio.InicioEnUtc(dia5).AddHours(10));
        var suscriptor = CrearSuscriptor(contexto, DiaDeNegocio.InicioEnUtc(dia6));

        foreach (var evento in hechoPrimero ? new[] { hecho, rechazo } : new[] { rechazo, hecho })
            await suscriptor.ProcesarAsync(evento, CancellationToken.None);

        // El día 3 no tiene nada grabado (la fila nace el día 4); el Apto del día 4 baja a «No apto» y desde la finalización
        // del día 5 la fila está retirada, en los dos órdenes.
        (contexto.CambioAFecha(_seguro.Id, dia3)?.Estado).Should().BeNull();
        contexto.CambioAFecha(_seguro.Id, dia4)!.Estado.Should().Be(nameof(EstadoAptitudInbound.NoApto), "el día 4 ya estaba rechazada");
        foreach (var dia in new[] { dia5, dia6 })
            (contexto.CambioAFecha(_seguro.Id, dia)?.Estado).Should().BeNull($"el {dia} el contrato ya está finalizado");
    }

    [Fact]
    public async Task La_finalizacion_de_un_suspendido_lo_retira_el_dia_del_hecho_sin_retrofecharla_al_cierre_real()
    {
        // Un Suspendido no contaba desde la suspensión, que el modelo no guarda. El cierre real tampoco dice cuándo se supo,
        // así que no se adelanta la retirada a él: lo grabado antes del hecho se conserva (A1, #393), como en main.
        var cierreReal = Hoy.AddDays(2);
        var finalizacion = cierreReal.AddDays(3);
        var contexto = new CumplimientoFalso();
        Dar(_seguro, venc: finalizacion.AddDays(30), validadaEnUtc: DiaDeNegocio.InicioEnUtc(cierreReal));
        await CrearSuscriptor(contexto, DiaDeNegocio.InicioEnUtc(cierreReal))
            .ProcesarAsync(Aviso(contexto, _evidencias.Single(), aceptada: true), CancellationToken.None);

        _contrato.Suspender();
        _contrato.Finalizar(cierreReal, finalizacion);
        var cierre = new EventoBandejaSalidaLeido(Guid.NewGuid(), ContratoAccesoFinalizado.TipoEstable,
            1, _contrato.Id, "{}", DiaDeNegocio.InicioEnUtc(finalizacion).AddHours(10));
        await CrearSuscriptor(contexto, DiaDeNegocio.InicioEnUtc(finalizacion.AddDays(2))).ProcesarAsync(cierre, CancellationToken.None);

        contexto.Historial.OrderBy(c => c.FechaEfecto).Select(c => (c.Estado, c.FechaEfecto)).Should().Equal(
            (nameof(EstadoAptitudInbound.Apto), cierreReal), (null, finalizacion));
    }

    [Fact]
    public async Task Un_veredicto_del_hueco_entre_el_fin_pactado_y_la_renovacion_no_acredita_el_hueco()
    {
        var finPactado = Hoy.AddDays(2);
        var hueco = finPactado.AddDays(1);
        var renovacion = hueco.AddDays(2);
        var despacho = renovacion.AddDays(1);
        _contrato.Actualizar(finPactado, null, _usuario, AhoraUtc);
        _contrato.Actualizar(despacho.AddDays(30), null, _usuario, DiaDeNegocio.InicioEnUtc(renovacion));
        var contexto = new CumplimientoFalso();
        Dar(_seguro, venc: despacho.AddDays(30), validadaEnUtc: DiaDeNegocio.InicioEnUtc(hueco));

        await CrearSuscriptor(contexto, DiaDeNegocio.InicioEnUtc(despacho))
            .ProcesarAsync(Aviso(contexto, _evidencias.Single(), aceptada: true), CancellationToken.None);

        foreach (var dia in new[] { hueco, hueco.AddDays(1) })
            (contexto.CambioAFecha(_seguro.Id, dia)?.Estado).Should().BeNull();
        contexto.Actuales.Should().ContainSingle().Which.Estado.Should().Be(nameof(EstadoAptitudInbound.Apto));
    }

    [Fact]
    public async Task Una_validacion_despachada_tras_el_vencimiento_no_acredita_su_dia_y_fecha_la_caducidad_en_D_mas_uno()
    {
        var lunes = Hoy.AddDays(2);
        var martes = lunes.AddDays(1);
        var jueves = martes.AddDays(2);
        var contexto = new CumplimientoFalso();
        Dar(_seguro, venc: lunes, validadaEnUtc: DiaDeNegocio.InicioEnUtc(lunes));
        var aviso = Aviso(contexto, _evidencias.Single(), aceptada: true);

        await CrearSuscriptor(contexto, DiaDeNegocio.InicioEnUtc(jueves)).ProcesarAsync(aviso, CancellationToken.None);

        // Solo degradar (#393): el lunes ya pasó y no se acredita; la caducidad, que degrada, sí se fecha en D+1.
        contexto.CambioAFecha(_seguro.Id, lunes).Should().BeNull();
        var caducidad = contexto.CambioAFecha(_seguro.Id, martes)!;
        (caducidad.Estado, caducidad.Causa, caducidad.FechaEfecto).Should()
            .Be((nameof(EstadoAptitudInbound.NoApto), nameof(CausaNoAptitudInbound.Vencido), martes));
    }

    [Fact]
    public async Task Una_validacion_tardia_tras_un_cambio_posterior_no_acredita_su_dia_y_conserva_el_no_apto_grabado()
    {
        var lunes = Hoy.AddDays(2);
        var martes = lunes.AddDays(1);
        var miercoles = martes.AddDays(1);
        var jueves = miercoles.AddDays(1);
        var viernes = jueves.AddDays(1);
        var contexto = new CumplimientoFalso();
        await CrearSuscriptor(contexto).ProcesarAsync(new(Guid.NewGuid(), RecalcularCumplimientoInbound.TipoEstable,
            1, _contrato.Id, "{}", AhoraUtc), CancellationToken.None);
        Dar(_seguro, venc: lunes, validadaEnUtc: DiaDeNegocio.InicioEnUtc(lunes));
        var aviso = Aviso(contexto, _evidencias.Single(), aceptada: true);
        // Otro recálculo del contrato observa el jueves la caducidad antes de que llegue el aviso de la validación del lunes.
        await CrearSuscriptor(contexto, DiaDeNegocio.InicioEnUtc(jueves)).ProcesarAsync(new(Guid.NewGuid(),
            RecalcularCumplimientoInbound.TipoEstable, 1, _contrato.Id, "{}", DiaDeNegocio.InicioEnUtc(jueves)), CancellationToken.None);

        await CrearSuscriptor(contexto, DiaDeNegocio.InicioEnUtc(viernes)).ProcesarAsync(aviso, CancellationToken.None);

        // Solo degradar (#393): sin el Apto del lunes no hay transición que arrastrar, así que los días pasados conservan el
        // «No apto» grabado (sin documento validado) y la caducidad observada el jueves sigue en su día.
        foreach (var dia in new[] { lunes, martes, miercoles })
        {
            var cambio = contexto.CambioAFecha(_seguro.Id, dia)!;
            (cambio.Estado, cambio.Causa).Should()
                .Be((nameof(EstadoAptitudInbound.NoApto), nameof(CausaNoAptitudInbound.SinDocumentoValidado)), $"el {dia} es anterior al proceso");
        }
        var caducidad = contexto.CambioAFecha(_seguro.Id, jueves)!;
        (caducidad.Estado, caducidad.Causa, caducidad.FechaEfecto).Should()
            .Be((nameof(EstadoAptitudInbound.NoApto), nameof(CausaNoAptitudInbound.Vencido), jueves));
        contexto.Historial.Should().NotContain(c => c.Estado == nameof(EstadoAptitudInbound.Apto));
    }

    [Fact]
    public async Task Las_transiciones_por_tiempo_reconstruidas_cuentan_con_un_veredicto_posterior_sin_cambio_propio()
    {
        var lunes = Hoy.AddDays(2);
        var martes = lunes.AddDays(1);
        var miercoles = martes.AddDays(1);
        var jueves = miercoles.AddDays(1);
        var viernes = jueves.AddDays(1);
        var vencimientoDeY = viernes.AddDays(30);
        var contexto = new CumplimientoFalso();
        Dar(_seguro, venc: martes);
        var avisoDeX = Aviso(contexto, _evidencias[^1], aceptada: true);
        Dar(_seguro, venc: vencimientoDeY);
        var y = _evidencias[^1];
        var avisoDeY = Aviso(contexto, y, aceptada: true);
        // Las dos validaciones del sábado se procesan el sábado.
        await CrearSuscriptor(contexto).ProcesarAsync(avisoDeX, CancellationToken.None);
        await CrearSuscriptor(contexto).ProcesarAsync(avisoDeY, CancellationToken.None);
        y.Rechazar(CausaRechazoAcreditacion.DatosErroneos, "Motivo de prueba", _usuario, DiaDeNegocio.InicioEnUtc(lunes).AddHours(1));
        var rechazoDelLunes = Aviso(contexto, y, aceptada: false);
        y.Validar(_usuario, DiaDeNegocio.InicioEnUtc(martes).AddHours(1));
        var revalidacionDelMartes = Aviso(contexto, y, aceptada: true);
        // El despachador estuvo parado: los dos avisos se procesan el viernes, en orden.
        var suscriptor = CrearSuscriptor(contexto, DiaDeNegocio.InicioEnUtc(viernes));

        await suscriptor.ProcesarAsync(rechazoDelLunes, CancellationToken.None);
        await suscriptor.ProcesarAsync(revalidacionDelMartes, CancellationToken.None);

        // X cubre el lunes y el martes: siguen Apto y, a igual estado, conservan el vencimiento grabado (el de Y). Desde el
        // miércoles X está vencida e Y, revalidada el martes, solo cuenta desde su proceso del viernes.
        foreach (var dia in new[] { lunes, martes })
        {
            var cambio = contexto.CambioAFecha(_seguro.Id, dia)!;
            (cambio.Estado, cambio.Vencimiento).Should().Be((nameof(EstadoAptitudInbound.Apto), vencimientoDeY), $"el {dia}");
        }
        foreach (var dia in new[] { miercoles, jueves })
            contexto.CambioAFecha(_seguro.Id, dia)!.Estado.Should().Be(nameof(EstadoAptitudInbound.NoApto),
                $"el {dia} la revalidación del martes aún no se había procesado");
        var acreditacion = contexto.CambioAFecha(_seguro.Id, viernes)!;
        (acreditacion.Estado, acreditacion.Vencimiento, acreditacion.FechaEfecto).Should()
            .Be((nameof(EstadoAptitudInbound.Apto), vencimientoDeY, viernes));
    }

    [Fact]
    public async Task Una_validacion_posterior_al_vencimiento_no_anticipa_la_tolerancia_a_antes_de_su_veredicto()
    {
        var lunes = Hoy.AddDays(2);
        var miercoles = lunes.AddDays(2);
        var jueves = miercoles.AddDays(1);
        var licencia = Tipo("Licencia", AmbitoAplicacion.Empresa, GrupoTipoDocumento.HabilitacionesYOficios);
        Requisito(licencia, ModoVigenciaRequisito.LaPoneElDocumento, null, tolerancia: 3);
        Dar(licencia, venc: lunes, validadaEnUtc: DiaDeNegocio.InicioEnUtc(miercoles));
        var contexto = new CumplimientoFalso();

        // El recálculo del jueves llega antes que el aviso de la validación del miércoles.
        await CrearSuscriptor(contexto, DiaDeNegocio.InicioEnUtc(jueves)).ProcesarAsync(new(Guid.NewGuid(),
            RecalcularCumplimientoInbound.TipoEstable, 1, _contrato.Id, "{}", DiaDeNegocio.InicioEnUtc(jueves)), CancellationToken.None);

        var cambio = contexto.CambioAFecha(licencia.Id, jueves)!;
        (cambio.Estado, cambio.FechaEfecto).Should().Be((nameof(EstadoAptitudInbound.EnTolerancia), jueves),
            "la tolerancia empezó el martes, pero la acreditación no existe antes de su validación del miércoles");
        contexto.CambioAFecha(licencia.Id, miercoles).Should().BeNull();
    }

    [Fact]
    public async Task La_tolerancia_no_se_anticipa_si_otro_nivel_solo_queda_cubierto_por_una_equivalencia_posterior()
    {
        var lunes = Hoy.AddDays(2);
        var martes = lunes.AddDays(1);
        var miercoles = martes.AddDays(1);
        var jueves = miercoles.AddDays(1);
        var licencia = Tipo("Licencia", AmbitoAplicacion.Empresa, GrupoTipoDocumento.HabilitacionesYOficios);
        var equivalente = Tipo("Licencia equivalente", AmbitoAplicacion.Empresa, GrupoTipoDocumento.HabilitacionesYOficios);
        Requisito(licencia, ModoVigenciaRequisito.LaPoneElDocumento, null, tolerancia: 4);
        var plantillaDelClienteEmpresarial = PlantillaRequisitos.ParaExigenciasDe(_contrato.ClienteEmpresarialId);
        var nivelDelClienteEmpresarial = plantillaDelClienteEmpresarial.AnadirRequisito(licencia, null, new AtributosRequisito(
            OrigenRequisito.ExigenciaN3, ModoVigenciaRequisito.LaPoneElDocumento, null, null, true, null,
            DestinatarioRequisito.Todos, TiposContratacion.Todos, [], AmbitoDocumentoRequisito.GeneralTec));
        _plantillas.Plantillas.Add(plantillaDelClienteEmpresarial);
        _plantillasConsulta.Equivalencias.Add(EquivalenciaDocumental.Crear(equivalente, nivelDelClienteEmpresarial));

        Dar(licencia, venc: lunes);
        var contexto = new CumplimientoFalso();
        var recuento = new EventoBandejaSalidaLeido(Guid.NewGuid(), RecalcularCumplimientoInbound.TipoEstable,
            1, _contrato.Id, "{}", DiaDeNegocio.InicioEnUtc(martes));
        await CrearSuscriptor(contexto, DiaDeNegocio.InicioEnUtc(martes)).ProcesarAsync(recuento, CancellationToken.None);
        Dar(equivalente, venc: jueves.AddDays(10), validadaEnUtc: DiaDeNegocio.InicioEnUtc(miercoles));
        var suscriptor = CrearSuscriptor(contexto, DiaDeNegocio.InicioEnUtc(jueves));
        await suscriptor.ProcesarAsync(recuento with { Id = Guid.NewGuid() }, CancellationToken.None);

        contexto.CambioAFecha(licencia.Id, martes)!.Estado.Should().Be(nameof(EstadoAptitudInbound.NoApto));
        contexto.CambioAFecha(licencia.Id, jueves)!.Estado.Should().Be(nameof(EstadoAptitudInbound.EnTolerancia));

        await suscriptor.ProcesarAsync(Aviso(contexto, _evidencias[^1], aceptada: true), CancellationToken.None);
        contexto.CambioAFecha(licencia.Id, martes)!.Estado.Should().Be(nameof(EstadoAptitudInbound.NoApto));
        // Solo degradar (#393): la equivalencia validada el miércoles y procesada el jueves no acredita el miércoles.
        contexto.CambioAFecha(licencia.Id, miercoles)!.Estado.Should().Be(nameof(EstadoAptitudInbound.NoApto));
        contexto.CambioAFecha(licencia.Id, jueves)!.Estado.Should().Be(nameof(EstadoAptitudInbound.EnTolerancia));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task La_tolerancia_calculada_por_tiempo_no_precede_el_alta_de_la_participacion_ni_acredita_un_dia_sin_nada_grabado(
        bool conAptoGrabado)
    {
        var lunes = Hoy.AddDays(2);
        var martes = lunes.AddDays(1);
        var miercoles = martes.AddDays(1);
        var jueves = miercoles.AddDays(1);
        var participacionNueva = _contrato.AnadirParticipacion(Guid.NewGuid(), miercoles);
        typeof(ParticipacionContratoAcceso).GetProperty(nameof(ParticipacionContratoAcceso.TenantContratistaId))!
            .SetValue(participacionNueva, Guid.NewGuid());
        var licencia = Tipo("Licencia", AmbitoAplicacion.Empresa, GrupoTipoDocumento.HabilitacionesYOficios);
        Requisito(licencia, ModoVigenciaRequisito.LaPoneElDocumento, null, tolerancia: 4);
        Dar(licencia, venc: lunes);
        var contexto = new CumplimientoFalso();
        if (conAptoGrabado)
            await CrearSuscriptor(contexto, DiaDeNegocio.InicioEnUtc(lunes)).ProcesarAsync(new(Guid.NewGuid(),
                RecalcularCumplimientoInbound.TipoEstable, 1, _contrato.Id, "{}", DiaDeNegocio.InicioEnUtc(lunes)), CancellationToken.None);
        var evento = new EventoBandejaSalidaLeido(Guid.NewGuid(), RecalcularCumplimientoInbound.TipoEstable,
            1, _contrato.Id, "{}", DiaDeNegocio.InicioEnUtc(jueves));

        await CrearSuscriptor(contexto, DiaDeNegocio.InicioEnUtc(jueves)).ProcesarAsync(evento, CancellationToken.None);

        var fechasPorParticipacion = contexto.Actuales.Where(f => f.TipoDocumentoId == licencia.Id)
            .ToDictionary(f => f.ParticipacionId, f => contexto.Historial
                .Single(c => c.EstadoCumplimientoId == f.Id && c.Estado == nameof(EstadoAptitudInbound.EnTolerancia)).FechaEfecto);
        fechasPorParticipacion[participacionNueva.Id].Should().Be(jueves);
        // Solo degradar (#393): sobre un Apto grabado la tolerancia degrada y se fecha el martes; sin nada grabado ese día,
        // «En tolerancia» lo acreditaría, así que se fecha el día de proceso.
        fechasPorParticipacion[_contrato.Participaciones.Single(p => p.Id != participacionNueva.Id).Id]
            .Should().Be(conAptoGrabado ? martes : jueves);
    }

    [Theory]
    [InlineData(true, SensibilidadDocumental.DatosPersonales, false)]
    [InlineData(false, SensibilidadDocumental.CategoriaEspecialSalud, false)]
    [InlineData(false, null, false)]
    [InlineData(false, (SensibilidadDocumental)99, false)]
    [InlineData(false, SensibilidadDocumental.DatosPersonales, true)]
    [InlineData(false, SensibilidadDocumental.SinDatosPersonales, true)]
    public void El_aviso_solo_detalla_veredictos_de_evidencia_clasificada_sin_datos_de_salud(
        bool soloConclusion, SensibilidadDocumental? sensibilidad, bool esperaDetalle)
    {
        Dar(_seguro, conclusion: soloConclusion ? ConclusionAptitud.Apto : null, trabajador: Guid.NewGuid());
        var evidencia = _evidencias.Single();
        var contratoDestino = Guid.NewGuid();
        var aviso = RecalcularCumplimientoInbound.PorVeredictoDe(contratoDestino, "clave", evidencia, sensibilidad);

        using var datos = JsonDocument.Parse(JsonSerializer.Serialize(aviso));
        datos.RootElement.GetProperty(nameof(RecalcularCumplimientoInbound.ContratoAccesoId)).GetGuid().Should().Be(contratoDestino);
        aviso.VersionEsquema.Should().Be((short)(esperaDetalle ? 2 : 1));
        if (esperaDetalle)
        {
            datos.RootElement.GetProperty(nameof(RecalcularCumplimientoInbound.EvidenciaId)).GetGuid().Should().Be(evidencia.Id);
            datos.RootElement.GetProperty(nameof(RecalcularCumplimientoInbound.Aceptada)).GetBoolean().Should().BeTrue();
            datos.RootElement.GetProperty(nameof(RecalcularCumplimientoInbound.FechaEfectiva)).GetString().Should().Be("2026-12-05");
            datos.RootElement.GetProperty(nameof(RecalcularCumplimientoInbound.InstanteVeredictoUtc)).GetDateTime().Should().Be(AhoraUtc);
        }
        else
            datos.RootElement.EnumerateObject().Select(p => p.Name).Should().Equal(nameof(RecalcularCumplimientoInbound.ContratoAccesoId));
    }

    [Fact]
    public async Task Dos_participaciones_TEC_materializan_los_mismos_requisitos_que_la_valoracion_del_contrato_completo()
    {
        var segunda = _contrato.AnadirParticipacion(Guid.NewGuid(), Hoy);
        // Prepara en memoria otro vínculo TEC. La guarda de la base todavía reserva su alta a un incremento posterior.
        typeof(ParticipacionContratoAcceso).GetProperty(nameof(ParticipacionContratoAcceso.TenantContratistaId))!
            .SetValue(segunda, Guid.NewGuid());
        Dar(_seguro, venc: Hoy.AddDays(10));
        var formacion = Tipo("Curso de manejo de equipos", AmbitoAplicacion.Trabajador, GrupoTipoDocumento.HabilitacionesYOficios);
        Requisito(formacion, ModoVigenciaRequisito.LaPoneElDocumento, null);
        Dar(formacion, venc: Hoy.AddDays(10), trabajador: Guid.NewGuid());

        var contexto = new CumplimientoFalso();
        await CrearSuscriptor(contexto).ProcesarAsync(new(Guid.NewGuid(), RecalcularCumplimientoInbound.TipoEstable,
            1, _contrato.Id, "{}", AhoraUtc), CancellationToken.None);

        var alVuelo = (await ValoracionCumplimientoInbound.ValorarCentroAsync(_contratos, new EvidenciasQueryContextFalso(_evidencias),
            _plantillasConsulta, _tipos, new AlcanceDatosServiceFalso(), _contrato.CentroId, Hoy, CancellationToken.None))
            .Single().Requisitos;
        alVuelo.Should().HaveCount(2).And.OnlyContain(r => r.Valorado.Resultado.Estado == EstadoAptitudInbound.Apto);
        contexto.Actuales.Should().HaveCount(4);
        foreach (var participacion in _contrato.Participaciones)
        {
            contexto.Actuales.Where(e => e.ParticipacionId == participacion.Id)
                .Select(e => (e.TipoDocumentoId, e.TrabajadorOrigenId, e.Estado, e.Causa, e.Vencimiento))
                .Should().BeEquivalentTo(alVuelo.Select(r => (r.TipoDocumentoId, r.TrabajadorOrigenId ?? Guid.Empty,
                    r.Valorado.Resultado.Estado.ToString(), r.Valorado.Resultado.Causa?.ToString(), r.Valorado.Resultado.Vencimiento)));
        }
    }

    [Fact]
    public async Task Una_conclusion_transcrita_solo_mantiene_el_estado_actual_tambien_al_retirar_el_requisito()
    {
        var tipo = Tipo("Certificado transcrito", AmbitoAplicacion.Trabajador, GrupoTipoDocumento.HabilitacionesYOficios);
        Requisito(tipo, ModoVigenciaRequisito.LaPoneElDocumento, null);
        Dar(tipo, venc: Hoy.AddDays(10), conclusion: ConclusionAptitud.Apto, trabajador: Guid.NewGuid());
        var contexto = new CumplimientoFalso();
        var suscriptor = CrearSuscriptor(contexto);
        var evento = new EventoBandejaSalidaLeido(Guid.NewGuid(), RecalcularCumplimientoInbound.TipoEstable,
            1, _contrato.Id, "{}", AhoraUtc);

        await suscriptor.ProcesarAsync(evento, CancellationToken.None);

        var fila = contexto.Actuales.Single(e => e.TipoDocumentoId == tipo.Id);
        fila.Estado.Should().Be(nameof(EstadoAptitudInbound.Apto));
        fila.Vencimiento.Should().BeNull();
        contexto.Historial.Should().NotContain(c => c.EstadoCumplimientoId == fila.Id);

        _contrato.Suspender();
        await suscriptor.ProcesarAsync(evento with { Id = Guid.NewGuid() }, CancellationToken.None);

        fila.Estado.Should().BeNull();
        contexto.Historial.Should().NotContain(c => c.EstadoCumplimientoId == fila.Id);
    }

    [Fact]
    public async Task Un_No_aplica_de_salud_en_el_primer_recalculo_solo_materializa_el_estado_actual()
    {
        var aptitud = Tipo("Certificado de aptitud", AmbitoAplicacion.Trabajador, GrupoTipoDocumento.VigilanciaDeLaSalud,
            SensibilidadDocumental.CategoriaEspecialSalud);
        aptitud.EstablecerSoloConclusionAptitud(true);
        var requisito = Requisito(aptitud, ModoVigenciaRequisito.Fija, 12);
        var trabajador = Guid.NewGuid();
        var formacion = Tipo("Curso de manejo de equipos", AmbitoAplicacion.Trabajador, GrupoTipoDocumento.HabilitacionesYOficios);
        Requisito(formacion, ModoVigenciaRequisito.LaPoneElDocumento, null);
        Dar(formacion, venc: Hoy.AddDays(10), trabajador: trabajador);
        _plantillasConsulta.Excepciones.Add(ExcepcionRequisito.Marcar(
            _contrato.Id, requisito, trabajador, "Lo cubre la obra principal", "Ana Ruiz", "Directora de PRL", Guid.NewGuid(),
            _usuario, vigenteDesde: Hoy, vigenteHasta: null, hoy: Hoy));
        var contexto = new CumplimientoFalso();

        await CrearSuscriptor(contexto).ProcesarAsync(new(Guid.NewGuid(), RecalcularCumplimientoInbound.TipoEstable,
            1, _contrato.Id, "{}", AhoraUtc), CancellationToken.None);

        var fila = contexto.Actuales.Single(e => e.TipoDocumentoId == aptitud.Id && e.TrabajadorOrigenId == trabajador);
        fila.Estado.Should().Be(nameof(EstadoAptitudInbound.Apto));
        fila.SoloEstadoActual.Should().BeTrue();
        fila.Causa.Should().BeNull();
        fila.Vencimiento.Should().BeNull();
        contexto.Historial.Should().NotContain(c => c.EstadoCumplimientoId == fila.Id);
    }

    [Fact]
    public async Task Retirar_una_participacion_solo_da_de_baja_su_proyeccion()
    {
        var vigente = _contrato.Participaciones.Single();
        var retirada = _contrato.AnadirParticipacion(Guid.NewGuid(), Hoy.AddDays(-1));
        typeof(ParticipacionContratoAcceso).GetProperty(nameof(ParticipacionContratoAcceso.TenantContratistaId))!
            .SetValue(retirada, Guid.NewGuid());
        Dar(_seguro, venc: Hoy.AddDays(10));
        var contexto = new CumplimientoFalso();
        var suscriptor = CrearSuscriptor(contexto);
        var evento = new EventoBandejaSalidaLeido(Guid.NewGuid(), RecalcularCumplimientoInbound.TipoEstable,
            1, _contrato.Id, "{}", AhoraUtc);
        await suscriptor.ProcesarAsync(evento, CancellationToken.None);
        var filaVigente = contexto.Actuales.Single(e => e.ParticipacionId == vigente.Id);
        var filaRetirada = contexto.Actuales.Single(e => e.ParticipacionId == retirada.Id);
        var revisionVigente = filaVigente.Revision;
        filaRetirada.Estado.Should().Be(nameof(EstadoAptitudInbound.Apto));

        _contrato.RetirarParticipacionPorId(retirada.Id, Hoy, _usuario, AhoraUtc);
        await suscriptor.ProcesarAsync(evento with { Id = Guid.NewGuid() }, CancellationToken.None);

        contexto.Actuales.Select(e => e.Id).Should().BeEquivalentTo([filaVigente.Id, filaRetirada.Id]);
        filaVigente.Estado.Should().Be(nameof(EstadoAptitudInbound.Apto));
        filaVigente.Revision.Should().Be(revisionVigente);
        contexto.Historial.Should().ContainSingle(c => c.EstadoCumplimientoId == filaVigente.Id);
        filaRetirada.Estado.Should().BeNull();
        var baja = contexto.Historial.Where(c => c.Estado == null).Should().ContainSingle().Which;
        baja.EstadoCumplimientoId.Should().Be(filaRetirada.Id);
        baja.FechaEfecto.Should().Be(Hoy);
    }

    // ── Solo degradar (decisión de 2026-12-10, #393) ────────────────────────────

    [Fact]
    public async Task Solo_degradar_un_rechazo_procesado_tarde_baja_a_no_apto_su_dia_y_los_siguientes()
    {
        var lunes = Hoy.AddDays(2);
        var martes = lunes.AddDays(1);
        var miercoles = martes.AddDays(1);
        var contexto = new CumplimientoFalso();
        Dar(_seguro, venc: miercoles.AddDays(10));
        var evidencia = _evidencias.Single();
        await CrearSuscriptor(contexto).ProcesarAsync(Aviso(contexto, evidencia, aceptada: true), CancellationToken.None);
        contexto.CambioAFecha(_seguro.Id, lunes)!.Estado.Should().Be(nameof(EstadoAptitudInbound.Apto));
        evidencia.Rechazar(CausaRechazoAcreditacion.DatosErroneos, "Motivo de prueba", _usuario,
            DiaDeNegocio.InicioEnUtc(lunes).AddHours(10));
        var rechazo = Aviso(contexto, evidencia, aceptada: false);

        await CrearSuscriptor(contexto, DiaDeNegocio.InicioEnUtc(miercoles).AddHours(9)).ProcesarAsync(rechazo, CancellationToken.None);

        var delLunes = contexto.CambioAFecha(_seguro.Id, lunes)!;
        (delLunes.Estado, delLunes.FechaEfecto).Should().Be((nameof(EstadoAptitudInbound.NoApto), lunes));
        foreach (var dia in new[] { martes, miercoles })
            contexto.CambioAFecha(_seguro.Id, dia)!.Estado.Should().Be(nameof(EstadoAptitudInbound.NoApto), $"el {dia} ya estaba rechazada");
    }

    [Fact]
    public async Task Solo_degradar_una_validacion_procesada_tarde_no_acredita_los_dias_pasados_y_fecha_el_apto_el_dia_de_proceso()
    {
        var lunes = Hoy.AddDays(2);
        var martes = lunes.AddDays(1);
        var miercoles = martes.AddDays(1);
        var contexto = new CumplimientoFalso();
        await CrearSuscriptor(contexto, DiaDeNegocio.InicioEnUtc(lunes)).ProcesarAsync(new(Guid.NewGuid(),
            RecalcularCumplimientoInbound.TipoEstable, 1, _contrato.Id, "{}", DiaDeNegocio.InicioEnUtc(lunes)), CancellationToken.None);
        contexto.CambioAFecha(_seguro.Id, lunes)!.Estado.Should().Be(nameof(EstadoAptitudInbound.NoApto));
        Dar(_seguro, venc: miercoles.AddDays(10), validadaEnUtc: DiaDeNegocio.InicioEnUtc(lunes).AddHours(10));
        var validacion = Aviso(contexto, _evidencias.Single(), aceptada: true);

        await CrearSuscriptor(contexto, DiaDeNegocio.InicioEnUtc(miercoles).AddHours(9)).ProcesarAsync(validacion, CancellationToken.None);

        foreach (var dia in new[] { lunes, martes })
            contexto.CambioAFecha(_seguro.Id, dia)!.Estado.Should().Be(nameof(EstadoAptitudInbound.NoApto), $"el {dia} es anterior al proceso");
        var acreditacion = contexto.CambioAFecha(_seguro.Id, miercoles)!;
        (acreditacion.Estado, acreditacion.FechaEfecto).Should().Be((nameof(EstadoAptitudInbound.Apto), miercoles));
        contexto.Historial.Should().NotContain(c => c.FechaEfecto < miercoles
            && (c.Estado == nameof(EstadoAptitudInbound.Apto) || c.Estado == nameof(EstadoAptitudInbound.EnTolerancia)));
    }

    [Fact]
    public async Task Solo_degradar_un_rechazo_tardio_degrada_el_apto_de_una_participacion_que_empezo_despues_de_su_dia()
    {
        var lunes = Hoy.AddDays(2);
        var martes = lunes.AddDays(1);
        var miercoles = martes.AddDays(1);
        var participacionNueva = _contrato.AnadirParticipacion(Guid.NewGuid(), martes);
        typeof(ParticipacionContratoAcceso).GetProperty(nameof(ParticipacionContratoAcceso.TenantContratistaId))!
            .SetValue(participacionNueva, Guid.NewGuid());
        Dar(_seguro, venc: miercoles.AddDays(10));
        var evidencia = _evidencias.Single();
        var contexto = new CumplimientoFalso();
        // El rechazo del lunes aún no está confirmado cuando el recálculo del martes graba el Apto de la participación nueva.
        var nueveDelMartes = DiaDeNegocio.InicioEnUtc(martes).AddHours(9);
        await CrearSuscriptor(contexto, nueveDelMartes).ProcesarAsync(new(Guid.NewGuid(), RecalcularCumplimientoInbound.TipoEstable,
            1, _contrato.Id, "{}", nueveDelMartes), CancellationToken.None);
        var filaNueva = contexto.Actuales.Single(f => f.ParticipacionId == participacionNueva.Id);
        CambioDeLaFila(contexto, filaNueva, martes)!.Estado.Should().Be(nameof(EstadoAptitudInbound.Apto));
        evidencia.Rechazar(CausaRechazoAcreditacion.DatosErroneos, "Motivo de prueba", _usuario,
            DiaDeNegocio.InicioEnUtc(lunes).AddHours(10));
        var rechazo = Aviso(contexto, evidencia, aceptada: false);

        await CrearSuscriptor(contexto, DiaDeNegocio.InicioEnUtc(miercoles).AddHours(9)).ProcesarAsync(rechazo, CancellationToken.None);

        var martesDeLaNueva = CambioDeLaFila(contexto, filaNueva, martes)!;
        (martesDeLaNueva.Estado, martesDeLaNueva.FechaEfecto).Should().Be((nameof(EstadoAptitudInbound.NoApto), martes),
            "la participación empezó después del día del rechazo, pero su Apto del martes ya lo desmentía");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Solo_degradar_un_rechazo_tardio_degrada_el_apto_de_un_requisito_que_empezo_despues_de_su_dia(
        bool empiezaElContrato)
    {
        // El tipo solo lo pide una Actividad que cuenta desde el martes: o la Actividad empieza el martes en un contrato ya
        // empezado, o es una Actividad sin primer día propio de un contrato que empieza el martes. La capa del Centro no lo pide.
        var lunes = Hoy.AddDays(2);
        var martes = lunes.AddDays(1);
        var miercoles = martes.AddDays(1);
        var actividad = new ActividadCatalogo("trabajos-en-altura", "Trabajos en altura");
        var plantillaDeLaActividad = PlantillaRequisitos.ParaActividad(actividad);
        var altura = Tipo("Certificado de trabajos en altura", AmbitoAplicacion.Empresa, GrupoTipoDocumento.HabilitacionesYOficios);
        Requisito(altura, ModoVigenciaRequisito.LaPoneElDocumento, null, plantilla: plantillaDeLaActividad);
        _plantillas.Plantillas.Add(plantillaDeLaActividad);
        if (empiezaElContrato)
        {
            typeof(ContratoAcceso).GetProperty(nameof(ContratoAcceso.FechaInicio))!.SetValue(_contrato, martes);
            _contratos.ListaActividades.Add(ActividadContrato.Anadir(_contrato.Id, actividad, _usuario));
        }
        else
        {
            _contratos.ListaActividades.Add(ActividadContrato.Anadir(_contrato, actividad, _usuario, martes, martes));
        }
        Dar(altura, venc: miercoles.AddDays(10));
        var evidencia = _evidencias.Single();
        var contexto = new CumplimientoFalso();
        // El rechazo del lunes aún no está confirmado cuando el recálculo del martes graba el Apto del requisito nuevo.
        var nueveDelMartes = DiaDeNegocio.InicioEnUtc(martes).AddHours(9);
        await CrearSuscriptor(contexto, nueveDelMartes).ProcesarAsync(new(Guid.NewGuid(), RecalcularCumplimientoInbound.TipoEstable,
            1, _contrato.Id, "{}", nueveDelMartes), CancellationToken.None);
        contexto.CambioAFecha(altura.Id, martes)!.Estado.Should().Be(nameof(EstadoAptitudInbound.Apto));
        evidencia.Rechazar(CausaRechazoAcreditacion.DatosErroneos, "Motivo de prueba", _usuario,
            DiaDeNegocio.InicioEnUtc(lunes).AddHours(10));
        var rechazo = Aviso(contexto, evidencia, aceptada: false);

        await CrearSuscriptor(contexto, DiaDeNegocio.InicioEnUtc(miercoles).AddHours(9)).ProcesarAsync(rechazo, CancellationToken.None);

        var martesDelRequisito = contexto.CambioAFecha(altura.Id, martes)!;
        (martesDelRequisito.Estado, martesDelRequisito.FechaEfecto).Should().Be((nameof(EstadoAptitudInbound.NoApto), martes),
            "el requisito empezó después del día del rechazo, pero su Apto del martes ya lo desmentía");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Solo_degradar_un_rechazo_tardio_degrada_el_apto_grabado_despues_de_su_dia_en_un_contrato_finalizado(bool hechoPrimero)
    {
        var lunes = Hoy.AddDays(2);
        var martes = lunes.AddDays(1);
        var miercoles = martes.AddDays(1);
        var jueves = miercoles.AddDays(1);
        var viernes = jueves.AddDays(1);
        var participacionNueva = _contrato.AnadirParticipacion(Guid.NewGuid(), martes);
        typeof(ParticipacionContratoAcceso).GetProperty(nameof(ParticipacionContratoAcceso.TenantContratistaId))!
            .SetValue(participacionNueva, Guid.NewGuid());
        Dar(_seguro, venc: viernes.AddDays(10));
        var evidencia = _evidencias.Single();
        var contexto = new CumplimientoFalso();
        // El rechazo del lunes aún no está confirmado cuando el recálculo del martes graba el Apto de la participación nueva.
        var nueveDelMartes = DiaDeNegocio.InicioEnUtc(martes).AddHours(9);
        await CrearSuscriptor(contexto, nueveDelMartes).ProcesarAsync(new(Guid.NewGuid(), RecalcularCumplimientoInbound.TipoEstable,
            1, _contrato.Id, "{}", nueveDelMartes), CancellationToken.None);
        var filaNueva = contexto.Actuales.Single(f => f.ParticipacionId == participacionNueva.Id);
        CambioDeLaFila(contexto, filaNueva, martes)!.Estado.Should().Be(nameof(EstadoAptitudInbound.Apto));
        evidencia.Rechazar(CausaRechazoAcreditacion.DatosErroneos, "Motivo de prueba", _usuario,
            DiaDeNegocio.InicioEnUtc(lunes).AddHours(10));
        var rechazo = Aviso(contexto, evidencia, aceptada: false);
        _contrato.Finalizar(jueves, jueves);
        var hecho = new EventoBandejaSalidaLeido(Guid.NewGuid(), ContratoAccesoFinalizado.TipoEstable,
            1, _contrato.Id, "{}", DiaDeNegocio.InicioEnUtc(jueves).AddHours(10));
        var suscriptor = CrearSuscriptor(contexto, DiaDeNegocio.InicioEnUtc(viernes).AddHours(9));

        foreach (var evento in hechoPrimero ? new[] { hecho, rechazo } : new[] { rechazo, hecho })
            await suscriptor.ProcesarAsync(evento, CancellationToken.None);

        foreach (var dia in new[] { martes, miercoles })
            CambioDeLaFila(contexto, filaNueva, dia)!.Estado.Should().Be(nameof(EstadoAptitudInbound.NoApto),
                $"el {dia} la evidencia ya estaba rechazada, aunque el contrato ya no esté Activo");
        CambioDeLaFila(contexto, filaNueva, jueves)!.Estado.Should().BeNull("el contrato se finalizó el jueves");
        contexto.Historial.Should().NotContain(c => c.EstadoCumplimientoId == filaNueva.Id && c.FechaEfecto > martes
            && c.Estado == nameof(EstadoAptitudInbound.Apto));
    }

    [Fact]
    public async Task Un_aviso_v1_sin_candidato_reconcilia_desde_su_dia_y_la_evidencia_cuenta_desde_su_veredicto_favorable_vigente()
    {
        var lunes = Hoy.AddDays(2);
        var martes = lunes.AddDays(1);
        var miercoles = martes.AddDays(1);
        var jueves = miercoles.AddDays(1);
        var viernes = jueves.AddDays(1);
        var contexto = new CumplimientoFalso();
        Dar(_seguro, venc: viernes.AddDays(10));
        var evidencia = _evidencias.Single();
        await CrearSuscriptor(contexto).ProcesarAsync(Aviso(contexto, evidencia, aceptada: true), CancellationToken.None);
        var diezDelLunes = DiaDeNegocio.InicioEnUtc(lunes).AddHours(10);
        evidencia.Rechazar(CausaRechazoAcreditacion.DatosErroneos, "Motivo de prueba", _usuario, diezDelLunes);
        var avisoV1 = contexto.Registrar(new EventoBandejaSalidaLeido(Guid.NewGuid(), RecalcularCumplimientoInbound.TipoPorVeredicto, 1,
            _contrato.Id, JsonSerializer.Serialize(new { ContratoAccesoId = _contrato.Id }), diezDelLunes));
        // Los veredictos siguientes llegan con avisos v2 y se procesan su día; la evidencia acaba validada el jueves, así que
        // sus dos últimos veredictos (miércoles y jueves) no deciden el martes: lo decide el aviso v2 de la revalidación.
        foreach (var (dia, aceptada) in new[] { (martes, true), (miercoles, false), (jueves, true) })
        {
            var instante = DiaDeNegocio.InicioEnUtc(dia).AddHours(10);
            if (aceptada)
                evidencia.Validar(_usuario, instante);
            else
                evidencia.Rechazar(CausaRechazoAcreditacion.DatosErroneos, "Motivo de prueba", _usuario, instante);
            await CrearSuscriptor(contexto, instante.AddHours(1)).ProcesarAsync(Aviso(contexto, evidencia, aceptada), CancellationToken.None);
        }

        await CrearSuscriptor(contexto, DiaDeNegocio.InicioEnUtc(viernes).AddHours(9)).ProcesarAsync(avisoV1, CancellationToken.None);

        contexto.CambioAFecha(_seguro.Id, lunes)!.Estado.Should().Be(nameof(EstadoAptitudInbound.NoApto),
            "el veredicto del aviso v1 pudo ser el rechazo del lunes");
        // shortcut: la evidencia solo cuenta desde su veredicto favorable vigente (jueves); el Apto del martes, grabado con la
        // revalidación ya sustituida, se degrada aunque se observara ese día (no se conserva el historial de veredictos).
        foreach (var dia in new[] { martes, miercoles })
            contexto.CambioAFecha(_seguro.Id, dia)!.Estado.Should().Be(nameof(EstadoAptitudInbound.NoApto), $"el {dia}");
        var acreditacion = contexto.CambioAFecha(_seguro.Id, jueves)!;
        (acreditacion.Estado, acreditacion.FechaEfecto).Should().Be((nameof(EstadoAptitudInbound.Apto), jueves),
            "la validación del jueves se procesó el jueves");
    }

    [Fact]
    public async Task Un_rechazo_tardio_no_escribe_los_dias_sin_nada_grabado_y_la_revalidacion_cuenta_desde_su_proceso()
    {
        var lunes = Hoy.AddDays(2);
        var martes = lunes.AddDays(1);
        var miercoles = martes.AddDays(1);
        var jueves = miercoles.AddDays(1);
        var contexto = new CumplimientoFalso();
        Dar(_seguro, venc: jueves.AddDays(10));
        var evidencia = _evidencias.Single();
        _ = Aviso(contexto, evidencia, aceptada: true);
        evidencia.Rechazar(CausaRechazoAcreditacion.DatosErroneos, "Motivo de prueba", _usuario,
            DiaDeNegocio.InicioEnUtc(lunes).AddHours(10));
        var rechazo = Aviso(contexto, evidencia, aceptada: false);
        evidencia.Validar(_usuario, DiaDeNegocio.InicioEnUtc(martes).AddHours(10));
        _ = Aviso(contexto, evidencia, aceptada: true);
        // El primer recálculo del contrato es el del miércoles: hasta entonces la fila no tiene nada grabado.
        await CrearSuscriptor(contexto, DiaDeNegocio.InicioEnUtc(miercoles).AddHours(9)).ProcesarAsync(new(Guid.NewGuid(),
            RecalcularCumplimientoInbound.TipoEstable, 1, _contrato.Id, "{}", DiaDeNegocio.InicioEnUtc(miercoles)), CancellationToken.None);

        await CrearSuscriptor(contexto, DiaDeNegocio.InicioEnUtc(jueves).AddHours(9)).ProcesarAsync(rechazo, CancellationToken.None);

        // Sin nada grabado el lunes y el martes no se escribe nada. El Apto que el recálculo del miércoles grabó antes de
        // procesar el aviso de la revalidación se degrada: la revalidación cuenta desde su proceso, el jueves.
        foreach (var dia in new[] { lunes, martes })
            contexto.CambioAFecha(_seguro.Id, dia).Should().BeNull($"el {dia} no tenía nada grabado");
        contexto.CambioAFecha(_seguro.Id, miercoles)!.Estado.Should().Be(nameof(EstadoAptitudInbound.NoApto));
        var acreditacion = contexto.CambioAFecha(_seguro.Id, jueves)!;
        (acreditacion.Estado, acreditacion.FechaEfecto).Should().Be((nameof(EstadoAptitudInbound.Apto), jueves));
    }

    // ── Reconciliación única: min(grabado, valoración), independiente del orden de entrega ──

    [Fact]
    public async Task Rechazo_revalidacion_renovacion_y_recalculo_dan_el_mismo_historial_en_cualquier_orden_de_entrega()
    {
        // Codex, ronda 2, ALTA 1: la evidencia deja Apto el sábado, se rechaza el lunes y se revalida el martes; el martes
        // llega además una renovación con otro vencimiento. La bandeja de salida lo despacha todo el miércoles.
        var sabado = Hoy;
        var lunes = Hoy.AddDays(2);
        var martes = lunes.AddDays(1);
        var miercoles = martes.AddDays(1);
        var molde = new CumplimientoFalso();
        Dar(_seguro, venc: miercoles.AddDays(10));
        var evidencia = _evidencias[^1];
        var validacionDelSabado = Aviso(molde, evidencia, aceptada: true);
        evidencia.Rechazar(CausaRechazoAcreditacion.DatosErroneos, "Motivo de prueba", _usuario, DiaDeNegocio.InicioEnUtc(lunes).AddHours(10));
        var rechazo = Aviso(molde, evidencia, aceptada: false);
        evidencia.Validar(_usuario, DiaDeNegocio.InicioEnUtc(martes).AddHours(10));
        var revalidacion = Aviso(molde, evidencia, aceptada: true);
        Dar(_seguro, venc: miercoles.AddDays(60), validadaEnUtc: DiaDeNegocio.InicioEnUtc(martes).AddHours(12));
        var renovacion = Aviso(molde, _evidencias[^1], aceptada: true);
        var recuento = new EventoBandejaSalidaLeido(Guid.NewGuid(), RecalcularCumplimientoInbound.TipoEstable, 1,
            _contrato.Id, "{}", DiaDeNegocio.InicioEnUtc(martes));

        var historiales = await HistorialesPorOrdenAsync(molde, validacionDelSabado, DiaDeNegocio.InicioEnUtc(miercoles).AddHours(9),
            [rechazo, revalidacion, renovacion, recuento], sabado, miercoles);

        historiales.Should().HaveCount(24);
        foreach (var (orden, historial) in historiales)
        {
            historial.Select(d => d.Estado).Should().Equal(
                [nameof(EstadoAptitudInbound.Apto), nameof(EstadoAptitudInbound.Apto), nameof(EstadoAptitudInbound.NoApto),
                    nameof(EstadoAptitudInbound.NoApto), nameof(EstadoAptitudInbound.Apto)],
                $"la revalidación y la renovación procesadas el miércoles no acreditan el martes (orden {orden})");
            historial.Should().Equal(historiales[0].Historial, $"el orden de entrega no cambia el historial (orden {orden})");
        }
    }

    [Fact]
    public async Task Un_rechazo_v1_ambiguo_y_la_finalizacion_dan_el_mismo_historial_en_cualquier_orden_de_entrega()
    {
        // Codex, ronda 2, ALTA 2: el rechazo del lunes llega con un aviso v1; la revalidación del martes y el rechazo del
        // miércoles sobrescriben sus instantes, así que no se identifica. El contrato se finaliza el miércoles y la bandeja de
        // salida despacha los cuatro avisos el jueves.
        var sabado = Hoy;
        var lunes = Hoy.AddDays(2);
        var martes = lunes.AddDays(1);
        var miercoles = martes.AddDays(1);
        var jueves = miercoles.AddDays(1);
        var molde = new CumplimientoFalso();
        Dar(_seguro, venc: jueves.AddDays(10));
        var evidencia = _evidencias[^1];
        var validacionDelSabado = Aviso(molde, evidencia, aceptada: true);
        var diezDelLunes = DiaDeNegocio.InicioEnUtc(lunes).AddHours(10);
        evidencia.Rechazar(CausaRechazoAcreditacion.DatosErroneos, "Motivo de prueba", _usuario, diezDelLunes);
        var avisoV1 = molde.Registrar(new EventoBandejaSalidaLeido(Guid.NewGuid(), RecalcularCumplimientoInbound.TipoPorVeredicto, 1,
            _contrato.Id, JsonSerializer.Serialize(new { ContratoAccesoId = _contrato.Id }), diezDelLunes));
        evidencia.Validar(_usuario, DiaDeNegocio.InicioEnUtc(martes).AddHours(10));
        var revalidacion = Aviso(molde, evidencia, aceptada: true);
        evidencia.Rechazar(CausaRechazoAcreditacion.DatosErroneos, "Motivo de prueba", _usuario, DiaDeNegocio.InicioEnUtc(miercoles).AddHours(10));
        var rechazo = Aviso(molde, evidencia, aceptada: false);
        var hecho = new EventoBandejaSalidaLeido(Guid.NewGuid(), ContratoAccesoFinalizado.TipoEstable, 1, _contrato.Id, "{}",
            DiaDeNegocio.InicioEnUtc(miercoles).AddHours(12));

        // El sábado el contrato aún está Activo: la validación deja Apto. La finalización se aplica antes del despacho.
        var historiales = await HistorialesPorOrdenAsync(molde, validacionDelSabado, DiaDeNegocio.InicioEnUtc(jueves).AddHours(9),
            [avisoV1, revalidacion, rechazo, hecho], sabado, jueves, antesDelDespacho: () => _contrato.Finalizar(miercoles, miercoles));

        historiales.Should().HaveCount(24);
        foreach (var (orden, historial) in historiales)
        {
            historial.Select(d => d.Estado).Should().Equal(
                [nameof(EstadoAptitudInbound.Apto), nameof(EstadoAptitudInbound.Apto), nameof(EstadoAptitudInbound.NoApto),
                    nameof(EstadoAptitudInbound.NoApto), null, null],
                $"el lunes y el martes no quedan Apto aunque la finalización se procese antes (orden {orden})");
            historial.Should().Equal(historiales[0].Historial, $"el orden de entrega no cambia el historial (orden {orden})");
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Un_rechazo_tardio_de_un_Trabajador_solo_degrada_el_historial_de_ese_Trabajador(bool avisoV1TrasMedianoche)
    {
        var lunes = Hoy.AddDays(2);
        var martes = lunes.AddDays(1);
        var miercoles = martes.AddDays(1);
        var formacion = Tipo("Carné de operador", AmbitoAplicacion.Trabajador, GrupoTipoDocumento.HabilitacionesYOficios);
        Requisito(formacion, ModoVigenciaRequisito.LaPoneElDocumento, null);
        var pilar = Guid.NewGuid();
        var jorge = Guid.NewGuid();
        Dar(formacion, venc: miercoles.AddDays(10), trabajador: pilar);
        var dePilar = _evidencias[^1];
        // La validación de Jorge del lunes aún no se ha procesado, pero un recálculo que ya la veía le grabó Apto el lunes:
        // si el rechazo de Pilar reconciliara también las filas de Jorge, las bajaría (su evidencia cuenta desde su proceso).
        Dar(formacion, venc: miercoles.AddDays(10), trabajador: jorge, validadaEnUtc: DiaDeNegocio.InicioEnUtc(lunes).AddHours(8));
        var contexto = new CumplimientoFalso();
        Aviso(contexto, _evidencias[^1], aceptada: true);
        var nueveDelLunes = DiaDeNegocio.InicioEnUtc(lunes).AddHours(9);
        await CrearSuscriptor(contexto, nueveDelLunes).ProcesarAsync(new(Guid.NewGuid(), RecalcularCumplimientoInbound.TipoEstable,
            1, _contrato.Id, "{}", nueveDelLunes), CancellationToken.None);
        // Con el v1, el rechazo es de las 23:59 del lunes y su guardado cruza medianoche: el aviso nace el martes a las 00:01.
        var medianoche = DiaDeNegocio.InicioEnUtc(martes);
        dePilar.Rechazar(CausaRechazoAcreditacion.DatosErroneos, "Motivo de prueba", _usuario,
            avisoV1TrasMedianoche ? medianoche.AddMinutes(-1) : DiaDeNegocio.InicioEnUtc(lunes).AddHours(10));

        var despacho = avisoV1TrasMedianoche ? medianoche.AddHours(9) : DiaDeNegocio.InicioEnUtc(miercoles).AddHours(9);
        EventoBandejaSalidaLeido aviso;
        if (avisoV1TrasMedianoche)
        {
            // Otro veredicto del día de publicación impide identificar el aviso. El rechazo del día anterior solo afecta a Pilar.
            Dar(_seguro, venc: miercoles.AddDays(10), validadaEnUtc: medianoche.AddSeconds(30));
            aviso = new(Guid.NewGuid(), RecalcularCumplimientoInbound.TipoPorVeredicto, 1, _contrato.Id, "{}", medianoche.AddMinutes(1));
        }
        else
            aviso = Aviso(contexto, dePilar, aceptada: false);

        await CrearSuscriptor(contexto, despacho).ProcesarAsync(aviso, CancellationToken.None);

        var filaDePilar = contexto.Actuales.Single(f => f.TrabajadorOrigenId == pilar);
        var filaDeJorge = contexto.Actuales.Single(f => f.TrabajadorOrigenId == jorge);
        foreach (var dia in new[] { lunes, martes })
        {
            CambioDeLaFila(contexto, filaDePilar, dia)!.Estado.Should().Be(nameof(EstadoAptitudInbound.NoApto), $"el {dia}");
            CambioDeLaFila(contexto, filaDeJorge, dia)!.Estado.Should().Be(nameof(EstadoAptitudInbound.Apto), $"el {dia}");
        }
        contexto.Historial.Where(c => c.EstadoCumplimientoId == filaDeJorge.Id).Should().ContainSingle("Jorge no cambia");
    }

    [Fact]
    public async Task Un_aviso_v1_ajeno_no_revisa_el_historial_desde_un_rechazo_antiguo_conservado()
    {
        // EvidenciaInbound conserva su último rechazo aunque se revalide. Si un aviso v1 ajeno (el reparto de un veredicto de
        // salud del Centro) contara ese rechazo antiguo, revisaría desde él, y la otra evidencia, rechazada y revalidada después,
        // solo cuenta desde su revalidación: los días intermedios bajarían sin que ningún veredicto de entonces lo pida.
        var dia1 = Hoy.AddDays(1);
        var dia5 = Hoy.AddDays(5);
        var dia6 = Hoy.AddDays(6);
        var dia8 = Hoy.AddDays(8);
        Dar(_seguro, venc: dia8.AddDays(30));
        Dar(_seguro, venc: dia8.AddDays(30));
        var contexto = new CumplimientoFalso();
        await CrearSuscriptor(contexto).ProcesarAsync(new(Guid.NewGuid(), RecalcularCumplimientoInbound.TipoEstable, 1, _contrato.Id,
            "{}", AhoraUtc), CancellationToken.None);
        _evidencias[0].Rechazar(CausaRechazoAcreditacion.DatosErroneos, "Motivo de prueba", _usuario, DiaDeNegocio.InicioEnUtc(dia1).AddHours(10));
        _evidencias[1].Rechazar(CausaRechazoAcreditacion.DatosErroneos, "Motivo de prueba", _usuario, DiaDeNegocio.InicioEnUtc(dia5).AddHours(10));
        _evidencias[1].Validar(_usuario, DiaDeNegocio.InicioEnUtc(dia6).AddHours(10));
        var publicacion = DiaDeNegocio.InicioEnUtc(dia8).AddHours(9);

        await CrearSuscriptor(contexto, publicacion.AddMinutes(5)).ProcesarAsync(new(Guid.NewGuid(),
            RecalcularCumplimientoInbound.TipoPorVeredicto, 1, _contrato.Id, "{}", publicacion), CancellationToken.None);

        for (var dia = dia1; dia < dia8; dia = dia.AddDays(1))
            contexto.CambioAFecha(_seguro.Id, dia)!.Estado.Should().Be(nameof(EstadoAptitudInbound.Apto),
                $"el {dia}: un aviso v1 del {dia8} solo cuenta los rechazos de su día y de la víspera");
    }

    [Fact]
    public async Task Un_rechazo_tardio_baja_de_apto_a_en_tolerancia_si_la_valoracion_del_dia_lo_da()
    {
        // Nunca sube no es «solo baja a No apto»: con la licencia en plazo rechazada, la otra está vencida dentro de su
        // tolerancia, y esos días bajan de Apto a «En tolerancia».
        var lunes = Hoy.AddDays(2);
        var martes = lunes.AddDays(1);
        var miercoles = martes.AddDays(1);
        var jueves = miercoles.AddDays(1);
        var licencia = Tipo("Licencia", AmbitoAplicacion.Empresa, GrupoTipoDocumento.HabilitacionesYOficios);
        Requisito(licencia, ModoVigenciaRequisito.LaPoneElDocumento, null, tolerancia: 5);
        Dar(licencia, venc: lunes);
        Dar(licencia, venc: jueves.AddDays(30));
        var enPlazo = _evidencias[^1];
        var contexto = new CumplimientoFalso();
        await CrearSuscriptor(contexto).ProcesarAsync(new(Guid.NewGuid(), RecalcularCumplimientoInbound.TipoEstable,
            1, _contrato.Id, "{}", AhoraUtc), CancellationToken.None);
        contexto.CambioAFecha(licencia.Id, martes)!.Estado.Should().Be(nameof(EstadoAptitudInbound.Apto));
        enPlazo.Rechazar(CausaRechazoAcreditacion.DatosErroneos, "Motivo de prueba", _usuario, DiaDeNegocio.InicioEnUtc(martes).AddHours(10));

        await CrearSuscriptor(contexto, DiaDeNegocio.InicioEnUtc(jueves).AddHours(9))
            .ProcesarAsync(Aviso(contexto, enPlazo, aceptada: false), CancellationToken.None);

        foreach (var dia in new[] { martes, miercoles, jueves })
            contexto.CambioAFecha(licencia.Id, dia)!.Estado.Should().Be(nameof(EstadoAptitudInbound.EnTolerancia), $"el {dia}");
        contexto.CambioAFecha(licencia.Id, lunes)!.Estado.Should().Be(nameof(EstadoAptitudInbound.Apto), "antes del rechazo");
    }

    [Theory]
    [InlineData("equivalencia quitada")]
    [InlineData("requisito quitado")]
    public async Task Un_rechazo_tardio_degrada_aunque_hoy_el_requisito_ya_no_admita_el_tipo_o_no_se_resuelva(string cambio)
    {
        // Revisión de #393, M1: el lunes a las 10:00 se rechaza la evidencia que cubría la licencia; la bandeja de salida está
        // parada; antes de procesar el aviso se quita la equivalencia o el requisito. El lunes y el martes no pueden quedar
        // Apto: con la configuración de hoy se valoran o, si no se puede, bajan a «No apto». El «No aplica» retroactivo queda
        // como shortcut pendiente de decisión (SuscriptorCumplimientoInbound).
        var lunes = Hoy.AddDays(2);
        var martes = lunes.AddDays(1);
        var miercoles = martes.AddDays(1);
        var licencia = Tipo("Licencia", AmbitoAplicacion.Empresa, GrupoTipoDocumento.HabilitacionesYOficios);
        RequisitoPlantilla requisito;
        EquivalenciaDocumental? equivalencia = null;
        if (cambio == "equivalencia quitada")
        {
            var equivalente = Tipo("Licencia equivalente", AmbitoAplicacion.Empresa, GrupoTipoDocumento.HabilitacionesYOficios);
            var plantillaDelClienteEmpresarial = PlantillaRequisitos.ParaExigenciasDe(_contrato.ClienteEmpresarialId);
            requisito = plantillaDelClienteEmpresarial.AnadirRequisito(licencia, null, new AtributosRequisito(
                OrigenRequisito.ExigenciaN3, ModoVigenciaRequisito.LaPoneElDocumento, null, null, true, null,
                DestinatarioRequisito.Todos, TiposContratacion.Todos, [], AmbitoDocumentoRequisito.GeneralTec));
            _plantillas.Plantillas.Add(plantillaDelClienteEmpresarial);
            equivalencia = EquivalenciaDocumental.Crear(equivalente, requisito);
            _plantillasConsulta.Equivalencias.Add(equivalencia);
            Dar(equivalente, venc: miercoles.AddDays(30));
        }
        else
        {
            requisito = Requisito(licencia, ModoVigenciaRequisito.LaPoneElDocumento, null);
            Dar(licencia, venc: miercoles.AddDays(30));
        }
        var evidencia = _evidencias[^1];
        var contexto = new CumplimientoFalso();
        await CrearSuscriptor(contexto).ProcesarAsync(new(Guid.NewGuid(), RecalcularCumplimientoInbound.TipoEstable,
            1, _contrato.Id, "{}", AhoraUtc), CancellationToken.None);
        contexto.CambioAFecha(licencia.Id, martes)!.Estado.Should().Be(nameof(EstadoAptitudInbound.Apto));
        evidencia.Rechazar(CausaRechazoAcreditacion.DatosErroneos, "Motivo de prueba", _usuario, DiaDeNegocio.InicioEnUtc(lunes).AddHours(10));
        var aviso = Aviso(contexto, evidencia, aceptada: false);
        if (equivalencia is not null)
            equivalencia.Retirar();
        else
            _plantilla.RetirarRequisito(requisito.Id);

        await CrearSuscriptor(contexto, DiaDeNegocio.InicioEnUtc(miercoles).AddHours(9)).ProcesarAsync(aviso, CancellationToken.None);

        foreach (var dia in new[] { lunes, martes })
            contexto.CambioAFecha(licencia.Id, dia)!.Estado.Should().Be(nameof(EstadoAptitudInbound.NoApto), $"el {dia} ({cambio})");
        contexto.CambioAFecha(licencia.Id, Hoy.AddDays(1))!.Estado.Should().Be(nameof(EstadoAptitudInbound.Apto), "antes del rechazo");
    }

    [Fact]
    public async Task Un_rechazo_tardio_reescribe_la_causa_de_un_no_apto_vencido_sin_tocar_el_estado()
    {
        // Revisión de #393, M3: el lunes y el martes estaban «No apto» por vencido; el rechazo del lunes, procesado el
        // miércoles, deja en esos días la causa del rechazo, como hacía main.
        var lunes = Hoy.AddDays(2);
        var martes = lunes.AddDays(1);
        var miercoles = martes.AddDays(1);
        Dar(_seguro, venc: Hoy);
        var vencida = _evidencias[^1];
        var contexto = new CumplimientoFalso();
        var nueveDelLunes = DiaDeNegocio.InicioEnUtc(lunes).AddHours(9);
        await CrearSuscriptor(contexto, nueveDelLunes).ProcesarAsync(new(Guid.NewGuid(), RecalcularCumplimientoInbound.TipoEstable,
            1, _contrato.Id, "{}", nueveDelLunes), CancellationToken.None);
        foreach (var dia in new[] { Hoy.AddDays(1), lunes, martes })
            contexto.CambioAFecha(_seguro.Id, dia)!.Causa.Should().Be(nameof(CausaNoAptitudInbound.Vencido));
        vencida.Rechazar(CausaRechazoAcreditacion.DatosErroneos, "Motivo de prueba", _usuario, DiaDeNegocio.InicioEnUtc(lunes).AddHours(10));

        await CrearSuscriptor(contexto, DiaDeNegocio.InicioEnUtc(miercoles).AddHours(9))
            .ProcesarAsync(Aviso(contexto, vencida, aceptada: false), CancellationToken.None);

        foreach (var dia in new[] { lunes, martes })
        {
            var cambio = contexto.CambioAFecha(_seguro.Id, dia)!;
            (cambio.Estado, cambio.Causa, cambio.Vencimiento).Should().Be(
                (nameof(EstadoAptitudInbound.NoApto), nameof(CausaNoAptitudInbound.SinDocumentoValidado), (DateOnly?)null), $"el {dia}");
        }
        contexto.CambioAFecha(_seguro.Id, Hoy.AddDays(1))!.Causa.Should().Be(nameof(CausaNoAptitudInbound.Vencido), "antes del rechazo");
    }

    [Fact]
    public async Task Un_rechazo_tardio_con_la_misma_causa_y_otro_vencimiento_conserva_lo_grabado()
    {
        // Revisión de #393, M3, otra rama: el lunes y el martes estaban «No apto» por vencido con la evidencia que vencía el
        // domingo; se rechaza y la otra vencía el sábado. La causa es la misma, así que se conserva el vencimiento grabado.
        var domingo = Hoy.AddDays(1);
        var lunes = Hoy.AddDays(2);
        var martes = lunes.AddDays(1);
        var miercoles = martes.AddDays(1);
        Dar(_seguro, venc: Hoy);
        Dar(_seguro, venc: domingo);
        var laDelDomingo = _evidencias[^1];
        var contexto = new CumplimientoFalso();
        var nueveDelLunes = DiaDeNegocio.InicioEnUtc(lunes).AddHours(9);
        await CrearSuscriptor(contexto, nueveDelLunes).ProcesarAsync(new(Guid.NewGuid(), RecalcularCumplimientoInbound.TipoEstable,
            1, _contrato.Id, "{}", nueveDelLunes), CancellationToken.None);
        laDelDomingo.Rechazar(CausaRechazoAcreditacion.DatosErroneos, "Motivo de prueba", _usuario, DiaDeNegocio.InicioEnUtc(lunes).AddHours(10));

        await CrearSuscriptor(contexto, DiaDeNegocio.InicioEnUtc(miercoles).AddHours(9))
            .ProcesarAsync(Aviso(contexto, laDelDomingo, aceptada: false), CancellationToken.None);

        foreach (var dia in new[] { lunes, martes })
        {
            var cambio = contexto.CambioAFecha(_seguro.Id, dia)!;
            (cambio.Estado, cambio.Causa, cambio.Vencimiento).Should().Be(
                (nameof(EstadoAptitudInbound.NoApto), nameof(CausaNoAptitudInbound.Vencido), (DateOnly?)domingo), $"el {dia}");
        }
        contexto.CambioAFecha(_seguro.Id, miercoles)!.Vencimiento.Should().Be(Hoy, "hoy se observa con la que queda");
    }

    [Fact]
    public async Task Una_retirada_registrada_con_fecha_anterior_no_borra_el_no_apto_grabado_antes_de_registrarla()
    {
        // Revisión de #393, M2 (A1): la Empresa contratista está «No apto» desde el día 0; el día 21 un Gestor CAE la retira
        // con fecha del día 1. Lo grabado antes del día 21 se conserva y la consulta a fecha lo sigue mostrando.
        var dia1 = Hoy.AddDays(1);
        var dia21 = Hoy.AddDays(21);
        var participacion = _contrato.AnadirParticipacion(Guid.NewGuid(), Hoy);
        typeof(ParticipacionContratoAcceso).GetProperty(nameof(ParticipacionContratoAcceso.TenantContratistaId))!
            .SetValue(participacion, Guid.NewGuid());
        var contexto = new CumplimientoFalso();
        await CrearSuscriptor(contexto).ProcesarAsync(new(Guid.NewGuid(), RecalcularCumplimientoInbound.TipoEstable,
            1, _contrato.Id, "{}", AhoraUtc), CancellationToken.None);
        var registro = DiaDeNegocio.InicioEnUtc(dia21).AddHours(10);
        _contrato.RetirarParticipacionPorId(participacion.Id, dia1, _usuario, registro);
        var aviso = registro.AddDays(1);
        var despacho = dia21.AddDays(3);

        await CrearSuscriptor(contexto, DiaDeNegocio.InicioEnUtc(despacho)).ProcesarAsync(new(Guid.NewGuid(),
            RecalcularCumplimientoInbound.TipoEstable, 1, _contrato.Id, "{}", aviso), CancellationToken.None);

        var fila = contexto.Actuales.Single(f => f.ParticipacionId == participacion.Id && f.TipoDocumentoId == _seguro.Id);
        var baja = CambioDeLaFila(contexto, fila, despacho)!;
        baja.Estado.Should().BeNull();
        baja.FechaEfecto.Should().Be(dia21, "la retirada se fecha al registrarla");
        foreach (var dia in new[] { dia1, Hoy.AddDays(10), dia21.AddDays(-1) })
            ((await ConsultarAsync(contexto, participacion.Id, _seguro.Id, dia, despacho))?.Estado).Should()
                .Be(EstadoAptitudInbound.NoApto, $"el {dia} se grabó antes de conocer la retirada");
        foreach (var dia in new[] { dia21, despacho.AddDays(-1), despacho })
            (await ConsultarAsync(contexto, participacion.Id, _seguro.Id, dia, despacho)).Should().BeNull("desde el registro ya no cuenta");
    }

    [Fact]
    public async Task Un_cierre_real_registrado_con_fecha_anterior_no_borra_el_no_apto_grabado_antes_de_la_finalizacion()
    {
        // Revisión de #393, M2 (A1): el contrato está «No apto» desde el día 0; el día 21 se finaliza con cierre real del
        // día 1. La consulta a fecha sigue mostrando el «No apto» de los días 2 a 20.
        var dia1 = Hoy.AddDays(1);
        var dia21 = Hoy.AddDays(21);
        var contexto = new CumplimientoFalso();
        await CrearSuscriptor(contexto).ProcesarAsync(new(Guid.NewGuid(), RecalcularCumplimientoInbound.TipoEstable,
            1, _contrato.Id, "{}", AhoraUtc), CancellationToken.None);
        _contrato.Finalizar(dia1, dia21);
        var hecho = new EventoBandejaSalidaLeido(Guid.NewGuid(), ContratoAccesoFinalizado.TipoEstable, 1, _contrato.Id, "{}",
            DiaDeNegocio.InicioEnUtc(dia21).AddHours(10));

        await CrearSuscriptor(contexto, DiaDeNegocio.InicioEnUtc(dia21).AddHours(11)).ProcesarAsync(hecho, CancellationToken.None);

        var participacion = _contrato.Participaciones.Single().Id;
        foreach (var dia in new[] { dia1.AddDays(1), Hoy.AddDays(10), dia21.AddDays(-1) })
            ((await ConsultarAsync(contexto, participacion, _seguro.Id, dia, dia21))?.Estado).Should()
                .Be(EstadoAptitudInbound.NoApto, $"el {dia} el contrato aún contaba");
        (await ConsultarAsync(contexto, participacion, _seguro.Id, dia21, dia21)).Should().BeNull("desde la finalización no cuenta");
    }

    [Fact]
    public async Task Un_aviso_cuya_evidencia_es_de_otro_contrato_del_Centro_no_reconcilia_el_pasado_de_este()
    {
        // Revisión de #393, B6: el reparto de un veredicto de Trabajador a los demás contratos del Centro lleva una evidencia
        // ajena. La valoración de un día pasado solo lee evidencias del contrato, así que el aviso no escribe nada antes de hoy.
        var lunes = Hoy.AddDays(2);
        var martes = lunes.AddDays(1);
        var miercoles = martes.AddDays(1);
        // Una validación del lunes aún sin procesar: una reconciliación del contrato entero bajaría el lunes y el martes.
        Dar(_seguro, venc: miercoles.AddDays(30), validadaEnUtc: DiaDeNegocio.InicioEnUtc(lunes).AddHours(8));
        var contexto = new CumplimientoFalso();
        Aviso(contexto, _evidencias[^1], aceptada: true);
        var nueveDelLunes = DiaDeNegocio.InicioEnUtc(lunes).AddHours(9);
        await CrearSuscriptor(contexto, nueveDelLunes).ProcesarAsync(new(Guid.NewGuid(), RecalcularCumplimientoInbound.TipoEstable,
            1, _contrato.Id, "{}", nueveDelLunes), CancellationToken.None);
        var antes = contexto.Historial.Count;
        var instante = DiaDeNegocio.InicioEnUtc(lunes).AddHours(10);
        var deOtroContrato = new RecalcularCumplimientoInbound(_contrato.Id, Guid.NewGuid().ToString(), PorVeredicto: true,
            EvidenciaId: Guid.NewGuid(), InstanteVeredictoUtc: instante, FechaEfectiva: lunes, Aceptada: false);
        var aviso = contexto.Registrar(new(Guid.NewGuid(), deOtroContrato.Tipo, deOtroContrato.VersionEsquema, _contrato.Id,
            JsonSerializer.Serialize(deOtroContrato), instante));

        await CrearSuscriptor(contexto, DiaDeNegocio.InicioEnUtc(miercoles).AddHours(9)).ProcesarAsync(aviso, CancellationToken.None);

        contexto.Historial.Skip(antes).Should().NotContain(c => c.FechaEfecto < miercoles, "el aviso ajeno no toca el pasado");
    }

    /// <summary>
    /// Reproduce el escenario en cada orden de entrega de <paramref name="avisos"/>, con un contexto nuevo: parte del Apto que
    /// grabó el proceso de <paramref name="inicial"/> en <paramref name="desde"/>, después aplica <paramref name="antesDelDespacho"/> y despacha todos los avisos en
    /// <paramref name="despacho"/>. Devuelve, por orden, el valor del seguro cada día de <paramref name="desde"/> a
    /// <paramref name="hasta"/>.
    /// </summary>
    private async Task<List<(string Orden, List<(string? Estado, string? Causa, DateOnly? Vencimiento)> Historial)>> HistorialesPorOrdenAsync(
        CumplimientoFalso molde, EventoBandejaSalidaLeido inicial, DateTime despacho, EventoBandejaSalidaLeido[] avisos,
        DateOnly desde, DateOnly hasta, Action? antesDelDespacho = null)
    {
        var estadoDelContrato = (Estado: _contrato.Estado, Cierre: _contrato.FechaCierreReal);
        var resultado = new List<(string, List<(string?, string?, DateOnly?)>)>();
        foreach (var orden in Permutaciones(Enumerable.Range(0, avisos.Length).ToList()))
        {
            RestaurarContrato(estadoDelContrato);
            var contexto = new CumplimientoFalso();
            foreach (var aviso in molde.Avisos)
                contexto.Registrar(aviso);
            // Lo que grabó el sábado el proceso de la validación, que entonces era el veredicto vigente.
            var participacion = _contrato.Participaciones.Single();
            var fila = new EstadoCumplimientoInbound(_contrato.Id, participacion.Id, participacion.EmpresaContratistaId, Guid.Empty, _seguro.Id);
            contexto.Agregar(fila);
            contexto.Agregar(fila.Aplicar(nameof(EstadoAptitudInbound.Apto), null, desde.AddDays(40), desde)!);
            contexto.Procesados[inicial.Id] = AhoraUtc;
            antesDelDespacho?.Invoke();
            var suscriptor = CrearSuscriptor(contexto, despacho);
            foreach (var i in orden)
                await suscriptor.ProcesarAsync(avisos[i], CancellationToken.None);

            var historial = new List<(string?, string?, DateOnly?)>();
            for (var dia = desde; dia <= hasta; dia = dia.AddDays(1))
            {
                var cambio = contexto.CambioAFecha(_seguro.Id, dia);
                historial.Add((cambio?.Estado, cambio?.Causa, cambio?.Vencimiento));
            }
            resultado.Add((string.Join(",", orden), historial));
        }
        RestaurarContrato(estadoDelContrato);
        antesDelDespacho?.Invoke();
        return resultado;

        void RestaurarContrato((EstadoContratoAcceso Estado, DateOnly? Cierre) estado)
        {
            typeof(ContratoAcceso).GetProperty(nameof(ContratoAcceso.Estado))!.SetValue(_contrato, estado.Estado);
            typeof(ContratoAcceso).GetProperty(nameof(ContratoAcceso.FechaCierreReal))!.SetValue(_contrato, estado.Cierre);
        }
    }

    private static IEnumerable<List<int>> Permutaciones(List<int> elementos)
    {
        if (elementos.Count <= 1)
        {
            yield return elementos;
            yield break;
        }
        foreach (var primero in elementos)
        {
            foreach (var resto in Permutaciones(elementos.Where(e => e != primero).ToList()))
                yield return [primero, .. resto];
        }
    }

    private static CambioCumplimientoInbound? CambioDeLaFila(CumplimientoFalso contexto, EstadoCumplimientoInbound fila, DateOnly dia) =>
        contexto.Historial.Where(c => c.EstadoCumplimientoId == fila.Id && c.FechaEfecto <= dia)
            .OrderByDescending(c => c.FechaEfecto).ThenByDescending(c => c.Revision).FirstOrDefault();

    /// <summary>La consulta a fecha sobre el historial del contexto, por quien alcanza el Tenant TCE entero.</summary>
    private Task<CumplimientoInboundAFechaDto?> ConsultarAsync(
        CumplimientoFalso contexto, Guid participacionId, Guid tipo, DateOnly dia, DateOnly hoy) =>
        new ObtenerCumplimientoInboundAFechaQueryHandler(contexto, _contratos, new AlcanceDatosServiceFalso(),
            new AutorizacionInboundQuePermite(), new RelojCumplimiento(DiaDeNegocio.InicioEnUtc(hoy).AddHours(12)))
            .Handle(new(_contrato.Id, participacionId, null, tipo, dia), CancellationToken.None);

    private SuscriptorConMarca CrearSuscriptor(
        CumplimientoFalso contexto, DateTime? ahoraUtc = null, RegistroFalso? registro = null) =>
        new(new SuscriptorCumplimientoInbound(contexto, contexto, _contratos, new EvidenciasQueryContextFalso(_evidencias),
            _plantillasConsulta, _tipos, new RelojCumplimiento(ahoraUtc), registro), contexto);

    /// <summary>Como el despachador: guarda la marca de proceso del aviso después del efecto del suscriptor.</summary>
    private sealed class SuscriptorConMarca(SuscriptorCumplimientoInbound suscriptor, CumplimientoFalso contexto)
    {
        public bool Atiende(string tipo) => suscriptor.Atiende(tipo);

        public async Task ProcesarAsync(EventoBandejaSalidaLeido evento, CancellationToken cancellationToken)
        {
            contexto.Registrar(evento);
            contexto.Procesados[evento.Id] = await suscriptor.ProcesarAsync(evento, cancellationToken);
        }
    }

    private sealed class RegistroFalso : ILogger<SuscriptorCumplimientoInbound>
    {
        public List<(LogLevel Nivel, IReadOnlyList<KeyValuePair<string, object?>> Datos)> Entradas { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            Entradas.Add((logLevel, state as IReadOnlyList<KeyValuePair<string, object?>> ?? []));
    }

    private static EventoBandejaSalidaLeido Aviso(CumplimientoFalso contexto, EvidenciaInbound evidencia, bool aceptada)
    {
        var instante = aceptada ? evidencia.ValidadaEnUtc : evidencia.RechazadaEnUtc!.Value;
        var aviso = new RecalcularCumplimientoInbound(evidencia.ContratoAccesoId, Guid.NewGuid().ToString(), PorVeredicto: true,
            EvidenciaId: evidencia.Id, InstanteVeredictoUtc: instante, FechaEfectiva: DiaDeNegocio.De(instante), Aceptada: aceptada);
        var payload = JsonSerializer.Serialize(aviso);
        return contexto.Registrar(new(Guid.NewGuid(), aviso.Tipo, aviso.VersionEsquema, aviso.AgregadoId, payload, instante));
    }

    private sealed class RelojCumplimiento(DateTime? ahoraUtc = null) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(ahoraUtc ?? AhoraUtc);
    }

    private sealed class CumplimientoFalso : IEstadoCumplimientoInboundContext, IEstadoCumplimientoInboundQueryContext
    {
        public List<EstadoCumplimientoInbound> Actuales { get; } = [];
        public List<CambioCumplimientoInbound> Historial { get; } = [];
        /// <summary>Los avisos de veredicto que la bandeja de salida conserva y sus marcas de proceso.</summary>
        public List<EventoBandejaSalidaLeido> Avisos { get; } = [];
        public Dictionary<Guid, DateTime> Procesados { get; } = [];
        public IQueryable<EstadoCumplimientoInbound> EstadosCumplimientoInbound => new TestAsyncQueryable<EstadoCumplimientoInbound>(Actuales.AsQueryable());
        public IQueryable<CambioCumplimientoInbound> CambiosCumplimientoInbound => new TestAsyncQueryable<CambioCumplimientoInbound>(Historial.AsQueryable());
        public Task SerializarRecalculoAsync(Guid contratoId) => Task.CompletedTask;
        public Task<List<AvisoDeVeredictoInbound>> LeerAvisosDeVeredictoAsync(Guid contratoId, string suscriptor, CancellationToken cancellationToken) =>
            Task.FromResult(Avisos.Where(a => a.AgregadoId == contratoId)
                .Select(a => new AvisoDeVeredictoInbound(a.Id, a.VersionEsquema, a.OcurridoEnUtc, a.Payload,
                    Procesados.TryGetValue(a.Id, out var procesado) ? procesado : null)).ToList());

        public EventoBandejaSalidaLeido Registrar(EventoBandejaSalidaLeido evento)
        {
            if (evento.Tipo == RecalcularCumplimientoInbound.TipoPorVeredicto && Avisos.All(a => a.Id != evento.Id))
                Avisos.Add(evento);
            return evento;
        }
        public void Agregar(EstadoCumplimientoInbound estado) => Actuales.Add(estado);
        public void Agregar(CambioCumplimientoInbound cambio) => Historial.Add(cambio);

        public CambioCumplimientoInbound? CambioAFecha(Guid tipo, DateOnly dia)
        {
            var fila = Actuales.Single(f => f.TipoDocumentoId == tipo);
            return Historial.Where(c => c.EstadoCumplimientoId == fila.Id && c.FechaEfecto <= dia)
                .OrderByDescending(c => c.FechaEfecto).ThenByDescending(c => c.Revision).FirstOrDefault();
        }
    }

    // ── Preparación ─────────────────────────────────────────────────────────────

    private Task<ResultadoEmisionCaducidades> Emitir(DateOnly? dia = null) =>
        new EmisorCaducidadesInbound(
            new ConfiguracionQueryContextFalso(_configuraciones), _contratos, new EvidenciasQueryContextFalso(_evidencias),
            _plantillasConsulta, _tipos, new ClavesDeBandejaFalsas(_bandeja), _bandeja, _unidad)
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

    private RequisitoPlantilla Requisito(TipoDocumento tipo, ModoVigenciaRequisito modo, int? meses, int? tolerancia = null,
        PlantillaRequisitos? plantilla = null) =>
        (plantilla ?? _plantilla).AnadirRequisito(tipo, requisitoBase: null, new AtributosRequisito(
            OrigenRequisito.PropioTenant, modo, meses, tolerancia, true, null, DestinatarioRequisito.Todos, TiposContratacion.Todos, [],
            AmbitoDocumentoRequisito.GeneralTec));

    private void Dar(
        TipoDocumento tipo, DateOnly? venc = null, DateOnly? emision = null, ConclusionAptitud? conclusion = null,
        Guid? trabajador = null, DateTime? validadaEnUtc = null) =>
        _evidencias.Add(EvidenciaInbound.Registrar(
            new EvidenciaInbound.Procedencia(_contrato.Id, _tenantContratista, Guid.NewGuid(), Guid.NewGuid()),
            tipo.Id, new EvidenciaInbound.Sujeto(trabajador, trabajador is null ? "Montajes Moncayo S.L." : "Pilar Sanjuán Aznar",
                trabajador is null ? null : "12345678Z"),
            emision ?? new DateOnly(2026, 1, 1), venc, soloConclusionAptitud: conclusion is not null, conclusion,
            conclusion is null ? new EvidenciaInbound.ArchivoCopiado($"{Guid.NewGuid():N}/copia.pdf", new string('a', 64)) : null,
            _usuario, validadaEnUtc ?? AhoraUtc));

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
