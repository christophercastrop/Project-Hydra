using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones;
using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Comunicaciones;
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
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace CaeManager.IntegrationTests.Comunicaciones;

/// <summary>
/// <b>La propuesta de recordatorio a los dos días laborables de espera de respuesta externa (decisión del 2026-10-17), tal
/// como corre en producción:</b> conectado como <c>cae_app_runtime</c>, con los interceptores reales de sesión RLS, sellado y
/// auditoría, y sin usuario. Mismo arnés que <see cref="CierreConversacionesResueltasBajoRlsTests"/>. Prueba que la tabla
/// nueva <c>PropuestasRecordatorioConversacion</c> existe con su RLS y su FK compuesta, que el proceso ve las filas de cada
/// Tenant propietario (también el suspendido), que no repite la propuesta de una espera y que descarta sola la que dejó de
/// aplicar. La siembra va como propietario de la base, porque no es lo que se mide.
/// </summary>
public class PropuestaRecordatoriosConversacionBajoRlsTests
{
    [Fact]
    public async Task Bajo_el_rol_de_runtime_propone_una_vez_por_espera_en_cada_Tenant_y_descarta_la_que_ya_no_aplica()
    {
        await using var arnes = await ArnesDeArranqueRuntime.CrearAsync(datosDePruebaActivos: false, serviciosAdicionales: ConPlazos);
        var ahora = DateTime.UtcNow;

        var tenantA = new Tenant("Tenant propietario con conversaciones en espera");
        var tenantSuspendido = new Tenant("Tenant propietario suspendido con una espera larga");
        tenantSuspendido.Suspender();

        Conversacion esperaLarga, esperaReciente, abiertaVieja, esperaDelSuspendido;
        await using (var propietarioBd = CrearContextoPropietario(arnes.CadenaPropietario, new TenantActualPorAmbito()))
        {
            propietarioBd.Tenants.AddRange(tenantA, tenantSuspendido);
            await propietarioBd.SaveChangesAsync();

            using (AmbitoTenantExplicito.Establecer(tenantA.Id))
            {
                esperaLarga = Sembrar("Esperando desde hace diez días", EstadoConversacion.EsperandoRespuestaExterna, ahora.AddDays(-10));
                esperaReciente = Sembrar("Esperando desde ayer", EstadoConversacion.EsperandoRespuestaExterna, ahora.AddDays(-1));
                abiertaVieja = Sembrar("Abierta desde hace semanas", EstadoConversacion.Abierta, ahora.AddDays(-30));
                propietarioBd.Conversaciones.AddRange(esperaLarga, esperaReciente, abiertaVieja);
                await propietarioBd.SaveChangesAsync();
            }

            using (AmbitoTenantExplicito.Establecer(tenantSuspendido.Id))
            {
                esperaDelSuspendido = Sembrar("Esperando desde hace doce días", EstadoConversacion.EsperandoRespuestaExterna, ahora.AddDays(-12));
                propietarioBd.Conversaciones.Add(esperaDelSuspendido);
                await propietarioBd.SaveChangesAsync();
            }
        }

        var job = new PropuestaRecordatoriosConversacionHostedService(
            arnes.Servicios.GetRequiredService<IServiceScopeFactory>(),
            new LiderSiempre(),
            _registro);

        await job.ProcesarAsync(ahora, CancellationToken.None);
        await job.ProcesarAsync(ahora.AddHours(1), CancellationToken.None);
        _registro.Errores.Should().BeEmpty("un fallo por Tenant se registra y se sigue; aquí no debe haber ninguno");

        await using (var verificacion = CrearContextoPropietario(arnes.CadenaPropietario, new TenantActualPorAmbito()))
        {
            var propuestas = await verificacion.PropuestasRecordatorioConversacion.IgnoreQueryFilters().AsNoTracking().ToListAsync();
            var deEsteTest = propuestas.Where(p => new[]
                { esperaLarga.Id, esperaReciente.Id, abiertaVieja.Id, esperaDelSuspendido.Id }
                .Contains(p.ConversacionId)).ToList();

            deEsteTest.Select(p => p.ConversacionId).Should().BeEquivalentTo([esperaLarga.Id, esperaDelSuspendido.Id],
                "solo las esperas de correo de más de dos días laborables; el segundo pase no repite la propuesta de la misma espera");
            deEsteTest.Should().OnlyContain(p => p.Estado == EstadoPropuestaRecordatorio.Pendiente, "se propone; nada se envía solo");
            deEsteTest.Single(p => p.ConversacionId == esperaLarga.Id).TenantId.Should().Be(tenantA.Id,
                "la propuesta vive en el Tenant propietario de la conversación");
            deEsteTest.Single(p => p.ConversacionId == esperaDelSuspendido.Id).TenantId.Should().Be(tenantSuspendido.Id);

            var idPropuesta = deEsteTest.Single(p => p.ConversacionId == esperaLarga.Id).Id;
            (await verificacion.RegistrosAuditoria.IgnoreQueryFilters().AsNoTracking()
                    .AnyAsync(r => r.EntidadId == idPropuesta && r.TipoActor == TipoActorAuditoria.Sistema))
                .Should().BeTrue("la propuesta queda auditada como acción del Sistema, sin persona detrás");
        }

        // Llega la respuesta externa: la conversación se reabre y la propuesta Pendiente se descarta sola en el pase siguiente.
        using (AmbitoTenantExplicito.Establecer(tenantA.Id))
        {
            using var ambito = arnes.Servicios.CreateScope();
            var runtime = ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
            var cargada = (await new ConversacionRepository(runtime).ObtenerPorIdAsync(esperaLarga.Id))!;
            cargada.AgregarMensaje(DireccionMensaje.Entrante, CanalConversacion.Correo, "empresa@contraparte.es",
                "<p>Ya lo tenéis.</p>", ahora.AddHours(1));
            await runtime.SaveChangesAsync();
        }

        await job.ProcesarAsync(ahora.AddHours(2), CancellationToken.None);

        await using var final = CrearContextoPropietario(arnes.CadenaPropietario, new TenantActualPorAmbito());
        (await final.PropuestasRecordatorioConversacion.IgnoreQueryFilters().AsNoTracking()
                .SingleAsync(p => p.ConversacionId == esperaLarga.Id))
            .Estado.Should().Be(EstadoPropuestaRecordatorio.Descartada, "la espera terminó al llegar la respuesta");
        (await final.PropuestasRecordatorioConversacion.IgnoreQueryFilters().AsNoTracking()
                .SingleAsync(p => p.ConversacionId == esperaDelSuspendido.Id))
            .Estado.Should().Be(EstadoPropuestaRecordatorio.Pendiente, "la otra espera sigue igual");
    }

