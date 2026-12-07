using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones.Deteccion;
using CaeManager.Application.Integraciones;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Integraciones;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.Configuracion;
using CaeManager.Infrastructure.Coordinacion;
using CaeManager.Infrastructure.Integraciones;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Repositories;
using CaeManager.IntegrationTests.Arranque;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace CaeManager.IntegrationTests.Integraciones;

public class CompensacionWhatsAppBajoRlsTests
{
    public enum FalloFinal { Concurrencia, Integridad, Consulta, ConfirmacionIncierta }

    [Theory]
    [InlineData(FalloFinal.Concurrencia, true)]
    [InlineData(FalloFinal.Integridad, true)]
    [InlineData(FalloFinal.Consulta, false)]
    [InlineData(FalloFinal.ConfirmacionIncierta, false)]
    public async Task Ante_un_fallo_final_solo_borra_el_blob_huerfano_si_puede_confirmarlo(FalloFinal caso, bool borraHuerfano)
    {
        var propietario = new Tenant("Tenant propietario de la línea");
        var almacen = new AlmacenamientoFalso();
        var automatizaciones = new RegistroDeFallos();
        var whatsApp = new WhatsAppFalso();
        var deteccion = new DeteccionInactiva();
        Exception fallo = caso switch
        {
            FalloFinal.ConfirmacionIncierta => new TimeoutException("Resultado del guardado final incierto."),
            FalloFinal.Integridad => new DbUpdateException("Guardado final rechazado por integridad.",
                new PostgresException("Restricción de prueba.", "ERROR", "ERROR", PostgresErrorCodes.UniqueViolation)),
            _ => new DbUpdateConcurrencyException("Guardado final rechazado por concurrencia."),
        };
        await using var arnes = await ArnesDeArranqueRuntime.CrearAsync(datosDePruebaActivos: false, serviciosAdicionales: servicios =>
        {
            RegistrarConsulta(servicios, caso == FalloFinal.Consulta);
            servicios.AddSingleton<IFileStorageService>(almacen);
            servicios.AddSingleton<IWhatsAppCloudApiClient>(whatsApp);
            servicios.AddSingleton<IRegistroAutomatizacionesService>(automatizaciones);
            servicios.AddSingleton<IAlertaCriticaService>(deteccion);
            servicios.AddSingleton<IIntencionConversacionService>(deteccion);
            servicios.AddScoped<IUnitOfWork>(sp => new RechazoDelGuardadoFinal(sp.GetRequiredService<CaeManagerDbContext>(), fallo));
            servicios.AddScoped<IEventoWebhookRepository, EventoWebhookRepository>();
            servicios.AddScoped<IConexionIntegracionRepository, ConexionIntegracionRepository>();
            servicios.AddScoped<ILineaWhatsAppRepository, LineaWhatsAppRepository>();
            servicios.AddScoped<IConversacionRepository, ConversacionRepository>();
            servicios.AddScoped<IContactoWhatsAppRepository, ContactoWhatsAppRepository>();
            servicios.AddScoped<IEmpresaRepository, EmpresaRepository>();
            servicios.AddScoped<IngestaWebhookWhatsAppService>();
        });
        await CrearTenantsAsync(arnes, propietario);
        var evento = await CrearEventoAsync(arnes, propietario.Id);

        var ambitoFactory = arnes.Servicios.GetRequiredService<IServiceScopeFactory>();
        var lider = new LiderDeUnCiclo();
        using var servicio = new IngestaWebhookWhatsAppHostedService(ambitoFactory, lider,
            new SenalIngestaWhatsApp(), TimeProvider.System, NullLogger<IngestaWebhookWhatsAppHostedService>.Instance);
        await servicio.StartAsync(CancellationToken.None);
        try
        {
            await lider.CicloTerminado.Task.WaitAsync(TimeSpan.FromSeconds(30));
        }
        finally
        {
            await servicio.StopAsync(CancellationToken.None);
        }

        automatizaciones.Fallo.Should().Be(fallo.Message, "se alcanzó el guardado final y su error sobrevivió a la compensación");
        almacen.Subidas.Should().Equal("confirmado.pdf", "huerfano.pdf");
        whatsApp.Envios.Should().Be(1);
        using var coordenada = AmbitoTenantExplicito.Establecer(propietario.Id);
        await using var verificacion = ambitoFactory.CreateAsyncScope();
        var bd = verificacion.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        (await bd.EventosWebhook.Where(e => e.Id == evento.Id).Select(e => e.Estado).SingleAsync())
            .Should().Be(EstadoEventoWebhook.Procesando);
        (await bd.AdjuntosMensaje.Select(a => a.ArchivoUrl).ToListAsync()).Should().Equal("confirmado.pdf");
        almacen.Borradas.Should().Equal(borraHuerfano ? new[] { "huerfano.pdf" } : Array.Empty<string>());
    }

