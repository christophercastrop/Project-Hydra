using CaeManager.Domain.Plataforma;
using FluentAssertions;
using Xunit;

namespace CaeManager.Domain.Tests.Plataforma;

/// <summary>
/// Forma de una fila de auditoría de plataforma: Actor real, acción conocida, motivo obligatorio y
/// acotado, detalle acotado, fecha UTC. Que la fila no se reescriba ni se borre, y que solo la escriba
/// un AdminPlataforma global a su propio nombre, lo fija la base (AuditoriaPlataformaBajoRuntimeTests).
/// </summary>
public class RegistroAuditoriaPlataformaTests
{
    private static readonly DateTime Ahora = new(2026, 11, 30, 9, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Registra_la_accion_con_el_actor_real_y_el_motivo_limpio()
    {
        var actor = Guid.NewGuid();

        var registro = RegistroAuditoriaPlataforma.Registrar(
            actor, AccionAuditoriaPlataforma.RotacionClaveFirmaCredenciales, "  Rotación anual  ",
            segundoFactorVerificado: true, Ahora, detalle: "  kid nuevo k2; retirado k1 ");

        registro.Id.Should().NotBeEmpty();
        registro.ActorUsuarioId.Should().Be(actor);
        registro.Accion.Should().Be(AccionAuditoriaPlataforma.RotacionClaveFirmaCredenciales);
        registro.Motivo.Should().Be("Rotación anual");
        registro.SegundoFactorVerificado.Should().BeTrue();
        registro.FechaUtc.Should().Be(Ahora);
        registro.TenantObjetivoId.Should().BeNull("la rotación de la clave es global: no apunta a ningún Tenant");
        registro.Detalle.Should().Be("kid nuevo k2; retirado k1");
    }

    [Fact]
    public void Conserva_el_Tenant_objetivo_cuando_lo_hay_y_deja_nulo_el_detalle_en_blanco()
    {
        var tenant = Guid.NewGuid();

        var registro = RegistroAuditoriaPlataforma.Registrar(
            Guid.NewGuid(), AccionAuditoriaPlataforma.RotacionEmergenciaClaveFirmaCredenciales, "Clave comprometida",
            segundoFactorVerificado: false, Ahora, tenantObjetivoId: tenant, detalle: "   ");

        registro.TenantObjetivoId.Should().Be(tenant);
        registro.Detalle.Should().BeNull();
        registro.SegundoFactorVerificado.Should().BeFalse();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Sin_motivo_no_se_registra(string? motivo)
    {
        var accion = () => RegistroAuditoriaPlataforma.Registrar(
            Guid.NewGuid(), AccionAuditoriaPlataforma.RotacionClaveFirmaCredenciales, motivo!, true, Ahora);

        accion.Should().Throw<ArgumentException>().WithParameterName("motivo");
    }

    [Fact]
    public void El_motivo_y_el_detalle_estan_acotados_y_no_se_truncan_en_silencio()
    {
        var limite = RegistroAuditoriaPlataforma.Registrar(
            Guid.NewGuid(), AccionAuditoriaPlataforma.RotacionClaveFirmaCredenciales,
            new string('m', RegistroAuditoriaPlataforma.LongitudMaximaMotivo), true, Ahora,
            detalle: new string('d', RegistroAuditoriaPlataforma.LongitudMaximaDetalle));
        limite.Motivo.Should().HaveLength(RegistroAuditoriaPlataforma.LongitudMaximaMotivo);
        limite.Detalle.Should().HaveLength(RegistroAuditoriaPlataforma.LongitudMaximaDetalle);

        var motivoLargo = () => RegistroAuditoriaPlataforma.Registrar(
            Guid.NewGuid(), AccionAuditoriaPlataforma.RotacionClaveFirmaCredenciales,
            new string('m', RegistroAuditoriaPlataforma.LongitudMaximaMotivo + 1), true, Ahora);
        motivoLargo.Should().Throw<ArgumentException>().WithParameterName("motivo");

        var detalleLargo = () => RegistroAuditoriaPlataforma.Registrar(
            Guid.NewGuid(), AccionAuditoriaPlataforma.RotacionClaveFirmaCredenciales, "Motivo", true, Ahora,
            detalle: new string('d', RegistroAuditoriaPlataforma.LongitudMaximaDetalle + 1));
        detalleLargo.Should().Throw<ArgumentException>().WithParameterName("detalle");
    }

    [Fact]
    public void Exige_actor_accion_conocida_Tenant_no_vacio_y_fecha_UTC()
    {
        var sinActor = () => RegistroAuditoriaPlataforma.Registrar(
            Guid.Empty, AccionAuditoriaPlataforma.RotacionClaveFirmaCredenciales, "Motivo", true, Ahora);
        sinActor.Should().Throw<ArgumentException>().WithParameterName("actorUsuarioId");

        var accionDesconocida = () => RegistroAuditoriaPlataforma.Registrar(
            Guid.NewGuid(), (AccionAuditoriaPlataforma)99, "Motivo", true, Ahora);
        accionDesconocida.Should().Throw<ArgumentOutOfRangeException>().WithParameterName("accion");

        var tenantVacio = () => RegistroAuditoriaPlataforma.Registrar(
            Guid.NewGuid(), AccionAuditoriaPlataforma.RotacionClaveFirmaCredenciales, "Motivo", true, Ahora,
            tenantObjetivoId: Guid.Empty);
        tenantVacio.Should().Throw<ArgumentException>().WithParameterName("tenantObjetivoId");

        var fechaLocal = () => RegistroAuditoriaPlataforma.Registrar(
            Guid.NewGuid(), AccionAuditoriaPlataforma.RotacionClaveFirmaCredenciales, "Motivo", true,
            new DateTime(2026, 11, 30, 9, 0, 0, DateTimeKind.Local));
        fechaLocal.Should().Throw<ArgumentException>().WithParameterName("fechaUtc");
    }
}
