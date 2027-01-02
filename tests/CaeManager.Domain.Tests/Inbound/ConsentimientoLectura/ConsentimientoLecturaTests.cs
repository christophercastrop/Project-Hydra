using CaeManager.Domain.Inbound.ConsentimientoLectura;
using FluentAssertions;
using Xunit;

namespace CaeManager.Domain.Tests.Inbound.ConsentimientoLectura;

public class ConsentimientoLecturaTests
{
    private static readonly DateTime Ahora = new(2026, 11, 30, 9, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void La_eleccion_pertenece_al_consentimiento_y_sobrevive_en_el_historial()
    {
        var usuario = Guid.NewGuid();
        var empresa = Guid.NewGuid();
        var consentimiento = ConsentimientoLecturaDocumental.Otorgar(usuario, "v1", Ahora, empresa);
        consentimiento.Revocar(usuario, Ahora);

        consentimiento.EmpresaPropiaElegidaId.Should().Be(empresa);
        ConsentimientoLecturaDocumental.Otorgar(usuario, "v1", Ahora).EmpresaPropiaElegidaId.Should().BeNull();
        FluentActions.Invoking(() => ConsentimientoLecturaDocumental.Otorgar(usuario, "v1", Ahora, Guid.Empty))
            .Should().Throw<ArgumentException>().WithParameterName("empresaId");
    }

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
    public void Continuar_sin_autorizar_conserva_quien_cuando_y_la_version_y_no_tiene_transicion()
    {
        var usuario = Guid.NewGuid();
        var version = new string('a', 32);

        var constancia = ContinuacionSinAutorizacion.Registrar(usuario, version, Ahora);

        (constancia.ContinuadoPorUsuarioId, constancia.ContinuadoEnUtc, constancia.VersionTexto).Should().Be((usuario, Ahora, version));
        typeof(ContinuacionSinAutorizacion).GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance
                | System.Reflection.BindingFlags.DeclaredOnly).Where(m => !m.IsSpecialName)
            .Should().BeEmpty("solo se añade: ni se cambia ni se retira");
    }

    [Fact]
    public void Continuar_sin_autorizar_exige_usuario_version_acotada_y_UTC()
    {
        static Action Registrar(Guid usuario, string version, DateTime instante) =>
            () => ContinuacionSinAutorizacion.Registrar(usuario, version, instante);

        Registrar(Guid.Empty, "v1", Ahora).Should().Throw<ArgumentException>().WithParameterName("continuadoPorUsuarioId");
        foreach (var version in new[] { "", "   ", new string('a', 33) })
            Registrar(Guid.NewGuid(), version, Ahora).Should().Throw<ArgumentException>().WithParameterName("versionTexto");
        Registrar(Guid.NewGuid(), "v1", DateTime.SpecifyKind(Ahora, DateTimeKind.Local)).Should().Throw<ArgumentException>()
            .WithParameterName("ahoraUtc");
    }

    [Fact]
    public void La_version_del_texto_admite_exactamente_32_caracteres()
    {
        var version = new string('a', 32);

        ConsentimientoLecturaDocumental.Otorgar(Guid.NewGuid(), version, Ahora).VersionTexto.Should().Be(version);
    }

    [Fact]
    public void Se_puede_cerrar_cada_decision_en_el_mismo_instante_en_que_se_tomo()
    {
        var usuario = Guid.NewGuid();
        var tce = Guid.NewGuid();
        var consentimiento = ConsentimientoLecturaDocumental.Otorgar(usuario, "v1", Ahora);
        var revocacion = RevocacionLecturaTenantTce.Revocar(tce, usuario, Ahora);
        var decision = ConfirmacionTenantTce.Confirmar(tce, usuario, Ahora);

        consentimiento.Revocar(usuario, Ahora);
        revocacion.Restablecer(usuario, Ahora);
        var nueva = decision.CambiarDecision(usuario, Ahora);

        consentimiento.RevocadoEnUtc.Should().Be(Ahora);
        revocacion.RestablecidaEnUtc.Should().Be(Ahora);
        decision.SustituidaEnUtc.Should().Be(Ahora);
        nueva.DecididaEnUtc.Should().Be(Ahora);
    }

    [Theory]
    [InlineData(DateTimeKind.Local)]
    [InlineData(DateTimeKind.Unspecified)]
    public void Otorgar_y_revocar_exigen_UTC_sin_dejar_una_revocacion_parcial(DateTimeKind tipo)
    {
        var usuario = Guid.NewGuid();
        var instante = DateTime.SpecifyKind(Ahora.AddHours(1), tipo);
        var otorgar = () => ConsentimientoLecturaDocumental.Otorgar(usuario, "v1", instante);
        otorgar.Should().Throw<ArgumentException>().WithParameterName("ahoraUtc");

        var consentimiento = ConsentimientoLecturaDocumental.Otorgar(usuario, "v1", Ahora);
        var revocar = () => consentimiento.Revocar(usuario, instante);
        revocar.Should().Throw<ArgumentException>().WithParameterName("ahoraUtc");
        consentimiento.RevocadoEnUtc.Should().BeNull();
        consentimiento.RevocadoPorUsuarioId.Should().BeNull();
    }

    [Theory]
    [InlineData(DateTimeKind.Local)]
    [InlineData(DateTimeKind.Unspecified)]
    public void Revocar_y_restablecer_por_Tenant_TCE_exigen_UTC_sin_dejar_un_restablecimiento_parcial(DateTimeKind tipo)
    {
        var usuario = Guid.NewGuid();
        var tce = Guid.NewGuid();
        var instante = DateTime.SpecifyKind(Ahora.AddHours(1), tipo);
        var revocar = () => RevocacionLecturaTenantTce.Revocar(tce, usuario, instante);
        revocar.Should().Throw<ArgumentException>().WithParameterName("ahoraUtc");

        var revocacion = RevocacionLecturaTenantTce.Revocar(tce, usuario, Ahora);
        var restablecer = () => revocacion.Restablecer(usuario, instante);
        restablecer.Should().Throw<ArgumentException>().WithParameterName("ahoraUtc");
        revocacion.RestablecidaEnUtc.Should().BeNull();
        revocacion.RestablecidaPorUsuarioId.Should().BeNull();
    }

