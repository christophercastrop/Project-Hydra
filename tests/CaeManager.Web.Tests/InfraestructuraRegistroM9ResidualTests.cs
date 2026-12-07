using System.Data.Common;
using System.Reflection;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones.Eventos;
using CaeManager.Application.Tenants;
using CaeManager.Domain.ApiKeys;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.Auditing;
using CaeManager.Infrastructure.Autenticacion;
using CaeManager.Infrastructure.Coordinacion;
using CaeManager.Infrastructure.Firmas;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Plataforma;
using CaeManager.Infrastructure.Proyectos;
using CaeManager.Infrastructure.Retencion;
using CaeManager.Web.Tests.Email;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.Internal;
using Microsoft.Extensions.Options;
using Npgsql;
using PdfSharp.Pdf.IO;
using StackExchange.Redis;

namespace CaeManager.Web.Tests;

public sealed class InfraestructuraRegistroM9ResidualTests
{
    private const string Correo = "persona@ejemplo.test";

    [Fact]
    public async Task Particiones_registra_el_fallo_de_configuracion_antes_de_abrir_la_conexion()
    {
        var registro = new RegistroQueCapturaTodo<ParticionesEventosHostedService>();
        using var servicio = new ParticionesEventosHostedService(
            new ConfigurationBuilder().Build(), new HostingEnvironment { EnvironmentName = Correo }, registro);

        await EjecutarHastaElPrimerRegistroAsync(servicio, registro);

        registro.DebeRegistrarDiagnostico("Falló la creación de las particiones mensuales futuras de la auditoría",
            nameof(InvalidOperationException));
    }

    [Fact]
    public async Task Purga_de_auditoria_registra_el_fallo_de_la_eleccion_de_lider()
    {
        var registro = new RegistroQueCapturaTodo<PurgaRegistrosCaducadosHostedService>();
        using var servicios = new ServiceCollection().BuildServiceProvider();
        using var servicio = new PurgaRegistrosCaducadosHostedService(
            servicios.GetRequiredService<IServiceScopeFactory>(), new LiderQueFalla(), registro);

        await EjecutarHastaElPrimerRegistroAsync(servicio, registro);

        registro.DebeRegistrarDiagnostico("Falló la purga de registros de auditoría fuera de retención", nameof(IOException));
    }

    [Fact]
    public async Task Cierre_de_eventos_registra_el_fallo_del_ciclo()
    {
        var registro = new RegistroQueCapturaTodo<CierreEventosTerminadosHostedService>();
        using var servicios = new ServiceCollection().BuildServiceProvider();
        using var servicio = new CierreEventosTerminadosHostedService(
            servicios.GetRequiredService<IServiceScopeFactory>(), new LiderQueFalla(), registro);

        await EjecutarHastaElPrimerRegistroAsync(servicio, registro);

        registro.DebeRegistrarDiagnostico("Falló un ciclo de cierre de eventos terminados", nameof(IOException));
    }

    [Fact]
    public async Task Cierre_de_eventos_registra_el_fallo_de_cada_Tenant_propietario_y_continua()
    {
        await using var contexto = await ClienteActivoEndpointsAutorizacionTests.CrearContexto();
        var primero = new Tenant("Primer Tenant propietario");
        var segundo = new Tenant("Segundo Tenant propietario");
        contexto.AddRange(primero, segundo);
        await contexto.SaveChangesAsync();
        using var servicios = new ServiceCollection()
            .AddSingleton<ITenantsQueryContext>(contexto)
            .AddScoped<CaeManagerDbContext>(_ => throw new IOException(Correo))
            .BuildServiceProvider();
        var registro = new RegistroQueCapturaTodo<CierreEventosTerminadosHostedService>();
        using var servicio = new CierreEventosTerminadosHostedService(
            servicios.GetRequiredService<IServiceScopeFactory>(), new LiderQueFalla(), registro);

        await servicio.ProcesarAsync(CancellationToken.None);

        registro.Entradas.Should().HaveCount(2);
        foreach (var tenant in new[] { primero, segundo })
            registro.DebeRegistrarDiagnostico($"Falló el cierre de eventos terminados del Tenant propietario {tenant.Id}",
                nameof(IOException), $"TenantId={tenant.Id}");
    }