    /// <summary>
    /// Con buzón conectado, el envío sale como respuesta al último entrante de correo. Un hilo que abrió el Gestor CAE y cuyo
    /// único entrante con id externo es de una conversación de WhatsApp vinculada no tiene a qué responder: proponer allí deja
    /// una tarjeta imposible de aprobar. El mismo hilo con un entrante de correo sí se propone.
    /// </summary>
    [Fact]
    public async Task Con_buzon_conectado_solo_propone_si_hay_un_entrante_de_correo_al_que_responder()
    {
        await using var arnes = await ArnesDeArranqueRuntime.CrearAsync(datosDePruebaActivos: false, serviciosAdicionales: ConPlazos);
        var ahora = DateTime.UtcNow;
        var tenant = new Tenant("Tenant propietario con buzón conectado");
        Conversacion soloWhatsApp, conCorreo;
        await using (var propietarioBd = CrearContextoPropietario(arnes.CadenaPropietario, new TenantActualPorAmbito()))
        {
            propietarioBd.Tenants.Add(tenant);
            await propietarioBd.SaveChangesAsync();
            using (AmbitoTenantExplicito.Establecer(tenant.Id))
            {
                soloWhatsApp = SembrarConEntrante(CanalConversacion.WhatsApp, ahora.AddDays(-10));
                conCorreo = SembrarConEntrante(CanalConversacion.Correo, ahora.AddDays(-10));
                propietarioBd.Conversaciones.AddRange(soloWhatsApp, conCorreo);
                await propietarioBd.SaveChangesAsync();
            }
        }

        await new PropuestaRecordatoriosConversacionHostedService(
                arnes.Servicios.GetRequiredService<IServiceScopeFactory>(), new LiderSiempre(), _registro)
            .ProcesarAsync(ahora, CancellationToken.None);
        _registro.Errores.Should().BeEmpty();

        await using var verificacion = CrearContextoPropietario(arnes.CadenaPropietario, new TenantActualPorAmbito());
        (await verificacion.PropuestasRecordatorioConversacion.IgnoreQueryFilters().AsNoTracking()
                .Where(p => p.ConversacionId == soloWhatsApp.Id || p.ConversacionId == conCorreo.Id)
                .Select(p => p.ConversacionId).ToListAsync())
            .Should().Equal(conCorreo.Id);
    }

