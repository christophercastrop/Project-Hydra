using CaeManager.Domain.Inbound.Configuracion;
using FluentAssertions;
using Xunit;

namespace CaeManager.Domain.Tests.Inbound.Configuracion;

public class AvisosProgramadosInboundTests
{
    private static readonly DateOnly Hoy = new(2026, 12, 14);

    [Fact]
    public void Las_cinco_reglas_de_serie_conservan_identidad_y_origen_al_ajustar_pausar_y_reanudar()
    {
        var reglas = ReglaAvisoTenantInbound.DeSerieIniciales(Hoy);
        reglas.Should().HaveCount(5).And.OnlyHaveUniqueItems(r => r.Id);
        foreach (var regla in reglas)
        {
            regla.Id.Version.Should().Be(7);
            regla.ParaMotor().Id.Should().Be(regla.Id);
            regla.DeSerie.Should().BeTrue();
            Assert.Throws<InvalidOperationException>(() => regla.Editar("Otra", regla.ParaMotor().Pauta, Hoy));
            Assert.Throws<InvalidOperationException>(() => regla.Editar(regla.Nombre, PautaAvisoInbound.DocumentoNuevo(), Hoy));
            Assert.Throws<InvalidOperationException>(regla.Retirar);
        }

        var ola = reglas.Single(r => r.DiasUmbral == 15);
        ola.Editar(ola.Nombre, PautaAvisoInbound.Vencimiento(10, 2), Hoy.AddDays(1));
        ola.CambiarEstado(false, Hoy.AddDays(2));
        ola.ParaMotor().Activa.Should().BeFalse();
        ola.ActivaDesde.Should().Be(Hoy.AddDays(1));
        ola.CambiarEstado(true, Hoy.AddDays(3));
        ola.ParaMotor().ActivaDesde.Should().Be(Hoy.AddDays(3));
        ola.ParaMotor().Pauta.DiasUmbral.Should().Be(10);
        ola.Revision.Should().Be(4);
    }

    [Fact]
    public void Una_regla_propia_retirada_conserva_los_avisos_y_no_se_reactiva()
    {
        var regla = ReglaAvisoTenantInbound.Propia("Carga", PautaAvisoInbound.DocumentoNuevo(), Hoy);
        regla.Editar("Estados", PautaAvisoInbound.PorEstado(3, EstadoParaAvisoInbound.EnTolerancia), Hoy);
        regla.ParaMotor().Pauta.Estados.Should().Equal(EstadoParaAvisoInbound.EnTolerancia);
        var grupo = new GrupoDestinoAvisoInbound();
        var aviso = AvisoProgramadoInbound.Programar(grupo.Id, regla, Guid.NewGuid(), Hoy, Hoy.AddDays(2));
        regla.Retirar();
        regla.ParaMotor().Activa.Should().BeFalse();
        aviso.ReglaId.Should().Be(regla.Id);
        Assert.Throws<InvalidOperationException>(() => regla.CambiarEstado(true, Hoy));
        Assert.Throws<InvalidOperationException>(() => AvisoProgramadoInbound.Programar(grupo.Id, regla, Guid.NewGuid(), Hoy));
    }

    [Fact]
    public void Solo_el_resumen_omite_el_hecho_y_no_se_recuperan_dias_anteriores_al_alta()
    {
        var grupo = new GrupoDestinoAvisoInbound();
        var resumen = ReglaAvisoTenantInbound.DeSerieIniciales(Hoy).Single(r => r.DiaResumen != null);
        var propia = ReglaAvisoTenantInbound.Propia("Carga", PautaAvisoInbound.DocumentoNuevo(), Hoy);
        Assert.Throws<ArgumentException>(() => AvisoProgramadoInbound.Programar(grupo.Id, resumen, Guid.NewGuid(), Hoy));
        Assert.Throws<ArgumentException>(() => AvisoProgramadoInbound.Programar(grupo.Id, propia, null, Hoy));
        Assert.Throws<ArgumentException>(() => AvisoProgramadoInbound.Programar(grupo.Id, propia, Guid.Empty, Hoy));
        Assert.Throws<ArgumentException>(() => AvisoProgramadoInbound.Programar(Guid.Empty, resumen, null, Hoy));
        Assert.Throws<InvalidOperationException>(() => AvisoProgramadoInbound.Programar(grupo.Id, resumen, null, Hoy.AddDays(-1)));
        Assert.Throws<ArgumentOutOfRangeException>(() => AvisoProgramadoInbound.Programar(grupo.Id, resumen, null, Hoy, Hoy));
    }

