using CaeManager.Application.Inbound.Caducidades;
using CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;
using CaeManager.Application.Inbound.ContratosAcceso.Informes;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using CaeManager.Domain.Inbound.Requisitos;
using FluentAssertions;

namespace CaeManager.Application.Tests.Inbound.ContratosAcceso;

public class RevalidacionPorNivelTests
{
    private static readonly DateOnly Hoy = new(2026, 12, 17);
    private static readonly DateTime Ahora = new(2026, 12, 17, 15, 0, 0, DateTimeKind.Utc);
    private readonly Guid _tipo = Guid.NewGuid();
    private readonly Guid _origen = Guid.NewGuid();
    private readonly Guid _requisito = Guid.NewGuid();
    private readonly ContratoAcceso _contrato = ContratoAcceso.Crear(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Hoy, null, null);
    private readonly ParticipacionContratoAcceso _participacion;
    private readonly EvidenciaInbound _evidencia;

    public RevalidacionPorNivelTests()
    {
        _contrato.VincularTenantContratista(_origen);
        _participacion = _contrato.Participaciones.Single();
        _evidencia = Registrar(_tipo);
    }

    private EvidenciaInbound Registrar(Guid tipo) => EvidenciaInbound.Registrar(
        new(_contrato.Id, _origen, Guid.NewGuid(), Guid.NewGuid()), tipo, new(null, "Empresa", null),
        Hoy.AddDays(-1), Hoy.AddMonths(1), false, null, new("archivo.pdf", new string('a', 64)),
        Guid.NewGuid(), Ahora.AddMinutes(-1), Ahora.AddHours(-1));

    private NivelRequisitoExigido Nivel(TipoVeredictoInbound? decision = null, Guid? version = null, Guid? participacion = null) =>
        new([new(ModoVigenciaRequisito.LaPoneElDocumento, null)], "Seguro", 0, false, new HashSet<Guid> { _tipo }, new HashSet<Guid>())
        {
            AceptadaDesdeUtc = null,
            RequisitoId = _requisito,
            Revalidaciones = new([new(_contrato.Id, _requisito, Guid.NewGuid(), participacion ?? _participacion.Id,
                _evidencia.Id, version ?? _evidencia.Version, decision)])
        };

    private RequisitoValorado Valorar(NivelRequisitoExigido nivel, NivelRequisitoExigido? otro = null,
        EvidenciaInbound? adicional = null) =>
        ValoradorRequisitoInbound.Evaluar([new("Seguro", _tipo, otro is null ? [nivel] : [nivel, otro])],
            adicional is null ? [_evidencia] : [_evidencia, adicional], Hoy,
            SujetoDelRequisitoInbound.EmpresaContratista, participacion: _participacion).Single();

    [Fact]
    public void La_revision_solo_suspende_la_capa_afectada_sin_reclamar_otra_subida()
    {
        var nivel = Nivel();
        var otro = nivel with { RequisitoId = Guid.NewGuid() };
        Valorar(otro).Resultado.Estado.Should().Be(EstadoAptitudInbound.Apto);
        var valorado = Valorar(nivel, otro);
        valorado.Resultado.Estado.Should().Be(EstadoAptitudInbound.NoApto);
        valorado.HayRevalidacionPendiente.Should().BeTrue();
        valorado.TiposPorNivelBloqueado.Should().BeEmpty();
        var fila = new RequisitoDeSujetoInbound(_tipo, null, null, valorado, [nivel.Tipos, otro.Tipos]);
        fila.LoCubreLoSubidoSinValidar(_ => false).Should().BeTrue();
        HechosAvisosInbound.DeRequisito(_contrato.CentroId, _contrato.Id, _participacion,
            new("Seguro", _tipo, [nivel, otro]), [_evidencia], [], [], Ahora).Should().BeEmpty();
    }

    [Fact]
    public void La_revision_no_oculta_una_segunda_capa_aun_sin_documento()
    {
        var tipoAusente = Guid.NewGuid();
        var nivel = Nivel();
        var otro = nivel with { RequisitoId = Guid.NewGuid(), Tipos = new HashSet<Guid> { tipoAusente } };
        var valorado = Valorar(nivel, otro);
        var fila = new RequisitoDeSujetoInbound(_tipo, null, null, valorado, [nivel.Tipos, otro.Tipos]);
        fila.LoCubreLoSubidoSinValidar(t => t == _tipo).Should().BeFalse();
        fila.LoCubreLoSubidoSinValidar(t => t == tipoAusente).Should().BeTrue();
        valorado.TiposPorNivelBloqueado.Should().ContainSingle().Which.Should().ContainSingle().Which.Should().Be(tipoAusente);
    }

