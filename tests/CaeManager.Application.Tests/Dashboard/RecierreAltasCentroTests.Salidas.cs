using CaeManager.Application.Centros;
using CaeManager.Domain.Centros;
using FluentAssertions;

namespace CaeManager.Application.Tests.Dashboard;

public partial class RecierreAltasCentroTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task M2_otro_Cliente_empresarial_o_salida_durante_la_baja_conservan_la_exencion(bool otroDestino)
    {
        var historia = new Historia();
        var centro = historia.Crear(1, Inicio(1), ViaAltaCentro.Outbound);
        historia.Eliminar(centro, Inicio(1).AddMinutes(otroDestino ? 180 : 59));
        historia.EnvioSmtp(Inicio(1).AddHours(1), true, false, 1, false, otroDestino ? Guid.NewGuid() : null);
        await historia.CerrarAsync(1);
        historia.Altas(1).Single().Motivo.Should().Be(MotivoAltaCentro.SinActividad);
        historia.Reabrir(1);
        await historia.CerrarAsync(1);
        historia.Altas(1).Single().Motivo.Should().Be(MotivoAltaCentro.SinActividad);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task La_baja_entre_el_correo_y_el_apunte_smtp_solo_cuenta_si_hay_entrega(bool entregado, bool cruzaMes)
    {
        var historia = new Historia();
        var centro = historia.Crear(1, Inicio(1), ViaAltaCentro.Outbound);
        var salida = cruzaMes ? Inicio(2).AddSeconds(-45) : Inicio(1).AddHours(1);
        historia.EnvioSmtp(salida, entregado, enCopia: cruzaMes, mesEnlace: null, otroTenant: false);
        historia.Eliminar(centro, salida.AddSeconds(30));

        await historia.CerrarAsync(1);
        var altas = historia.Altas(1);
        altas.Single().Motivo.Should().Be(entregado ? MotivoAltaCentro.ActividadDesconocida : MotivoAltaCentro.SinActividad);
        altas.Count(a => a.Cobrable).Should().Be(entregado ? 1 : 0);
        historia.Reabrir(1);
        await historia.CerrarAsync(1);
        historia.Altas(1).Should().BeEquivalentTo(altas);
    }

    [Fact]
    public async Task Un_intento_de_prioridad_fallido_con_el_Centro_de_alta_no_cuenta()
    {
        var historia = new Historia();
        var centro = historia.Crear(1, Inicio(1), ViaAltaCentro.Outbound);
        historia.Intentar(centro, Inicio(1).AddHours(1));
        historia.Eliminar(centro, Inicio(1).AddHours(2));
        await historia.CerrarAsync(1);
        historia.Altas(1).Single().Motivo.Should().Be(MotivoAltaCentro.SinActividad);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task P1_las_prioridades_de_otro_Centro_no_se_extienden_a_febrero(bool previa, bool tardia)
    {
        var h = new Historia();
        var b = h.Crear(2, Inicio(1), ViaAltaCentro.Outbound);
        var febrero = Inicio(2);
        if (previa) h.Prioridad(b, febrero.AddHours(-14));
        h.Prioridad(b, febrero.AddHours(9));
        if (tardia) h.Prioridad(b, febrero.AddDays(20));
        var a = h.Crear(1, tardia ? febrero.AddDays(18) : febrero.AddHours(1), ViaAltaCentro.Outbound);
        h.Eliminar(a, febrero.AddDays(tardia ? 22 : 3));
        await h.CerrarAsync(1);
        await h.CerrarAsync(2);
        h.Altas(2).Single().Motivo.Should().Be(MotivoAltaCentro.SinActividad);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task P2_recerrar_febrero_antes_de_enero_conserva_las_altas(bool fallo)
    {
        var h = new Historia();
        var b = h.Crear(2, Inicio(1), ViaAltaCentro.Outbound);
        var c = h.Crear(3, Inicio(1), ViaAltaCentro.Outbound);
        h.Eliminar(c, Inicio(1).AddDays(1));
        if (fallo) h.Intentar(b, Inicio(1).AddDays(10));
        h.Restaurar(c, Inicio(2).AddDays(1));
        h.Usar(c, Inicio(2).AddDays(2));
        var a = h.Crear(1, Inicio(2).AddDays(5), ViaAltaCentro.Outbound);
        h.Prioridad(b, Inicio(2).AddDays(6));
        h.Eliminar(a, Inicio(2).AddDays(8));
        await h.CerrarAsync(1);
        await h.CerrarAsync(2);
        var antes = h.Altas(2);
        antes.Single(x => x.CentroId == a).Motivo.Should().Be(MotivoAltaCentro.SinActividad);
        antes.Single(x => x.CentroId == c).Cobrable.Should().BeTrue();
        h.Reabrir(1);
        h.Reabrir(2);
        await h.CerrarAsync(2);
        await h.CerrarAsync(1);
        h.Altas(2).Should().Equal(antes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task P3_la_solicitud_de_febrero_no_justifica_una_salida_de_enero(bool siguiente)
    {
        var h = new Historia();
        var b = h.Crear(2, Inicio(1), ViaAltaCentro.Outbound);
        var a = h.Crear(1, Inicio(1).AddDays(2), ViaAltaCentro.Outbound);
        var control = h.Crear(3, Inicio(1).AddDays(2), ViaAltaCentro.Outbound);
        h.Prioridad(a, Inicio(2).AddHours(-10), anotar: false);
        h.Eliminar(a, Inicio(2).AddHours(-5));
        h.Eliminar(control, Inicio(2).AddHours(-5));
        if (siguiente) h.Prioridad(b, Inicio(2).AddHours(9));
        await h.CerrarAsync(1);
        h.Altas(1).Single(x => x.CentroId == a).Motivo.Should().Be(MotivoAltaCentro.ActividadDesconocida);
        h.Altas(1).Single(x => x.CentroId == control).Motivo.Should().Be(MotivoAltaCentro.SinActividad);
    }

    private sealed partial class Historia
    {
        private readonly Guid usuario = Guid.NewGuid();

        public void Intentar(Guid centroId, DateTime fecha) =>
            Registrar("Mensaje", Guid.Empty, fecha, new { criterios = new { origen = "PrioridadValidacion", centroId, intento = "true" } });

        public void Prioridad(Guid centroId, DateTime fecha, bool anotar = true)
        {
            Intentar(centroId, fecha);
            Registrar("Mensaje", Guid.Empty, fecha, new { criterios = new { origen = "PrioridadValidacion", centroId } },
                aceptado: true);
            if (anotar)
                Registrar("SolicitudPrioridadDocumento", Guid.NewGuid(), fecha.AddSeconds(1), new { CentroId = centroId });
        }
    }
}
