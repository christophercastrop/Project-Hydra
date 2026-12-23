using CaeManager.Domain.Integraciones;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Repositories;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CaeManager.IntegrationTests.Integraciones;

/// <summary>
/// Igual que <c>TrabajoAnalisisDocumentoRepositoryReclamoTests</c> pero para
/// la cola de <see cref="EventoWebhook"/> (auditoría de colas, 2026-08-30) —
/// mismo reclamo atómico con <c>FOR UPDATE SKIP LOCKED</c>, con el filtro por
/// proveedor añadido (cada consumidor, Microsoft 365 o WhatsApp, drena solo
/// su propia cola).
/// </summary>
public class EventoWebhookRepositoryReclamoTests : IAsyncLifetime
{
    private readonly string _cadenaConexion = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly Guid _tenantA = Guid.NewGuid();

    public async Task InitializeAsync()
    {
        await using var dbContext = CrearContexto(_tenantA);
        await dbContext.Database.MigrateAsync();
    }

    public async Task DisposeAsync() =>
        await BaseDatosPostgresDePruebas.EliminarAsync(_cadenaConexion);

    private CaeManagerDbContext CrearContexto(Guid? tenantId, bool conReintentos = true)
    {
        var tenantActual = new TenantActualAmbiental { TenantId = tenantId };
        var options = new DbContextOptionsBuilder<CaeManagerDbContext>()
            // EnableRetryOnFailure como en ConfiguracionDeContexto (producción)
            // — ver TrabajoAnalisisDocumentoRepositoryReclamoTests para el
            // porqué: sin esto el test no detecta que una transacción abierta
            // a mano revienta bajo NpgsqlRetryingExecutionStrategy.
            .UseNpgsql(_cadenaConexion, npgsql =>
            {
                npgsql.MigrationsAssembly("CaeManager.Migrations.PostgreSQL");
                if (conReintentos)
                    npgsql.EnableRetryOnFailure();
            })
            .AddInterceptors(new TenantSelladoInterceptor(tenantActual))
            .Options;

        return new CaeManagerDbContext(options, new EphemeralDataProtectionProvider(), tenantActual);
    }

    [Fact]
    public async Task ReclamarSiguientePendienteAsync_lo_marca_procesando_y_respeta_el_proveedor()
    {
        Guid conexionM365Id, conexionWhatsAppId;
        await using (var contexto = CrearContexto(_tenantA))
        {
            var conexionM365 = new ConexionIntegracion("buzon@ejemplo.com", "Buzón M365");
            var conexionWhatsApp = new ConexionIntegracion("+34600000000", "Línea WhatsApp", proveedor: ProveedorIntegracion.WhatsApp);
            contexto.ConexionesIntegracion.AddRange(conexionM365, conexionWhatsApp);
            await contexto.SaveChangesAsync();
            conexionM365Id = conexionM365.Id;
            conexionWhatsAppId = conexionWhatsApp.Id;

            new EventoWebhookRepository(contexto).Agregar(new EventoWebhook(conexionWhatsAppId, "{\"whatsapp\":true}"));
            await contexto.SaveChangesAsync();
        }

        await using var contextoM365 = CrearContexto(_tenantA);
        (await new EventoWebhookRepository(contextoM365).ReclamarSiguientePendienteAsync(ProveedorIntegracion.Microsoft365))
            .Should().BeNull("el único evento pendiente pertenece a la conexión de WhatsApp, no a Microsoft 365");

        await using var contextoWhatsApp = CrearContexto(_tenantA);
        var reclamado = await new EventoWebhookRepository(contextoWhatsApp).ReclamarSiguientePendienteAsync(ProveedorIntegracion.WhatsApp);

        reclamado.Should().NotBeNull();
        reclamado!.ConexionIntegracionId.Should().Be(conexionWhatsAppId);
        reclamado.Estado.Should().Be(EstadoEventoWebhook.Procesando);
    }

    [Fact]
    public async Task ReclamarSiguientePendienteAsync_no_reclama_uno_todavia_en_backoff()
    {
        await using (var contexto = CrearContexto(_tenantA))
        {
            var conexion = new ConexionIntegracion("buzon@ejemplo.com", "Buzón M365");
            contexto.ConexionesIntegracion.Add(conexion);
            await contexto.SaveChangesAsync();

            var evento = new EventoWebhook(conexion.Id, "{}");
            evento.RegistrarFallo("fallo transitorio simulado");
            new EventoWebhookRepository(contexto).Agregar(evento);
            await contexto.SaveChangesAsync();
        }

        await using var contexto2 = CrearContexto(_tenantA);
        var reclamado = await new EventoWebhookRepository(contexto2).ReclamarSiguientePendienteAsync(ProveedorIntegracion.Microsoft365);

        reclamado.Should().BeNull("SiguienteIntentoEnUtc todavía está en el futuro tras el backoff");
    }