    [Fact]
    public async Task La_clave_de_integracion_vigente_recibe_su_token_si_falla_el_registro_de_uso()
    {
        const string presentadaEnPrueba = "talveg_int_ab12-solo-prueba";
        var clave = new ClaveIntegracionTenant("ERP", "ERP", "talveg_int_ab12",
            CabeceraClaveApi.HashDeClave(presentadaEnPrueba), [AlcancesIntegracion.ClientesLeer],
            DateTime.UtcNow.AddDays(1), Guid.NewGuid());
        var repositorio = new ClavesEnMemoria(clave, Guid.NewGuid());
        var registro = new RegistroQueCapturaTodo<EmisorTokenClaveIntegracion>();
        var emisor = new EmisorTokenClaveIntegracion(
            repositorio, new GuardadoQueFalla(), new EphemeralDataProtectionProvider(), registro);

        var token = await emisor.EmitirAsync(new CredencialesClaveIntegracion(clave.Id, presentadaEnPrueba));

        token.Should().NotBeNullOrWhiteSpace();
        registro.DebeRegistrarDiagnostico("No se pudo registrar el último uso de la Clave de Integración",
            nameof(IOException), $"ClaveId={clave.Id}");
    }

    [Fact]
    public async Task El_notificador_registra_el_fallo_de_un_suscriptor_y_entrega_el_aviso_al_siguiente()
    {
        var tenantBeneficiario = Guid.NewGuid();
        var registro = new RegistroQueCapturaTodo<NotificadorMensajesTiempoReal>();
        var notificador = new NotificadorMensajesTiempoReal(registro);
        var recibidos = new List<MensajeWhatsAppRecibidoEvent>();
        using var roto = notificador.Suscribir(tenantBeneficiario, _ => throw new IOException(Correo));
        using var sano = notificador.Suscribir(tenantBeneficiario, aviso =>
        {
            recibidos.Add(aviso);
            return Task.CompletedTask;
        });
        var mensaje = new MensajeWhatsAppRecibidoEvent(tenantBeneficiario, Guid.NewGuid());

        await notificador.PublicarAsync(mensaje);

        recibidos.Should().Equal(mensaje);
        registro.DebeRegistrarDiagnostico("Un suscriptor de tiempo real falló al recibir el aviso", nameof(IOException));
    }

    [Fact]
    public async Task El_backplane_registra_el_fallo_del_analizador_de_configuracion_sin_la_cadena()
    {
        var registro = new RegistroQueCapturaTodo<VerificacionSignalRRedisHostedService>();
        var cadena = $"{Correo}=1";
        Action analizar = () => ConfigurationOptions.Parse(cadena);
        analizar.Should().Throw<ArgumentException>().WithMessage($"*{Correo}*");
        var servicio = new VerificacionSignalRRedisHostedService(
            Options.Create(new SignalRRedisOptions { Activo = true, CadenaConexion = cadena }), registro);

        await servicio.StartAsync(CancellationToken.None);

        registro.DebeRegistrarDiagnostico("Backplane de SignalR: SignalR:Redis está activado pero no se pudo conectar",
            nameof(ArgumentException));
    }

    [Fact]
    public async Task El_verificador_registra_el_PDF_ilegible_sin_el_texto_del_analizador()
    {
        var bytes = Encoding.ASCII.GetBytes($"%PDF-1.7\nstartxref\n({Correo})\n%%EOF\n");
        Action abrir = () =>
        {
            using var entrada = new MemoryStream(bytes);
            using var pdf = PdfReader.Open(entrada, PdfDocumentOpenMode.Import);
        };
        abrir.Should().Throw<PdfReaderException>().WithMessage($"*{Correo}*");
        var registro = new RegistroQueCapturaTodo<VerificadorFirmaPdfService>();
        var verificador = new VerificadorFirmaPdfService(new AlmacenConfianzaFirmas(new X509Certificate2Collection()), registro);

        var resultado = await verificador.VerificarAsync(bytes);

        resultado.Error.Codigo.Should().Be("VerificadorFirmaPdf.ArchivoInvalido");
        registro.DebeRegistrarDiagnostico("No se pudo leer el PDF para verificar firmas",
            nameof(PdfReaderException), $"Bytes={bytes.Length}");
    }

