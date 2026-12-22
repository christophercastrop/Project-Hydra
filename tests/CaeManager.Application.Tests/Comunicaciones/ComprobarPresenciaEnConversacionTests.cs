using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones.Presencia;
using CaeManager.Application.Comunicaciones.Queries.ComprobarPresenciaEnConversacion;
using CaeManager.Application.Plataforma;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Common;
using CaeManager.Application.Tests.Configuracion;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Plataforma;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Comunicaciones;

/// <summary>Quién puede figurar en «quién más está en el hilo»: la misma visibilidad que el detalle, leída de nuevo cada vez.</summary>
public class ComprobarPresenciaEnConversacionTests
{
    private readonly Guid _tenant = Guid.NewGuid();
    private readonly Guid _usuario = Guid.NewGuid();
    private readonly Conversacion _conversacion = new("Documentación pendiente", clienteId: Guid.NewGuid());
    private readonly ComunicacionesQueryContextFalso _contexto = new();
    private readonly SesionContada _sesion = new();

    public ComprobarPresenciaEnConversacionTests() => _contexto.ListaConversaciones.Add(_conversacion);

    private Task<IdentidadEnConversacion?> ComprobarAsync(
        AlcanceMemoizadoRevocableFalso? alcance = null, Guid? conversacion = null, ActorAuditoria? actor = null, bool sinTenant = false)
    {
        alcance ??= new AlcanceMemoizadoRevocableFalso(new AlcanceDatosServiceFalso());
        return new ComprobarPresenciaEnConversacionQueryHandler(_contexto, alcance, alcance, _sesion,
                new TenantActualFijo(sinTenant ? null : _tenant), new CurrentUserServiceFalso(_usuario, "GestorCae", _tenant),
                new ActorFijo(actor ?? ActorAuditoria.Normal(_usuario)))
            .Handle(new(conversacion ?? _conversacion.Id), CancellationToken.None);
    }

    [Fact]
    public async Task Da_el_Tenant_el_usuario_efectivo_y_el_actor_real_con_su_via()
    {
        var actor = new ActorAuditoria(Guid.NewGuid(), _usuario, TipoViaAcceso.Normal, Guid.NewGuid());

        (await ComprobarAsync(actor: actor)).Should().Be(new IdentidadEnConversacion(_tenant, _usuario, actor));
        _sesion.Revalidaciones.Should().Be(1, "una Sesión Privilegiada cerrada no vale por estar memorizada");
    }

    [Fact]
    public async Task Al_reasignar_el_hilo_fuera_de_la_Asignacion_de_Cartera_deja_de_poder_figurar()
    {
        var alcance = new AlcanceMemoizadoRevocableFalso(
            new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: [_conversacion.ClienteId!.Value]));
        (await ComprobarAsync(alcance)).Should().NotBeNull();

        alcance.Revocar();

        (await ComprobarAsync(alcance)).Should().BeNull("se descarta el alcance que el circuito tenía memorizado");
    }

    [Fact]
    public async Task Sin_conversacion_sin_Tenant_o_sin_actor_real_no_se_figura()
    {
        (await ComprobarAsync(conversacion: Guid.NewGuid())).Should().BeNull();
        (await ComprobarAsync(sinTenant: true)).Should().BeNull();
        (await ComprobarAsync(actor: ActorAuditoria.SinResolver)).Should().BeNull();
    }

    [Fact]
    public async Task Desde_una_Sesion_Privilegiada_no_se_figura()
    {
        _sesion.Activa = new SesionPrivilegiadaActiva(Guid.NewGuid(), Guid.NewGuid(), _tenant, CapacidadPrivilegio.SoporteLectura, null);

        (await ComprobarAsync()).Should().BeNull("quien da soporte no es una persona del equipo gestionando el hilo");
    }

    private sealed class ActorFijo(ActorAuditoria actor) : IActorAuditoria
    {
        public Task<ActorAuditoria> ObtenerAsync() => Task.FromResult(actor);

        public ActorAuditoria? ObtenerSiYaEstaResuelto() => actor;
    }

    private sealed class SesionContada : ISesionPrivilegiadaActual
    {
        public int Revalidaciones { get; private set; }

        public SesionPrivilegiadaActiva? Activa { get; set; }

        public Task<SesionPrivilegiadaActiva?> ObtenerAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<SesionPrivilegiadaActiva?>(null);

        public Task<SesionPrivilegiadaActiva?> RevalidarAsync(CancellationToken cancellationToken = default)
        {
            Revalidaciones++;
            return Task.FromResult(Activa);
        }
    }
}
