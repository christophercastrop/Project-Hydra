using System.Data.Common;
using CaeManager.Application.Common;
using CaeManager.Domain.Integraciones;
using CaeManager.Infrastructure.Auditing;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Repositories;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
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

    private CaeManagerDbContext CrearContexto(
        Guid? tenantId, bool conReintentos = true, string? cadenaConexion = null, params IInterceptor[] delante)
    {
        var tenantActual = new TenantActualAmbiental { TenantId = tenantId };
        var options = new DbContextOptionsBuilder<CaeManagerDbContext>()
            // EnableRetryOnFailure como en ConfiguracionDeContexto (producción)
            // — ver TrabajoAnalisisDocumentoRepositoryReclamoTests para el
            // porqué: sin esto el test no detecta que una transacción abierta
            // a mano revienta bajo NpgsqlRetryingExecutionStrategy.
            .UseNpgsql(cadenaConexion ?? _cadenaConexion, npgsql =>
            {
                npgsql.MigrationsAssembly("CaeManager.Migrations.PostgreSQL");
                if (conReintentos)
                    npgsql.EnableRetryOnFailure();
            })
            .AddInterceptors([.. delante, new TenantSelladoInterceptor(tenantActual)])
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

    /// <summary>
    /// El orden inverso: la recuperación ya tenía el evento por candidato cuando quien lo ingiere renueva su reclamo. Espera a
    /// que la renovación confirme y decide sobre el plazo nuevo, no sobre el que leyó al listarlo.
    /// </summary>
    [Fact]
    public async Task RecuperarEstancadoAsync_espera_a_quien_lo_esta_renovando_y_no_se_lo_quita()
    {
        var id = await SembrarReclamadoHaceUnRatoAsync();
        var umbral = TimeSpan.FromMinutes(5);
        using var limite = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var contexto = CrearContexto(_tenantA);
        var repositorio = new EventoWebhookRepository(contexto);
        (await repositorio.ObtenerIdsEstancadosAsync(ProveedorIntegracion.Microsoft365, umbral, maximo: 10, excluidos: [], limite.Token))
            .Should().Equal([id], "control: es candidato");

        var sinConfirmar = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var confirmar = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var quienLoIngiere = CrearContexto(_tenantA, delante: new AntesDeConfirmar(async () =>
        {
            sinConfirmar.TrySetResult();
            await confirmar.Task.WaitAsync(limite.Token);
        }));
        var renovacion = new EventoWebhookRepository(quienLoIngiere).RenovarReclamoAsync(id, intentosAlReclamar: 0, limite.Token);
        await sinConfirmar.Task.WaitAsync(limite.Token);

        var recuperacion = repositorio.RecuperarEstancadoAsync(id, umbral, cancellationToken: limite.Token);
        await using var observador = CrearContexto(_tenantA);
        while (!recuperacion.IsCompleted && !await observador.Database.SqlQuery<bool>(
                   $"SELECT EXISTS (SELECT FROM pg_stat_activity WHERE datname = current_database() AND cardinality(pg_blocking_pids(pid)) > 0) AS \"Value\"")
                   .SingleAsync(limite.Token))
            await Task.Delay(20, limite.Token);
        recuperacion.IsCompleted.Should().BeFalse("control: espera a que se suelte la fila");

        confirmar.SetResult();

        (await renovacion).Should().NotBeNull("control: el reclamo se renueva");
        (await recuperacion).Should().BeNull("al soltarse la fila, su plazo es nuevo");
        var guardado = await LeerAsync(id);
        guardado.Estado.Should().Be(EstadoEventoWebhook.Procesando);
        guardado.Intentos.Should().Be(0);
        guardado.IniciadoEnUtc.Should().BeAfter(DateTime.UtcNow.AddMinutes(-5), "conserva el plazo renovado; antes llevaba diez minutos");
    }

    [Fact]
    public async Task DevolverAPendienteAsync_lo_deja_reclamable_sin_gastar_un_intento()
    {
        var id = await SembrarReclamadoHaceUnRatoAsync();

        await using (var contexto = CrearContexto(_tenantA))
            (await new EventoWebhookRepository(contexto).DevolverAPendienteAsync(id, intentosAlReclamar: 0))!.Id.Should().Be(id);

        (await LeerAsync(id)).Should().Be((EstadoEventoWebhook.Pendiente, 0, null));
        await using var otro = CrearContexto(_tenantA);
        (await new EventoWebhookRepository(otro).ReclamarSiguientePendienteAsync(ProveedorIntegracion.Microsoft365))!.Id.Should().Be(id);
    }

    [Fact]
    public async Task DevolverAPendienteAsync_no_toca_el_reclamo_de_otro()
    {
        var id = await SembrarReclamadoHaceUnRatoAsync();
        await using (var otroProceso = CrearContexto(_tenantA))
        {
            RecuperarYReclamar(await otroProceso.EventosWebhook.SingleAsync(e => e.Id == id));
            await otroProceso.SaveChangesAsync();
        }

        var antes = await LeerAsync(id);
        await using (var contexto = CrearContexto(_tenantA))
            (await new EventoWebhookRepository(contexto).DevolverAPendienteAsync(id, intentosAlReclamar: 0)).Should().BeNull();

        (await LeerAsync(id)).Should().Be(antes);
    }

    /// <summary>El apagado corta el guardado de la ingesta cuando ya se estaba confirmando: se espera a ver en qué queda.</summary>
    [Fact]
    public async Task DevolverAPendienteAsync_espera_al_guardado_en_curso_y_no_reabre_un_evento_completado()
    {
        var id = await SembrarReclamadoHaceUnRatoAsync();
        using var limite = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var ingesta = CrearContexto(_tenantA, conReintentos: false);
        await using var transaccion = await ingesta.Database.BeginTransactionAsync(limite.Token);
        (await ingesta.EventosWebhook.SingleAsync(e => e.Id == id, limite.Token)).MarcarProcesado();
        await ingesta.SaveChangesAsync(limite.Token);

        await using var contexto = CrearContexto(_tenantA);
        var devolucion = new EventoWebhookRepository(contexto).DevolverAPendienteAsync(id, intentosAlReclamar: 0, limite.Token);
        await using var observador = CrearContexto(_tenantA);
        while (!devolucion.IsCompleted && !await observador.Database.SqlQuery<bool>(
                   $"SELECT EXISTS (SELECT FROM pg_stat_activity WHERE datname = current_database() AND cardinality(pg_blocking_pids(pid)) > 0) AS \"Value\"")
                   .SingleAsync(limite.Token))
            await Task.Delay(20, limite.Token);
        devolucion.IsCompleted.Should().BeFalse("control: espera a que se suelte la fila");

        await transaccion.CommitAsync(limite.Token);

        (await devolucion).Should().BeNull();
        (await LeerAsync(id)).Estado.Should().Be(EstadoEventoWebhook.Completado);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(EventoWebhook.MaximoIntentos - 1)]
    public async Task AplazarRecuperacionAsync_solo_adelanta_la_marca_de_inicio_de_un_estancado(int intentos)
    {
        var id = await SembrarReclamadoHaceUnRatoAsync();
        var ahora = (await LeerAsync(id)).IniciadoEnUtc!.Value;
        await using var contexto = CrearContexto(_tenantA);
        await contexto.EventosWebhook.ExecuteUpdateAsync(s => s.SetProperty(e => e.Intentos, intentos));
        var repositorio = new EventoWebhookRepository(contexto);

        for (var vez = 0; vez < 30; vez++)
        {
            ahora = ahora.AddMinutes(10);
            await repositorio.AplazarRecuperacionAsync(id, TimeSpan.FromMinutes(5), ahora);
            (await LeerAsync(id)).Should().Be((EstadoEventoWebhook.Procesando, intentos, ahora));
        }

        await repositorio.AplazarRecuperacionAsync(id, TimeSpan.FromMinutes(5), ahora.AddMinutes(1));
        (await LeerAsync(id)).IniciadoEnUtc.Should().Be(ahora, "ya no está estancado");
    }

    /// <summary>Quien lo reclamó sigue vivo: nadie más lo ha reclamado, así que el aplazamiento no le quita el evento.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Un_aplazamiento_no_invalida_el_reclamo_ni_lo_deja_recuperable_antes_de_tiempo(bool renovar)
    {
        var id = await SembrarReclamadoHaceUnRatoAsync();
        await using var contexto = CrearContexto(_tenantA);
        var repositorio = new EventoWebhookRepository(contexto);

        await repositorio.AplazarRecuperacionAsync(id, TimeSpan.FromMinutes(5), DateTime.UtcNow);

        (await repositorio.ObtenerIdsEstancadosAsync(ProveedorIntegracion.Microsoft365, TimeSpan.FromMinutes(5), maximo: 10, excluidos: [])).Should().BeEmpty();
        (await repositorio.RecuperarEstancadoAsync(id, TimeSpan.FromMinutes(5))).Should().BeNull();
        (await repositorio.ReclamarSiguientePendienteAsync(ProveedorIntegracion.Microsoft365)).Should().BeNull("no está en la cola");
        (renovar
            ? await repositorio.RenovarReclamoAsync(id, intentosAlReclamar: 0)
            : await repositorio.DevolverAPendienteAsync(id, intentosAlReclamar: 0)).Should().NotBeNull();
        (await LeerAsync(id)).Intentos.Should().Be(0);
    }

    /// <summary>El contexto se reutiliza en el reintento: sin vaciarlo, guardaría también la auditoría del intento revertido.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Un_fallo_transitorio_al_guardar_se_reintenta_y_deja_una_sola_auditoria(bool renovar)
    {
        var id = await SembrarReclamadoHaceUnRatoAsync();
        var fallo = new FallaElPrimerGuardado();

        await using (var contexto = CrearContexto(
                         _tenantA, delante: [new AuditoriaInterceptor(new ActorFijo(ActorAuditoria.Normal(Guid.NewGuid()))), fallo]))
        {
            var repositorio = new EventoWebhookRepository(contexto);
            (renovar
                ? await repositorio.RenovarReclamoAsync(id, intentosAlReclamar: 0)
                : await repositorio.RecuperarEstancadoAsync(id, TimeSpan.FromMinutes(5))).Should().NotBeNull();
        }

        fallo.Guardados.Should().Be(2, "control: el primero falla y se reintenta");
        var guardado = await LeerAsync(id);
        guardado.Estado.Should().Be(renovar ? EstadoEventoWebhook.Procesando : EstadoEventoWebhook.Pendiente);
        guardado.Intentos.Should().Be(renovar ? 0 : 1, "el intento revertido no cuenta");
        await using var lectura = CrearContexto(_tenantA);
        (await lectura.RegistrosAuditoria.CountAsync(r => r.EntidadId == id)).Should().Be(1);
    }

    /// <summary>
    /// La devolución falla antes de confirmar y, antes de que se repita, otro proceso aplaza el evento: consta que no se guardó
    /// nada y el reclamo sigue siendo el mismo, así que se devuelve igual.
    /// </summary>
    [Fact]
    public async Task DevolverAPendienteAsync_repetida_tras_fallar_antes_de_confirmar_no_la_frena_un_aplazamiento()
    {
        var id = await SembrarReclamadoHaceUnRatoAsync();
        DateTime? aplazadoEn = null;
        var fallo = new FallaElPrimerGuardado();
        var aplazamiento = new AntesDeLaSegundaTransaccion(async () =>
        {
            await using var otro = CrearContexto(_tenantA);
            await new EventoWebhookRepository(otro).AplazarRecuperacionAsync(id, TimeSpan.FromMinutes(5), DateTime.UtcNow);
            aplazadoEn = (await LeerAsync(id)).IniciadoEnUtc;
        });

        await using (var contexto = CrearContexto(_tenantA, delante: [fallo, aplazamiento]))
            (await new EventoWebhookRepository(contexto).DevolverAPendienteAsync(id, intentosAlReclamar: 0)).Should().NotBeNull();

        fallo.Guardados.Should().Be(2, "control: el primero falla y se repite");
        aplazadoEn.Should().BeAfter(DateTime.UtcNow.AddMinutes(-5), "control: se aplazó; antes llevaba diez minutos");
        (await LeerAsync(id)).Should().Be((EstadoEventoWebhook.Pendiente, 0, null));
    }

    /// <summary>
    /// La devolución se confirma, se pierde la respuesta y otra réplica reclama el evento, sin sumar intentos, antes de que se
    /// repita: el reclamo nuevo se conserva, aunque por el desfase de los relojes lleve la misma marca de inicio que el anterior.
    /// </summary>
    [Fact]
    public async Task DevolverAPendienteAsync_repetida_tras_perder_la_confirmacion_no_quita_el_reclamo_a_otra_replica()
    {
        var id = await SembrarReclamadoHaceUnRatoAsync();
        var delPrimero = await LeerAsync(id);
        (EstadoEventoWebhook, int, DateTime?)? deOtra = null;
        var confirmacion = new SePierdeLaPrimeraConfirmacion(async () =>
        {
            await using var otra = CrearContexto(_tenantA);
            (await new EventoWebhookRepository(otra).ReclamarSiguientePendienteAsync(ProveedorIntegracion.Microsoft365))!.Id
                .Should().Be(id, "control: la devolución llegó a confirmarse");
            await otra.EventosWebhook.Where(e => e.Id == id)
                .ExecuteUpdateAsync(s => s.SetProperty(e => e.IniciadoEnUtc, delPrimero.IniciadoEnUtc));
            deOtra = await LeerAsync(id);
            deOtra.Should().Be(delPrimero, "control: por sus datos, los dos reclamos son iguales");
        });

        await using (var contexto = CrearContexto(_tenantA, delante: confirmacion))
            (await new EventoWebhookRepository(contexto).DevolverAPendienteAsync(id, intentosAlReclamar: 0)).Should().BeNull();

        confirmacion.Confirmadas.Should().Be(2, "control: se repite");
        var guardado = await LeerAsync(id);
        guardado.Should().Be(deOtra!.Value);
        (guardado.Estado, guardado.Intentos).Should().Be((EstadoEventoWebhook.Procesando, 0));
    }

    /// <summary>
    /// Falla la propia confirmación y no se guarda nada: la fila sigue como se leyó, y se devuelve al repetirla
    /// en vez de esperar a que se dé por estancado, que gastaría su último intento.
    /// </summary>
    [Fact]
    public async Task DevolverAPendienteAsync_se_repite_si_la_confirmacion_no_llego_a_guardarse()
    {
        const int Intentos = EventoWebhook.MaximoIntentos - 1;
        var id = await SembrarReclamadoHaceUnRatoAsync();
        await using (var siembra = CrearContexto(_tenantA))
            await siembra.EventosWebhook.Where(e => e.Id == id).ExecuteUpdateAsync(s => s.SetProperty(e => e.Intentos, Intentos));
        var confirmaciones = 0;
        var fallo = new AntesDeConfirmar(() =>
            ++confirmaciones == 1 ? throw new TimeoutException("No se pudo confirmar.") : Task.CompletedTask);

        await using (var contexto = CrearContexto(_tenantA, delante: fallo))
            (await new EventoWebhookRepository(contexto).DevolverAPendienteAsync(id, Intentos)).Should().NotBeNull();

        confirmaciones.Should().Be(2, "control: la primera falla y se repite");
        (await LeerAsync(id)).Should().Be((EstadoEventoWebhook.Pendiente, Intentos, null));
    }

    [Fact]
    public async Task RenovarReclamoAsync_repetido_tras_perder_la_confirmacion_conserva_su_reclamo()
    {
        var id = await SembrarReclamadoHaceUnRatoAsync();
        var confirmacion = new SePierdeLaPrimeraConfirmacion(() => Task.CompletedTask);

        await using (var contexto = CrearContexto(_tenantA, delante: confirmacion))
            (await new EventoWebhookRepository(contexto).RenovarReclamoAsync(id, intentosAlReclamar: 0)).Should().NotBeNull();

        confirmacion.Confirmadas.Should().Be(2, "control: se repite");
        var guardado = await LeerAsync(id);
        (guardado.Estado, guardado.Intentos).Should().Be((EstadoEventoWebhook.Procesando, 0));
        guardado.IniciadoEnUtc.Should().BeAfter(DateTime.UtcNow.AddMinutes(-5), "antes llevaba diez minutos");
    }

    /// <summary>
    /// El reclamo se confirma y se pierde la respuesta: lo recibe quien lo hizo. Darlo por estancado gastaría su último intento.
    /// Entre medias, otra réplica no lo puede reclamar.
    /// </summary>
    [Fact]
    public async Task ReclamarSiguientePendienteAsync_repetido_tras_perder_la_confirmacion_entrega_el_mismo_evento()
    {
        const int Intentos = EventoWebhook.MaximoIntentos - 1;
        var id = await SembrarPendienteAsync(Intentos);
        EventoWebhook? deOtra = null;
        (EstadoEventoWebhook Estado, int Intentos, DateTime? IniciadoEnUtc)? confirmado = null;
        var confirmacion = new SePierdeLaPrimeraConfirmacion(async () =>
        {
            confirmado = await LeerAsync(id);
            await using var otra = CrearContexto(_tenantA);
            deOtra = await new EventoWebhookRepository(otra).ReclamarSiguientePendienteAsync(ProveedorIntegracion.Microsoft365);
        });

        await using (var contexto = CrearContexto(
                         _tenantA, delante: [new AuditoriaInterceptor(new ActorFijo(ActorAuditoria.Normal(Guid.NewGuid()))), confirmacion]))
        {
            var evento = await new EventoWebhookRepository(contexto).ReclamarSiguientePendienteAsync(ProveedorIntegracion.Microsoft365);
            evento!.Id.Should().Be(id);
            (evento.Estado, evento.Intentos).Should().Be((EstadoEventoWebhook.Procesando, Intentos));
        }

        confirmacion.Confirmadas.Should().Be(2, "control: se repite");
        deOtra.Should().BeNull();
        var guardado = await LeerAsync(id);
        confirmado!.Value.Estado.Should().Be(EstadoEventoWebhook.Procesando, "control: el primer reclamo se confirmó");
        (guardado.Estado, guardado.Intentos).Should().Be((EstadoEventoWebhook.Procesando, Intentos));
        await using var lectura = CrearContexto(_tenantA);
        (await lectura.RegistrosAuditoria.CountAsync(r => r.EntidadId == id)).Should().Be(2, "el reclamo y su renovación");
    }

    /// <summary>
    /// Al repetir el reclamo su plazo ya ha vencido, y otra réplica lo da por estancado y espera la fila. Sale con un plazo nuevo,
    /// así que ni ella ni ninguna otra se lo quitan a quien lo recibe, ni gastan su último intento.
    /// </summary>
    [Fact]
    public async Task ReclamarSiguientePendienteAsync_repetido_con_el_plazo_vencido_lo_renueva_antes_de_entregarlo()
    {
        const int Intentos = EventoWebhook.MaximoIntentos - 1;
        var umbral = TimeSpan.FromMinutes(15);
        var id = await SembrarPendienteAsync(Intentos);
        using var limite = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var otra = CrearContexto(_tenantA);
        var repositorio = new EventoWebhookRepository(otra);
        Task<EventoWebhook?>? recuperacion = null;
        var confirmaciones = 0;
        var alRenovar = new AntesDeConfirmar(async () =>
        {
            if (++confirmaciones != 2)
                return;
            (await repositorio.ObtenerIdsEstancadosAsync(ProveedorIntegracion.Microsoft365, umbral, maximo: 10, excluidos: [], limite.Token))
                .Should().Equal([id], "control: el reclamo se confirmó y su plazo ha vencido");
            recuperacion = repositorio.RecuperarEstancadoAsync(id, umbral, cancellationToken: limite.Token);
            await using var observador = CrearContexto(_tenantA);
            while (!recuperacion.IsCompleted && !await observador.Database.SqlQuery<bool>(
                       $"SELECT EXISTS (SELECT FROM pg_stat_activity WHERE datname = current_database() AND cardinality(pg_blocking_pids(pid)) > 0) AS \"Value\"")
                       .SingleAsync(limite.Token))
                await Task.Delay(20, limite.Token);
            recuperacion.IsCompleted.Should().BeFalse("control: espera a que se suelte la fila");
        });

        await using (var contexto = CrearContexto(
                         _tenantA, delante: [new ElPrimerGuardadoEsDeHaceUnaHora(), new SePierdeLaPrimeraConfirmacion(() => Task.CompletedTask), alRenovar]))
        {
            var evento = await new EventoWebhookRepository(contexto).ReclamarSiguientePendienteAsync(ProveedorIntegracion.Microsoft365, limite.Token);
            evento!.Id.Should().Be(id);
            evento.IniciadoEnUtc.Should().BeAfter(DateTime.UtcNow.AddMinutes(-5));
        }

        confirmaciones.Should().Be(2, "control: se repite");
        (await recuperacion!).Should().BeNull("al soltarse la fila, su plazo es nuevo");
        (await repositorio.RecuperarEstancadoAsync(id, umbral, cancellationToken: limite.Token)).Should().BeNull();
        var guardado = await LeerAsync(id);
        (guardado.Estado, guardado.Intentos).Should().Be((EstadoEventoWebhook.Procesando, Intentos));
        guardado.IniciadoEnUtc.Should().BeAfter(DateTime.UtcNow.AddMinutes(-5));
    }

    /// <summary>
    /// Se corta la conexión con la confirmación aún en curso en el servidor: la fila sigue bloqueada y, para los demás, en
    /// Pendiente. Repetir el reclamo espera a ver en qué queda, en vez de darla por ajena, y entrega el evento.
    /// </summary>
    [Fact]
    public async Task ReclamarSiguientePendienteAsync_repetido_con_la_confirmacion_en_curso_la_espera_y_entrega_el_evento()
    {
        const int Intentos = EventoWebhook.MaximoIntentos - 1;
        var id = await SembrarPendienteAsync(Intentos);
        using var limite = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        // Un disparador diferido se ejecuta dentro del COMMIT, que no termina hasta que se suelte el cerrojo.
        await using var freno = CrearContexto(_tenantA, conReintentos: false);
        await freno.Database.ExecuteSqlRawAsync("""
            CREATE FUNCTION frenar_confirmacion() RETURNS trigger LANGUAGE plpgsql AS
            $$ BEGIN PERFORM pg_advisory_xact_lock_shared(849); RETURN NULL; END $$;
            CREATE CONSTRAINT TRIGGER frenar_confirmacion AFTER UPDATE ON "EventosWebhook"
            DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION frenar_confirmacion();
            """, limite.Token);
        await using var cerrojo = await freno.Database.BeginTransactionAsync(limite.Token);
        await freno.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(849)", limite.Token);

        await using var corte = new CorteDeRespuestaDelCommit(_cadenaConexion);
        await using var contexto = CrearContexto(
            _tenantA, cadenaConexion: corte.Cadena, delante: [new AuditoriaInterceptor(new ActorFijo(ActorAuditoria.Normal(Guid.NewGuid()))), corte]);
        var reclamo = new EventoWebhookRepository(contexto).ReclamarSiguientePendienteAsync(ProveedorIntegracion.Microsoft365, limite.Token);

        await using var observador = CrearContexto(_tenantA);
        List<int> confirmando = [];
        while (!reclamo.IsCompleted && confirmando.Count == 0)
        {
            await Task.Delay(20, limite.Token);
            confirmando = await observador.Database.SqlQuery<int>($"""
                SELECT pid AS "Value" FROM pg_locks
                WHERE locktype = 'advisory' AND NOT granted AND database = (SELECT oid FROM pg_database WHERE datname = current_database())
                """).ToListAsync(limite.Token);
        }

        var primero = confirmando.Should().ContainSingle("control: el servidor está confirmando el primer reclamo").Subject;
        corte.CortarSinEsperarRespuesta();

        while (!reclamo.IsCompleted && !await observador.Database.SqlQuery<bool>(
                   $"SELECT EXISTS (SELECT FROM pg_stat_activity WHERE datname = current_database() AND {primero} = ANY(pg_blocking_pids(pid))) AS \"Value\"")
                   .SingleAsync(limite.Token))
            await Task.Delay(20, limite.Token);
        reclamo.IsCompleted.Should().BeFalse("espera a que termine la primera confirmación");
        corte.FalloDeTransporte.Should().BeTrue("control: el primer intento perdió la conexión");
        (await LeerAsync(id)).Estado.Should().Be(EstadoEventoWebhook.Pendiente, "control: sigue sin confirmarse");

        await cerrojo.CommitAsync(limite.Token);

        var evento = await reclamo;
        evento!.Id.Should().Be(id);
        corte.IntentosDeConfirmacion.Should().Be(2, "control: se repite una vez");
        var guardado = await LeerAsync(id);
        (guardado.Estado, guardado.Intentos).Should().Be((EstadoEventoWebhook.Procesando, Intentos));
        await using var lectura = CrearContexto(_tenantA);
        (await lectura.RegistrosAuditoria.CountAsync(r => r.EntidadId == id)).Should()
            .Be(2, "la primera confirmación llegó a guardarse y la segunda la renueva; si se hubiera deshecho, solo quedaría la segunda");
    }

    /// <summary>
    /// Sin respuesta del reclamo, otra réplica lo devuelve y lo reclama con los mismos intentos y, por el desfase de los relojes,
    /// la misma marca de inicio. Solo xmin los distingue: ni se entrega dos veces ni, si el apagado impide repetirlo, se le quita.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReclamarSiguientePendienteAsync_sin_confirmacion_no_quita_el_reclamo_a_otra_replica(bool apagado)
    {
        var id = await SembrarPendienteAsync(intentos: 0);
        (EstadoEventoWebhook, int, DateTime?)? deOtra = null;
        var confirmacion = new SePierdeLaPrimeraConfirmacion(async () =>
        {
            var delPrimero = await LeerAsync(id);
            await using var otra = CrearContexto(_tenantA);
            var repositorio = new EventoWebhookRepository(otra);
            (await repositorio.DevolverAPendienteAsync(id, intentosAlReclamar: 0)).Should().NotBeNull("control: el primer reclamo se confirmó");
            (await repositorio.ReclamarSiguientePendienteAsync(ProveedorIntegracion.Microsoft365))!.Id.Should().Be(id);
            await otra.EventosWebhook.Where(e => e.Id == id)
                .ExecuteUpdateAsync(s => s.SetProperty(e => e.IniciadoEnUtc, delPrimero.IniciadoEnUtc));
            deOtra = await LeerAsync(id);
            deOtra.Should().Be(delPrimero, "control: por sus datos, los dos reclamos son iguales");
            if (apagado)
                throw new OperationCanceledException();
        });

        await using (var contexto = CrearContexto(_tenantA, delante: confirmacion))
        {
            var reclamar = () => new EventoWebhookRepository(contexto).ReclamarSiguientePendienteAsync(ProveedorIntegracion.Microsoft365);
            if (apagado)
                await reclamar.Should().ThrowAsync<OperationCanceledException>();
            else
                (await reclamar()).Should().BeNull();
        }

        confirmacion.Confirmadas.Should().Be(2, "control: se vuelve a mirar");
        (await LeerAsync(id)).Should().Be(deOtra!.Value);
    }

    /// <summary>La transacción se deshace: el reintento lee la base, no lo que el primer intento dejó rastreado.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReclamarSiguientePendienteAsync_repetido_tras_fallar_antes_de_confirmar_deja_una_sola_auditoria(bool alConfirmar)
    {
        var id = await SembrarPendienteAsync(intentos: 0);
        var fallos = 0;
        IInterceptor fallo = alConfirmar
            ? new AntesDeConfirmar(() => ++fallos == 1 ? throw new TimeoutException("No se pudo confirmar.") : Task.CompletedTask)
            : new FallaElPrimerGuardado();

        await using (var contexto = CrearContexto(
                         _tenantA, delante: [new AuditoriaInterceptor(new ActorFijo(ActorAuditoria.Normal(Guid.NewGuid()))), fallo]))
            (await new EventoWebhookRepository(contexto).ReclamarSiguientePendienteAsync(ProveedorIntegracion.Microsoft365))!.Id.Should().Be(id);

        (fallo is FallaElPrimerGuardado guardado ? guardado.Guardados : fallos).Should().Be(2, "control: el primero falla y se repite");
        var evento = await LeerAsync(id);
        (evento.Estado, evento.Intentos).Should().Be((EstadoEventoWebhook.Procesando, 0));
        await using var lectura = CrearContexto(_tenantA);
        (await lectura.RegistrosAuditoria.CountAsync(r => r.EntidadId == id)).Should().Be(1);
    }

    /// <summary>El apagado corta la respuesta de un reclamo confirmado: nadie lo va a ingerir, así que vuelve a la cola.</summary>
    [Fact]
    public async Task ReclamarSiguientePendienteAsync_cortado_al_confirmar_lo_devuelve_sin_gastar_un_intento()
    {
        const int Intentos = EventoWebhook.MaximoIntentos - 1;
        var id = await SembrarPendienteAsync(Intentos);
        using var parada = new CancellationTokenSource();
        var confirmacion = new SePierdeLaPrimeraConfirmacion(() =>
        {
            parada.Cancel();
            throw new OperationCanceledException(parada.Token);
        });

        await using (var contexto = CrearContexto(_tenantA, delante: confirmacion))
        {
            var reclamar = () => new EventoWebhookRepository(contexto)
                .ReclamarSiguientePendienteAsync(ProveedorIntegracion.Microsoft365, parada.Token);
            await reclamar.Should().ThrowAsync<OperationCanceledException>();
        }

        (await LeerAsync(id)).Should().Be((EstadoEventoWebhook.Pendiente, Intentos, null));
        await using var otra = CrearContexto(_tenantA);
        (await new EventoWebhookRepository(otra).ReclamarSiguientePendienteAsync(ProveedorIntegracion.Microsoft365))!.Id.Should().Be(id);
    }

    [Fact]
    public async Task RecuperarEstancadoAsync_no_descarta_cambios_ajenos_sin_guardar()
    {
        var id = await SembrarReclamadoHaceUnRatoAsync();
        await using var contexto = CrearContexto(_tenantA);
        contexto.ConexionesIntegracion.Add(new ConexionIntegracion("otro@ejemplo.com", "Otro buzón"));

        var recuperar = () => new EventoWebhookRepository(contexto).RecuperarEstancadoAsync(id, TimeSpan.FromMinutes(5));

        await recuperar.Should().ThrowAsync<InvalidOperationException>();
        contexto.ChangeTracker.HasChanges().Should().BeTrue("lo ajeno sigue pendiente");
        (await LeerAsync(id)).Estado.Should().Be(EstadoEventoWebhook.Procesando);
    }

    private sealed class AntesDeConfirmar(Func<Task> aviso) : DbTransactionInterceptor
    {
        public override async ValueTask<InterceptionResult> TransactionCommittingAsync(
            DbTransaction transaction, TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
        {
            await aviso();
            return result;
        }
    }

    /// <summary>La primera transacción se confirma, pasa algo y su respuesta no llega: para la estrategia de ejecución, un fallo transitorio.</summary>
    private sealed class SePierdeLaPrimeraConfirmacion(Func<Task> alConfirmar) : DbTransactionInterceptor
    {
        public int Confirmadas { get; private set; }

        public override async Task TransactionCommittedAsync(
            DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            if (++Confirmadas > 1)
                return;
            await alConfirmar();
            throw new TimeoutException("Se perdió la confirmación.");
        }
    }

    /// <summary>Entre los dos intentos: la primera transacción ya se ha deshecho.</summary>
    private sealed class AntesDeLaSegundaTransaccion(Func<Task> aviso) : DbTransactionInterceptor
    {
        private int _transacciones;

        public override async ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(
            DbConnection connection, TransactionStartingEventData eventData, InterceptionResult<DbTransaction> result,
            CancellationToken cancellationToken = default)
        {
            if (++_transacciones == 2)
                await aviso();
            return result;
        }
    }

    /// <summary>Un fallo que la estrategia de ejecución considera transitorio, después de que la auditoría añada su registro.</summary>
    private sealed class FallaElPrimerGuardado : SaveChangesInterceptor
    {
        public int Guardados { get; private set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default) =>
            ++Guardados == 1 ? throw new TimeoutException("Fallo transitorio simulado.") : ValueTask.FromResult(result);
    }

    /// <summary>El primer reclamo queda guardado con el plazo ya vencido, como si se retomara mucho después de escribirlo.</summary>
    private sealed class ElPrimerGuardadoEsDeHaceUnaHora : SaveChangesInterceptor
    {
        private bool _guardado;

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (!_guardado)
                eventData.Context!.ChangeTracker.Entries<EventoWebhook>().Single().Property(e => e.IniciadoEnUtc).CurrentValue = DateTime.UtcNow.AddHours(-1);
            _guardado = true;
            return ValueTask.FromResult(result);
        }
    }

    private sealed class ActorFijo(ActorAuditoria actor) : IActorAuditoria
    {
        public Task<ActorAuditoria> ObtenerAsync() => Task.FromResult(actor);

        public ActorAuditoria? ObtenerSiYaEstaResuelto() => actor;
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

    private async Task<Guid> SembrarPendienteAsync(int intentos)
    {
        await using var contexto = CrearContexto(_tenantA);
        var conexion = new ConexionIntegracion("buzon@ejemplo.com", "Buzón M365");
        var evento = new EventoWebhook(conexion.Id, "{}");
        contexto.AddRange(conexion, evento);
        await contexto.SaveChangesAsync();
        await contexto.EventosWebhook.ExecuteUpdateAsync(s => s.SetProperty(e => e.Intentos, intentos));
        return evento.Id;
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
    public async Task ObtenerIdsEstancadosAsync_devuelve_los_que_llevan_procesando_mas_del_umbral()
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

        var estancados = await repositorio.ObtenerIdsEstancadosAsync(ProveedorIntegracion.Microsoft365, TimeSpan.Zero, maximo: 10, excluidos: []);

        estancados.Should().Equal(estancado.Id);
    }

    [Fact]
    public async Task ObtenerIdsEstancadosAsync_devuelve_como_mucho_el_maximo_por_antiguedad_y_desempata_por_Id()
    {
        await using var contexto = CrearContexto(_tenantA);
        var conexion = new ConexionIntegracion("buzon@ejemplo.com", "Buzón M365");
        contexto.ConexionesIntegracion.Add(conexion);
        var antiguo = DateTime.UtcNow.AddHours(-2);
        var estancados = new[] { antiguo.AddMinutes(1), antiguo.AddMinutes(1), antiguo.AddMinutes(1), antiguo }.Select(inicio =>
        {
            var evento = new EventoWebhook(conexion.Id, "{}");
            evento.MarcarEnProceso();
            contexto.EventosWebhook.Add(evento).Property(e => e.IniciadoEnUtc).CurrentValue = inicio;
            return evento.Id;
        }).ToList();
        await contexto.SaveChangesAsync();

        var repositorio = new EventoWebhookRepository(contexto);
        List<Guid> enOrden = [estancados[3], .. estancados.Take(3).OrderBy(id => id.ToString(), StringComparer.Ordinal)];
        (await repositorio.ObtenerIdsEstancadosAsync(ProveedorIntegracion.Microsoft365, TimeSpan.FromMinutes(5), maximo: 3, excluidos: []))
            .Should().Equal(enOrden.Take(3));
        (await repositorio.ObtenerIdsEstancadosAsync(
            ProveedorIntegracion.Microsoft365, TimeSpan.FromMinutes(5), maximo: 2, excluidos: [enOrden[0], enOrden[2]]))
            .Should().Equal([enOrden[1], enOrden[3]], "los excluidos no ocupan sitio");
    }

    /// <summary>Solo los estancados, del proveedor y del Tenant propietario del contexto, aunque se pregunte por otros.</summary>
    [Fact]
    public async Task FiltrarEstancadosAsync_solo_devuelve_los_que_siguen_estancados()
    {
        var estancado = await SembrarReclamadoHaceUnRatoAsync();
        await using var contexto = CrearContexto(_tenantA);
        var repositorio = new EventoWebhookRepository(contexto);
        var otro = new EventoWebhook((await contexto.ConexionesIntegracion.SingleAsync()).Id, "{}");
        otro.MarcarEnProceso();
        contexto.EventosWebhook.Add(otro).Property(e => e.IniciadoEnUtc).CurrentValue = DateTime.UtcNow.AddMinutes(-10);
        await contexto.SaveChangesAsync();
        var devuelto = otro.Id;
        var umbral = TimeSpan.FromMinutes(5);
        Guid[] ids = [devuelto, estancado, Guid.NewGuid()];
        (await repositorio.FiltrarEstancadosAsync(ProveedorIntegracion.Microsoft365, umbral, ids))
            .Should().BeEquivalentTo([estancado, devuelto], "control: los dos lo están");

        await repositorio.DevolverAPendienteAsync(devuelto, intentosAlReclamar: 0);

        (await repositorio.FiltrarEstancadosAsync(ProveedorIntegracion.Microsoft365, umbral, ids)).Should().Equal(estancado);
        (await repositorio.FiltrarEstancadosAsync(ProveedorIntegracion.WhatsApp, umbral, ids)).Should().BeEmpty();
        await using var deOtroTenant = CrearContexto(Guid.NewGuid());
        (await new EventoWebhookRepository(deOtroTenant).FiltrarEstancadosAsync(ProveedorIntegracion.Microsoft365, umbral, ids))
            .Should().BeEmpty();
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