    [Fact]
    public async Task Un_usuario_de_otro_Tenant_propietario_no_compensa_archivos_ajenos()
    {
        var propietario = new Tenant("Tenant propietario de la línea");
        var otro = new Tenant("Tenant del usuario sin acceso a la línea");
        var almacen = new AlmacenamientoFalso();
        await using var arnes = await ArnesDeArranqueRuntime.CrearAsync(datosDePruebaActivos: false,
            tenantActualPersonalizado: new TenantActualDePrueba(otro.Id),
            currentUserServicePersonalizado: new CurrentUserServiceFalso(Guid.NewGuid(), tenantOrigenId: otro.Id),
            serviciosAdicionales: servicios =>
            {
                RegistrarConsulta(servicios);
                servicios.AddSingleton<IFileStorageService>(almacen);
            });
        await CrearTenantsAsync(arnes, propietario, otro);
        var evento = await CrearEventoAsync(arnes, propietario.Id);
        evento.MarcarProcesado();
        var ambitoFactory = arnes.Servicios.GetRequiredService<IServiceScopeFactory>();
        var rechazo = new DbUpdateConcurrencyException();
        string[] archivos = ["confirmado.pdf", "huerfano.pdf"];

        using (AmbitoTenantExplicito.Establecer(propietario.Id))
        {
            await using var ambito = ambitoFactory.CreateAsyncScope();
            var bd = ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
            var conversacion = Conversacion.CrearWhatsApp("+34600000002", evento.ConexionIntegracionId, null, null);
            var mensaje = conversacion.AgregarMensaje(DireccionMensaje.Entrante, CanalConversacion.WhatsApp, "+34600000002", "Documento");
            mensaje.AgregarAdjunto(archivos[0], "application/pdf", 1, archivos[0]);
            bd.Conversaciones.Add(conversacion);
            await bd.SaveChangesAsync();
        }

        await using (var ambitoAjeno = ambitoFactory.CreateAsyncScope())
        {
            var bd = ambitoAjeno.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
            (await bd.AdjuntosMensaje.AnyAsync()).Should().BeFalse("el usuario de otro Tenant propietario no ve el adjunto confirmado");
            await CompensacionBlobsHuerfanosIngesta.CompensarWhatsAppAsync(evento, archivos, rechazo, ambitoFactory, NullLogger.Instance);
        }
        almacen.Borradas.Should().BeEmpty();

        using (AmbitoTenantExplicito.Establecer(propietario.Id))
            await CompensacionBlobsHuerfanosIngesta.CompensarWhatsAppAsync(evento, archivos, rechazo, ambitoFactory, NullLogger.Instance);
        almacen.Borradas.Should().Equal("huerfano.pdf", "bajo la coordenada del Tenant propietario se conserva el adjunto confirmado y se elimina el huérfano");
    }

    private static void RegistrarConsulta(IServiceCollection servicios, bool fallar = false)
    {
        servicios.AddScoped<CompensacionBlobsHuerfanosIngesta.ConsultarClavesConfirmadas>(sp => fallar
            ? (_, _, _) => throw new TimeoutException("No se pudo leer la base de datos.")
            : sp.GetRequiredService<CaeManagerDbContext>().ObtenerClavesAdjuntosConfirmadosAsync);
    }

    private static async Task CrearTenantsAsync(ArnesDeArranqueRuntime arnes, params Tenant[] tenants)
    {
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>().UseNpgsql(arnes.CadenaPropietario).Options;
        await using var contexto = new CaeManagerDbContext(opciones, new EphemeralDataProtectionProvider(), new TenantActualAmbiental());
        contexto.Tenants.AddRange(tenants);
        await contexto.SaveChangesAsync();
    }

