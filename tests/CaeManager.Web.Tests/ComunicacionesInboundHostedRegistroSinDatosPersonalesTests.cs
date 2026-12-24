using System.Data;
using System.Data.Common;
using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones.LecturaVega;
using CaeManager.Application.Inbound.Caducidades;
using CaeManager.Application.Tenants;
using CaeManager.Application.Tests.Comercial;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.Comunicaciones;
using CaeManager.Infrastructure.Coordinacion;
using CaeManager.Infrastructure.Inbound.Caducidades;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Web.Tests.Email;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace CaeManager.Web.Tests;

public class ComunicacionesInboundHostedRegistroSinDatosPersonalesTests
{
    private const string CorreoPersonal = "persona@ejemplo.test";

    [Theory]
    [InlineData(true, "Falló el reintento de avisos de conversaciones Críticas.")]
    [InlineData(false, "No se pudieron reintentar los avisos del Tenant propietario {TenantId}.")]
    public async Task Avisos_de_conversaciones_criticas_conserva_el_diagnostico(bool falloDeCiclo, string textoFijo)
    {
        var registro = new RegistroQueCapturaTodo<AvisosConversacionesCriticasHostedService>();
        var tenant = new Tenant("Tenant propietario de prueba");
        using var servicios = CrearServicios(tenant).AddScoped<CaeManagerDbContext>(_ => throw ExcepcionConCorreo())
            .BuildServiceProvider();
        using var cancelacion = new CancellationTokenSource();
        using var servicio = new AvisosConversacionesCriticasHostedService(
            servicios.GetRequiredService<IServiceScopeFactory>(), new LiderDeUnCiclo(falloDeCiclo, cancelacion),
            TimeProvider.System, new AlertaOperativaInerte(), registro);

        await EjecutarUnCicloAsync(servicio, cancelacion.Token);

        ComprobarRegistro(registro, textoFijo, falloDeCiclo ? null : tenant.Id,
            falloDeCiclo ? LogLevel.Error : LogLevel.Warning);
    }

    [Fact]
    public async Task Un_aviso_pendiente_conserva_el_id_de_la_conversacion_y_el_diagnostico()
    {
        var registro = new RegistroQueCapturaTodo<AvisosConversacionesCriticasHostedService>();
        var tenant = new Tenant("Tenant propietario de prueba");
        var conversacionId = Guid.NewGuid();
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>().UseSqlite("Data Source=:memory:")
            .AddInterceptors(new ConversacionPendiente(conversacionId)).Options;
        var contextosAbiertos = 0;
        using var servicios = CrearServicios(tenant).AddScoped<CaeManagerDbContext>(_ =>
        {
            if (++contextosAbiertos == 2)
                throw ExcepcionConCorreo();
            return new CaeManagerDbContext(opciones, new EphemeralDataProtectionProvider(),
                new TenantActualAmbiental { TenantId = tenant.Id });
        }).BuildServiceProvider();
        using var cancelacion = new CancellationTokenSource();
        using var servicio = new AvisosConversacionesCriticasHostedService(
            servicios.GetRequiredService<IServiceScopeFactory>(), new LiderDeUnCiclo(false, cancelacion),
            TimeProvider.System, new AlertaOperativaInerte(), registro);

        await EjecutarUnCicloAsync(servicio, cancelacion.Token);

        contextosAbiertos.Should().Be(2);
        registro.DebeEstarLimpioDeDatosPersonales(CorreoPersonal);
        registro.Entradas.Should().ContainSingle(e => e.Nivel == LogLevel.Warning).Which.Contenido.Should()
            .Contain($"El aviso de la conversación {conversacionId} sigue pendiente.")
            .And.Contain($"ConversacionId={conversacionId}").And.Contain("Diagnostico=IOException");
    }