    [Fact]
    public async Task La_lectura_de_Sesion_Privilegiada_falla_en_cerrado_y_registra_la_denegacion_depurada()
    {
        await using var conexion = new SqliteConnection("Data Source=:memory:");
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>().UseSqlite(conexion)
            .AddInterceptors(new ComandoDeLecturaDenegado()).Options;
        await using var contexto = new CaeManagerDbContext(
            opciones, new EphemeralDataProtectionProvider(), new TenantActualAmbiental());
        var registro = new RegistroQueCapturaTodo<RegistroLecturaSesionPrivilegiada>();
        var servicio = new RegistroLecturaSesionPrivilegiada(contexto, registro);
        var sesion = Guid.NewGuid();
        const string operacion = "ListarAuditoria";

        (await servicio.RegistrarAsync(sesion, operacion)).Should().BeFalse();

        registro.DebeRegistrarDiagnostico($"No se pudo registrar la lectura {operacion}",
            "PostgresException (SqlState: 42501)", $"Operacion={operacion}", $"SesionId={sesion}");
    }

    [Fact]
    public async Task El_sellado_registra_los_fallos_de_restauracion_y_de_descarte_de_conexion()
    {
        using var conexion = new ConexionQueFallaAlCerrar();
        await conexion.OpenAsync();
        conexion.CreateFunction<string, long, string>("current_setting", (_, _) => "previo");
        conexion.CreateFunction<string, string, long, string>("set_config",
            (_, valor, _) => valor == "previo" ? throw new IOException(Correo) : valor);
        await using var contexto = new DbContext(new DbContextOptionsBuilder().UseSqlite(conexion).Options);
        var registro = new RegistroQueCapturaTodo<TenantSelladoInterceptor>();
        var interceptor = new TenantSelladoInterceptor(new TenantActualAmbiental(), log: registro);
        // Prepara un movimiento real del interceptor sin simular el protocolo de transacciones de PostgreSQL.
        const BindingFlags instanciaPrivada = BindingFlags.Instance | BindingFlags.NonPublic;
        var aplicar = typeof(TenantSelladoInterceptor).GetMethod("AplicarTenantDelLoteAsync", instanciaPrivada)!;
        var restaurar = typeof(TenantSelladoInterceptor).GetMethod("RestaurarAsync", instanciaPrivada)!;

        await (Task)aplicar.Invoke(interceptor, [contexto, conexion])!;
        await (Task)restaurar.Invoke(interceptor, [false])!;

        registro.DebeRegistrarDiagnostico("No se pudo devolver a la conexión el contexto de sesión anterior al lote",
            nameof(SqliteException));
        registro.DebeRegistrarDiagnostico("No se pudo cerrar la conexión física tras fallar la devolución del contexto",
            nameof(IOException));
    }

    private static async Task EjecutarHastaElPrimerRegistroAsync<T>(
        BackgroundService servicio, RegistroQueCapturaTodo<T> registro)
    {
        using var limite = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await servicio.StartAsync(limite.Token);
        try
        {
            while (registro.Entradas.Count == 0)
                await Task.Delay(20, limite.Token);
        }
        finally
        {
            await servicio.StopAsync(CancellationToken.None);
        }
    }

    private sealed class LiderQueFalla : IEleccionLiderService
    {
        public Task<bool> IntentarEjecutarComoLiderAsync(string clave, Func<CancellationToken, Task> trabajo,
            CancellationToken cancellationToken) => Task.FromException<bool>(new IOException(Correo));
    }

    private sealed class GuardadoQueFalla : IUnitOfWork
    {
        public Task<int> SaveChangesAsync(CancellationToken cancellationToken = default) =>
            Task.FromException<int>(new IOException(Correo));
    }

    private sealed class ClavesEnMemoria(ClaveIntegracionTenant clave, Guid tenantPropietarioId) : IClaveIntegracionTenantRepository
    {
        public Task<Guid?> ObtenerTenantPorHashAsync(string hashClave, CancellationToken cancellationToken = default) =>
            Task.FromResult<Guid?>(hashClave == clave.HashClave ? tenantPropietarioId : null);

        public Task<ClaveIntegracionTenant?> ObtenerPorHashAsync(string hashClave, CancellationToken cancellationToken = default) =>
            Task.FromResult<ClaveIntegracionTenant?>(hashClave == clave.HashClave ? clave : null);

        public Task<ClaveIntegracionTenant?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<bool> TenantAdmiteClaveAsync(Guid tenantPropietarioId, DateTime emitidaEnUtc,
            CancellationToken cancellationToken = default) => Task.FromResult(true);
    }

    private sealed class ComandoDeLecturaDenegado : DbCommandInterceptor
    {
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default) =>
            throw new PostgresException(Correo, "ERROR", "ERROR", PostgresErrorCodes.InsufficientPrivilege);
    }

    private sealed class ConexionQueFallaAlCerrar() : SqliteConnection("Data Source=:memory:")
    {
        public override Task CloseAsync() => Task.FromException(new IOException(Correo));
    }
}
