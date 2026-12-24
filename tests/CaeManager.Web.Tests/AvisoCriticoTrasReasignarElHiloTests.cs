using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones;
using CaeManager.Application.Comunicaciones.Commands.CambiarPrioridadConversacion;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Operaciones;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.Comunicaciones;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Repositories;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CaeManager.Web.Tests;

/// <summary>
/// El aviso de una conversación Crítica solo queda guardado para el Operador CAE que la lleva, aunque otra persona le cambie el
/// Cliente empresarial a la vez. Servicio y transacción reales; la RLS entre Tenants la mide <c>AvisosCriticosBajoRlsTests</c>.
/// </summary>
public class AvisoCriticoTrasReasignarElHiloTests : HiloReasignadoEnOtroCircuito
{
    private readonly Guid _otroClienteEmpresarial = Guid.NewGuid();
    private readonly Guid _operadorAnterior = Guid.NewGuid();
    private readonly Guid _operadorNuevo = Guid.NewGuid();

    [Fact]
    public async Task Si_se_reasigna_mientras_se_avisa_el_Operador_CAE_anterior_no_recibe_nada_y_el_reintento_avisa_al_nuevo()
    {
        await SembrarOperacionesAsync();
        await using (var circuito = CrearContexto(_tenant))
        {
            var directorio = new Directorio(() => ReasignarDesdeOtroCircuitoAsync(_otroClienteEmpresarial));
            (await EscriturasTrasReasignarElHiloEnOtroCircuitoTests.EnviarAsync(
                new CambiarPrioridadConversacionCommand(_conversacionId, PrioridadConversacion.Critica), circuito, Cartera,
                Servicio(circuito, directorio))).EsExitoso.Should().BeTrue("la prioridad ya estaba guardada");
            directorio.Consultados.Should().Equal([_operadorAnterior], "control: el aviso iba al Operador CAE anterior");
        }

        (await DestinatariosAsync()).Should().BeEmpty();
        var eventoId = await EventoPendienteAsync();
        eventoId.Should().NotBeNull("el proceso de fondo lo reintenta");

        await using var reintento = CrearContexto(_tenant);
        var servicio = Servicio(reintento, new Directorio());
        var operacion = await servicio.ResolverAsync(_tenant, _otroClienteEmpresarial, null, CancellationToken.None);
        await servicio.AvisarCriticaAsync(operacion!, eventoId!.Value, CancellationToken.None);

        (await DestinatariosAsync()).Should().Equal(Directorio.PersonaDe(_operadorNuevo));
        (await EventoPendienteAsync()).Should().BeNull();
    }

    /// <summary>Lo que ve un reintento de la transacción: la conversación recién cargada, ya reasignada, y la operación de antes.</summary>
    [Fact]
    public async Task Con_la_conversacion_ya_reasignada_no_se_avisa_a_la_operacion_que_la_llevaba()
    {
        await SembrarOperacionesAsync();
        var eventoId = await MarcarCriticaAsync();
        await using var circuito = CrearContexto(_tenant);
        var servicio = Servicio(circuito, new Directorio());
        var anterior = await servicio.ResolverAsync(_tenant, _clienteEmpresarialEnCartera, null, CancellationToken.None);
        anterior!.OperadorCaeTenantId.Should().Be(_operadorAnterior);
        await ReasignarDesdeOtroCircuitoAsync(_otroClienteEmpresarial);

        var avisar = () => servicio.AvisarCriticaAsync(anterior, eventoId, CancellationToken.None);

        (await avisar.Should().ThrowAsync<InvalidOperationException>()).WithMessage("*ya no lleva la conversación*");
        (await DestinatariosAsync()).Should().BeEmpty();
        (await EventoPendienteAsync()).Should().Be(eventoId);
    }

    [Fact]
    public async Task Si_falla_guardar_los_avisos_el_evento_sigue_pendiente()
    {
        await SembrarOperacionesAsync();
        var eventoId = await MarcarCriticaAsync();
        var guardados = 0;
        await using var circuito = CrearContexto(new TenantActualAmbiental { TenantId = _tenant },
            [new AlGuardar(() => ++guardados == 2 ? throw new InvalidOperationException("Fallo de la prueba") : Task.CompletedTask)], []);
        var servicio = Servicio(circuito, new Directorio());
        var operacion = await servicio.ResolverAsync(_tenant, _clienteEmpresarialEnCartera, null, CancellationToken.None);

        var avisar = () => servicio.AvisarCriticaAsync(operacion!, eventoId, CancellationToken.None);

        (await avisar.Should().ThrowAsync<InvalidOperationException>()).WithMessage("Fallo de la prueba");
        guardados.Should().Be(2, "control: el primero confirma el evento y el segundo escribe los avisos");
        (await DestinatariosAsync()).Should().BeEmpty();
        (await EventoPendienteAsync()).Should().Be(eventoId);
    }

