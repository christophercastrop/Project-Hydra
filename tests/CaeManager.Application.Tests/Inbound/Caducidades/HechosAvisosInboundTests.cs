using CaeManager.Application.Inbound.Caducidades;
using CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.Configuracion;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using CaeManager.Domain.Inbound.PendientesValidacion;
using CaeManager.Domain.Inbound.Requisitos;
using FluentAssertions;

namespace CaeManager.Application.Tests.Inbound.Caducidades;

public class HechosAvisosInboundTests
{
    private static readonly DateTime Ahora = new(2026, 12, 13, 23, 30, 0, DateTimeKind.Utc);
    private static readonly DateOnly Hoy = new(2026, 12, 14);
    private readonly Guid _centro = Guid.NewGuid();
    private readonly Guid _contrato = Guid.NewGuid();
    private readonly Guid _participacion = Guid.NewGuid();
    private readonly Guid _tipo = Guid.NewGuid();
    private readonly Guid _usuario = Guid.NewGuid();
    private readonly Guid _origen = Guid.NewGuid();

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
    public void La_tolerancia_incluye_el_ultimo_dia_y_al_salir_cambia_el_hecho()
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
        siguiente.HechoId.Should().NotBe(ultimo.HechoId);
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
    public void Ni_salud_ni_Trabajadores_generan_claves_tampoco_para_el_resumen()
    {
        var pendiente = Pendiente(null);
        Hechos([Evidencia(Hoy, Ahora)], pendientes: [pendiente], salud: true).Should().BeEmpty();
        var trabajador = Guid.NewGuid();
        Hechos([Evidencia(Hoy, Ahora, trabajador)], pendientes: [Pendiente(trabajador)]).Should().BeEmpty();
        var hecho = Hechos([], pendientes: [pendiente]).Single();
        hecho.Desde.Should().Be(Hoy);
        hecho.Estado.Should().Be(EstadoParaAvisoInbound.PendienteDeValidar);
        pendiente.Retirar(Ahora);
        Hechos([], pendientes: [pendiente]).Should().BeEmpty();
    }

    [Fact]
    public void Ni_la_activacion_ni_el_alta_del_Centro_recuperan_hechos_anteriores_aunque_toque_repetir()
    {
        var pauta = PautaAvisoInbound.PorEstado(1, EstadoParaAvisoInbound.EnTolerancia);
        var regla = ReglaAvisoTenantInbound.Propia("Tolerancia", pauta, Hoy.AddDays(-7), true);
        var hecho = Hechos([Evidencia(Hoy.AddDays(-2), Ahora.AddDays(-4))]).Single();
        var grupo = Guid.NewGuid();
        IEnumerable<AvisoProgramableInbound> Evaluar() =>
            AvisosInternosInbound.Evaluar(Hoy, null, grupo, [regla.ParaMotor()], hecho, true);
        Evaluar().Should().ContainSingle();
        regla.EditarCentrosVisibles(false, [_centro], new HashSet<Guid> { _centro }, Hoy, true);
        Evaluar().Should().BeEmpty();
        regla = ReglaAvisoTenantInbound.Propia("Nueva", pauta, Hoy, true);
        Evaluar().Should().BeEmpty();
        hecho = hecho with { Desde = Hoy };
        Evaluar().Should().ContainSingle();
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

    private EvidenciaInbound Evidencia(DateOnly vence, DateTime validada, Guid? trabajador = null) =>
        EvidenciaInbound.Registrar(new(_contrato, _origen, Guid.NewGuid(), Guid.NewGuid()), _tipo,
            new(trabajador, "Sujeto de prueba", null), Hoy.AddMonths(-1), vence, false, null,
            new("copia.pdf", new string('a', 64)), _usuario, validada);

    private PendienteValidacionInbound Pendiente(Guid? trabajador) =>
        PendienteValidacionInbound.Indexar(new(_contrato, Guid.NewGuid()), trabajador, _tipo, Ahora);

    private IEnumerable<HechoParaAvisoInbound> Hechos(IReadOnlyList<EvidenciaInbound> evidencias,
        IReadOnlyList<VeredictoInbound>? veredictos = null, IReadOnlyList<PendienteValidacionInbound>? pendientes = null,
        bool salud = false, DateTime? ahora = null)
    {
        var nivel = new NivelRequisitoExigido([new(ModoVigenciaRequisito.LaPoneElDocumento, null)],
            "Documento", 2, salud, new HashSet<Guid> { _tipo }, new HashSet<Guid>());
        return HechosAvisosInbound.DeRequisito(_centro, _contrato, _participacion, new("Documento", _tipo, [nivel]),
            evidencias, pendientes ?? [], veredictos ?? [], ahora ?? Ahora);
    }
}