    [Theory]
    [InlineData(true, "Falló un ciclo de cierre de conversaciones resueltas.")]
    [InlineData(false, "Falló el cierre de conversaciones resueltas del Tenant propietario {TenantId}; se continúa con el resto.")]
    public async Task Cierre_de_conversaciones_resueltas_conserva_el_diagnostico(bool falloDeCiclo, string textoFijo)
    {
        var registro = new RegistroQueCapturaTodo<CierreConversacionesResueltasHostedService>();
        var tenant = new Tenant("Tenant propietario de prueba");
        using var servicios = CrearServicios(tenant).AddScoped<CaeManagerDbContext>(_ => throw ExcepcionConCorreo())
            .BuildServiceProvider();
        using var cancelacion = new CancellationTokenSource();
        using var servicio = new CierreConversacionesResueltasHostedService(
            servicios.GetRequiredService<IServiceScopeFactory>(), new LiderDeUnCiclo(falloDeCiclo, cancelacion), registro);

        await EjecutarUnCicloAsync(servicio, cancelacion.Token);

        ComprobarRegistro(registro, textoFijo, falloDeCiclo ? null : tenant.Id);
    }

    [Theory]
    [InlineData(true, "Falló un ciclo de la lectura por Vega de los adjuntos de entrada.")]
    [InlineData(false, "Falló la lectura por Vega de los adjuntos de entrada del tenant {TenantId}; se continúa con el resto.")]
    public async Task Lectura_Vega_conserva_el_diagnostico(bool falloDeCiclo, string textoFijo)
    {
        var registro = new RegistroQueCapturaTodo<LecturaVegaAdjuntosHostedService>();
        var tenant = new Tenant("Tenant propietario de prueba");
        using var servicios = CrearServicios(tenant).AddScoped<LecturaVegaAdjuntosEntrantesService>(_ => throw ExcepcionConCorreo())
            .BuildServiceProvider();
        using var cancelacion = new CancellationTokenSource();
        using var servicio = new LecturaVegaAdjuntosHostedService(
            servicios.GetRequiredService<IServiceScopeFactory>(), new LiderDeUnCiclo(falloDeCiclo, cancelacion),
            Options.Create(new LecturaVegaAdjuntoOptions { Activa = true, TopeDiarioPorTenant = 1 }),
            Options.Create(new ExtraccionDocumentoAdjuntoOptions { Activa = true }), registro);

        await EjecutarUnCicloAsync(servicio, cancelacion.Token);

        ComprobarRegistro(registro, textoFijo, falloDeCiclo ? null : tenant.Id);
    }

    [Theory]
    [InlineData(true, "Falló un ciclo de propuesta de recordatorios de conversación.")]
    [InlineData(false, "Falló la propuesta de recordatorios del Tenant propietario {TenantId}; se continúa con el resto.")]
    public async Task Propuesta_de_recordatorios_conserva_el_diagnostico(bool falloDeCiclo, string textoFijo)
    {
        var registro = new RegistroQueCapturaTodo<PropuestaRecordatoriosConversacionHostedService>();
        var tenant = new Tenant("Tenant propietario de prueba");
        using var servicios = CrearServicios(tenant).AddScoped<CaeManagerDbContext>(_ => throw ExcepcionConCorreo())
            .BuildServiceProvider();
        using var cancelacion = new CancellationTokenSource();
        using var servicio = new PropuestaRecordatoriosConversacionHostedService(
            servicios.GetRequiredService<IServiceScopeFactory>(), new LiderDeUnCiclo(falloDeCiclo, cancelacion), registro);

        await EjecutarUnCicloAsync(servicio, cancelacion.Token);

        ComprobarRegistro(registro, textoFijo, falloDeCiclo ? null : tenant.Id);
    }

