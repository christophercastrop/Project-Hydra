using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Notificaciones;
using CaeManager.Domain.Operaciones;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.Comunicaciones;
using CaeManager.Infrastructure.Coordinacion;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Repositories;
using CaeManager.IntegrationTests.Arranque;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace CaeManager.IntegrationTests.Comunicaciones;

public class AvisosCriticosBajoRlsTests
{
    /// <summary>Con <paramref name="avisoPrevio"/>, el aviso ya estaba guardado y el evento, sin confirmar.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task El_aviso_se_guarda_solo_en_el_Operador_CAE_y_el_reintento_no_lo_duplica(bool avisoPrevio)
    {
        var personaId = Guid.NewGuid();
        await using var arnes = await ArnesDeArranqueRuntime.CrearAsync(false, serviciosAdicionales: servicios =>
        {
            servicios.AddSingleton<IDirectorioUsuariosService>(new DirectorioDePrueba(personaId));
            servicios.AddScoped<IUnitOfWork>(sp => sp.GetRequiredService<CaeManagerDbContext>());
            servicios.AddScoped<INotificacionUsuarioRepository, NotificacionUsuarioRepository>();
            servicios.AddScoped<ITransaccionDeComando, TransaccionDeComando>();
            servicios.AddScoped<IContextoOperativoConversacionService, ContextoOperativoConversacionService>();
        });
        var propietario = new Tenant("Propietario de la conversación");
        var operador = new Tenant("Operador CAE de prueba");
        var ahora = DateTime.UtcNow;
        var conversacion = new Conversacion("Asunto confidencial que no debe aparecer en el aviso");
        conversacion.CambiarPrioridad(PrioridadConversacion.Critica);
        var eventoId = conversacion.AvisoCriticaPendienteId!.Value;
        var tenantAmbiental = new TenantAmbiental();
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(arnes.CadenaPropietario, pg => pg.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"))
            .AddInterceptors(new TenantSelladoInterceptor(tenantAmbiental)).Options;
        await using (var siembra = new CaeManagerDbContext(opciones, new EphemeralDataProtectionProvider(), tenantAmbiental))
        {
            siembra.Tenants.AddRange(propietario, operador);
            await siembra.SaveChangesAsync();
            // Amparada por su DelegacionTenant de origen: sin ella no opera el hilo (AmparoDeOrigen).
            OperacionExternaAmparada.Agregar(siembra, AsignacionOperacion.Externa(propietario.Id, operador.Id,
                ServicioCae.Outbound, new AmbitoAsignacion(), ahora.AddDays(-1), null, ahora));
            using (AmbitoTenantExplicito.Establecer(propietario.Id))
            {
                siembra.Conversaciones.Add(conversacion);
                await siembra.SaveChangesAsync();
            }
            if (avisoPrevio)
                using (AmbitoTenantExplicito.Establecer(operador.Id))
                {
                    siembra.NotificacionesUsuario.Add(new NotificacionUsuario(personaId, "Conversación Crítica", "Aviso previo",
                        "/comunicaciones", "Abrir conversaciones", eventoId));
                    await siembra.SaveChangesAsync();
                }
        }

        using var actor = AmbitoActorAuditoria.EstablecerSistema();
        using (AmbitoTenantExplicito.Establecer(propietario.Id))
        using (var scope = arnes.Servicios.CreateScope())
        {
            var contexto = scope.ServiceProvider.GetRequiredService<IContextoOperativoConversacionService>();
            var operacion = await contexto.ResolverAsync(propietario.Id, null, null, CancellationToken.None);
            operacion!.OperadorCaeTenantId.Should().Be(operador.Id);
            await contexto.AvisarCriticaAsync(operacion, eventoId, CancellationToken.None);
            await contexto.AvisarCriticaAsync(operacion, eventoId, CancellationToken.None);
            var db = scope.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
            (await db.NotificacionesUsuario.CountAsync()).Should().Be(0, "la RLS del Tenant propietario no ve los avisos del Operador CAE");
        }
        var job = new AvisosConversacionesCriticasHostedService(arnes.Servicios.GetRequiredService<IServiceScopeFactory>(),
            new LiderSiempre(), TimeProvider.System, new AlertaOperativaInerte(),
            NullLogger<AvisosConversacionesCriticasHostedService>.Instance);
        await job.ProcesarAsync(CancellationToken.None);

        using (AmbitoTenantExplicito.Establecer(operador.Id))
        using (var scope = arnes.Servicios.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
            var avisos = await db.NotificacionesUsuario.ToListAsync();
            avisos.Should().ContainSingle().Which.UsuarioDestinatarioId.Should().Be(personaId);
            avisos[0].Mensaje.Should().NotContain(conversacion.Asunto);
            (await scope.ServiceProvider.GetRequiredService<IContextoOperativoConversacionService>()
                .ResolverAsync(propietario.Id, null, null, CancellationToken.None)).Should().BeNull();
        }
        using (AmbitoTenantExplicito.Establecer(propietario.Id))
        using (var scope = arnes.Servicios.CreateScope())
            (await scope.ServiceProvider.GetRequiredService<CaeManagerDbContext>().Conversaciones.SingleAsync())
                .AvisoCriticaPendienteId.Should().BeNull();
    }

    /// <summary>
    /// Otra persona cambia el Cliente empresarial de la conversación cuando el proceso de fondo ya la ha cargado y ha resuelto
    /// su Operador CAE. El anterior no conserva ningún aviso, y el ciclo siguiente avisa solo al que la lleva.
    /// </summary>
    [Fact]
    public async Task Si_la_conversacion_se_reasigna_mientras_se_avisa_solo_queda_el_aviso_del_Operador_CAE_que_la_lleva()
    {
        ArnesDeArranqueRuntime? enUso = null;
        var propietario = new Tenant("Propietario de la conversación");
        var anterior = new Tenant("Operador CAE anterior");
        var nuevo = new Tenant("Operador CAE nuevo");
        var clienteAnterior = Empresa.CrearComoCliente("Cliente empresarial anterior", "B12345674", false, null, null);
        var clienteNuevo = Empresa.CrearComoCliente("Cliente empresarial nuevo", "B10380202", false, null, null);
        var conversacion = new Conversacion("Asunto", clienteAnterior.Id);
        conversacion.CambiarPrioridad(PrioridadConversacion.Critica);
        var eventoId = conversacion.AvisoCriticaPendienteId;
        var directorio = new DirectorioQueReasigna(async () =>
        {
            using var ambito = AmbitoTenantExplicito.Establecer(propietario.Id);
            using var otro = enUso!.Servicios.CreateScope();
            var db = otro.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
            (await db.Conversaciones.SingleAsync()).AsignarCliente(clienteNuevo.Id);
            await db.SaveChangesAsync();
        });
        await using var arnes = await ArnesDeArranqueRuntime.CrearAsync(false, serviciosAdicionales: servicios =>
        {
            servicios.AddSingleton<IDirectorioUsuariosService>(directorio);
            servicios.AddScoped<IUnitOfWork>(sp => sp.GetRequiredService<CaeManagerDbContext>());
            servicios.AddScoped<INotificacionUsuarioRepository, NotificacionUsuarioRepository>();
            servicios.AddScoped<ITransaccionDeComando, TransaccionDeComando>();
            servicios.AddScoped<IContextoOperativoConversacionService, ContextoOperativoConversacionService>();
        });
        enUso = arnes;
        var ahora = DateTime.UtcNow;
        var tenantAmbiental = new TenantAmbiental();
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(arnes.CadenaPropietario, pg => pg.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"))
            .AddInterceptors(new TenantSelladoInterceptor(tenantAmbiental)).Options;
        await using (var siembra = new CaeManagerDbContext(opciones, new EphemeralDataProtectionProvider(), tenantAmbiental))
        {
            siembra.Tenants.AddRange(propietario, anterior, nuevo);
            await siembra.SaveChangesAsync();
            using (AmbitoTenantExplicito.Establecer(propietario.Id))
            {
                siembra.Empresas.AddRange(clienteAnterior, clienteNuevo);
                await siembra.SaveChangesAsync();
                OperacionExternaAmparada.Agregar(siembra, AsignacionOperacion.Externa(propietario.Id, anterior.Id,
                    ServicioCae.Outbound, AmbitoAsignacion.DeRelacionCliente(clienteAnterior.Id), ahora.AddDays(-1), null, ahora));
                OperacionExternaAmparada.Agregar(siembra, AsignacionOperacion.Externa(propietario.Id, nuevo.Id,
                    ServicioCae.Outbound, AmbitoAsignacion.DeRelacionCliente(clienteNuevo.Id), ahora.AddDays(-1), null, ahora));
                siembra.Conversaciones.Add(conversacion);
                await siembra.SaveChangesAsync();
            }
        }

        using var actor = AmbitoActorAuditoria.EstablecerSistema();
        var reloj = new RelojQueSeAdelanta();
        var job = new AvisosConversacionesCriticasHostedService(arnes.Servicios.GetRequiredService<IServiceScopeFactory>(),
            new LiderSiempre(), reloj, new AlertaOperativaInerte(),
            NullLogger<AvisosConversacionesCriticasHostedService>.Instance);

        await job.ProcesarAsync(CancellationToken.None);

        directorio.Consultados.Should().Equal([anterior.Id], "control: el aviso iba al Operador CAE anterior");
        (await AvisosAsync(anterior.Id)).Should().Be(0);
        (await AvisosAsync(nuevo.Id)).Should().Be(0);
        (await PendienteAsync()).Should().Be(eventoId);

        // El ciclo siguiente, un minuto después: es cuando toca el primer reintento.
        reloj.Adelanto = TimeSpan.FromMinutes(1);
        await job.ProcesarAsync(CancellationToken.None);

        (await AvisosAsync(anterior.Id)).Should().Be(0);
        (await AvisosAsync(nuevo.Id)).Should().Be(1);
        (await PendienteAsync()).Should().BeNull();

        async Task<int> AvisosAsync(Guid tenantId)
        {
            using var ambito = AmbitoTenantExplicito.Establecer(tenantId);
            using var scope = arnes.Servicios.CreateScope();
            return await scope.ServiceProvider.GetRequiredService<CaeManagerDbContext>().NotificacionesUsuario.CountAsync();
        }

        async Task<Guid?> PendienteAsync()
        {
            using var ambito = AmbitoTenantExplicito.Establecer(propietario.Id);
            using var scope = arnes.Servicios.CreateScope();
            return (await scope.ServiceProvider.GetRequiredService<CaeManagerDbContext>().Conversaciones.SingleAsync()).AvisoCriticaPendienteId;
        }
    }

    /// <summary>Un Coordinador CAE por Operador CAE; la primera consulta reasigna la conversación.</summary>
    private sealed class DirectorioQueReasigna(Func<Task> reasignar) : IDirectorioUsuariosService
    {
        public List<Guid> Consultados { get; } = [];

        public async Task<IReadOnlyList<Guid>> ObtenerCuentasActivasConRolAsync(Guid tenantId, string rol, CancellationToken cancellationToken = default)
        {
            if (rol != "CoordinadorCae") return [];
            Consultados.Add(tenantId);
            if (Consultados.Count == 1) await reasignar();
            return [Guid.NewGuid()];
        }
        public Task<bool> EsVisibleEnTenantActualAsync(Guid usuarioId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyDictionary<Guid, string>> ObtenerNombresVisiblesAsync(IReadOnlyCollection<Guid> usuarioIds, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Guid?> ObtenerTenantDeUsuarioAsync(Guid usuarioId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> EsCuentaActivaConRolAsync(Guid usuarioId, Guid tenantId, string rol, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class RelojQueSeAdelanta : TimeProvider
    {
        public TimeSpan Adelanto { get; set; }
        public override DateTimeOffset GetUtcNow() => System.GetUtcNow() + Adelanto;
    }

    private sealed class TenantAmbiental : ITenantActual
    {
        public Guid? TenantId => AmbitoTenantExplicito.TenantIdActual;
    }

    private sealed class LiderSiempre : IEleccionLiderService
    {
        public async Task<bool> IntentarEjecutarComoLiderAsync(string clave, Func<CancellationToken, Task> trabajo, CancellationToken cancellationToken)
        {
            await trabajo(cancellationToken);
            return true;
        }
    }

    private sealed class DirectorioDePrueba(Guid personaId) : IDirectorioUsuariosService
    {
        public Task<IReadOnlyList<Guid>> ObtenerCuentasActivasConRolAsync(Guid tenantId, string rol, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<Guid>>(rol == "CoordinadorCae" ? [personaId] : rol == "GestorCae" ? [Guid.NewGuid()] : []);
        public Task<bool> EsVisibleEnTenantActualAsync(Guid usuarioId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyDictionary<Guid, string>> ObtenerNombresVisiblesAsync(IReadOnlyCollection<Guid> usuarioIds, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Guid?> ObtenerTenantDeUsuarioAsync(Guid usuarioId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> EsCuentaActivaConRolAsync(Guid usuarioId, Guid tenantId, string rol, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
