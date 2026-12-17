using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using FluentAssertions;
using Xunit;

namespace CaeManager.Domain.Tests.Inbound.EvidenciasInbound;

public class RevalidacionRequisitoInboundTests
{
    private static readonly DateTime Ahora = new(2026, 12, 17, 10, 0, 0, DateTimeKind.Utc);
    private static readonly DateOnly Emision = new(2026, 12, 1);
    private readonly Guid _autor = Guid.NewGuid();
    private readonly ParticipacionContratoAcceso _participacion;
    private readonly EvidenciaInbound _evidencia;
    private readonly TipoDocumento _tipo;
    private readonly RevalidacionRequisitoInbound _solicitud;
    private readonly RevalidacionRequisitoInbound.Lectura _lectura;

    public RevalidacionRequisitoInboundTests()
    {
        var contrato = ContratoAcceso.Crear(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Emision, null, null);
        var origen = Guid.NewGuid();
        contrato.VincularTenantContratista(origen);
        _participacion = contrato.Participaciones.Single();
        _tipo = new("Seguro", null, false, 1, AmbitoAplicacion.Empresa, sensibilidad: SensibilidadDocumental.SinDatosPersonales);
        _evidencia = Registrar(_tipo, origen);
        _solicitud = Solicitar(_tipo, _evidencia);
        _lectura = new(_solicitud.Id, _solicitud.RevisionId, _evidencia.Version, new(contrato.Id, origen, _evidencia.DocumentoOrigenId,
            _evidencia.HuellaSha256, _tipo.Id, Emision, null), _autor, false, new string('b', 64));
    }

    [Fact]
    public void La_decision_esta_vinculada_al_nivel_efectivo_incluso_si_la_revision_general_se_mantiene()
    {
        FluentActions.Invoking(() => _solicitud.Decidir(_lectura with { HuellaNivelSha256 = "" }, _autor, Ahora,
            TipoVeredictoInbound.Validado)).Should().Throw<InvalidOperationException>();
        var decision = _solicitud.Decidir(_lectura, _autor, Ahora, TipoVeredictoInbound.Validado);
        FluentActions.Invoking(() => _solicitud.Materializar(decision.Id,
            _lectura with { HuellaNivelSha256 = new string('c', 64) }, _autor, Ahora.AddMinutes(1)))
            .Should().Throw<InvalidOperationException>();
        decision.Estado.Should().Be(EstadoVeredictoInbound.EnVentana);
        ((IPropiedadesSensiblesAuditoria)decision).PropiedadesSensiblesAuditoria.Should().Contain("HuellaNivelSha256");
    }

    private EvidenciaInbound Registrar(TipoDocumento tipo, Guid origen) => EvidenciaInbound.Registrar(
        new(_participacion.ContratoAccesoId, origen, Guid.NewGuid(), Guid.NewGuid()), tipo.Id,
        new(null, "Empresa", null), Emision, null, false, null, new("copia.pdf", new string('a', 64)),
        Guid.NewGuid(), Ahora.AddMinutes(-1), Ahora.AddDays(-1));

    private RevalidacionRequisitoInbound Solicitar(TipoDocumento tipo, EvidenciaInbound evidencia) =>
        RevalidacionRequisitoInbound.Solicitar(Guid.NewGuid(), Guid.NewGuid(), _participacion, evidencia, tipo, _autor, Ahora);