    [Theory]
    [InlineData(true, "Falló un ciclo del servicio de caducidades de Inbound.")]
    [InlineData(false, "Falló el servicio de caducidades de Inbound del Tenant propietario {TenantId} (1 seguidos); se continúa con el resto y se reintenta pasada la espera.")]
    public async Task Caducidades_de_Inbound_conserva_el_diagnostico(bool falloDeCiclo, string textoFijo)
    {
        var registro = new RegistroQueCapturaTodo<CaducidadesInboundHostedService>();
        var tenant = new Tenant("Tenant propietario de prueba");
        using var servicios = CrearServicios(tenant).AddScoped<EmisorCaducidadesInbound>(_ => throw ExcepcionConCorreo())
            .BuildServiceProvider();
        using var cancelacion = new CancellationTokenSource();
        using var servicio = new CaducidadesInboundHostedService(
            servicios.GetRequiredService<IServiceScopeFactory>(), new LiderDeUnCiclo(falloDeCiclo, cancelacion),
            TimeProvider.System, registro);

        await EjecutarUnCicloAsync(servicio, cancelacion.Token);

        ComprobarRegistro(registro, textoFijo, falloDeCiclo ? null : tenant.Id);
    }

    private static void ComprobarRegistro<T>(
        RegistroQueCapturaTodo<T> registro, string textoFijo, Guid? tenantId, LogLevel nivel = LogLevel.Error)
    {
        registro.DebeEstarLimpioDeDatosPersonales(CorreoPersonal);
        var contenido = registro.Entradas.Should().ContainSingle(e => e.Nivel == nivel).Which.Contenido;
        contenido.Should().Contain(textoFijo.Replace("{TenantId}", tenantId?.ToString(), StringComparison.Ordinal))
            .And.Contain("Diagnostico=IOException").And.Contain(nameof(TimeoutException));
        if (tenantId is { } id)
            contenido.Should().Contain($"TenantId={id}");
    }

    private static IServiceCollection CrearServicios(Tenant tenant)
    {
        var consulta = new TenantsQueryContextFalso();
        consulta.ListaTenants.Add(tenant);
        return new ServiceCollection().AddSingleton<ITenantsQueryContext>(consulta);
    }

    private static async Task EjecutarUnCicloAsync(BackgroundService servicio, CancellationToken cancellationToken)
    {
        try
        {
            await servicio.StartAsync(cancellationToken);
            // El líder cancela en su finally. Si falla el ciclo, el servicio registra el error después.
            // La finalización de ExecuteTask indica que ya se han escrito todas las entradas. El límite solo evita un cuelgue.
            await servicio.ExecuteTask!.WaitAsync(TimeSpan.FromMinutes(5), CancellationToken.None);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // El líder detiene el servicio al terminar el ciclo, antes del siguiente intervalo.
        }

        cancellationToken.IsCancellationRequested.Should().BeTrue("el líder debe haber terminado el ciclo");
    }

    private static IOException ExcepcionConCorreo() => new(CorreoPersonal, new TimeoutException(CorreoPersonal));

    private sealed class LiderDeUnCiclo(bool falloDeCiclo, CancellationTokenSource cancelacion) : IEleccionLiderService
    {
        public async Task<bool> IntentarEjecutarComoLiderAsync(
            string clave, Func<CancellationToken, Task> trabajo, CancellationToken cancellationToken)
        {
            try
            {
                if (falloDeCiclo)
                    throw ExcepcionConCorreo();
                await trabajo(cancellationToken);
                return true;
            }
            finally
            {
                await cancelacion.CancelAsync();
            }
        }
    }

    private sealed class ConversacionPendiente(Guid conversacionId) : DbCommandInterceptor
    {
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            // La primera consulta proyecta el ID y el evento; el siguiente ámbito falla al abrir el contexto.
            var filas = new DataTable();
            filas.Columns.Add("Id", typeof(Guid));
            filas.Columns.Add("EventoId", typeof(Guid));
            filas.Rows.Add(conversacionId, Guid.NewGuid());
            return ValueTask.FromResult(InterceptionResult<DbDataReader>.SuppressWithResult(filas.CreateDataReader()));
        }
    }
}