    [Fact]
    public void El_veredicto_firme_solo_acredita_la_version_revisada_y_conserva_la_vigencia_original()
    {
        var valida = Valorar(Nivel(TipoVeredictoInbound.Validado));
        valida.Resultado.Estado.Should().Be(EstadoAptitudInbound.Apto);
        valida.Resultado.Vencimiento.Should().Be(_evidencia.FechaVencimiento);
        Valorar(Nivel(TipoVeredictoInbound.Validado, Guid.NewGuid())).Resultado.Estado.Should().Be(EstadoAptitudInbound.NoApto);
        var rechazo = Valorar(Nivel(TipoVeredictoInbound.Rechazado));
        rechazo.HayRechazada.Should().BeTrue();
        rechazo.HayRevalidacionPendiente.Should().BeFalse();
        rechazo.Resultado.Estado.Should().Be(EstadoAptitudInbound.NoApto);
        _evidencia.Estado.Should().Be(EstadoEvidenciaInbound.Aceptada);
    }

    [Fact]
    public void Conservar_la_evidencia_al_reingresar_no_levanta_el_bloqueo_anterior()
    {
        var valorado = Valorar(Nivel(participacion: Guid.NewGuid()));
        valorado.Resultado.Estado.Should().Be(EstadoAptitudInbound.NoApto);
        valorado.HayRevalidacionPendiente.Should().BeTrue();
    }

    [Fact]
    public void Si_la_nueva_vigencia_ya_no_cubre_el_dia_se_sigue_reclamando()
    {
        var vencida = EvidenciaInbound.Registrar(new(_contrato.Id, _origen, Guid.NewGuid(), Guid.NewGuid()), _tipo,
            new(null, "Empresa", null), Hoy.AddMonths(-3), Hoy.AddDays(-1), false, null, new("antes.pdf", new string('b', 64)),
            Guid.NewGuid(), Ahora.AddMinutes(-2), Ahora.AddHours(-2));
        var nivel = Nivel();
        HechosAvisosInbound.DeRequisito(_contrato.CentroId, _contrato.Id, _participacion,
            new("Seguro", _tipo, [nivel]), [vencida, _evidencia], [], [], Ahora).Should().BeEmpty();

        var despues = ValoradorRequisitoInbound.Evaluar([new("Seguro", _tipo, [nivel])], [_evidencia],
            Hoy.AddMonths(2), SujetoDelRequisitoInbound.EmpresaContratista, participacion: _participacion).Single();
        despues.HayRevalidacionPendiente.Should().BeFalse();
        despues.TiposPorNivelBloqueado.Should().ContainSingle();
    }

    [Fact]
    public void Otra_evidencia_equivalente_puede_acreditar_la_capa()
    {
        var otro = Registrar(Guid.NewGuid());
        var nivel = Nivel() with { Tipos = new HashSet<Guid> { _tipo, otro.TipoDocumentoId } };
        var valorado = Valorar(nivel, adicional: otro);
        valorado.Resultado.Estado.Should().Be(EstadoAptitudInbound.Apto);
        valorado.HayRevalidacionPendiente.Should().BeFalse();
    }

    [Fact]
    public void Una_conclusion_no_apta_vigente_sigue_bloqueando_sin_revelar_la_revision()
    {
        var medica = EvidenciaInbound.Registrar(new(_contrato.Id, _origen, Guid.NewGuid(), Guid.NewGuid()), _tipo,
            new(Guid.NewGuid(), "Ana Pérez", "12345678Z"), Hoy, Hoy.AddMonths(1), true, ConclusionAptitud.NoApto, new("apto.pdf", new string('c', 64)), Guid.NewGuid(), Ahora.AddMinutes(-1));
        var valorado = Valorar(Nivel(), adicional: medica);
        valorado.Resultado.Estado.Should().Be(EstadoAptitudInbound.NoApto);
        valorado.RevelaSalud.Should().BeTrue();
        valorado.HayRevalidacionPendiente.Should().BeFalse();
        valorado.TiposPorNivelBloqueado.Should().BeEmpty();
    }
}