    [Fact]
    public async Task Repetir_el_mismo_evento_no_duplica_el_aviso()
    {
        await SembrarOperacionesAsync();
        var eventoId = await MarcarCriticaAsync();
        await using var circuito = CrearContexto(_tenant);
        var servicio = Servicio(circuito, new Directorio());
        var operacion = await servicio.ResolverAsync(_tenant, _clienteEmpresarialEnCartera, null, CancellationToken.None);

        await servicio.AvisarCriticaAsync(operacion!, eventoId, CancellationToken.None);
        await servicio.AvisarCriticaAsync(operacion!, eventoId, CancellationToken.None);

        (await DestinatariosAsync()).Should().Equal(Directorio.PersonaDe(_operadorAnterior));
        (await EventoPendienteAsync()).Should().BeNull();
    }

    /// <summary>
    /// Dentro de una transacción ajena no se puede deshacer a la vez la confirmación y los avisos: no se toca ninguno, y al
    /// confirmarla el evento sigue pendiente para el proceso de fondo.
    /// </summary>
    [Fact]
    public async Task Dentro_de_una_transaccion_ajena_no_se_avisa_y_el_evento_sigue_pendiente()
    {
        await SembrarOperacionesAsync();
        await using (var circuito = CrearContexto(_tenant))
        {
            var directorio = new Directorio();
            await using var ajena = await circuito.Database.BeginTransactionAsync();

            (await EscriturasTrasReasignarElHiloEnOtroCircuitoTests.EnviarAsync(
                new CambiarPrioridadConversacionCommand(_conversacionId, PrioridadConversacion.Critica), circuito, Cartera,
                Servicio(circuito, directorio))).EsExitoso.Should().BeTrue("la prioridad sí se guarda");
            await ajena.CommitAsync();

            directorio.Consultados.Should().BeEmpty();
        }

        (await DestinatariosAsync()).Should().BeEmpty();
        (await EventoPendienteAsync()).Should().NotBeNull("el proceso de fondo lo avisa después");
    }

    /// <summary>Decisión del 2026-12-24: el Administrador es solo el destinatario de reserva, y siempre el del Tenant del Operador CAE.</summary>
    [Theory]
    [InlineData("CoordinadorCae", "DireccionCae", "Administrador")]
    [InlineData("DireccionCae", "Administrador")]
    [InlineData("CoordinadorCae", "Administrador")]
    [InlineData("Administrador")]
    public async Task El_Administrador_del_Operador_CAE_solo_recibe_el_aviso_si_no_hay_Coordinador_ni_Direccion_CAE(params string[] roles)
    {
        await SembrarOperacionesAsync();
        var eventoId = await MarcarCriticaAsync();
        await using var circuito = CrearContexto(_tenant);
        var directorio = new DirectorioPorRol(roles);
        var servicio = Servicio(circuito, directorio);
        var operacion = await servicio.ResolverAsync(_tenant, _clienteEmpresarialEnCartera, null, CancellationToken.None);

        await servicio.AvisarCriticaAsync(operacion!, eventoId, CancellationToken.None);

        var esperados = roles is ["Administrador"] ? roles : roles.Where(r => r != "Administrador");
        (await DestinatariosAsync()).Should().BeEquivalentTo(esperados.Select(r => directorio.Personas[r]));
        directorio.TenantsConsultados.Should().OnlyContain(t => t == _operadorAnterior, "nunca se busca en el Tenant propietario");
        (await EventoPendienteAsync()).Should().BeNull();
        await using var lectura = CrearContexto(_tenant);
        (await lectura.NotificacionesUsuario.IgnoreQueryFilters().Select(n => n.Mensaje).Distinct().ToListAsync())
            .Should().ContainSingle().Which.Should().StartWith("Hay una conversación Crítica que requiere atención");
    }

    [Fact]
    public async Task Sin_ningun_destinatario_el_evento_sigue_pendiente()
    {
        await SembrarOperacionesAsync();
        var eventoId = await MarcarCriticaAsync();
        await using var circuito = CrearContexto(_tenant);
        var servicio = Servicio(circuito, new DirectorioPorRol("GestorCae"));
        var operacion = await servicio.ResolverAsync(_tenant, _clienteEmpresarialEnCartera, null, CancellationToken.None);

        var avisar = () => servicio.AvisarCriticaAsync(operacion!, eventoId, CancellationToken.None);

        (await avisar.Should().ThrowAsync<InvalidOperationException>()).WithMessage("*no tiene destinatarios activos*");
        (await DestinatariosAsync()).Should().BeEmpty();
        (await EventoPendienteAsync()).Should().Be(eventoId);
    }

