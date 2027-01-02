using System.Data.Common;
using CaeManager.Application.BandejaSalida;
using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones.Deteccion;
using CaeManager.Application.Integraciones;
using CaeManager.Domain.BandejaSalida;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Integraciones;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.Autorizacion;
using CaeManager.Infrastructure.BandejaSalida;
using CaeManager.Infrastructure.Configuracion;
using CaeManager.Infrastructure.Coordinacion;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.Integraciones;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Repositories;
using CaeManager.IntegrationTests.Arranque;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using RegistroDeAvisos = CaeManager.IntegrationTests.Integraciones.CompensacionBlobsHuerfanosIngestaTests.RegistroDeAvisos;

namespace CaeManager.IntegrationTests.Integraciones;

public class CompensacionWhatsAppBajoRlsTests
{
    public enum FalloGuardado { Concurrencia, Integridad, Consulta, ConfirmacionIncierta, Intermedio }

    [Fact]
    public async Task Solo_una_reserva_gana_bajo_Rls_y_otro_Tenant_propietario_no_ve_ni_reserva_el_evento()
    {
        var propietario = new Tenant("Tenant propietario de la salida");
        var otro = new Tenant("Otro Tenant propietario");
        var avisos = new AvisosPublicados();
        await using var arnes = await ArnesDeArranqueRuntime.CrearAsync(datosDePruebaActivos: false, serviciosAdicionales: servicios =>
        {
            servicios.AddSingleton<IPublisher>(avisos);
            servicios.AddSingleton<IRegistroAutomatizacionesService>(new RegistroDeFallos());
            servicios.AddScoped<ITransaccionDeComando>(sp => new TransaccionDeComando(sp.GetRequiredService<CaeManagerDbContext>()));
            servicios.AddScoped<ISuscriptorEventoBandejaSalida, SuscriptorSalidasIngesta>();
            servicios.Configure<WhatsAppCloudApiOptions>(opciones =>
            {
                opciones.AppSecret = "prueba";
                opciones.VerifyToken = "prueba";
            });
        });
        await CrearTenantsAsync(arnes, propietario, otro);
        var ambitos = arnes.Servicios.GetRequiredService<IServiceScopeFactory>();
        using var actor = AmbitoActorAuditoria.EstablecerSistema();
        using var coordenada = AmbitoTenantExplicito.Establecer(propietario.Id);
        await using var lectura = arnes.Servicios.CreateAsyncScope();
        var bd = lectura.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        var salida = new SalidaIngesta(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), EfectoIngesta.Aviso);
        new BandejaSalidaEventos(bd, TimeProvider.System).Registrar(salida);
        await bd.SaveChangesAsync();
        var id = await bd.EventosBandejaSalida.Where(e => e.AgregadoId == salida.ConversacionId).Select(e => e.Id).SingleAsync();

        using (AmbitoTenantExplicito.Establecer(otro.Id))
        {
            await using var ajeno = arnes.Servicios.CreateAsyncScope();
            var otroContexto = ajeno.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
            (await otroContexto.EventosBandejaSalida.AnyAsync(e => e.Id == id)).Should().BeFalse();
            Func<Task> entregar = () => SalidasIngesta.EntregarAsync(ambitos, otro.Id, id, salida);
            await entregar.Should().ThrowAsync<InvalidOperationException>();
            var ajena = new SalidasIngesta.IntentoSalida(ambitos, otro.Id, () => Task.FromResult<Guid?>(id));
            Func<Task> reservar = () => ajena.ReservarAsync();
            var rechazo = await reservar.Should().ThrowAsync<DbUpdateException>();
            rechazo.Which.InnerException.Should().BeOfType<PostgresException>().Which.SqlState
                .Should().Be(PostgresErrorCodes.ForeignKeyViolation);
        }

        var comenzar = new TaskCompletionSource<Guid?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var primero = new SalidasIngesta.IntentoSalida(ambitos, propietario.Id, () => comenzar.Task);
        var segundo = new SalidasIngesta.IntentoSalida(ambitos, propietario.Id, () => comenzar.Task);
        var carrera = Task.WhenAll(primero.ReservarAsync(), segundo.ReservarAsync());
        comenzar.SetResult(id);
        var ganadores = await carrera;
        ganadores.Should().BeEquivalentTo(new[] { true, false });
        var ganador = ganadores[0] ? primero : segundo;
        var perdedor = ganadores[0] ? segundo : primero;
        Func<Task> finalizarSinReserva = perdedor.FinalizarAsync;
        await finalizarSinReserva.Should().ThrowAsync<InvalidOperationException>();

