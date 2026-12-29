using CaeManager.Domain.Inbound.Configuracion;
using FluentAssertions;
using Xunit;

namespace CaeManager.Domain.Tests.Inbound.Configuracion;

public class EntregasAvisoInboundTests
{
    private static readonly DateOnly Dia = new(2026, 12, 14);
    private static readonly DateTime Ahora = new(2026, 12, 14, 8, 0, 0, DateTimeKind.Utc);

    private static (ReglaAvisoTenantInbound Regla, AvisoProgramadoInbound Aviso) Preparar()
    {
        var regla = ReglaAvisoTenantInbound.Propia("Carga", PautaAvisoInbound.DocumentoNuevo(), Dia, true);
        regla.EditarMensaje(true, true, "Asunto", "Cuerpo");
        var aviso = AvisoProgramadoInbound.Programar(Guid.NewGuid(), regla, Guid.NewGuid(), Dia);
        var cuenta = Guid.NewGuid();
        aviso.AgregarEntrega(regla, cuenta, CanalAvisoInbound.Correo);
        aviso.AgregarEntrega(regla, cuenta, CanalAvisoInbound.InicioSesion);
        return (regla, aviso);
    }

    [Fact]
    public void Solo_los_Centros_que_motivaron_el_aviso_pueden_seguir_acreditandolo()
    {
        var regla = ReglaAvisoTenantInbound.Propia("Resumen", PautaAvisoInbound.ResumenSemanal(Dia.DayOfWeek), Dia, true);
        var (origen, ajeno) = (Guid.NewGuid(), Guid.NewGuid());
        var aviso = AvisoProgramadoInbound.Programar(Guid.NewGuid(), regla, null, Dia, centrosOrigen: [origen]);
        aviso.PuedeAcreditarlo(origen).Should().BeTrue();
        aviso.PuedeAcreditarlo(ajeno).Should().BeFalse();
        AvisoProgramadoInbound.Programar(Guid.NewGuid(), regla, null, Dia, centrosOrigen: [])
            .PuedeAcreditarlo(origen).Should().BeFalse();
        AvisoProgramadoInbound.Programar(Guid.NewGuid(), regla, null, Dia)
            .PuedeAcreditarlo(ajeno).Should().BeTrue("los avisos antiguos no guardan su procedencia");
    }

    [Fact]
    public void La_pasada_completada_admite_repeticion_pero_no_retroceso()
    {
        var grupo = new GrupoDestinoAvisoInbound();
        grupo.UltimaPasadaCompletada.Should().BeNull();
        Assert.Throws<ArgumentOutOfRangeException>(() => grupo.CompletarPasada(default));
        grupo.CompletarPasada(Dia);
        grupo.CompletarPasada(Dia);
        grupo.CompletarPasada(Dia.AddDays(1));
        Assert.Throws<ArgumentOutOfRangeException>(() => grupo.CompletarPasada(Dia));
        grupo.UltimaPasadaCompletada.Should().Be(Dia.AddDays(1));
    }

    [Fact]
    public void El_alta_exige_cuenta_canal_revision_y_destino_unico_antes_de_reservar()
    {
        var (regla, aviso) = Preparar();
        aviso.RevisionProgramada.Should().Be(regla.Revision);
        var usuario = aviso.Entregas.First().UsuarioId;
        Assert.Throws<ArgumentException>(() => aviso.AgregarEntrega(regla, Guid.Empty, CanalAvisoInbound.Correo));
        Assert.Throws<ArgumentOutOfRangeException>(() => aviso.AgregarEntrega(regla, usuario, (CanalAvisoInbound)99));
        Assert.Throws<InvalidOperationException>(() => aviso.AgregarEntrega(regla, usuario, CanalAvisoInbound.Correo));
        Assert.Throws<InvalidOperationException>(() => aviso.AgregarEntrega(Preparar().Regla, usuario, CanalAvisoInbound.Correo));
        aviso.Reservar(Ahora);
        Assert.Throws<InvalidOperationException>(() => aviso.AgregarEntrega(regla, Guid.NewGuid(), CanalAvisoInbound.Correo));
        aviso.LiberarTrasFallo(Ahora.AddHours(3));
        Assert.Throws<InvalidOperationException>(() => aviso.AgregarEntrega(regla, Guid.NewGuid(), CanalAvisoInbound.Correo));
        aviso.Entregas.Should().HaveCount(2);
    }

    [Theory]
    [InlineData(true, CanalAvisoInbound.InicioSesion)]
    [InlineData(false, CanalAvisoInbound.Correo)]
    public void No_se_programa_un_canal_apagado_ni_una_revision_anterior(bool correo, CanalAvisoInbound canal)
    {
        var (regla, anterior) = Preparar();
        regla.EditarMensaje(correo, !correo, "Asunto", "Cuerpo");
        var nuevo = AvisoProgramadoInbound.Programar(Guid.NewGuid(), regla, Guid.NewGuid(), Dia);
        Assert.Throws<ArgumentOutOfRangeException>(() => nuevo.AgregarEntrega(regla, Guid.NewGuid(), canal));
        Assert.Throws<InvalidOperationException>(() => anterior.AgregarEntrega(regla, Guid.NewGuid(), CanalAvisoInbound.Correo));
    }