    [Theory]
    [InlineData(DateTimeKind.Local)]
    [InlineData(DateTimeKind.Unspecified)]
    public void Decidir_y_cambiar_de_decision_exigen_UTC_sin_cerrar_la_decision_vigente(DateTimeKind tipo)
    {
        var usuario = Guid.NewGuid();
        var tce = Guid.NewGuid();
        var instante = DateTime.SpecifyKind(Ahora.AddHours(1), tipo);
        var confirmar = () => ConfirmacionTenantTce.Confirmar(tce, usuario, instante);
        var rechazar = () => ConfirmacionTenantTce.Rechazar(tce, usuario, instante);
        confirmar.Should().Throw<ArgumentException>().WithParameterName("ahoraUtc");
        rechazar.Should().Throw<ArgumentException>().WithParameterName("ahoraUtc");

        var decision = ConfirmacionTenantTce.Confirmar(tce, usuario, Ahora);
        var cambiar = () => decision.CambiarDecision(usuario, instante);
        cambiar.Should().Throw<ArgumentException>().WithParameterName("ahoraUtc");
        decision.SustituidaEnUtc.Should().BeNull();
        decision.SustituidaPorUsuarioId.Should().BeNull();
        decision.DaLectura.Should().BeTrue();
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

    [Fact]
    public void Confirmar_y_Rechazar_exigen_el_Tenant_TCE_y_el_autor_y_nacen_vigentes()
    {
        var tce = Guid.NewGuid();
        var usuario = Guid.NewGuid();

        foreach (var decidir in new Func<Guid, Guid, DateTime, ConfirmacionTenantTce>[] { ConfirmacionTenantTce.Confirmar, ConfirmacionTenantTce.Rechazar })
        {
            FluentActions.Invoking(() => decidir(Guid.Empty, usuario, Ahora))
                .Should().Throw<ArgumentException>().WithParameterName("tenantTceId");
            FluentActions.Invoking(() => decidir(tce, Guid.Empty, Ahora))
                .Should().Throw<ArgumentException>().WithParameterName("decididaPorUsuarioId");
        }

        var confirmada = ConfirmacionTenantTce.Confirmar(tce, usuario, Ahora);
        var rechazada = ConfirmacionTenantTce.Rechazar(tce, usuario, Ahora);

        confirmada.Should().Match<ConfirmacionTenantTce>(c => c.TenantTceId == tce && c.DecididaPorUsuarioId == usuario
            && c.DecididaEnUtc == Ahora && c.Estado == EstadoConfirmacionTenantTce.Confirmado && c.EstaVigente && c.DaLectura
            && c.SustituidaEnUtc == null && c.SustituidaPorUsuarioId == null);
        rechazada.Estado.Should().Be(EstadoConfirmacionTenantTce.Rechazado);
        rechazada.EstaVigente.Should().BeTrue();
        rechazada.DaLectura.Should().BeFalse("solo una confirmación vigente en estado Confirmado deja leer");
    }

    [Theory]
    [InlineData(EstadoConfirmacionTenantTce.Confirmado, EstadoConfirmacionTenantTce.Rechazado)]
    [InlineData(EstadoConfirmacionTenantTce.Rechazado, EstadoConfirmacionTenantTce.Confirmado)]
    public void Cambiar_de_decision_cierra_la_vigente_una_vez_y_abre_la_contraria_en_otra_fila(
        EstadoConfirmacionTenantTce inicial, EstadoConfirmacionTenantTce contraria)
    {
        var tce = Guid.NewGuid();
        var decision = inicial == EstadoConfirmacionTenantTce.Confirmado
            ? ConfirmacionTenantTce.Confirmar(tce, Guid.NewGuid(), Ahora)
            : ConfirmacionTenantTce.Rechazar(tce, Guid.NewGuid(), Ahora);
        var usuario = Guid.NewGuid();

        FluentActions.Invoking(() => decision.CambiarDecision(Guid.Empty, Ahora)).Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => decision.CambiarDecision(usuario, Ahora.AddSeconds(-1))).Should().Throw<ArgumentException>();
        decision.EstaVigente.Should().BeTrue("un intento fallido no deja nada a medias");

        var nueva = decision.CambiarDecision(usuario, Ahora.AddHours(1));

        decision.Estado.Should().Be(inicial, "la decisión de una fila no cambia");
        decision.EstaVigente.Should().BeFalse();
        decision.DaLectura.Should().BeFalse();
        decision.SustituidaPorUsuarioId.Should().Be(usuario);
        decision.SustituidaEnUtc.Should().Be(Ahora.AddHours(1));
        nueva.Should().NotBeSameAs(decision);
        nueva.Should().Match<ConfirmacionTenantTce>(c => c.TenantTceId == tce && c.Estado == contraria && c.EstaVigente
            && c.DecididaPorUsuarioId == usuario && c.DecididaEnUtc == Ahora.AddHours(1));
        nueva.DaLectura.Should().Be(contraria == EstadoConfirmacionTenantTce.Confirmado);
        FluentActions.Invoking(() => decision.CambiarDecision(usuario, Ahora.AddHours(2)))
            .Should().Throw<InvalidOperationException>("la fila sustituida ya no cambia");
    }
}
