using CaeManager.Application.Centros;
using CaeManager.Application.Dashboard;
using CaeManager.Application.Dashboard.Queries;
using CaeManager.Domain.Centros;
using FluentAssertions;

namespace CaeManager.Application.Tests.Dashboard;

public partial class ActividadEntreSalidaYRegistroTests
{
    private sealed partial class Historia
    {
        // El correo salió, pero no se pudo anotar la solicitud. El rastro antiguo no identifica el Centro.
        public void SinAnotacion(string origen, DateTime f) =>
            Anotar("Mensaje", Guid.Empty, f, new { criterios = new { origen } });

        public Task<MotivoAltaCentro> EnFebrero(DateTime alta, DateTime baja, DateTime inicio) =>
            LeerFebrero(AltaDeFebrero(Guid.NewGuid(), alta, baja), inicio);

        public CentroMedido AltaDeFebrero(Guid id, DateTime alta, DateTime baja)
        {
            Anotar("Centro", id, alta, new { CreadoEnUtc = alta });
            Anotar("Centro", id, baja, new { EliminadoEnUtc = baja }, true);
            return new CentroMedido(id, OtroClienteEmpresarial, "Z", new VidaDeRegistro
            {
                CreadoEnUtc = alta,
                EstaEliminado = true,
                EliminadoEnUtc = baja,
            }, ViaAltaCentro.Outbound);
        }

        public async Task<MotivoAltaCentro> LeerFebrero(CentroMedido centro, DateTime inicio)
        {
            var febrero = new MesCuadroDireccion(2027, 2);
            var actividad = await AltasDeCentro.LeerActividadAsync(this, tenant, [centro], inicio, febrero.FinUtc, null, default);
            return AltasDeCentro.Resolver(new MesAMedir(febrero, febrero.FinUtc), [centro], actividad)!.Single().Motivo;
        }
    }

    [Fact]
    public async Task ZS_prioridad_normal_a_ambos_lados_del_mes()
    {
        var f = Enero.FinUtc;
        var h = new Historia();
        h.Enviar("Prioridad", f.AddHours(-9), f.AddHours(-9).AddSeconds(1), Guid.NewGuid(), null);
        h.Enviar("Prioridad", f.AddHours(10), f.AddHours(10).AddSeconds(1), Guid.NewGuid(), null);
        h.Enviar("Prioridad", f.AddDays(12), f.AddDays(12).AddSeconds(1), Guid.NewGuid(), null);
        (await h.EnFebrero(f.AddDays(11), f.AddDays(13), f)).Should().Be(MotivoAltaCentro.SinActividad);
    }

    [Fact]
    public async Task ZS_control_solo_febrero()
    {
        var f = Enero.FinUtc;
        var h = new Historia();
        h.Enviar("Prioridad", f.AddHours(10), f.AddHours(10).AddSeconds(1), Guid.NewGuid(), null);
        h.Enviar("Prioridad", f.AddDays(12), f.AddDays(12).AddSeconds(1), Guid.NewGuid(), null);
        (await h.EnFebrero(f.AddDays(11), f.AddDays(13), f)).Should().Be(MotivoAltaCentro.SinActividad);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ZS_fallo_de_enero_no_contamina_febrero(bool dosMeses)
    {
        var f = Enero.FinUtc;
        var h = new Historia();
        h.SinAnotacion("PrioridadValidacion", f.AddDays(-20));
        h.Enviar("Prioridad", f.AddDays(12), f.AddDays(12).AddSeconds(1), Guid.NewGuid(), null);
        (await h.EnFebrero(f.AddDays(11), f.AddDays(13), dosMeses ? Enero.InicioUtc : f)).Should().Be(MotivoAltaCentro.SinActividad);
    }

    [Fact]
    public async Task ZS_fallo_ultimo_dia_no_lo_justifica_otro_envio()
    {
        var f = Enero.FinUtc;
        var h = new Historia();
        h.SinAnotacion("PrioridadValidacion", f.AddHours(-5));
        h.Enviar("Prioridad", f.AddHours(9), f.AddHours(9).AddSeconds(1), Guid.NewGuid(), null);
        (await h.MedirAsync(f.AddHours(-1)))[Centro].Should().Be(MotivoAltaCentro.ActividadDesconocida);
    }

    [Theory]
    [InlineData(230)]
    [InlineData(20270131)]
    public async Task Varias_prioridades_del_mismo_usuario_dan_el_mismo_febrero_con_o_sin_enero(int semilla)
    {
        var azar = new Random(semilla);
        var febrero = Enero.FinUtc;
        for (var caso = 0; caso < 120; caso++)
        {
            var historia = new Historia();
            var alta = febrero.AddHours(azar.Next(1, 240));
            var baja = alta.AddHours(azar.Next(1, 240));
            var sede = historia.AltaDeFebrero(Centro, alta, baja);
            var esperado = MotivoAltaCentro.SinActividad;
            if (caso % 2 == 0)
                historia.SinAnotacion("PrioridadValidacion", febrero.AddDays(-10));
            foreach (var fecha in new[]
            {
                febrero.AddHours(-azar.Next(1, 24)), febrero.AddSeconds(-1), febrero.AddHours(azar.Next(1, 24)),
                alta, alta.AddMinutes(1), baja, baja.AddHours(1),
            })
            {
                var destino = caso % 3 != 0 && azar.Next(3) == 0 ? Centro : OtroCentro;
                var anotacion = fecha.AddSeconds(azar.Next(1, 60));
                var anotada = azar.Next(4) != 0;
                historia.Enviar("Prioridad", fecha, anotacion, destino, null, anotarSolicitud: anotada);
                if (destino != Centro) continue;
                if (anotada && alta <= anotacion && anotacion <= baja)
                    esperado = MotivoAltaCentro.ConActividad;
                else if (alta <= fecha && fecha <= baja && esperado == MotivoAltaCentro.SinActividad)
                    esperado = MotivoAltaCentro.ActividadDesconocida;
            }

            var solo = await historia.LeerFebrero(sede, febrero);
            var juntos = await historia.LeerFebrero(sede, Enero.InicioUtc);
            solo.Should().Be(esperado, "semilla {0}, caso {1}", semilla, caso);
            juntos.Should().Be(solo, "semilla {0}, caso {1}", semilla, caso);
        }
    }
}