    private ContextoOperativoConversacionService Servicio(CaeManagerDbContext circuito, IDirectorioUsuariosService directorio) =>
        new(circuito, new TenantActualAmbiental { TenantId = _tenant }, directorio, new NotificacionUsuarioRepository(circuito),
            circuito, new TransaccionDeComando(circuito));

    /// <summary>Cada Cliente empresarial lo lleva un Operador CAE externo distinto.</summary>
    private async Task SembrarOperacionesAsync()
    {
        var ahora = DateTime.UtcNow;
        await using var siembra = CrearContexto(_tenant);
        foreach (var (operador, clienteEmpresarial) in new[]
                 { (_operadorAnterior, _clienteEmpresarialEnCartera), (_operadorNuevo, _otroClienteEmpresarial) })
        {
            var origen = new DelegacionTenant(operador, _tenant);
            var operacion = AsignacionOperacion.Externa(_tenant, operador, ServicioCae.Outbound,
                AmbitoAsignacion.DeRelacionCliente(clienteEmpresarial), ahora.AddDays(-1), null, ahora);
            operacion.FijarOrigen(origen);
            siembra.AddRange(origen, operacion);
        }

        await siembra.SaveChangesAsync();
    }

    private async Task<Guid> MarcarCriticaAsync()
    {
        await using var otro = CrearContexto(_tenant);
        var conversacion = await otro.Conversaciones.SingleAsync(c => c.Id == _conversacionId);
        conversacion.CambiarPrioridad(PrioridadConversacion.Critica);
        await otro.SaveChangesAsync();
        return conversacion.AvisoCriticaPendienteId!.Value;
    }

    private async Task<Guid?> EventoPendienteAsync()
    {
        await using var lectura = CrearContexto(_tenant);
        return (await lectura.Conversaciones.SingleAsync(c => c.Id == _conversacionId)).AvisoCriticaPendienteId;
    }

    private async Task<List<Guid>> DestinatariosAsync()
    {
        await using var lectura = CrearContexto(_tenant);
        return await lectura.NotificacionesUsuario.IgnoreQueryFilters().Select(n => n.UsuarioDestinatarioId).ToListAsync();
    }

    /// <summary>Una cuenta activa por cada rol indicado, en cualquier Tenant por el que se pregunte.</summary>
    private sealed class DirectorioPorRol(params string[] roles) : IDirectorioUsuariosService
    {
        public Dictionary<string, Guid> Personas { get; } = roles.ToDictionary(r => r, _ => Guid.NewGuid());
        public List<Guid> TenantsConsultados { get; } = [];

        public Task<IReadOnlyList<Guid>> ObtenerCuentasActivasConRolAsync(
            Guid tenantId, string rol, CancellationToken cancellationToken = default)
        {
            TenantsConsultados.Add(tenantId);
            return Task.FromResult<IReadOnlyList<Guid>>(Personas.TryGetValue(rol, out var persona) ? [persona] : []);
        }

        public Task<bool> EsVisibleEnTenantActualAsync(Guid usuarioId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyDictionary<Guid, string>> ObtenerNombresVisiblesAsync(IReadOnlyCollection<Guid> usuarioIds, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Guid?> ObtenerTenantDeUsuarioAsync(Guid usuarioId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> EsCuentaActivaConRolAsync(Guid usuarioId, Guid tenantId, string rol, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    /// <summary>Un Coordinador CAE por Operador CAE. <paramref name="alConsultar"/> ocurre una vez, con la conversación ya cargada.</summary>
    private sealed class Directorio(Func<Task>? alConsultar = null) : IDirectorioUsuariosService
    {
        private Func<Task>? _pendiente = alConsultar;

        public List<Guid> Consultados { get; } = [];

        public static Guid PersonaDe(Guid operador)
        {
            var bytes = operador.ToByteArray();
            bytes[0] ^= 0xFF;
            return new Guid(bytes);
        }

        public async Task<IReadOnlyList<Guid>> ObtenerCuentasActivasConRolAsync(
            Guid tenantId, string rol, CancellationToken cancellationToken = default)
        {
            if (rol != "CoordinadorCae")
                return [];
            Consultados.Add(tenantId);
            if (Interlocked.Exchange(ref _pendiente, null) is { } ahora)
                await ahora();
            return [PersonaDe(tenantId)];
        }

        public Task<bool> EsVisibleEnTenantActualAsync(Guid usuarioId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyDictionary<Guid, string>> ObtenerNombresVisiblesAsync(IReadOnlyCollection<Guid> usuarioIds, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Guid?> ObtenerTenantDeUsuarioAsync(Guid usuarioId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> EsCuentaActivaConRolAsync(Guid usuarioId, Guid tenantId, string rol, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
