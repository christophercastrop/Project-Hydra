using CaeManager.Application.Common;
using CaeManager.Application.Plataforma;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Common;

public class AccesoDeRelecturaAutomaticaTests
{
    [Fact]
    public async Task Vuelve_a_comprobar_la_Sesion_Privilegiada_y_descarta_el_alcance_y_las_memorias()
    {
        var sesion = new SesionContada();
        var alcance = new Contador();
        var memo = new Contador();

        await new AccesoDeRelecturaAutomatica(new PuertaAccesoDatos(), alcance, sesion, [memo]).RevalidarAsync();

        sesion.Revalidaciones.Should().Be(1);
        sesion.Memoizadas.Should().Be(0, "la memoria de la sesión es justo lo que no vale aquí");
        alcance.Veces.Should().Be(1);
        memo.Veces.Should().Be(1);
    }

    [Fact]
    public async Task Si_la_comprobacion_falla_lanza_para_que_quien_llama_no_relea()
    {
        var acceso = new AccesoDeRelecturaAutomatica(
            new PuertaAccesoDatos(), new Contador(), new SesionContada { Falla = true }, []);

        await acceso.Invoking(a => a.RevalidarAsync()).Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task Espera_a_la_lectura_en_vuelo_para_que_no_vuelva_a_memoizar_lo_anterior()
    {
        var puerta = new PuertaAccesoDatos();
        var alcance = new Contador();
        var lectura = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var enVuelo = puerta.EjecutarAsync(() => lectura.Task);

        var revalidacion = new AccesoDeRelecturaAutomatica(puerta, alcance, new SesionContada(), []).RevalidarAsync();
        alcance.Veces.Should().Be(0, "la lectura anterior todavía tiene la puerta");

        lectura.SetResult();
        await enVuelo;
        await revalidacion;
        alcance.Veces.Should().Be(1);
    }

    private sealed class Contador : IInvalidadorAlcance, IMemoPorContexto
    {
        public int Veces { get; private set; }
        public void Invalidar() => Veces++;
    }

    private sealed class SesionContada : ISesionPrivilegiadaActual
    {
        public bool Falla { get; init; }
        public int Revalidaciones { get; private set; }
        public int Memoizadas { get; private set; }

        public Task<SesionPrivilegiadaActiva?> ObtenerAsync(CancellationToken cancellationToken = default)
        {
            Memoizadas++;
            return Task.FromResult<SesionPrivilegiadaActiva?>(null);
        }

        public Task<SesionPrivilegiadaActiva?> RevalidarAsync(CancellationToken cancellationToken = default)
        {
            Revalidaciones++;
            return Falla
                ? throw new InvalidOperationException("La base no responde.")
                : Task.FromResult<SesionPrivilegiadaActiva?>(null);
        }
    }
}
