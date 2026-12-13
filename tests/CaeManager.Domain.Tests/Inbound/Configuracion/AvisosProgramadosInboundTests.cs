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
    public void La_entrega_exige_reserva_y_solo_se_reintenta_tras_un_fallo()
    {
        var grupo = new GrupoDestinoAvisoInbound();
        var resumen = ReglaAvisoTenantInbound.DeSerieIniciales(Hoy).Single(r => r.DiaResumen != null);
        var aviso = AvisoProgramadoInbound.Programar(grupo.Id, resumen, null, Hoy);
        grupo.Id.Version.Should().Be(7);
        aviso.Id.Version.Should().Be(7);
        var ahora = DateTime.UtcNow;
        Assert.Throws<InvalidOperationException>(() => aviso.ConfirmarEntrega(ahora));
        aviso.Reservar();
        Assert.Throws<InvalidOperationException>(aviso.Reservar);
        aviso.LiberarTrasFallo();
        aviso.Reservar();
        Assert.Throws<ArgumentException>(() => aviso.ConfirmarEntrega(DateTime.SpecifyKind(ahora, DateTimeKind.Local)));
        aviso.ConfirmarEntrega(ahora);
        aviso.Intentos.Should().Be(2);
        aviso.EntregadoEnUtc.Should().Be(ahora);
        Assert.Throws<InvalidOperationException>(aviso.Reservar);
        Assert.Throws<InvalidOperationException>(aviso.LiberarTrasFallo);
    }
}