    [Fact]
    public async Task RenovarReclamoAsync_guarda_un_plazo_nuevo_sin_gastar_un_intento()
    {
        var id = await SembrarReclamadoHaceUnRatoAsync();

        await using (var contexto = CrearContexto(_tenantA))
            (await new EventoWebhookRepository(contexto).RenovarReclamoAsync(id, intentosAlReclamar: 0))!.Id.Should().Be(id);

        await using var lectura = CrearContexto(_tenantA);
        var guardado = await lectura.EventosWebhook.SingleAsync(e => e.Id == id);
        guardado.Estado.Should().Be(EstadoEventoWebhook.Procesando);
        guardado.Intentos.Should().Be(0);
        guardado.IniciadoEnUtc.Should().BeAfter(DateTime.UtcNow.AddMinutes(-5), "antes llevaba diez minutos");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RenovarReclamoAsync_no_escribe_si_el_reclamo_ya_no_es_el_mismo(bool loReclamoOtro)
    {
        var id = await SembrarReclamadoHaceUnRatoAsync();
        await using (var otroProceso = CrearContexto(_tenantA))
        {
            var suyo = await otroProceso.EventosWebhook.SingleAsync(e => e.Id == id);
            if (loReclamoOtro)
                RecuperarYReclamar(suyo);
            else
                suyo.MarcarProcesado();
            await otroProceso.SaveChangesAsync();
        }

        var antes = await LeerAsync(id);
        await using (var contexto = CrearContexto(_tenantA))
            (await new EventoWebhookRepository(contexto).RenovarReclamoAsync(id, intentosAlReclamar: 0)).Should().BeNull();

        (await LeerAsync(id)).Should().Be(antes);
    }

    [Fact]
    public async Task RenovarReclamoAsync_espera_a_quien_lo_esta_recuperando_y_no_se_lo_quita()
    {
        var id = await SembrarReclamadoHaceUnRatoAsync();
        using var limite = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        // Sin reintentos: esta conexión abre la transacción a mano para tener la fila bloqueada desde fuera.
        await using var otroProceso = CrearContexto(_tenantA, conReintentos: false);
        await using var transaccion = await otroProceso.Database.BeginTransactionAsync(limite.Token);
        RecuperarYReclamar(await otroProceso.EventosWebhook.SingleAsync(e => e.Id == id, limite.Token));
        await otroProceso.SaveChangesAsync(limite.Token);
        var suConexion = await otroProceso.Database.SqlQuery<int>($"SELECT pg_backend_pid() AS \"Value\"").SingleAsync(limite.Token);

        await using var contexto = CrearContexto(_tenantA);
        var renovacion = new EventoWebhookRepository(contexto).RenovarReclamoAsync(id, intentosAlReclamar: 0, limite.Token);

        await using var observador = CrearContexto(_tenantA);
        while (!renovacion.IsCompleted && !await observador.Database.SqlQuery<bool>(
                   $"SELECT EXISTS (SELECT FROM pg_stat_activity WHERE datname = current_database() AND {suConexion} = ANY(pg_blocking_pids(pid))) AS \"Value\"")
                   .SingleAsync(limite.Token))
            await Task.Delay(20, limite.Token);
        renovacion.IsCompleted.Should().BeFalse("control: espera a que se suelte la fila");

        await transaccion.CommitAsync(limite.Token);

        (await renovacion).Should().BeNull("al soltarse la fila, el reclamo ya es de otro");
        (await LeerAsync(id)).Intentos.Should().Be(1);
    }

    private static void RecuperarYReclamar(EventoWebhook evento)
    {
        evento.RecuperarSiEstancado(TimeSpan.Zero, DateTime.UtcNow);
        evento.MarcarEnProceso();
    }

    private async Task<(EstadoEventoWebhook Estado, int Intentos, DateTime? IniciadoEnUtc)> LeerAsync(Guid id)
    {
        await using var lectura = CrearContexto(_tenantA);
        var evento = await lectura.EventosWebhook.SingleAsync(e => e.Id == id);
        return (evento.Estado, evento.Intentos, evento.IniciadoEnUtc);
    }

    private async Task<Guid> SembrarReclamadoHaceUnRatoAsync()
    {
        await using var contexto = CrearContexto(_tenantA);
        var conexion = new ConexionIntegracion("buzon@ejemplo.com", "Buzón M365");
        contexto.ConexionesIntegracion.Add(conexion);
        await contexto.SaveChangesAsync();

        var evento = new EventoWebhook(conexion.Id, "{}");
        evento.MarcarEnProceso();
        new EventoWebhookRepository(contexto).Agregar(evento);
        await contexto.SaveChangesAsync();
        await contexto.EventosWebhook.ExecuteUpdateAsync(s => s.SetProperty(e => e.IniciadoEnUtc, DateTime.UtcNow.AddMinutes(-10)));
        return evento.Id;
    }

    [Fact]
    public async Task ObtenerEstancadosAsync_devuelve_los_que_llevan_procesando_mas_del_umbral()
    {
        await using var contexto = CrearContexto(_tenantA);
        var conexion = new ConexionIntegracion("buzon@ejemplo.com", "Buzón M365");
        contexto.ConexionesIntegracion.Add(conexion);
        await contexto.SaveChangesAsync();

        var repositorio = new EventoWebhookRepository(contexto);

        var estancado = new EventoWebhook(conexion.Id, "{}");
        estancado.MarcarEnProceso();
        repositorio.Agregar(estancado);

        var pendiente = new EventoWebhook(conexion.Id, "{}");
        repositorio.Agregar(pendiente);

        await contexto.SaveChangesAsync();

        var estancados = await repositorio.ObtenerEstancadosAsync(ProveedorIntegracion.Microsoft365, TimeSpan.Zero);

        estancados.Should().ContainSingle().Which.Id.Should().Be(estancado.Id);
    }

    /// <summary>Auditoría módulo 6: candidatos a redacción — terminados, sin redactar todavía y recibidos antes del límite de retención.</summary>
    [Fact]
    public async Task ObtenerParaRedactarAsync_solo_devuelve_terminados_sin_redactar_y_fuera_de_retencion()
    {
        await using var contexto = CrearContexto(_tenantA);
        var conexion = new ConexionIntegracion("buzon@ejemplo.com", "Buzón M365");
        contexto.ConexionesIntegracion.Add(conexion);
        await contexto.SaveChangesAsync();

        var repositorio = new EventoWebhookRepository(contexto);

        var completadoViejo = new EventoWebhook(conexion.Id, "{\"caso\":\"completado-viejo\"}");
        completadoViejo.MarcarProcesado();
        repositorio.Agregar(completadoViejo);

        var descartadoViejo = new EventoWebhook(conexion.Id, "{}");
        for (var i = 0; i < EventoWebhook.MaximoIntentos; i++) descartadoViejo.RegistrarFallo("fallo persistente");
        repositorio.Agregar(descartadoViejo);

        var pendienteViejo = new EventoWebhook(conexion.Id, "{}"); // nunca se toca: no está en estado terminal
        repositorio.Agregar(pendienteViejo);

        var yaRedactado = new EventoWebhook(conexion.Id, "{}");
        yaRedactado.MarcarProcesado();
        yaRedactado.RedactarPayload();
        repositorio.Agregar(yaRedactado);

        await contexto.SaveChangesAsync();

        // FechaRecepcionUtc la fija el constructor a DateTime.UtcNow — se
        // retrocede a mano por SQL para simular "recibido hace tiempo" sin
        // depender de un reloj inyectable que la entidad no tiene.
        await contexto.Database.ExecuteSqlInterpolatedAsync(
            $"""UPDATE "EventosWebhook" SET "FechaRecepcionUtc" = {DateTime.UtcNow.AddDays(-30)} WHERE "Id" IN ({completadoViejo.Id}, {descartadoViejo.Id}, {pendienteViejo.Id}, {yaRedactado.Id})""");

        var candidatos = await repositorio.ObtenerParaRedactarAsync(DateTime.UtcNow.AddDays(-7), maximo: 100);

        candidatos.Select(e => e.Id).Should().BeEquivalentTo([completadoViejo.Id, descartadoViejo.Id]);
    }

    [Fact]
    public async Task ObtenerParaRedactarAsync_no_devuelve_uno_terminado_pero_dentro_del_plazo_de_retencion()
    {
        await using var contexto = CrearContexto(_tenantA);
        var conexion = new ConexionIntegracion("buzon@ejemplo.com", "Buzón M365");
        contexto.ConexionesIntegracion.Add(conexion);
        await contexto.SaveChangesAsync();

        var repositorio = new EventoWebhookRepository(contexto);
        var completadoReciente = new EventoWebhook(conexion.Id, "{}");
        completadoReciente.MarcarProcesado();
        repositorio.Agregar(completadoReciente);
        await contexto.SaveChangesAsync();

        var candidatos = await repositorio.ObtenerParaRedactarAsync(DateTime.UtcNow.AddDays(-7), maximo: 100);

        candidatos.Should().BeEmpty("FechaRecepcionUtc es de ahora mismo, todavía dentro del plazo de retención");
    }
}