    private static async Task<EventoWebhook> CrearEventoAsync(ArnesDeArranqueRuntime arnes, Guid tenantPropietarioId)
    {
        using var coordenada = AmbitoTenantExplicito.Establecer(tenantPropietarioId);
        await using var ambito = arnes.Servicios.CreateAsyncScope();
        var bd = ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        var conexion = new ConexionIntegracion("+34600000001", "Línea de prueba", proveedor: ProveedorIntegracion.WhatsApp);
        var linea = new LineaWhatsApp(conexion.Id, "123", "456", "+34600000001", "token-de-prueba",
            ModoAsignacionLinea.PoolInbound, mensajeAutoTriage: "¿De qué empresa nos escribes?");
        var evento = new EventoWebhook(conexion.Id, "{}");
        bd.ConexionesIntegracion.Add(conexion);
        bd.LineasWhatsApp.Add(linea);
        bd.EventosWebhook.Add(evento);
        await bd.SaveChangesAsync();
        return evento;
    }

    private sealed class TenantActualDePrueba(Guid tenantUsuarioId) : ITenantActual
    {
        public Guid? TenantId => AmbitoTenantExplicito.TenantIdActual ?? tenantUsuarioId;
    }

    private sealed class RechazoDelGuardadoFinal(CaeManagerDbContext bd, Exception fallo) : IUnitOfWork
    {
        public Task<int> SaveChangesAsync(CancellationToken cancellationToken = default) =>
            bd.EventosWebhook.Local.Any(e => e.Estado == EstadoEventoWebhook.Completado)
                ? Task.FromException<int>(fallo)
                : bd.SaveChangesAsync(cancellationToken);
    }

    private sealed class LiderDeUnCiclo : IEleccionLiderService
    {
        public TaskCompletionSource CicloTerminado { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<bool> IntentarEjecutarComoLiderAsync(string clave, Func<CancellationToken, Task> trabajo, CancellationToken cancellationToken)
        {
            if (CicloTerminado.Task.IsCompleted) return false;
            try { await trabajo(cancellationToken); }
            finally { CicloTerminado.TrySetResult(); }
            return true;
        }
    }

    private sealed class RegistroDeFallos : IRegistroAutomatizacionesService
    {
        public string? Fallo { get; private set; }
        public Task<bool> EstaActivoAsync(string trabajoId, CancellationToken cancellationToken) => Task.FromResult(true);
        public Task RegistrarEjecucionAsync(string trabajoId, bool exitosa, CancellationToken cancellationToken,
            string? mensajeError = null, int? elementosEvaluados = null, int? elementosAfectados = null)
        {
            if (!exitosa) Fallo = mensajeError;
            return Task.CompletedTask;
        }
    }

    private sealed class DeteccionInactiva : IAlertaCriticaService, IIntencionConversacionService
    {
        public Task ProcesarAsync(Mensaje mensaje, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task ProcesarAsync(Conversacion conversacion, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class AlmacenamientoFalso : IFileStorageService
    {
        public List<string> Subidas { get; } = [];
        public List<string> Borradas { get; } = [];

        public Task<string> GuardarAsync(Stream contenido, string nombreArchivoOriginal, CancellationToken cancellationToken = default)
        {
            Subidas.Add(nombreArchivoOriginal);
            return Task.FromResult(nombreArchivoOriginal);
        }

        public Task EliminarAsync(string identificador, CancellationToken cancellationToken = default)
        {
            Borradas.Add(identificador);
            return Task.CompletedTask;
        }

        public Task<Stream> AbrirAsync(string identificador, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class WhatsAppFalso : IWhatsAppCloudApiClient
    {
        public int Envios { get; private set; }

        public NotificacionWhatsAppDto ExtraerNotificacion(string payloadJson, string phoneNumberId) => new(phoneNumberId,
            [Mensaje("wamid.1", "confirmado.pdf"), Mensaje("wamid.2", "huerfano.pdf")], []);

        private static MensajeEntranteWhatsAppDto Mensaje(string wamid, string archivo) =>
            new(wamid, "+34600000002", null, "document", null, wamid, archivo, "application/pdf", DateTime.UtcNow);

        public Task<Result<MediaDescargadoWhatsAppDto>> DescargarMediaAsync(string tokenAcceso, string mediaId, CancellationToken cancellationToken) =>
            Task.FromResult(Result.Exito(new MediaDescargadoWhatsAppDto([1], "application/pdf")));

        public Task<Result<string>> EnviarTextoAsync(string tokenAcceso, string phoneNumberId, string telefonoDestino, string texto,
            CancellationToken cancellationToken)
        {
            Envios++;
            return Task.FromResult(Result.Exito("wamid.respuesta"));
        }

        public IReadOnlyList<string> ExtraerPhoneNumberIds(string payloadJson) => throw new NotSupportedException();
        public IReadOnlyList<FragmentoWebhookWhatsAppDto> ParticionarPorPhoneNumberId(string payloadJson) => throw new NotSupportedException();
    }
}