    [Fact]
    public void El_rechazo_se_limita_a_un_requisito_y_conserva_la_evidencia_y_el_autor()
    {
        var otra = Solicitar(_tipo, _evidencia);
        var cierre = Guid.NewGuid();
        var decision = _solicitud.Decidir(_lectura, _autor, Ahora, TipoVeredictoInbound.Rechazado,
            CausaRechazoEvidenciaInbound.Incompleto, "  Falta anexo  ");
        var limite = Ahora + VeredictoInbound.VentanaDeshacer;
        void Finalizar(DateTime t) => _solicitud.Materializar(decision.Id,
            _lectura with { UsuarioLectorId = cierre, SubidoPorQuienLee = true }, cierre, t);
        FluentActions.Invoking(() => Finalizar(limite)).Should().Throw<InvalidOperationException>();
        Finalizar(limite.AddMicroseconds(1));
        decision.Estado.Should().Be(EstadoVeredictoInbound.Materializado);
        decision.CerradaPorUsuarioId.Should().Be(cierre);
        decision.RegistradoPorUsuarioId.Should().Be(_autor);
        decision.MotivoRechazo.Should().Be("Falta anexo");
        ((IPropiedadesSensiblesAuditoria)decision).PropiedadesSensiblesAuditoria.Should().Contain("MotivoRechazo");
        ((IPropiedadesSensiblesAuditoria)_solicitud).PropiedadesSensiblesAuditoria.Should().Contain("HuellaSha256");
        otra.Decisiones.Should().BeEmpty();
        _evidencia.Estado.Should().Be(EstadoEvidenciaInbound.Aceptada);
        _evidencia.SubidoEnUtc.Should().Be(Ahora.AddDays(-1));
        FluentActions.Invoking(() => _solicitud.Decidir(_lectura, _autor, limite.AddMinutes(1), TipoVeredictoInbound.Validado))
            .Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void Solo_el_autor_deshace_y_el_descartado_permite_otro_intento_sin_perder_el_historial()
    {
        var primero = _solicitud.Decidir(_lectura, _autor, Ahora, TipoVeredictoInbound.Validado);
        var limite = primero.EfectivoDesdeUtc;
        FluentActions.Invoking(() => primero.Deshacer(Guid.NewGuid(), limite)).Should().Throw<InvalidOperationException>();
        FluentActions.Invoking(() => _solicitud.Decidir(_lectura, _autor, limite, TipoVeredictoInbound.Validado))
            .Should().Throw<InvalidOperationException>();
        primero.Deshacer(_autor, limite);
        var segundo = _solicitud.Decidir(_lectura, _autor, limite, TipoVeredictoInbound.Validado);
        var fin = segundo.EfectivoDesdeUtc.AddMicroseconds(1);
        FluentActions.Invoking(() => segundo.Deshacer(_autor, fin)).Should().Throw<InvalidOperationException>();
        segundo.Descartar(_autor, fin);
        _solicitud.Decidir(_lectura, _autor, fin, TipoVeredictoInbound.Validado);
        _solicitud.Decisiones.Select(d => d.Estado).Should().Equal(EstadoVeredictoInbound.Deshecho,
            EstadoVeredictoInbound.Descartado, EstadoVeredictoInbound.EnVentana);
    }

    [Fact]
    public void Se_repite_el_cotejo_al_materializar_incluida_la_separacion_de_funciones()
    {
        var original = _lectura.Original;
        var cambios = new[]
        {
            _lectura with { RevalidacionId = Guid.NewGuid() },
            _lectura with { RevisionId = Guid.NewGuid() },
            _lectura with { VersionEvidencia = Guid.NewGuid() },
            _lectura with { Original = original with { FechaVencimiento = Emision.AddMonths(1) } },
            _lectura with { Original = original with { HuellaOriginalSha256 = new string('b', 64) } },
            _lectura with { Original = original with { DocumentoOrigenId = Guid.NewGuid() } },
            _lectura with { SubidoPorQuienLee = true },
            _lectura with { UsuarioLectorId = Guid.NewGuid() },
        };
        foreach (var cambio in cambios)
            FluentActions.Invoking(() => _solicitud.Decidir(cambio, _autor, Ahora, TipoVeredictoInbound.Validado))
                .Should().Throw<InvalidOperationException>();
        var decision = _solicitud.Decidir(_lectura, _autor, Ahora, TipoVeredictoInbound.Validado);
        foreach (var cambio in cambios)
            FluentActions.Invoking(() => _solicitud.Materializar(decision.Id, cambio, _autor, Ahora.AddMinutes(1)))
                .Should().Throw<InvalidOperationException>();
        decision.Estado.Should().Be(EstadoVeredictoInbound.EnVentana);
    }

    [Fact]
    public void La_participacion_debe_haber_empezado_aunque_figure_activa()
    {
        var contrato = ContratoAcceso.Crear(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Emision.AddMonths(1), null, null);
        contrato.VincularTenantContratista(_evidencia.TenantOrigenId);
        var futura = contrato.Participaciones.Single();
        var evidencia = EvidenciaInbound.Registrar(new(contrato.Id, _evidencia.TenantOrigenId, Guid.NewGuid(), Guid.NewGuid()),
            _tipo.Id, new(null, "Empresa", null), Emision, null, false, null, new("copia.pdf", new string('a', 64)), _autor, Ahora);
        futura.EstaActiva.Should().BeTrue();
        FluentActions.Invoking(() => RevalidacionRequisitoInbound.Solicitar(Guid.NewGuid(), Guid.NewGuid(),
            futura, evidencia, _tipo, _autor, Ahora)).Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void No_se_reabre_salud_ni_otra_empresa_ni_una_evidencia_rechazada()
    {
        var salud = new TipoDocumento("Salud", null, false, 1, AmbitoAplicacion.Trabajador);
        FluentActions.Invoking(() => Solicitar(salud, Registrar(salud, _evidencia.TenantOrigenId)))
            .Should().Throw<InvalidOperationException>();
        FluentActions.Invoking(() => Solicitar(_tipo, Registrar(_tipo, Guid.NewGuid())))
            .Should().Throw<InvalidOperationException>();
        _evidencia.Rechazar(CausaRechazoEvidenciaInbound.Ilegible, "Texto borroso", _autor, Ahora);
        FluentActions.Invoking(() => Solicitar(_tipo, _evidencia)).Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void No_se_confunde_un_rechazo_sin_causa_con_una_validacion()
    {
        FluentActions.Invoking(() => _solicitud.Decidir(_lectura, _autor, Ahora, TipoVeredictoInbound.Rechazado))
            .Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => _solicitud.Decidir(_lectura, _autor, Ahora, TipoVeredictoInbound.Rechazado,
            CausaRechazoEvidenciaInbound.Incompleto, " ")).Should().Throw<ArgumentException>();
        _solicitud.Decisiones.Should().BeEmpty();
    }
}
