using CaeManager.Domain.Inbound.ConsentimientoLectura;
using FluentAssertions;
using Xunit;

namespace CaeManager.Domain.Tests.Inbound.ConsentimientoLectura;

public class ConsentimientoLecturaTests
{
    private static readonly DateTime Ahora = new(2026, 11, 30, 9, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Otorgar_conserva_quien_cuando_y_la_version_del_texto_y_nace_sin_revocar()
    {
        var usuario = Guid.NewGuid();

        var consentimiento = ConsentimientoLecturaDocumental.Otorgar(usuario, "2026-11-v1", Ahora);

        consentimiento.OtorgadoPorUsuarioId.Should().Be(usuario);
        consentimiento.OtorgadoEnUtc.Should().Be(Ahora);
        consentimiento.VersionTexto.Should().Be("2026-11-v1");
        consentimiento.EstaRevocado.Should().BeFalse();
        consentimiento.RevocadoEnUtc.Should().BeNull();
        consentimiento.RevocadoPorUsuarioId.Should().BeNull();
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("123456789012345678901234567890123")]
    public void Otorgar_exige_una_version_del_texto_no_vacia_y_acotada(string version)
    {
        FluentActions.Invoking(() => ConsentimientoLecturaDocumental.Otorgar(Guid.NewGuid(), version, Ahora))
            .Should().Throw<ArgumentException>().WithParameterName("versionTexto");
    }

    [Fact]
    public void Otorgar_exige_quien_lo_da()
    {
        FluentActions.Invoking(() => ConsentimientoLecturaDocumental.Otorgar(Guid.Empty, "v1", Ahora))
            .Should().Throw<ArgumentException>().WithParameterName("otorgadoPorUsuarioId");
    }

    [Fact]
    public void Revocar_es_una_sola_vez_con_autor_y_no_antes_del_consentimiento()
    {
        var consentimiento = ConsentimientoLecturaDocumental.Otorgar(Guid.NewGuid(), "v1", Ahora);
        var usuario = Guid.NewGuid();

        FluentActions.Invoking(() => consentimiento.Revocar(Guid.Empty, Ahora)).Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => consentimiento.Revocar(usuario, Ahora.AddSeconds(-1))).Should().Throw<ArgumentException>();
        consentimiento.EstaRevocado.Should().BeFalse("un intento fallido no deja nada a medias");

        consentimiento.Revocar(usuario, Ahora.AddDays(1));

        consentimiento.EstaRevocado.Should().BeTrue();
        consentimiento.RevocadoPorUsuarioId.Should().Be(usuario);
        consentimiento.RevocadoEnUtc.Should().Be(Ahora.AddDays(1));
        FluentActions.Invoking(() => consentimiento.Revocar(usuario, Ahora.AddDays(2)))
            .Should().Throw<InvalidOperationException>("la revocación es definitiva: volver a consentir es otra fila");
    }

    [Fact]
    public void Revocar_por_Tenant_TCE_exige_el_Tenant_TCE_y_el_autor_y_nace_vigente()
    {
        var tce = Guid.NewGuid();
        var usuario = Guid.NewGuid();

        FluentActions.Invoking(() => RevocacionLecturaTenantTce.Revocar(Guid.Empty, usuario, Ahora))
            .Should().Throw<ArgumentException>().WithParameterName("tenantTceId");
        FluentActions.Invoking(() => RevocacionLecturaTenantTce.Revocar(tce, Guid.Empty, Ahora))
            .Should().Throw<ArgumentException>().WithParameterName("revocadaPorUsuarioId");

        var revocacion = RevocacionLecturaTenantTce.Revocar(tce, usuario, Ahora);

        revocacion.TenantTceId.Should().Be(tce);
        revocacion.RevocadaPorUsuarioId.Should().Be(usuario);
        revocacion.RevocadaEnUtc.Should().Be(Ahora);
        revocacion.EstaVigente.Should().BeTrue();
        revocacion.RestablecidaEnUtc.Should().BeNull();
        revocacion.RestablecidaPorUsuarioId.Should().BeNull();
    }

    [Fact]
    public void Restablecer_es_una_sola_vez_con_autor_y_no_antes_de_la_revocacion()
    {
        var revocacion = RevocacionLecturaTenantTce.Revocar(Guid.NewGuid(), Guid.NewGuid(), Ahora);
        var usuario = Guid.NewGuid();

        FluentActions.Invoking(() => revocacion.Restablecer(Guid.Empty, Ahora)).Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => revocacion.Restablecer(usuario, Ahora.AddSeconds(-1))).Should().Throw<ArgumentException>();
        revocacion.EstaVigente.Should().BeTrue();

        revocacion.Restablecer(usuario, Ahora.AddHours(1));

        revocacion.EstaVigente.Should().BeFalse();
        revocacion.RestablecidaPorUsuarioId.Should().Be(usuario);
        revocacion.RestablecidaEnUtc.Should().Be(Ahora.AddHours(1));
        FluentActions.Invoking(() => revocacion.Restablecer(usuario, Ahora.AddHours(2)))
            .Should().Throw<InvalidOperationException>("revocar de nuevo es otra fila");
    }
}
