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

        (await new AccesoDeRelecturaAutomatica(new PuertaAccesoDatos(), alcance, sesion, new Coordenada(), [memo]).RevalidarAsync())
            .Should().BeTrue();

        sesion.Revalidaciones.Should().Be(1);
        sesion.Memoizadas.Should().Be(0, "la memoria de la sesión es justo lo que no vale aquí");
        alcance.Veces.Should().Be(1);
        memo.Veces.Should().Be(1);
    }

    [Fact]
    public async Task Si_la_comprobacion_falla_lanza_para_que_quien_llama_no_relea()
    {
        var acceso = new AccesoDeRelecturaAutomatica(
            new PuertaAccesoDatos(), new Contador(), new SesionContada { Falla = true }, new Coordenada(), []);

        await acceso.Invoking(a => a.RevalidarAsync()).Should().ThrowAsync<InvalidOperationException>();
    }

    /// <summary>La Sesión Privilegiada revocada y la ausente dan el mismo <c>null</c>; las separa si había una seleccionada.</summary>
    [Theory]
    [InlineData(true, false, false)]
    [InlineData(true, true, true)]
    [InlineData(false, false, true)]
    public async Task Con_una_Sesion_Privilegiada_seleccionada_que_ya_no_vale_invalida_y_no_deja_releer(
        bool seleccionada, bool vigente, bool puedeReleer)
    {
        var alcance = new Contador();
        var coordenada = new Coordenada { HaySeleccionada = seleccionada };
        // Como puede ocurrir al revocarla: la selección se retira mientras se comprueba.
        var sesion = new SesionContada { Vigente = vigente, AlRevalidar = () => coordenada.HaySeleccionada = false };

        (await new AccesoDeRelecturaAutomatica(new PuertaAccesoDatos(), alcance, sesion, coordenada, []).RevalidarAsync())
            .Should().Be(puedeReleer);
        alcance.Veces.Should().Be(1, "lo memoizado se descarta también cuando no se relee");
    }

    [Fact]
    public async Task Espera_a_la_lectura_en_vuelo_para_que_no_vuelva_a_memoizar_lo_anterior()
    {
        var puerta = new PuertaAccesoDatos();
        var alcance = new Contador();
        var lectura = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var enVuelo = puerta.EjecutarAsync(() => lectura.Task);

        var revalidacion = new AccesoDeRelecturaAutomatica(puerta, alcance, new SesionContada(), new Coordenada(), []).RevalidarAsync();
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

    private sealed class Coordenada : ICoordenadaSesionPrivilegiada
    {
        public bool HaySeleccionada { get; set; }
    }

    private sealed class SesionContada : ISesionPrivilegiadaActual
    {
        public bool Falla { get; init; }
        public bool Vigente { get; init; }
        public Action? AlRevalidar { get; init; }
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
            AlRevalidar?.Invoke();
            return Falla
                ? throw new InvalidOperationException("La base no responde.")
                : Task.FromResult<SesionPrivilegiadaActiva?>(Vigente
                    ? new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), CaeManager.Domain.Plataforma.CapacidadPrivilegio.SoporteLectura, null)
                    : null);
        }
    }
}