    [Fact]
    public void Al_caducar_solo_se_recupera_lo_pendiente_y_el_intento_obsoleto_no_confirma_ni_descarta()
    {
        var (_, aviso) = Preparar();
        var primera = aviso.Entregas.First();
        var ultima = aviso.Entregas.Last();
        var intento = aviso.Reservar(Ahora);
        var vence = Ahora.AddHours(3);
        Assert.Throws<ArgumentException>(() => aviso.ConfirmarEntrega(Guid.NewGuid(), intento, Ahora));
        aviso.ConfirmarEntrega(primera.Id, intento, vence.AddTicks(-1));
        aviso.Estado.Should().Be(EstadoEntregaAvisoInbound.EnCurso);
        Assert.Throws<InvalidOperationException>(() => aviso.ConfirmarEntrega(primera.Id, intento, Ahora));
        Assert.Throws<InvalidOperationException>(() => aviso.ConfirmarEntrega(ultima.Id, intento, vence));
        aviso.LiberarTrasFallo(vence);
        var segundo = aviso.Reservar(vence);
        Assert.Throws<InvalidOperationException>(() => aviso.ConfirmarEntrega(ultima.Id, intento, vence));
        Assert.Throws<InvalidOperationException>(() =>
            aviso.DescartarEntrega(ultima.Id, intento, vence, MotivoDescarteAvisoInbound.HechoNoVigente));
        aviso.DescartarEntrega(ultima.Id, segundo, vence, MotivoDescarteAvisoInbound.DestinatarioNoVigente);
        primera.Intento.Should().Be(1);
        primera.FinalizadaEnUtc.Should().Be(vence.AddTicks(-1));
        ultima.Intento.Should().Be(2);
        ultima.Estado.Should().Be(EstadoEntregaAvisoInbound.Descartado);
        aviso.Estado.Should().Be(EstadoEntregaAvisoInbound.Entregado);
        aviso.EntregadoEnUtc.Should().Be(vence);
        aviso.ReservadoEnUtc.Should().BeNull();
        Assert.Throws<InvalidOperationException>(() => aviso.ConfirmarEntrega(ultima.Id, segundo, vence));
    }

    [Fact]
    public void Si_todas_se_descartan_el_grupo_no_registra_exito()
    {
        var (_, aviso) = Preparar();
        var intento = aviso.Reservar(Ahora);
        var primera = aviso.Entregas.First().Id;
        MotivoDescarteAvisoInbound[] invalidos =
        [
            (MotivoDescarteAvisoInbound)99, MotivoDescarteAvisoInbound.RevisionCambiada, MotivoDescarteAvisoInbound.SinDestinatarios,
        ];
        foreach (var motivo in invalidos)
            Assert.Throws<ArgumentOutOfRangeException>(() => aviso.DescartarEntrega(primera, intento, Ahora, motivo));
        aviso.DescartarEntrega(primera, intento, Ahora, MotivoDescarteAvisoInbound.CanalNoVigente);
        aviso.Estado.Should().Be(EstadoEntregaAvisoInbound.EnCurso);
        aviso.DescartarEntrega(aviso.Entregas.Last().Id, intento, Ahora, MotivoDescarteAvisoInbound.HechoNoVigente);
        aviso.Estado.Should().Be(EstadoEntregaAvisoInbound.Descartado);
        aviso.MotivoDescarte.Should().Be(MotivoDescarteAvisoInbound.SinDestinatarios);
        aviso.EntregadoEnUtc.Should().BeNull();
        aviso.ReservadoEnUtc.Should().BeNull();
        Assert.Throws<InvalidOperationException>(() => aviso.Reservar(Ahora));
    }

    [Fact]
    public void Solo_un_aviso_pendiente_sin_entregas_se_descarta_directamente()
    {
        var (regla, conEntregas) = Preparar();
        Assert.Throws<InvalidOperationException>(conEntregas.DescartarSinDestinatarios);
        conEntregas.Reservar(Ahora);
        Assert.Throws<InvalidOperationException>(conEntregas.DescartarSinDestinatarios);

        var aviso = AvisoProgramadoInbound.Programar(conEntregas.GrupoDestinoId, regla, Guid.NewGuid(), Dia);
        Assert.Throws<InvalidOperationException>(() => aviso.Reservar(Ahora));
        aviso.Estado.Should().Be(EstadoEntregaAvisoInbound.Pendiente);
        aviso.Intentos.Should().Be(0);
        aviso.ReservadoEnUtc.Should().BeNull();
        aviso.DescartarSinDestinatarios();
        aviso.Estado.Should().Be(EstadoEntregaAvisoInbound.Descartado);
        aviso.MotivoDescarte.Should().Be(MotivoDescarteAvisoInbound.SinDestinatarios);
        aviso.Intentos.Should().Be(0);
        aviso.ReservadoEnUtc.Should().BeNull();
        aviso.EntregadoEnUtc.Should().BeNull();
        Assert.Throws<InvalidOperationException>(aviso.DescartarSinDestinatarios);
        Assert.Throws<InvalidOperationException>(() => aviso.Reservar(Ahora));
    }
}