    [Fact]
    public void La_seleccion_solo_sustituye_los_Centros_visibles_y_el_orden_no_cambia_la_revision()
    {
        var regla = ReglaAvisoTenantInbound.Propia("Carga", PautaAvisoInbound.DocumentoNuevo(), Hoy);
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var todos = new HashSet<Guid> { a, b };
        var parcial = new HashSet<Guid> { a };
        regla.EditarCentrosVisibles([a, b], todos);
        regla.Revision.Should().Be(2);
        regla.EditarCentrosVisibles([b, a, a], todos);
        regla.EditarCentrosVisibles([a], parcial);
        regla.Revision.Should().Be(2);
        Assert.Throws<ArgumentException>(() => regla.EditarCentrosVisibles([b], parcial));
        regla.EditarCentrosVisibles([], parcial);
        regla.Revision.Should().Be(3);
        regla.ContarCentrosNoVisibles(parcial).Should().Be(1);
        regla.Centros.Single().CentroId.Should().Be(b);
        regla.EditarCentrosVisibles([], todos);
        regla.Centros.Should().BeEmpty();
    }

    [Fact]
    public void El_mensaje_exige_canal_y_textos_y_no_se_edita_tras_la_retirada()
    {
        var regla = ReglaAvisoTenantInbound.Propia("Carga", PautaAvisoInbound.DocumentoNuevo(), Hoy);
        Assert.Throws<ArgumentException>(() => regla.EditarMensaje(false, false, "Asunto", "Cuerpo"));
        Assert.Throws<ArgumentException>(() => regla.EditarMensaje(true, false, " ", "Cuerpo"));
        Assert.Throws<ArgumentException>(() => regla.EditarMensaje(false, true, "Asunto", " "));
        regla.EditarMensaje(false, true, "Asunto", "Cuerpo");
        regla.EditarMensaje(false, true, "Asunto", "Cuerpo");
        regla.Revision.Should().Be(2);
        regla.Retirar();
        Assert.Throws<InvalidOperationException>(() => regla.EditarMensaje(true, true, "Otro", "Texto"));
        Assert.Throws<InvalidOperationException>(() => regla.EditarCentrosVisibles([], new HashSet<Guid>()));
    }

    [Fact]
    public void La_entrega_exige_reserva_y_solo_se_reintenta_cuando_vence()
    {
        var grupo = new GrupoDestinoAvisoInbound();
        var resumen = ReglaAvisoTenantInbound.DeSerieIniciales(Hoy).Single(r => r.DiaResumen != null);
        var aviso = AvisoProgramadoInbound.Programar(grupo.Id, resumen, null, Hoy);
        grupo.Id.Version.Should().Be(7);
        aviso.Id.Version.Should().Be(7);
        var ahora = DateTime.UtcNow;
        Assert.Throws<InvalidOperationException>(() => aviso.ConfirmarEntrega(ahora));
        Assert.Throws<ArgumentException>(() => aviso.Reservar(DateTime.SpecifyKind(ahora, DateTimeKind.Local)));
        aviso.Reservar(ahora);
        var vence = ahora + AvisoProgramadoInbound.LimiteReserva;
        Assert.Throws<InvalidOperationException>(() => aviso.Reservar(ahora));
        Assert.Throws<InvalidOperationException>(() => aviso.LiberarTrasFallo(vence.AddTicks(-1)));
        aviso.ReservadoEnUtc.Should().Be(ahora);
        aviso.LiberarTrasFallo(vence);
        aviso.ReservadoEnUtc.Should().BeNull();
        aviso.Reservar(vence);
        Assert.Throws<ArgumentException>(() => aviso.ConfirmarEntrega(DateTime.SpecifyKind(ahora, DateTimeKind.Local)));
        Assert.Throws<InvalidOperationException>(() => aviso.ConfirmarEntrega(ahora));
        aviso.ConfirmarEntrega(vence);
        aviso.Intentos.Should().Be(2);
        aviso.EntregadoEnUtc.Should().Be(vence);
        aviso.ReservadoEnUtc.Should().BeNull();
        Assert.Throws<InvalidOperationException>(() => aviso.Reservar(vence));
        Assert.Throws<InvalidOperationException>(() => aviso.LiberarTrasFallo(vence));
    }
}