        var despacho = new DespachadorBandejaSalida(ambitos, TimeProvider.System, NullLogger<DespachadorBandejaSalida>.Instance);
        await despacho.DespacharEventoAsync(propietario.Id, id, CancellationToken.None);
        var pendiente = await bd.EventosBandejaSalida.AsNoTracking().SingleAsync(e => e.Id == id);
        pendiente.Estado.Should().Be(EstadoEventoBandejaSalida.Pendiente);
        pendiente.UltimoError.Should().Contain(nameof(ResultadoSalidaInciertoException));
        avisos.Publicados.Should().Be(0);

        await ganador.FinalizarAsync();
        (await bd.ProcesamientosEventoBandejaSalida.Where(m => m.EventoId == id)
            .Select(m => m.Suscriptor).ToListAsync()).Should().BeEquivalentTo(
                new[] { SalidasIngesta.Intento, SalidasIngesta.Fin });
        await despacho.DespacharEventoAsync(propietario.Id, id, CancellationToken.None);
        (await bd.EventosBandejaSalida.AsNoTracking().SingleAsync(e => e.Id == id)).Estado
            .Should().Be(EstadoEventoBandejaSalida.Despachado);
        avisos.Publicados.Should().Be(0);
    }

    [Fact]
    public async Task Confirmacion_incierta_tras_el_commit_del_primer_entrante_no_pierde_ni_repite_el_triaje_ni_el_aviso()
    {
        var propietario = new Tenant("Tenant propietario de la línea");
        var almacen = new AlmacenamientoFalso { ConClavesUnicas = true };
        var whatsApp = new WhatsAppFalso();
        var avisos = new AvisosPublicados();
        var cortes = 0;
        await using var arnes = await ArnesDeArranqueRuntime.CrearAsync(datosDePruebaActivos: false, serviciosAdicionales: servicios =>
        {
            RegistrarConsulta(servicios);
            RegistrarIngesta(servicios, almacen, whatsApp, new RegistroDeFallos(), avisos);
            servicios.AddScoped<IUnitOfWork>(sp => sp.GetRequiredService<CaeManagerDbContext>());
            servicios.AddScoped<ITransaccionDeComando>(sp =>
                new CorteTrasConfirmar(sp.GetRequiredService<CaeManagerDbContext>(), () => cortes++));
        });
        await CrearTenantsAsync(arnes, propietario);
        var responsable = await CrearAdministradorAsync(arnes, propietario.Id);
        var evento = await CrearEventoAsync(arnes, propietario.Id, gestorFijo: responsable);
        var ambitos = arnes.Servicios.GetRequiredService<IServiceScopeFactory>();

        await EjecutarUnCicloAsync(ambitos, new RegistroDeAvisos());

        cortes.Should().Be(1);
        using var coordenada = AmbitoTenantExplicito.Establecer(propietario.Id);
        await using var lectura = arnes.Servicios.CreateAsyncScope();
        var bd = lectura.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        (await bd.Mensajes.CountAsync(m => m.MensajeExternoId == "wamid.1")).Should().Be(1, "el COMMIT sí llegó");
        whatsApp.Envios.Should().Be(1);
        avisos.Publicados.Should().Be(1);
        almacen.Borradas.Should().BeEmpty();

        // Meta reentrega el mismo lote. Solo queda por incorporar y avisar el segundo entrante.
        bd.EventosWebhook.Add(new EventoWebhook(evento.ConexionIntegracionId, evento.PayloadCrudo));
        await bd.SaveChangesAsync();
        await EjecutarUnCicloAsync(ambitos, new RegistroDeAvisos());

        (await bd.Mensajes.Select(m => m.MensajeExternoId).ToListAsync()).Should().BeEquivalentTo(
            new[] { "wamid.1", "wamid.2", "wamid.respuesta" });
        whatsApp.Envios.Should().Be(1);
        avisos.Publicados.Should().Be(2);
    }

    private sealed class CorteTrasConfirmar(CaeManagerDbContext bd, Action corte) : ITransaccionDeComando
    {
        public async Task<Result> EjecutarAsync(Func<CancellationToken, Task<Result>> operacion, CancellationToken cancellationToken = default)
        {
            var resultado = await new TransaccionDeComando(bd).EjecutarConRecuperacionAsync(operacion, cancellationToken);
            if (resultado.EsFallido) return resultado;
            bd.ChangeTracker.Clear();
            corte();
            throw new ConfirmacionDeComandoInciertaException(new TimeoutException());
        }
    }

    [Theory]
    [InlineData(FalloGuardado.Concurrencia, null)]
    [InlineData(FalloGuardado.Integridad, null)]
    [InlineData(FalloGuardado.Consulta, "VerificacionAdjuntosFallida")]
    [InlineData(FalloGuardado.ConfirmacionIncierta, "ResultadoGuardadoIncierto")]
    [InlineData(FalloGuardado.Intermedio, "EventoNoCompletado")]
    public async Task Ante_un_fallo_de_guardado_solo_borra_el_blob_huerfano_si_puede_confirmarlo(FalloGuardado caso, string? motivoConservacion)
    {
        var propietario = new Tenant("Tenant propietario de la línea");
        var almacen = new AlmacenamientoFalso();
        var automatizaciones = new RegistroDeFallos();
        var whatsApp = new WhatsAppFalso();
        var avisos = new AvisosPublicados();
        var registro = new RegistroDeAvisos();
        var falloIntermedio = caso == FalloGuardado.Intermedio;
        Exception fallo = caso switch
        {
            FalloGuardado.ConfirmacionIncierta => new TimeoutException("Resultado del guardado final incierto tras subir huerfano.pdf."),
            FalloGuardado.Integridad => new DbUpdateException("Guardado final rechazado por integridad.",
                new PostgresException("Restricción de prueba.", "ERROR", "ERROR", PostgresErrorCodes.UniqueViolation)),
            FalloGuardado.Intermedio => new DbUpdateException("Guardado intermedio rechazado tras subir confirmado.pdf."),
            _ => new DbUpdateConcurrencyException("Guardado final rechazado por concurrencia."),
        };
        await using var arnes = await ArnesDeArranqueRuntime.CrearAsync(datosDePruebaActivos: false, serviciosAdicionales: servicios =>
        {
            RegistrarConsulta(servicios, caso == FalloGuardado.Consulta);
            RegistrarIngesta(servicios, almacen, whatsApp, automatizaciones, avisos);
            servicios.AddScoped<IUnitOfWork>(sp => new RechazoDelGuardado(sp.GetRequiredService<CaeManagerDbContext>(), fallo, falloIntermedio));
        });
        await CrearTenantsAsync(arnes, propietario);
        var evento = await CrearEventoAsync(arnes, propietario.Id);

        var ambitoFactory = arnes.Servicios.GetRequiredService<IServiceScopeFactory>();
        await EjecutarUnCicloAsync(ambitoFactory, registro);

        // El estado guarda un texto fijo, nunca el mensaje de la excepción (ASVS 4.0.3 V7.1.1).
        automatizaciones.Fallo.Should().Be("No se pudo completar la ingesta de webhooks de WhatsApp.",
            "se alcanzó el guardado final y su fallo sobrevivió a la compensación");
        automatizaciones.Fallo.Should().NotContain(fallo.Message);
        almacen.Subidas.Should().Equal(falloIntermedio ? new[] { "confirmado.pdf" } : new[] { "confirmado.pdf", "huerfano.pdf" });
        whatsApp.Envios.Should().Be(falloIntermedio ? 0 : 1);
        using var coordenada = AmbitoTenantExplicito.Establecer(propietario.Id);
        await using var verificacion = ambitoFactory.CreateAsyncScope();
        var bd = verificacion.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        (await bd.EventosWebhook.Where(e => e.Id == evento.Id).Select(e => e.Estado).SingleAsync())
            .Should().Be(EstadoEventoWebhook.Procesando);
        (await bd.AdjuntosMensaje.Select(a => a.ArchivoUrl).ToListAsync()).Should()
            .Equal(falloIntermedio ? Array.Empty<string>() : new[] { "confirmado.pdf" });
        almacen.Borradas.Should().Equal(motivoConservacion is null ? new[] { "huerfano.pdf" } : Array.Empty<string>());
        if (motivoConservacion is null)
            registro.Entradas.Where(e => e.Campos.ContainsKey("Motivo")).Should().BeEmpty();
        else
            ComprobarAviso(registro, evento.Id, motivoConservacion, almacen.Subidas);
        avisos.Publicados.Should().Be(falloIntermedio ? 0 : 1, "se avisa del mensaje que ya constaba y de ninguno más");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Si_falla_el_segundo_mensaje_solo_queda_y_se_avisa_lo_guardado_antes_de_responder(bool conRespuestaAutomatica)
    {
        var propietario = new Tenant("Tenant propietario de la línea");
        var almacen = new AlmacenamientoFalso();
        var automatizaciones = new RegistroDeFallos();
        var whatsApp = new WhatsAppFalso { FallaElSegundo = true };
        var avisos = new AvisosPublicados();
        await using var arnes = await ArnesDeArranqueRuntime.CrearAsync(datosDePruebaActivos: false, serviciosAdicionales: servicios =>
        {
            RegistrarConsulta(servicios);
            RegistrarIngesta(servicios, almacen, whatsApp, automatizaciones, avisos);
            servicios.AddScoped<IUnitOfWork>(sp => sp.GetRequiredService<CaeManagerDbContext>());
        });
        await CrearTenantsAsync(arnes, propietario);
        var evento = await CrearEventoAsync(arnes, propietario.Id, conRespuestaAutomatica);

        var ambitoFactory = arnes.Servicios.GetRequiredService<IServiceScopeFactory>();
        await EjecutarUnCicloAsync(ambitoFactory, new RegistroDeAvisos());

        automatizaciones.Fallo.Should().BeNull("el fallo de la ingesta se guardó en su evento");
        using var coordenada = AmbitoTenantExplicito.Establecer(propietario.Id);
        await using var verificacion = ambitoFactory.CreateAsyncScope();
        var bd = verificacion.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        var guardado = await bd.EventosWebhook.SingleAsync(e => e.Id == evento.Id);
        (guardado.Estado, guardado.Intentos).Should().Be((EstadoEventoWebhook.Pendiente, 1));
        (await bd.Mensajes.OrderBy(m => m.Direccion).Select(m => m.MensajeExternoId).ToListAsync()).Should()
            .BeEquivalentTo(conRespuestaAutomatica ? new[] { "wamid.1", "wamid.respuesta" } : Array.Empty<string>());
        almacen.Subidas.Should().Equal("confirmado.pdf");
        almacen.Borradas.Should().Equal(conRespuestaAutomatica ? Array.Empty<string>() : new[] { "confirmado.pdf" });
        avisos.Publicados.Should().Be(conRespuestaAutomatica ? 1 : 0);
        whatsApp.Envios.Should().Be(conRespuestaAutomatica ? 1 : 0);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Un_corte_al_abrir_la_transaccion_repite_la_ingesta_y_los_dos_mensajes_quedan_guardados(bool conRespuestaAutomatica)
    {
        var propietario = new Tenant("Tenant propietario de la línea");
        var almacen = new AlmacenamientoFalso { ConClavesUnicas = true };
        var automatizaciones = new RegistroDeFallos();
        var whatsApp = new WhatsAppFalso();
        var avisos = new AvisosPublicados();
        var corte = new CorteAlAbrirLaTransaccion();
        await using var arnes = await ArnesDeArranqueRuntime.CrearAsync(datosDePruebaActivos: false, serviciosAdicionales: servicios =>
        {
            RegistrarConsulta(servicios);
            RegistrarIngesta(servicios, almacen, whatsApp, automatizaciones, avisos);
            servicios.AddScoped<IUnitOfWork>(sp => sp.GetRequiredService<CaeManagerDbContext>());
            servicios.ConfigureDbContext<CaeManagerDbContext>(opciones => opciones.AddInterceptors(corte));
        });
        await CrearTenantsAsync(arnes, propietario);
        var administrador = await CrearAdministradorAsync(arnes, propietario.Id);
        var evento = await CrearEventoAsync(arnes, propietario.Id, conRespuestaAutomatica, administrador);

        var ambitoFactory = arnes.Servicios.GetRequiredService<IServiceScopeFactory>();
        await EjecutarUnCicloAsync(ambitoFactory, new RegistroDeAvisos());

        corte.Cortes.Should().Be(1, "control: la transacción se repitió");
        automatizaciones.Fallo.Should().BeNull();
        using var coordenada = AmbitoTenantExplicito.Establecer(propietario.Id);
        await using var verificacion = ambitoFactory.CreateAsyncScope();
        var bd = verificacion.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        var guardado = await bd.EventosWebhook.SingleAsync(e => e.Id == evento.Id);
        (guardado.Estado, guardado.Intentos).Should().Be((EstadoEventoWebhook.Completado, 0));
        (await bd.Mensajes.Select(m => m.MensajeExternoId).ToListAsync()).Should().BeEquivalentTo(
            conRespuestaAutomatica ? new[] { "wamid.1", "wamid.2", "wamid.respuesta" } : new[] { "wamid.1", "wamid.2" });
        var asignadas = await bd.Conversaciones.Select(c => c.EjecutivoAsignadoId).ToListAsync();
        asignadas.Should().NotBeEmpty().And.OnlyContain(id => id == administrador);
        if (conRespuestaAutomatica) asignadas.Should().ContainSingle("la respuesta se guarda con la conversación y el segundo mensaje la encuentra");
        // Con respuesta automática se guarda antes de responder al primero: el corte llega sin haber subido el segundo.
        string[] deshechos = conRespuestaAutomatica ? ["1-confirmado.pdf"] : ["1-confirmado.pdf", "2-huerfano.pdf"];
        string[] guardados = conRespuestaAutomatica ? ["2-confirmado.pdf", "3-huerfano.pdf"] : ["3-confirmado.pdf", "4-huerfano.pdf"];
        almacen.Subidas.Should().Equal([.. deshechos, .. guardados]);
        (await bd.AdjuntosMensaje.Select(a => a.ArchivoUrl).ToListAsync()).Should().BeEquivalentTo(guardados);
        almacen.Borradas.Should().BeEquivalentTo(deshechos);
        avisos.Publicados.Should().Be(2);
        whatsApp.Envios.Should().Be(conRespuestaAutomatica ? 1 : 0);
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
        await CrearAdjuntoAsync(ambitoFactory, propietario.Id, evento.ConexionIntegracionId, archivos[0]);

        var registroSinCoordenada = new RegistroDeAvisos();
        await using (var ambitoAjeno = ambitoFactory.CreateAsyncScope())
        {
            var bd = ambitoAjeno.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
            (await bd.AdjuntosMensaje.IgnoreQueryFilters().AnyAsync()).Should().BeFalse("RLS oculta al usuario el adjunto del otro Tenant propietario");
            await CompensacionBlobsHuerfanosIngesta.CompensarWhatsAppAsync(evento, archivos, rechazo, ambitoFactory, registroSinCoordenada);
        }
        almacen.Borradas.Should().BeEmpty();
        ComprobarAviso(registroSinCoordenada, evento.Id, "CoordenadaTenantPropietarioNoValida", archivos);

        var registroConTenantAjeno = new RegistroDeAvisos();
        await using var serviciosConTenantAjeno = new ServiceCollection()
            .AddSingleton<ITenantActual>(new TenantActualAmbiental { TenantId = otro.Id })
            .AddSingleton<CompensacionBlobsHuerfanosIngesta.ConsultarClavesConfirmadas>((_, _, _) => Task.FromResult(new List<string>()))
            .AddSingleton<IFileStorageService>(almacen)
            .BuildServiceProvider();
        using (AmbitoTenantExplicito.Establecer(propietario.Id))
            await CompensacionBlobsHuerfanosIngesta.CompensarWhatsAppAsync(evento, archivos, rechazo,
                serviciosConTenantAjeno.GetRequiredService<IServiceScopeFactory>(), registroConTenantAjeno);
        almacen.Borradas.Should().BeEmpty("la coordenada explícita sola no autoriza a compensar");
        ComprobarAviso(registroConTenantAjeno, evento.Id, "TenantEfectivoDistintoDelPropietario", archivos);

        using (AmbitoTenantExplicito.Establecer(propietario.Id))
            await CompensacionBlobsHuerfanosIngesta.CompensarWhatsAppAsync(evento, archivos, rechazo, ambitoFactory, NullLogger.Instance);
        almacen.Borradas.Should().Equal(new[] { "huerfano.pdf" }, "bajo la coordenada del Tenant propietario se conserva el adjunto confirmado y se elimina el huérfano");
    }

    [Fact]
    public async Task Un_adjunto_de_otro_Tenant_propietario_con_la_misma_clave_no_protege_el_archivo_huerfano()
    {
        var propietario = new Tenant("Tenant propietario de la línea");
        var otro = new Tenant("Otro Tenant propietario con la misma clave");
        var almacen = new AlmacenamientoFalso();
        await using var arnes = await ArnesDeArranqueRuntime.CrearAsync(datosDePruebaActivos: false, serviciosAdicionales: servicios =>
        {
            RegistrarConsulta(servicios);
            servicios.AddSingleton<IFileStorageService>(almacen);
        });
        await CrearTenantsAsync(arnes, propietario, otro);
        var evento = await CrearEventoAsync(arnes, propietario.Id);
        evento.MarcarProcesado();
        var ambitoFactory = arnes.Servicios.GetRequiredService<IServiceScopeFactory>();
        var confirmada = await almacen.GuardarAsync(Stream.Null, "confirmado.pdf");
        var compartida = await almacen.GuardarAsync(Stream.Null, "misma-clave.pdf");
        await CrearAdjuntoAsync(ambitoFactory, propietario.Id, evento.ConexionIntegracionId, confirmada);
        await CrearAdjuntoAsync(ambitoFactory, otro.Id, null, compartida);

        using (AmbitoTenantExplicito.Establecer(otro.Id))
        {
            await using var ambito = ambitoFactory.CreateAsyncScope();
            var bd = ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
            (await bd.AdjuntosMensaje.IgnoreQueryFilters().Select(a => a.ArchivoUrl).ToListAsync()).Should().Equal(compartida);
            (await bd.ObtenerClavesAdjuntosConfirmadosAsync(propietario.Id, [compartida], CancellationToken.None))
                .Should().BeEmpty("la consulta debe acotar también por el Tenant propietario del evento");
        }

        using var coordenada = AmbitoTenantExplicito.Establecer(propietario.Id);
        await using var verificacion = ambitoFactory.CreateAsyncScope();
        var bdPropietario = verificacion.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        (await bdPropietario.AdjuntosMensaje.IgnoreQueryFilters().Select(a => a.ArchivoUrl).ToListAsync()).Should().Equal(confirmada);
        await CompensacionBlobsHuerfanosIngesta.CompensarWhatsAppAsync(evento, [confirmada, compartida],
            new DbUpdateConcurrencyException(), ambitoFactory, NullLogger.Instance);
        almacen.Borradas.Should().Equal(new[] { compartida }, "solo una referencia del Tenant propietario protege el archivo");
    }

    private static void ComprobarAviso(RegistroDeAvisos registro, Guid eventoId, string motivo, IReadOnlyList<string> claves)
    {
        var aviso = registro.Entradas.Where(e => e.Campos.ContainsKey("Motivo")).Should().ContainSingle().Subject;
        aviso.Nivel.Should().Be(LogLevel.Warning);
        aviso.Campos["EventoWebhookId"].Should().Be(eventoId);
        aviso.Campos["Motivo"].Should().Be(motivo);
        aviso.Campos["CantidadClavesConservadas"].Should().Be(claves.Count);
        foreach (var clave in claves)
            aviso.Texto.Should().NotContain(clave);
    }

    private static async Task CrearAdjuntoAsync(IServiceScopeFactory ambitoFactory, Guid tenantPropietarioId, Guid? conexionId, string clave)
    {
        using var coordenada = AmbitoTenantExplicito.Establecer(tenantPropietarioId);
        await using var ambito = ambitoFactory.CreateAsyncScope();
        var bd = ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        if (conexionId is null)
        {
            var conexion = new ConexionIntegracion("+34600000003", "Línea de otro Tenant propietario", proveedor: ProveedorIntegracion.WhatsApp);
            bd.ConexionesIntegracion.Add(conexion);
            conexionId = conexion.Id;
        }
        var conversacion = Conversacion.CrearWhatsApp("+34600000002", conexionId.Value, null, null);
        var mensaje = conversacion.AgregarMensaje(DireccionMensaje.Entrante, CanalConversacion.WhatsApp, "+34600000002", "Documento");
        mensaje.AgregarAdjunto(clave, "application/pdf", 1, clave);
        bd.Conversaciones.Add(conversacion);
        await bd.SaveChangesAsync();
    }

    private static void RegistrarIngesta(IServiceCollection servicios, IFileStorageService almacen, IWhatsAppCloudApiClient whatsApp,
        IRegistroAutomatizacionesService automatizaciones, IPublisher avisos)
    {
        var deteccion = new DeteccionInactiva();
        servicios.AddSingleton(almacen);
        servicios.AddSingleton(whatsApp);
        servicios.AddSingleton(automatizaciones);
        servicios.AddSingleton(avisos);
        servicios.AddSingleton<IAlertaCriticaService>(deteccion);
        servicios.AddSingleton<IIntencionConversacionService>(deteccion);
        servicios.AddScoped<IDescarteCambiosPendientes>(sp => sp.GetRequiredService<CaeManagerDbContext>());
        servicios.AddScoped<IEventoWebhookRepository, EventoWebhookRepository>();
        servicios.AddScoped<IConexionIntegracionRepository, ConexionIntegracionRepository>();
        servicios.AddScoped<ILineaWhatsAppRepository, LineaWhatsAppRepository>();
        servicios.AddScoped<IConversacionRepository, ConversacionRepository>();
        servicios.AddScoped<IContactoWhatsAppRepository, ContactoWhatsAppRepository>();
        servicios.AddScoped<IEmpresaRepository, EmpresaRepository>();
        servicios.AddScoped(sp => FijarResponsableBuzonBajoRlsTests.Elegibilidad(
            sp.GetRequiredService<CaeManagerDbContext>(), sp.GetRequiredService<ITenantActual>()));
        servicios.AddScoped(sp => FijarResponsableBuzonBajoRlsTests.Retenida(
            sp.GetRequiredService<CaeManagerDbContext>(), sp.GetRequiredService<ITenantActual>()));
        servicios.AddScoped<ITransaccionDeComando>(sp => new TransaccionDeComando(sp.GetRequiredService<CaeManagerDbContext>()));
        servicios.AddScoped<IngestaWebhookWhatsAppService>();
    }

    private static async Task EjecutarUnCicloAsync(IServiceScopeFactory ambitoFactory, RegistroDeAvisos registro)
    {
        var lider = new LiderDeUnCiclo();
        using var servicio = new IngestaWebhookWhatsAppHostedService(ambitoFactory, lider,
            new SenalIngestaWhatsApp(), TimeProvider.System, registro);
        await servicio.StartAsync(CancellationToken.None);
        try
        {
            await lider.CicloTerminado.Task.WaitAsync(TimeSpan.FromSeconds(30));
        }
        finally
        {
            await servicio.StopAsync(CancellationToken.None);
        }
    }

    private static void RegistrarConsulta(IServiceCollection servicios, bool fallar = false)
    {
        servicios.AddScoped<CompensacionBlobsHuerfanosIngesta.ConsultarClavesConfirmadas>(sp => fallar
            ? (_, _, _) => throw new TimeoutException("No se pudo comprobar la clave huerfano.pdf.")
            : sp.GetRequiredService<CaeManagerDbContext>().ObtenerClavesAdjuntosConfirmadosAsync);
    }

    private static async Task CrearTenantsAsync(ArnesDeArranqueRuntime arnes, params Tenant[] tenants)
    {
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>().UseNpgsql(arnes.CadenaPropietario).Options;
        await using var contexto = new CaeManagerDbContext(opciones, new EphemeralDataProtectionProvider(), new TenantActualAmbiental());
        contexto.Tenants.AddRange(tenants);
        await contexto.SaveChangesAsync();
    }

    private static async Task<Guid> CrearAdministradorAsync(ArnesDeArranqueRuntime arnes, Guid tenantPropietarioId)
    {
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>().UseNpgsql(arnes.CadenaPropietario).Options;
        await using var contexto = new CaeManagerDbContext(opciones, new EphemeralDataProtectionProvider(), new TenantActualAmbiental());
        var id = Guid.NewGuid();
        contexto.Users.Add(new ApplicationUser
        {
            Id = id,
            TenantId = tenantPropietarioId,
            UserName = $"{id:N}@caemanager.local",
            NormalizedUserName = $"{id:N}@CAEMANAGER.LOCAL",
            Email = $"{id:N}@caemanager.local",
            NormalizedEmail = $"{id:N}@CAEMANAGER.LOCAL",
            NombreCompleto = "Administrador de prueba",
            EmailConfirmed = true,
            SecurityStamp = Guid.NewGuid().ToString(),
            ConcurrencyStamp = Guid.NewGuid().ToString(),
        });
        contexto.UserRoles.Add(new IdentityUserRole<Guid>
        {
            UserId = id,
            RoleId = await contexto.Roles.Where(r => r.Name == Roles.Administrador).Select(r => r.Id).SingleAsync(),
        });
        await contexto.SaveChangesAsync();
        return id;
    }

    private static async Task<EventoWebhook> CrearEventoAsync(
        ArnesDeArranqueRuntime arnes, Guid tenantPropietarioId, bool conRespuestaAutomatica = true, Guid? gestorFijo = null)
    {
        using var coordenada = AmbitoTenantExplicito.Establecer(tenantPropietarioId);
        await using var ambito = arnes.Servicios.CreateAsyncScope();
        var bd = ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        var conexion = new ConexionIntegracion("+34600000001", "Línea de prueba", proveedor: ProveedorIntegracion.WhatsApp);
        var linea = new LineaWhatsApp(conexion.Id, "123", "456", "+34600000001", "token-de-prueba",
            gestorFijo is null ? ModoAsignacionLinea.PoolInbound : ModoAsignacionLinea.GestorFijo, gestorFijo,
            mensajeAutoTriage: conRespuestaAutomatica ? "¿De qué empresa nos escribes?" : null);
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

    private sealed class RechazoDelGuardado(CaeManagerDbContext bd, Exception fallo, bool falloIntermedio) : IUnitOfWork
    {
        // En el caso intermedio también falla el guardado final del estado Pendiente y se alcanza la compensación.
        public Task<int> SaveChangesAsync(CancellationToken cancellationToken = default) =>
            bd.EventosWebhook.Local.Any(e => falloIntermedio || e.Estado == EstadoEventoWebhook.Completado)
                ? Task.FromException<int>(fallo)
                : bd.SaveChangesAsync(cancellationToken);
    }

    /// <summary>La primera transacción del comando se corta con un fallo transitorio antes de llegar a su operación.</summary>
    private sealed class CorteAlAbrirLaTransaccion : DbCommandInterceptor
    {
        public int Cortes { get; private set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (Cortes > 0 || !command.CommandText.Contains("pg_current_xact_id", StringComparison.Ordinal))
                return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);

            Cortes++;
            throw new PostgresException("Corte simulado.", "ERROR", "ERROR", PostgresErrorCodes.DeadlockDetected);
        }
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

    private sealed class AvisosPublicados : IPublisher
    {
        public int Publicados { get; private set; }

        public Task Publish(object notification, CancellationToken cancellationToken = default)
        {
            Publicados++;
            return Task.CompletedTask;
        }

        public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default)
            where TNotification : INotification => Publish((object)notification, cancellationToken);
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

        /// <summary>Como el almacén real: cada subida devuelve otra clave, aunque el nombre se repita.</summary>
        public bool ConClavesUnicas { get; init; }

        public Task<string> GuardarAsync(Stream contenido, string nombreArchivoOriginal, CancellationToken cancellationToken = default)
        {
            var clave = ConClavesUnicas ? $"{Subidas.Count + 1}-{nombreArchivoOriginal}" : nombreArchivoOriginal;
            Subidas.Add(clave);
            return Task.FromResult(clave);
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
        public bool FallaElSegundo { get; init; }

        public NotificacionWhatsAppDto ExtraerNotificacion(string payloadJson, string phoneNumberId) => new(phoneNumberId,
            [Mensaje("wamid.1", "confirmado.pdf"), Mensaje("wamid.2", "huerfano.pdf")], []);

        private static MensajeEntranteWhatsAppDto Mensaje(string wamid, string archivo) =>
            new(wamid, "+34600000002", null, "document", null, wamid, archivo, "application/pdf", DateTime.UtcNow);

        public Task<Result<MediaDescargadoWhatsAppDto>> DescargarMediaAsync(string tokenAcceso, string mediaId, CancellationToken cancellationToken) =>
            FallaElSegundo && mediaId == "wamid.2"
                ? throw new InvalidOperationException("Falla la descarga.")
                : Task.FromResult(Result.Exito(new MediaDescargadoWhatsAppDto([1], "application/pdf")));

        public Task<Result<string?>> EnviarTextoAsync(string tokenAcceso, string phoneNumberId, string telefonoDestino, string texto,
            CancellationToken cancellationToken)
        {
            Envios++;
            return Task.FromResult(Result.Exito<string?>("wamid.respuesta"));
        }

        public IReadOnlyList<string> ExtraerPhoneNumberIds(string payloadJson) => throw new NotSupportedException();
        public IReadOnlyList<FragmentoWebhookWhatsAppDto> ParticionarPorPhoneNumberId(string payloadJson) => throw new NotSupportedException();
    }
}
