using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using FluentAssertions;

namespace CaeManager.Domain.Tests.Inbound.EvidenciasInbound;

/// <summary>
/// El veredicto previo a la copia (B-22): nace en ventana, se deshace solo por quien lo dio y antes de que acabe, y se
/// materializa solo después. Las mismas reglas en la base (CHECK y disparador) las prueba
/// <c>VeredictosInboundBajoRuntimeTests</c> en CI.
/// </summary>
public class VeredictoInboundTests
{
    private static readonly DateTime Ahora = new(2026, 12, 10, 18, 0, 0, DateTimeKind.Utc);
    private static readonly Guid Gestor = Guid.NewGuid();

    private static VeredictoInbound.Objeto Objeto() =>
        new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), new string('a', 64), Guid.NewGuid(), new DateOnly(2026, 1, 1), new DateOnly(2027, 1, 1));

    private static VeredictoInbound Validado() =>
        VeredictoInbound.Validar(Objeto(), ViaVeredictoInbound.Manual, Gestor, Ahora);

    [Fact]
    public void La_auditoria_protege_el_motivo_literal_del_rechazo()
    {
        var auditoria = Assert.IsAssignableFrom<CaeManager.Domain.Auditoria.IPropiedadesSensiblesAuditoria>(Validado());

        auditoria.PropiedadesSensiblesAuditoria.Should().BeEquivalentTo(
            ["MotivoRechazo", "SelloAutorSha256", "CriteriosIncumplidos", "IdentidadConfirmada"]);
        typeof(VeredictoInbound).GetProperty(nameof(CaeManager.Domain.Auditoria.IPropiedadesSensiblesAuditoria.PropiedadesSensiblesAuditoria))
            .Should().BeNull("implementación explícita: EF no la toma por una columna");
    }

    [Fact]
    public void Nace_en_ventana_y_sus_efectos_esperan_diez_segundos()
    {
        var veredicto = Validado();

        veredicto.Estado.Should().Be(EstadoVeredictoInbound.EnVentana);
        veredicto.Tipo.Should().Be(TipoVeredictoInbound.Validado);
        veredicto.EfectivoDesdeUtc.Should().Be(Ahora.AddSeconds(10));
        veredicto.CausaRechazo.Should().BeNull();
        veredicto.MotivoRechazo.Should().BeNull();
        veredicto.EvidenciaId.Should().BeNull();
    }

    [Theory]
    [InlineData(CausaRechazoEvidenciaInbound.Ilegible)]
    [InlineData(CausaRechazoEvidenciaInbound.Incompleto)]
    public void Un_rechazo_lleva_causa_y_motivo_sin_espacios_sobrantes(CausaRechazoEvidenciaInbound causa)
    {
        var veredicto = VeredictoInbound.Rechazar(
            Objeto(), ViaVeredictoInbound.Manual, causa, "  No se lee la fecha.  ", Gestor, Ahora);

        veredicto.Tipo.Should().Be(TipoVeredictoInbound.Rechazado);
        veredicto.CausaRechazo.Should().Be(causa);
        veredicto.MotivoRechazo.Should().Be("No se lee la fecha.");
    }

    [Theory]
    [InlineData(ViaVeredictoInbound.Manual, (CausaRechazoEvidenciaInbound)99)]
    [InlineData(ViaVeredictoInbound.Lote, CausaRechazoEvidenciaInbound.Incompleto)]
    public void El_veredicto_no_admite_causas_desconocidas_ni_Incompleto_en_lote(ViaVeredictoInbound via, CausaRechazoEvidenciaInbound causa)
    {
        var registrar = () => VeredictoInbound.Rechazar(Objeto(), via, causa, "Falta una página.", Gestor, Ahora);

        registrar.Should().Throw<ArgumentException>().WithParameterName("causa");
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Un_rechazo_sin_motivo_no_se_registra(string motivo)
    {
        var registrar = () => VeredictoInbound.Rechazar(
            Objeto(), ViaVeredictoInbound.Manual, CausaRechazoEvidenciaInbound.Otro, motivo, Gestor, Ahora);

        registrar.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Un_rechazo_con_un_motivo_demasiado_largo_no_se_registra()
    {
        var registrar = () => VeredictoInbound.Rechazar(Objeto(), ViaVeredictoInbound.Manual, CausaRechazoEvidenciaInbound.Otro,
            new string('x', VeredictoInbound.LongitudMaximaMotivoRechazo + 1), Gestor, Ahora);

        registrar.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Un_vencimiento_anterior_a_la_emision_no_se_registra()
    {
        var objeto = Objeto() with { FechaVencimiento = new DateOnly(2025, 12, 31) };

        var registrar = () => VeredictoInbound.Validar(objeto, ViaVeredictoInbound.Manual, Gestor, Ahora);

        registrar.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Un_momento_que_no_es_UTC_no_se_registra()
    {
        var registrar = () => VeredictoInbound.Validar(
            Objeto(), ViaVeredictoInbound.Manual, Gestor, DateTime.SpecifyKind(Ahora, DateTimeKind.Unspecified));

        registrar.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Quien_lo_dio_lo_deshace_dentro_de_la_ventana()
    {
        var veredicto = Validado();

        veredicto.Deshacer(Gestor, Ahora.AddSeconds(10));

        // R-2: el Deshacer dura 10 s, incluido el instante en que se cumplen.
        veredicto.Estado.Should().Be(EstadoVeredictoInbound.Deshecho);
        veredicto.DeshechoEnUtc.Should().Be(Ahora.AddSeconds(10));
    }

    [Fact]
    public void Otro_usuario_no_lo_deshace()
    {
        var veredicto = Validado();

        var deshacer = () => veredicto.Deshacer(Guid.NewGuid(), Ahora.AddSeconds(1));

        deshacer.Should().Throw<InvalidOperationException>().WithMessage("*quien dio*");
        veredicto.Estado.Should().Be(EstadoVeredictoInbound.EnVentana);
    }

    [Fact]
    public void Al_acabar_la_ventana_ya_no_se_deshace()
    {
        var veredicto = Validado();

        var deshacer = () => veredicto.Deshacer(Gestor, Ahora.AddSeconds(10).AddTicks(1));

        deshacer.Should().Throw<InvalidOperationException>().WithMessage("*plazo*");
        veredicto.Estado.Should().Be(EstadoVeredictoInbound.EnVentana);
    }

    [Fact]
    public void Con_una_hora_anterior_al_registro_no_se_deshace()
    {
        // Mata: un Deshacer fechado antes del registro, que la base rechaza (CK_VeredictosInbound_EstadoCoherente).
        var veredicto = Validado();

        var deshacer = () => veredicto.Deshacer(Gestor, Ahora.AddTicks(-1));

        deshacer.Should().Throw<InvalidOperationException>().WithMessage("*antes de registrarse*");
        veredicto.Estado.Should().Be(EstadoVeredictoInbound.EnVentana);
    }

    [Fact]
    public void No_se_materializa_antes_de_que_acabe_la_ventana()
    {
        var veredicto = Validado();

        var materializar = () => veredicto.Materializar(Guid.NewGuid(), Ahora.AddSeconds(10));

        materializar.Should().Throw<InvalidOperationException>().WithMessage("*antes de que acabe*");
        veredicto.Estado.Should().Be(EstadoVeredictoInbound.EnVentana);
    }

    [Fact]
    public void Pasada_la_ventana_se_materializa_con_su_evidencia()
    {
        var veredicto = Validado();
        var evidencia = Guid.NewGuid();

        veredicto.Materializar(evidencia, Ahora.AddSeconds(10).AddMicroseconds(1));

        veredicto.Estado.Should().Be(EstadoVeredictoInbound.Materializado);
        veredicto.EvidenciaId.Should().Be(evidencia);
        veredicto.MaterializadoEnUtc.Should().Be(Ahora.AddSeconds(10).AddMicroseconds(1));
    }

    [Fact]
    public void Un_veredicto_deshecho_ya_no_se_materializa_ni_se_vuelve_a_deshacer()
    {
        var veredicto = Validado();
        veredicto.Deshacer(Gestor, Ahora.AddSeconds(1));

        veredicto.Invoking(v => v.Materializar(Guid.NewGuid(), Ahora.AddSeconds(11))).Should().Throw<InvalidOperationException>();
        veredicto.Invoking(v => v.Deshacer(Gestor, Ahora.AddSeconds(2))).Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void Un_veredicto_materializado_ya_no_se_deshace()
    {
        var veredicto = Validado();
        veredicto.Materializar(Guid.NewGuid(), Ahora.AddSeconds(11));

        veredicto.Invoking(v => v.Deshacer(Gestor, Ahora.AddSeconds(5))).Should().Throw<InvalidOperationException>();
    }

    [Theory]
    [InlineData("ABCDEF")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    public void Una_huella_del_original_que_no_es_SHA_256_en_minusculas_no_se_registra(string huella)
    {
        var registrar = () => VeredictoInbound.Validar(Objeto() with { HuellaOriginalSha256 = huella }, ViaVeredictoInbound.Manual, Gestor, Ahora);

        registrar.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Deshacer_o_materializar_con_un_momento_que_no_es_UTC_falla_en_el_dominio()
    {
        var veredicto = Validado();
        var local = DateTime.SpecifyKind(Ahora.AddSeconds(11), DateTimeKind.Local);

        veredicto.Invoking(v => v.Deshacer(Gestor, DateTime.SpecifyKind(Ahora.AddSeconds(1), DateTimeKind.Local))).Should().Throw<ArgumentException>();
        veredicto.Invoking(v => v.Materializar(Guid.NewGuid(), local)).Should().Throw<ArgumentException>();
        veredicto.Invoking(v => v.Descartar(local)).Should().Throw<ArgumentException>();
        veredicto.Estado.Should().Be(EstadoVeredictoInbound.EnVentana);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(9)]
    public void A_menos_de_un_microsegundo_del_fin_de_la_ventana_ni_se_materializa_ni_se_descarta(int ticks)
    {
        // Mata: comparar en ticks. PostgreSQL guarda microsegundos y Npgsql trunca los ticks sobrantes, así que ese instante
        // llega a la base igual que el fin de la ventana y el CHECK estricto rechazaría lo que el dominio aceptó.
        var veredicto = Validado();
        var momento = Ahora.AddSeconds(10).AddTicks(ticks);

        veredicto.Invoking(v => v.Materializar(Guid.NewGuid(), momento)).Should().Throw<InvalidOperationException>().WithMessage("*antes de que acabe*");
        veredicto.Invoking(v => v.Descartar(momento)).Should().Throw<InvalidOperationException>().WithMessage("*antes de que acabe*");
        veredicto.Estado.Should().Be(EstadoVeredictoInbound.EnVentana);
    }
    [Fact]
    public void Pasada_la_ventana_se_descarta_sin_evidencia_y_ya_no_cambia()
    {
        var veredicto = Validado();

        veredicto.Descartar(Ahora.AddSeconds(10).AddMicroseconds(1));

        veredicto.Estado.Should().Be(EstadoVeredictoInbound.Descartado);
        veredicto.DescartadoEnUtc.Should().Be(Ahora.AddSeconds(10).AddMicroseconds(1));
        veredicto.EvidenciaId.Should().BeNull();
        veredicto.Invoking(v => v.Materializar(Guid.NewGuid(), Ahora.AddSeconds(11))).Should().Throw<InvalidOperationException>();
        veredicto.Invoking(v => v.Descartar(Ahora.AddSeconds(11))).Should().Throw<InvalidOperationException>();
    }

    [Theory]
    [InlineData(CausaCierreVeredictoInbound.Definitiva, RegistroAuditoria.AccionDecisionCerrada)]
    [InlineData(CausaCierreVeredictoInbound.SinAutorizacion, RegistroAuditoria.AccionDecisionCerradaSinLectura)]
    [InlineData(CausaCierreVeredictoInbound.SinArchivo, RegistroAuditoria.AccionDecisionCerradaSinArchivo)]
    public void Cerrar_a_mano_descarta_con_una_accion_de_auditoria_que_dice_la_causa_y_el_descarte_automatico_no(
        CausaCierreVeredictoInbound causa, string accion)
    {
        var (aMano, solo) = (Validado(), Validado());

        aMano.CerrarAMano(causa, Ahora.AddSeconds(11));
        solo.Descartar(Ahora.AddSeconds(11));

        aMano.Estado.Should().Be(EstadoVeredictoInbound.Descartado);
        ((IAccionAuditoriaPropia)aMano).ConsumirAccionAuditoria().Should().Be(accion);
        ((IAccionAuditoriaPropia)aMano).ConsumirAccionAuditoria().Should().BeNull("se consume una vez");
        ((IAccionAuditoriaPropia)solo).ConsumirAccionAuditoria().Should().BeNull();
        Validado().Invoking(v => v.CerrarAMano(causa, Ahora.AddSeconds(9))).Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void Dentro_de_la_ventana_no_se_descarta_ni_un_deshecho_se_descarta()
    {
        // Mata: descartar en ventana, que quitaría a quien lo dio su Deshacer.
        var veredicto = Validado();
        veredicto.Invoking(v => v.Descartar(Ahora.AddSeconds(10))).Should().Throw<InvalidOperationException>().WithMessage("*antes de que acabe*");
        veredicto.Estado.Should().Be(EstadoVeredictoInbound.EnVentana);

        veredicto.Deshacer(Gestor, Ahora.AddSeconds(1));
        veredicto.Invoking(v => v.Descartar(Ahora.AddSeconds(11))).Should().Throw<InvalidOperationException>();
    }
}
