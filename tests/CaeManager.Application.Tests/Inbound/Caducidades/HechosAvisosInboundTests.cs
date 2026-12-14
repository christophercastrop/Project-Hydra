using CaeManager.Application.Inbound.Caducidades;
using CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.Configuracion;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using CaeManager.Domain.Inbound.PendientesValidacion;
using CaeManager.Domain.Inbound.Requisitos;
using FluentAssertions;

namespace CaeManager.Application.Tests.Inbound.Caducidades;

public class HechosAvisosInboundTests
{
    private sealed class RelojFijo : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2026, 12, 13, 23, 30, 0, TimeSpan.Zero);
    }

    private static readonly DateTime Ahora = new RelojFijo().GetUtcNow().UtcDateTime;
    private static readonly DateOnly Hoy = DiaDeNegocio.De(Ahora);
    private readonly Guid _centro = Guid.NewGuid();
    private readonly Guid _contrato = Guid.NewGuid();
    private readonly ParticipacionContratoAcceso _participacion = ContratoAcceso.Crear(
        Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Hoy.AddMonths(-1), null, null).Participaciones.Single();
    private readonly Guid _tipo = Guid.NewGuid();
    private readonly Guid _usuario = Guid.NewGuid();
    private readonly Guid _origen = Guid.NewGuid();

    [Theory]
    [InlineData(TratamientoRequisitosReingreso.Conservar)]
    [InlineData(TratamientoRequisitosReingreso.Rechazar)]
    [InlineData(TratamientoRequisitosReingreso.Limpiar)]
    public void La_subida_anterior_solo_genera_aviso_si_se_conserva(TratamientoRequisitosReingreso tratamiento)
    {
        var corte = Ahora.AddHours(-1);
        var contrato = ContratoAcceso.Crear(Guid.NewGuid(), _centro, Guid.NewGuid(), Hoy.AddMonths(-1), null, null);
        contrato.AnadirParticipacion(Guid.NewGuid(), Hoy.AddDays(-2));
        contrato.RetirarParticipacion(contrato.EmpresaContratistaId, Hoy.AddDays(-1), _usuario, Ahora.AddDays(-1));
        var nueva = contrato.AnadirParticipacion(contrato.EmpresaContratistaId, Hoy, tratamiento, _usuario, corte);
        var anterior = Evidencia(Hoy.AddDays(7), Ahora, subida: corte.AddDays(-2));
        var posterior = Evidencia(Hoy.AddDays(15), Ahora, subida: corte.AddMinutes(1));

        Hechos([anterior], participacion: nueva).Should().HaveCount(tratamiento == TratamientoRequisitosReingreso.Conservar ? 1 : 0);
        Hechos([anterior, posterior], participacion: nueva).Should().ContainSingle();
    }

    [Fact]
    public void La_renovacion_cambia_la_clave_incluso_si_coincide_el_vencimiento()
    {
        var primera = Evidencia(Hoy.AddDays(7), Ahora.AddDays(-1));
        var renovada = Evidencia(Hoy.AddDays(7), Ahora);
        var anterior = Hechos([primera]).Single();
        var actual = Hechos([primera, renovada]).Single();
        actual.HechoId.Should().NotBe(anterior.HechoId);
        actual.Desde.Should().Be(Hoy);
        Hechos([renovada, primera]).Should().Equal(actual);
    }

    [Fact]
    public void El_mismo_vencimiento_conserva_la_clave_al_entrar_y_salir_de_tolerancia()
    {
        var evidencia = Evidencia(Hoy.AddDays(-2), Ahora.AddDays(-10));
        var ultimo = Hechos([evidencia]).Single();
        ultimo.Estado.Should().Be(EstadoParaAvisoInbound.EnTolerancia);
        ultimo.Desde.Should().Be(Hoy.AddDays(-1));
        ultimo.ToleranciaHasta.Should().Be(Hoy);
        var siguiente = Hechos([evidencia], ahora: Ahora.AddDays(1)).Single();
        siguiente.Estado.Should().Be(EstadoParaAvisoInbound.Vencido);
        siguiente.Desde.Should().Be(Hoy.AddDays(1));
        siguiente.ToleranciaHasta.Should().BeNull();
        var vigente = Hechos([evidencia], ahora: Ahora.AddDays(-2)).Single();
        vigente.Estado.Should().Be(EstadoParaAvisoInbound.Vigente);
        siguiente.HechoId.Should().Be(ultimo.HechoId).And.Be(vigente.HechoId);

        var grupo = Guid.NewGuid();
        var dia = Hoy.AddDays(-2);
        var cero = ReglaAvisoInbound.Propia(Guid.NewGuid(), "Vence", PautaAvisoInbound.Vencimiento(0), dia);
        AvisoProgramableInbound Evaluar(DateOnly hoy, HechoParaAvisoInbound hecho) =>
            AvisosInternosInbound.Evaluar(hoy, dia, grupo, [cero], hecho, true).Single();
        var programado = Evaluar(dia, vigente);
        Evaluar(Hoy, ultimo).Should().Be(programado);
        Evaluar(Hoy.AddDays(1), siguiente).Should().Be(programado);
    }

    [Fact]
    public void Deshacer_y_la_ventana_no_generan_rechazo_solo_el_veredicto_materializado()
    {
        var evidencia = Evidencia(Hoy, Ahora.AddHours(-2));
        evidencia.Rechazar(CausaRechazoEvidenciaInbound.Ilegible, "Ilegible", _usuario, Ahora.AddMinutes(-1));
        VeredictoInbound Rechazo() => VeredictoInbound.Rechazar(
            new(_contrato, evidencia.TenantOrigenId, evidencia.DocumentoOrigenId, null, _tipo, evidencia.FechaEmision, Hoy),
            ViaVeredictoInbound.Manual, CausaRechazoEvidenciaInbound.Ilegible, "Ilegible", _usuario, Ahora.AddMinutes(-1));

        var deshecho = Rechazo();
        Hechos([evidencia], [deshecho]).Should().BeEmpty();
        deshecho.Deshacer(_usuario, deshecho.RegistradoEnUtc.AddSeconds(1));
        Hechos([evidencia], [deshecho]).Should().BeEmpty();
        var firme = Rechazo();
        firme.Materializar(evidencia.Id, Ahora);
        var hecho = Hechos([evidencia], [deshecho, firme]).Single();
        hecho.Estado.Should().Be(EstadoParaAvisoInbound.Rechazado);
        hecho.Desde.Should().Be(Hoy);
        hecho.Veredicto.Should().Be(EstadoVeredictoInbound.Materializado);
        Hechos([evidencia, Evidencia(Hoy.AddDays(30), Ahora)], [firme])
            .Should().OnlyContain(h => h.Estado == EstadoParaAvisoInbound.Vigente);
    }

    [Fact]
    public void Documento_nuevo_usa_el_instante_mas_tardio_entre_entrada_y_correspondencia_en_Madrid()
    {
        var entrada = Pendiente(null);
        var manana = Ahora.AddDays(1);
        HechoParaAvisoInbound Leer(DateTime fecha) => Hechos([], pendientes: [entrada], ahora: manana,
            fechasTipo: new Dictionary<Guid, DateTime?> { [entrada.Id] = fecha }).Single();
        Hechos([], pendientes: [entrada], fechasTipo: new Dictionary<Guid, DateTime?> { [entrada.Id] = null })
            .Should().BeEmpty();
        Leer(Ahora.AddDays(-1)).Desde.Should().Be(Hoy);
        var tardia = Leer(manana);
        tardia.Desde.Should().Be(Hoy.AddDays(1));
        var regla = ReglaAvisoInbound.Propia(Guid.NewGuid(), "Nuevo", PautaAvisoInbound.DocumentoNuevo(), Hoy);
        AvisosInternosInbound.Evaluar(tardia.Desde, tardia.Desde, Guid.NewGuid(), [regla], tardia, true)
            .Single().Clave.DiaPrevisto.Should().Be(tardia.Desde);
    }

    [Fact]
    public void Ni_salud_ni_Trabajadores_generan_claves_tampoco_para_el_resumen()
    {
        var pendiente = Pendiente(null);
        Hechos([Evidencia(Hoy, Ahora)], pendientes: [pendiente], salud: true).Should().BeEmpty();
        var trabajador = Guid.NewGuid();
        Hechos([Evidencia(Hoy, Ahora, trabajador)]).Should().BeEmpty();
        Hechos([], pendientes: [Pendiente(trabajador)]).Should().BeEmpty();
        Hechos([Evidencia(Hoy, Ahora), Evidencia(Hoy, Ahora, trabajador)]).Should().ContainSingle();
        var hecho = Hechos([], pendientes: [pendiente]).Single();
        hecho.Desde.Should().Be(Hoy);
        hecho.Estado.Should().Be(EstadoParaAvisoInbound.PendienteDeValidar);
        pendiente.Retirar(Ahora);
        Hechos([], pendientes: [pendiente]).Should().BeEmpty();
    }

    [Fact]
    public void La_repeticion_de_hoy_cuenta_desde_el_alta_del_Centro_la_activacion_y_la_reanudacion()
    {
        var pauta = PautaAvisoInbound.PorEstado(1, EstadoParaAvisoInbound.EnTolerancia);
        var regla = ReglaAvisoTenantInbound.Propia("Tolerancia", pauta, Hoy.AddDays(-7), true);
        var hecho = Hechos([Evidencia(Hoy.AddDays(-2), Ahora.AddDays(-4))]).Single();
        var grupo = Guid.NewGuid();
        IEnumerable<AvisoProgramableInbound> Evaluar() =>
            AvisosInternosInbound.Evaluar(Hoy, null, grupo, [regla.ParaMotor()], hecho, true);
        Evaluar().Should().ContainSingle();
        regla.EditarCentrosVisibles(false, [_centro], new HashSet<Guid> { _centro }, Hoy, true);
        Evaluar().Single().Clave.DiaPrevisto.Should().Be(Hoy);
        regla.CambiarEstado(false, Hoy);
        Evaluar().Should().BeEmpty();
        regla.CambiarEstado(true, Hoy);
        Evaluar().Single().Clave.DiaPrevisto.Should().Be(Hoy);
        regla = ReglaAvisoTenantInbound.Propia("Nueva", pauta, Hoy, true);
        Evaluar().Single().Clave.DiaPrevisto.Should().Be(Hoy);
    }

    [Fact]
    public void La_validacion_anterior_al_alta_cuenta_si_el_umbral_llega_despues()
    {
        var grupo = Guid.NewGuid();
        var regla = ReglaAvisoTenantInbound.Propia("Vence", PautaAvisoInbound.Vencimiento(7), Hoy, true);
        var hecho = Hechos([Evidencia(Hoy.AddDays(8), Ahora.AddDays(-20))]).Single();
        var manana = Hoy.AddDays(1);
        IEnumerable<AvisoProgramableInbound> Evaluar() =>
            AvisosInternosInbound.Evaluar(manana, Hoy.AddDays(-1), grupo, [regla.ParaMotor()], hecho, true);
        Evaluar().Single().Clave.DiaPrevisto.Should().Be(manana);
        regla.EditarCentrosVisibles(false, [_centro], new HashSet<Guid> { _centro }, manana, true);
        Evaluar().Single().Clave.DiaPrevisto.Should().Be(manana);
        hecho = hecho with { Vencimiento = Hoy.AddDays(7) };
        Evaluar().Should().BeEmpty();
        hecho = hecho with { Vencimiento = Hoy.AddDays(6) };
        regla = ReglaAvisoTenantInbound.Propia("Nueva", PautaAvisoInbound.Vencimiento(7), Hoy, true);
        Evaluar().Should().BeEmpty();
    }

    [Fact]
    public void La_pasada_siguiente_incluye_la_subida_y_el_rechazo_materializado_despues_de_la_primera()
    {
        var grupo = Guid.NewGuid();
        var subida = ReglaAvisoInbound.Propia(Guid.NewGuid(), "Subida", PautaAvisoInbound.DocumentoNuevo(), Hoy);
        var rechazo = ReglaAvisoInbound.RechazoDeSerie(Guid.NewGuid(), Hoy);
        var evidencia = Evidencia(Hoy, Ahora.AddHours(-2));
        evidencia.Rechazar(CausaRechazoEvidenciaInbound.Ilegible, "Ilegible", _usuario, Ahora.AddMinutes(-1));
        var firme = VeredictoInbound.Rechazar(
            new(_contrato, _origen, evidencia.DocumentoOrigenId, null, _tipo, evidencia.FechaEmision, Hoy),
            ViaVeredictoInbound.Manual, CausaRechazoEvidenciaInbound.Ilegible, "Ilegible", _usuario, Ahora.AddMinutes(-1));
        firme.Materializar(evidencia.Id, Ahora);
        var pendiente = Pendiente(null);
        ClaveAvisoInbound[] Evaluar(DateTime instante, DateOnly? ultima)
        {
            var hechos = Hechos([], pendientes: [pendiente], ahora: instante)
                .Concat(Hechos([evidencia], [firme], ahora: instante));
            return hechos.SelectMany(h => AvisosInternosInbound.Evaluar(DiaDeNegocio.De(instante), ultima, grupo,
                [subida, rechazo], h, true)).Select(a => a.Clave).ToArray();
        }

        Evaluar(Ahora.AddMinutes(-15), null).Should().BeEmpty();
        var claves = Evaluar(Ahora.AddDays(1), Hoy);
        claves.Select(c => c.ReglaId).Should().BeEquivalentTo(new[] { subida.Id, rechazo.Id });
        claves.Should().OnlyContain(c => c.DiaPrevisto == Hoy);
        Evaluar(Ahora, Hoy).Should().Equal(claves);
        Evaluar(Ahora.AddDays(2), Hoy.AddDays(1)).Should().BeEmpty();
    }

    [Fact]
    public void La_validacion_dentro_del_umbral_no_recupera_una_ola_anterior_a_la_validacion()
    {
        var grupo = Guid.NewGuid();
        var previsto = Hoy.AddDays(-2);
        var regla = ReglaAvisoInbound.Propia(Guid.NewGuid(), "Vence", PautaAvisoInbound.Vencimiento(7), previsto);
        var vence = Hoy.AddDays(5);
        var tarde = Hechos([Evidencia(vence, Ahora)]).Single();
        var aTiempo = Hechos([Evidencia(vence, Ahora.AddDays(-2))]).Single();

        AvisosInternosInbound.Evaluar(Hoy, previsto, grupo, [regla], tarde, true).Should().BeEmpty();
        AvisosInternosInbound.Evaluar(Hoy, previsto, grupo, [regla], aTiempo, true).Single().Clave.DiaPrevisto.Should().Be(previsto);
    }

    [Fact]
    public void El_resumen_conserva_el_vencimiento_en_tolerancia_y_vencido_pero_no_una_renovacion_posterior()
    {
        var regla = ReglaAvisoInbound.Propia(Guid.NewGuid(), "Resumen", PautaAvisoInbound.ResumenSemanal(Hoy.DayOfWeek), Hoy);
        var evidencia = Evidencia(Hoy, Ahora.AddDays(-1));
        var clave = AvisosInternosInbound.Evaluar(Hoy, null, Guid.NewGuid(), [regla], Hechos([evidencia]).Single(), true).Single().Clave;

        HechoParaAvisoInbound? Revalidar(int dias, EvidenciaInbound actual) =>
            AvisosInternosInbound.HechoVigente(Hoy.AddDays(dias), clave, null, [regla],
                Hechos([actual], ahora: Ahora.AddDays(dias)), true);

        Revalidar(1, evidencia)!.Estado.Should().Be(EstadoParaAvisoInbound.EnTolerancia);
        Revalidar(3, evidencia)!.Estado.Should().Be(EstadoParaAvisoInbound.Vencido);
        Revalidar(3, Evidencia(Hoy.AddDays(1), Ahora.AddDays(1))).Should().BeNull();
        Revalidar(3, Evidencia(Hoy.AddDays(90), Ahora.AddDays(1))).Should().BeNull();
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public void Al_programar_tarde_el_resumen_cuenta_la_validacion_previa_pero_no_la_renovacion_posterior(int dias)
    {
        var regla = ReglaAvisoInbound.Propia(Guid.NewGuid(), "Resumen", PautaAvisoInbound.ResumenSemanal(Hoy.DayOfWeek), Hoy);
        IEnumerable<AvisoProgramableInbound> Programar(EvidenciaInbound evidencia) =>
            AvisosInternosInbound.Evaluar(Hoy.AddDays(dias), Hoy.AddDays(-1), Guid.NewGuid(), [regla],
                Hechos([evidencia], ahora: Ahora.AddDays(dias)).Single(), true);

        Programar(Evidencia(Hoy, Ahora.AddDays(-1))).Single().Clave.DiaPrevisto.Should().Be(Hoy);
        Programar(Evidencia(Hoy.AddDays(1), Ahora.AddDays(1))).Should().BeEmpty();
    }

    [Fact]
    public void La_primera_pasada_solo_programa_hoy_y_C1_solo_gobierna_el_vencimiento()
    {
        var grupo = Guid.NewGuid();
        var hecho = Hechos([Evidencia(Hoy.AddDays(6), Ahora.AddDays(-3))]).Single();
        var regla = ReglaAvisoInbound.Propia(Guid.NewGuid(), "Vence", PautaAvisoInbound.Vencimiento(7), Hoy.AddDays(-5));
        var resumen = ReglaAvisoInbound.Propia(Guid.NewGuid(), "Resumen", PautaAvisoInbound.ResumenSemanal(Hoy.DayOfWeek),
            Hoy.AddDays(-5));
        AvisosInternosInbound.Evaluar(Hoy, null, grupo, [regla], hecho, true).Should().BeEmpty();
        var anterior = Hoy.AddDays(-2);
        AvisosInternosInbound.Evaluar(Hoy, anterior, grupo, [regla], hecho, true).Single()
            .Clave.DiaPrevisto.Should().Be(Hoy.AddDays(-1));
        AvisosInternosInbound.Evaluar(Hoy, anterior, grupo, [regla, resumen], hecho, false).Single()
            .Clave.ReglaId.Should().Be(resumen.Id);
    }

    private EvidenciaInbound Evidencia(DateOnly vence, DateTime validada, Guid? trabajador = null, DateTime? subida = null) =>
        EvidenciaInbound.Registrar(new(_contrato, _origen, Guid.NewGuid(), Guid.NewGuid()), _tipo,
            new(trabajador, "Sujeto de prueba", null), Hoy.AddMonths(-1), vence, false, null,
            new("copia.pdf", new string('a', 64)), _usuario, validada, subida);

    private PendienteValidacionInbound Pendiente(Guid? trabajador) =>
        PendienteValidacionInbound.Indexar(new(_contrato, Guid.NewGuid()), trabajador, _tipo, Ahora);

    private IEnumerable<HechoParaAvisoInbound> Hechos(IReadOnlyList<EvidenciaInbound> evidencias,
        IReadOnlyList<VeredictoInbound>? veredictos = null, IReadOnlyList<PendienteValidacionInbound>? pendientes = null,
        bool salud = false, DateTime? ahora = null, IReadOnlyDictionary<Guid, DateTime?>? fechasTipo = null, ParticipacionContratoAcceso? participacion = null)
    {
        var nivel = new NivelRequisitoExigido([new(ModoVigenciaRequisito.LaPoneElDocumento, null)],
            "Documento", 2, salud, new HashSet<Guid> { _tipo }, new HashSet<Guid>());
        return HechosAvisosInbound.DeRequisito(_centro, _contrato, participacion ?? _participacion, new("Documento", _tipo, [nivel]),
            evidencias, pendientes ?? [], veredictos ?? [], ahora ?? Ahora, fechasTipo);
    }
}