    /// <summary>Un hilo de correo con buzón conectado y un solo entrante, del canal indicado, anterior a la espera.</summary>
    private static Conversacion SembrarConEntrante(CanalConversacion canalDelEntrante, DateTime esperaDesdeUtc)
    {
        var conversacion = new Conversacion($"Hilo con un entrante de {canalDelEntrante}");
        conversacion.AsociarConexion(Guid.NewGuid(), $"hilo-{canalDelEntrante}");
        conversacion.AgregarMensaje(DireccionMensaje.Entrante, canalDelEntrante, "contacto", "<p>Hola</p>",
            esperaDesdeUtc.AddDays(-1), $"ext-{canalDelEntrante}");
        conversacion.CambiarEstado(EstadoConversacion.EsperandoRespuestaExterna, esperaDesdeUtc).EsExitoso.Should().BeTrue();
        return conversacion;
    }

    /// <summary>
    /// La FK compuesta (ConversacionId, TenantId) impide colgar una propuesta del Tenant A de una conversación del Tenant B,
    /// y la RLS no deja ver a un Tenant las propuestas de otro. Se exige el código de violación de FK (23503) y no una
    /// excepción cualquiera.
    /// </summary>
    [Fact]
    public async Task La_propuesta_no_cruza_Tenants_ni_por_la_FK_ni_por_la_RLS()
    {
        await using var arnes = await ArnesDeArranqueRuntime.CrearAsync(datosDePruebaActivos: false, serviciosAdicionales: ConPlazos);
        var ahora = DateTime.UtcNow;
        var tenantA = new Tenant("Tenant propietario A de la propuesta");
        var tenantB = new Tenant("Tenant propietario B ajeno");
        Conversacion espera;

        await using (var propietarioBd = CrearContextoPropietario(arnes.CadenaPropietario, new TenantActualPorAmbito()))
        {
            propietarioBd.Tenants.AddRange(tenantA, tenantB);
            await propietarioBd.SaveChangesAsync();
            using (AmbitoTenantExplicito.Establecer(tenantA.Id))
            {
                espera = Sembrar("Esperando respuesta", EstadoConversacion.EsperandoRespuestaExterna, ahora.AddDays(-10));
                propietarioBd.Conversaciones.Add(espera);
                await propietarioBd.SaveChangesAsync();
            }
        }

        await new PropuestaRecordatoriosConversacionHostedService(
                arnes.Servicios.GetRequiredService<IServiceScopeFactory>(), new LiderSiempre(),
                _registro)
            .ProcesarAsync(ahora, CancellationToken.None);
        _registro.Errores.Should().BeEmpty();

        using (AmbitoTenantExplicito.Establecer(tenantB.Id))
        {
            using var ambito = arnes.Servicios.CreateScope();
            var runtimeB = ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
            (await runtimeB.PropuestasRecordatorioConversacion.IgnoreQueryFilters().AnyAsync(p => p.ConversacionId == espera.Id))
                .Should().BeFalse("la RLS no deja ver al Tenant B la propuesta del Tenant A, ni saltándose el filtro de EF");
        }

        await using var propietario = CrearContextoPropietario(arnes.CadenaPropietario, new TenantActualPorAmbito());
        var idPropuesta = await propietario.PropuestasRecordatorioConversacion.IgnoreQueryFilters()
            .Where(p => p.ConversacionId == espera.Id).Select(p => p.Id).SingleAsync();
        var excepcion = await Record.ExceptionAsync(() => propietario.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE \"PropuestasRecordatorioConversacion\" SET \"TenantId\" = {tenantB.Id} WHERE \"Id\" = {idPropuesta}"));
        excepcion.Should().BeOfType<Npgsql.PostgresException>()
            .Which.SqlState.Should().Be("23503", "la FK compuesta ata la propuesta al Tenant propietario de su conversación");
    }

    /// <summary>
    /// Si la conversación cambia entre la lectura y el guardado, no se guarda su propuesta ni su descarte; los de la otra
    /// conversación del mismo Tenant y los del otro Tenant sí, y el pase siguiente la recupera. Aquí se mide con el rol de
    /// runtime: comparar la versión es un UPDATE de <c>Conversaciones</c> que tiene que pasar la RLS. Los casos por tipo de
    /// cambio están en <c>RecordatoriosConLaVersionVistaTests</c>.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Lo_decidido_con_una_conversacion_que_ha_cambiado_no_se_guarda_y_el_resto_del_pase_si(bool descarte)
    {
        await using var arnes = await ArnesDeArranqueRuntime.CrearAsync(datosDePruebaActivos: false, serviciosAdicionales: ConPlazos);
        var ahora = DateTime.UtcNow;
        var tenant = new Tenant("Tenant propietario con una conversación que cambia");
        var otroTenant = new Tenant("Otro Tenant propietario");
        Conversacion[] delTenant = [EnEspera(), EnEspera()];
        var delOtro = EnEspera();
        await using (var propietarioBd = CrearContextoPropietario(arnes.CadenaPropietario, new TenantActualPorAmbito()))
        {
            propietarioBd.Tenants.AddRange(tenant, otroTenant);
            await propietarioBd.SaveChangesAsync();
            foreach (var (tenantId, conversaciones) in new[] { (tenant.Id, delTenant), (otroTenant.Id, new[] { delOtro }) })
            {
                using var _ = AmbitoTenantExplicito.Establecer(tenantId);
                propietarioBd.Conversaciones.AddRange(conversaciones);
                await propietarioBd.SaveChangesAsync();
            }
        }

        var ambitos = arnes.Servicios.GetRequiredService<IServiceScopeFactory>();
        if (descarte)
        {
            await PasarAsync(ambitos, ahora);
            foreach (var conversacion in delTenant)
                CambiarComoRuntime(tenant.Id, conversacion.Id, c => c.CambiarEstado(EstadoConversacion.Abierta).EsExitoso.Should().BeTrue());
            CambiarComoRuntime(otroTenant.Id, delOtro.Id, c => c.CambiarEstado(EstadoConversacion.Abierta).EsExitoso.Should().BeTrue());
        }

        Guid? cambiada = null;
        await PasarAsync(new AmbitosConAvisoAlGuardar(ambitos, contexto =>
        {
            var conversacionId = contexto.ChangeTracker.Entries<PropuestaRecordatorioConversacion>()
                .First(e => e.State is EntityState.Added or EntityState.Modified).Entity.ConversacionId;
            if (cambiada is not null || delTenant.All(c => c.Id != conversacionId))
                return;
            cambiada = conversacionId;
            CambiarComoRuntime(tenant.Id, conversacionId, c => c.CambiarPrioridad(PrioridadConversacion.Urgente));
        }), ahora.AddHours(1));

        cambiada.Should().NotBeNull("control: el cambio ocurre entre la lectura y el guardado");
        var otra = delTenant.Single(c => c.Id != cambiada).Id;
        var guardado = descarte ? EstadoPropuestaRecordatorio.Descartada : EstadoPropuestaRecordatorio.Pendiente;
        var trasElChoque = new Dictionary<Guid, EstadoPropuestaRecordatorio> { [otra] = guardado, [delOtro.Id] = guardado };
        if (descarte)
            trasElChoque[cambiada!.Value] = EstadoPropuestaRecordatorio.Pendiente;
        (await PropuestasAsync()).Should().BeEquivalentTo(trasElChoque);

        await PasarAsync(ambitos, ahora.AddHours(2));

        trasElChoque[cambiada!.Value] = guardado;
        (await PropuestasAsync()).Should().BeEquivalentTo(trasElChoque, "el pase siguiente la vuelve a evaluar");
        _registro.Errores.Should().BeEmpty("un choque no es un fallo del Tenant");

        Conversacion EnEspera() => Sembrar("Esperando desde hace diez días", EstadoConversacion.EsperandoRespuestaExterna, ahora.AddDays(-10));

        Task PasarAsync(IServiceScopeFactory fabrica, DateTime cuando) =>
            new PropuestaRecordatoriosConversacionHostedService(fabrica, new LiderSiempre(), _registro).ProcesarAsync(cuando, CancellationToken.None);

        void CambiarComoRuntime(Guid tenantId, Guid conversacionId, Action<Conversacion> cambio)
        {
            using var _ = AmbitoTenantExplicito.Establecer(tenantId);
            using var ambito = ambitos.CreateScope();
            var runtime = ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
            cambio(runtime.Conversaciones.Single(c => c.Id == conversacionId));
            runtime.SaveChanges().Should().BeGreaterThan(0);
        }

        async Task<Dictionary<Guid, EstadoPropuestaRecordatorio>> PropuestasAsync()
        {
            Guid[] ids = [.. delTenant.Select(c => c.Id), delOtro.Id];
            await using var lectura = CrearContextoPropietario(arnes.CadenaPropietario, new TenantActualPorAmbito());
            return await lectura.PropuestasRecordatorioConversacion.IgnoreQueryFilters().AsNoTracking()
                .Where(p => ids.Contains(p.ConversacionId))
                .ToDictionaryAsync(p => p.ConversacionId, p => p.Estado);
        }
    }

    /// <summary>Los ámbitos del arnés, con un aviso cada vez que su contexto empieza a guardar: después de leer y antes de escribir.</summary>
    private sealed class AmbitosConAvisoAlGuardar(IServiceScopeFactory reales, Action<CaeManagerDbContext> alGuardar) : IServiceScopeFactory
    {
        public IServiceScope CreateScope()
        {
            var ambito = reales.CreateScope();
            ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>().SavingChanges +=
                (contexto, _) => alGuardar((CaeManagerDbContext)contexto!);
            return ambito;
        }
    }

    /// <summary>Una conversación de triage (sin Cliente) llevada a <paramref name="estado"/> en el instante <paramref name="desdeUtc"/>.</summary>
    private static Conversacion Sembrar(string asunto, EstadoConversacion estado, DateTime desdeUtc)
    {
        var conversacion = new Conversacion(asunto);
        if (estado != EstadoConversacion.Abierta)
            conversacion.CambiarEstado(estado, desdeUtc).EsExitoso.Should().BeTrue();
        return conversacion;
    }

    private static CaeManagerDbContext CrearContextoPropietario(string cadenaPropietario, TenantActualPorAmbito tenantPorAmbito)
    {
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(cadenaPropietario, npgsql => npgsql.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"))
            .AddInterceptors(new TenantSelladoInterceptor(tenantPorAmbito))
            .Options;

        return new CaeManagerDbContext(opciones, new EphemeralDataProtectionProvider(), tenantPorAmbito);
    }

    private sealed class TenantActualPorAmbito : ITenantActual
    {
        public Guid? TenantId => AmbitoTenantExplicito.TenantIdActual;
    }

    private sealed class LiderSiempre : IEleccionLiderService
    {
        public async Task<bool> IntentarEjecutarComoLiderAsync(
            string clave, Func<CancellationToken, Task> trabajo, CancellationToken cancellationToken)
        {
            await trabajo(cancellationToken);
            return true;
        }
    }
    private readonly RegistroDeErrores _registro = new();

    /// <summary>El proceso registra el fallo de un Tenant y sigue: sin esto el test solo vería «no hay propuestas».</summary>
    private sealed class RegistroDeErrores : ILogger<PropuestaRecordatoriosConversacionHostedService>
    {
        public List<string> Errores { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= LogLevel.Error) Errores.Add(formatter(state, exception) + " " + exception);
        }
    }
    /// <summary>
    /// El arnés no registra el servicio de plazos ni el repositorio de conversaciones (en producción lo hace
    /// InfrastructureServiceCollectionExtensions). Aquí el
    /// Operador CAE no se resuelve y el proceso cae al calendario por defecto, que es justo la rama que cubre este test;
    /// la resolución del Operador CAE la prueban los tests del SLA.
    /// </summary>
    private static void ConPlazos(IServiceCollection servicios)
    {
        servicios.AddScoped<IConversacionRepository, ConversacionRepository>();
        servicios.AddScoped<IContextoOperativoConversacionService, ContextoOperativoSinOperador>();
        servicios.AddSingleton(Options.Create(new CalendariosOperadorCaeOptions()));
        servicios.AddScoped<PlazosConversacionService>();
    }

    private sealed class ContextoOperativoSinOperador : IContextoOperativoConversacionService
    {
        public Task<OperacionDeConversacion?> ResolverAsync(Guid propietarioTenantId, Guid? clienteEmpresarialId, Guid? empresaId,
            CancellationToken cancellationToken) => Task.FromResult<OperacionDeConversacion?>(null);

        public Task AvisarCriticaAsync(OperacionDeConversacion operacion, Guid eventoId, CancellationToken cancellationToken) =>
            Task.CompletedTask;
    }
}
