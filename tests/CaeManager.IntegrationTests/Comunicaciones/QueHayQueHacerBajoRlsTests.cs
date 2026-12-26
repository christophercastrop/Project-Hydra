using System.Data;
using System.Data.Common;
using CaeManager.Application.Centros.Queries.ObtenerCanalesGestionDeCentro;
using CaeManager.Application.Comercial.LineaOutbound;
using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones;
using CaeManager.Application.Comunicaciones.AlertasCriticas;
using CaeManager.Application.Comunicaciones.Matching;
using CaeManager.Application.Comunicaciones.Queries.ObtenerConversacionPorId;
using CaeManager.Application.Comunicaciones.Queries.ObtenerConversaciones;
using CaeManager.Application.Comunicaciones.Queries.ObtenerIntencionConversacion;
using CaeManager.Application.Comunicaciones.Queries.ObtenerMensajesBuzonPersonal;
using CaeManager.Application.Comunicaciones.Queries.ObtenerNotasInternasConversacion;
using CaeManager.Application.Comunicaciones.Queries.ObtenerQueHayQueHacer;
using CaeManager.Application.Comunicaciones.Queries.ObtenerRecordatorioPropuestoConversacion;
using CaeManager.Application.Comunicaciones.Queries.ObtenerRepartoAdjuntos;
using CaeManager.Application.DependencyInjection;
using CaeManager.Application.Gestiones.Queries.ObtenerGestiones;
using CaeManager.Application.Plataforma;
using CaeManager.Application.Visitas.Queries.ObtenerDocumentacionVisita;
using CaeManager.Domain.AltaAutonoma;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Comercial;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Configuracion;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Gestiones;
using CaeManager.Domain.Integraciones;
using CaeManager.Domain.Operaciones;
using CaeManager.Domain.Plataforma;
using CaeManager.Domain.Tenants;
using CaeManager.Domain.Trabajadores;
using CaeManager.Domain.Visitas;
using CaeManager.Infrastructure.Autorizacion;
using CaeManager.Infrastructure.Comunicaciones;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Interceptors;
using CaeManager.Infrastructure.Persistence.Repositories;
using Microsoft.Extensions.Options;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using SesionPrivilegiadaActual = CaeManager.Infrastructure.Plataforma.SesionPrivilegiadaActual;

namespace CaeManager.IntegrationTests.Comunicaciones;

/// <summary>
/// GD-21, «Qué hay que hacer»: los filtros del listado de Gestiones (<c>GestionId</c> y <c>MensajeOrigenIds</c>) y la
/// consulta completa contra PostgreSQL, leyendo <b>como <c>cae_app_runtime</c></b> con los interceptores de sellado y de
/// sesión RLS de producción. La siembra va como propietario de la base, porque no es lo que se mide.
///
/// Dos Tenants propietarios con los mismos datos. En cada uno, además de la Gestión nacida del mensaje, hay una manual del
/// mismo Centro y otra nacida de otro hilo: sin el filtro, la lista las traería. El Gestor CAE sin Asignación de Cartera
/// sobre el Centro abre el hilo, pero no ve sus Gestiones ni su documentación. La Asignación de Cartera incluye los
/// identificadores de los dos Tenants propietarios: lo ajeno solo lo excluyen RLS y los filtros de Tenant.
///
/// Las dos pruebas de concurrencia escriben por otra conexión a mitad de la composición: nada de lo confirmado después de
/// abrir la instantánea puede aparecer en la lista. Y otras escriben antes de preguntar, sobre un contexto que ya había
/// memoizado o rastreado el estado anterior: ahí decide lo que hay en la base. Las de <see cref="LecturaConVisibilidad"/>
/// comprueban además que lo memoizado dentro de la instantánea no queda para la consulta siguiente del mismo ámbito.
///
/// Las demás consultas que devuelven texto de una conversación (el detalle, el reparto de adjuntos, las notas internas, el
/// recordatorio propuesto, la alerta crítica, la bandeja y el buzón personal) se miden aquí con la misma carrera, porque usan la
/// misma pieza y el mismo arnés.
/// </summary>
public class QueHayQueHacerBajoRlsTests : IAsyncLifetime
{
    private readonly string _cadenaConexion = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private Guid _tenantSesion;
    private Bloque _propio = null!;
    private Bloque _ajeno = null!;

    private CaeManagerDbContext ContextoPropietario()
    {
        var tenantPorAmbito = new TenantActualPorAmbito();
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(_cadenaConexion, npgsql => npgsql.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"))
            .AddInterceptors(new TenantSelladoInterceptor(tenantPorAmbito))
            .Options;
        return new CaeManagerDbContext(opciones, new EphemeralDataProtectionProvider(), tenantPorAmbito);
    }

    public async Task InitializeAsync()
    {
        await using var propietario = ContextoPropietario();
        await propietario.Database.MigrateAsync();

        var tenantSesion = new Tenant("Tenant propietario de la sesión");
        var tenantAjeno = new Tenant("Tenant propietario ajeno");
        propietario.Tenants.AddRange(tenantSesion, tenantAjeno);
        await propietario.SaveChangesAsync();
        _tenantSesion = tenantSesion.Id;

        _propio = await SembrarAsync(propietario, tenantSesion.Id);
        _ajeno = await SembrarAsync(propietario, tenantAjeno.Id);
    }

    public Task DisposeAsync() => BaseDatosPostgresDePruebas.EliminarAsync(_cadenaConexion);

    [Fact]
    public async Task El_listado_filtra_por_mensaje_de_origen_y_por_Gestion_sin_salir_del_Tenant_ni_de_la_cartera()
    {
        await using var runtime = ContextoRuntime();
        var conCartera = Gestiones(runtime, ConCartera(_propio));
        async Task<List<Guid>> IdsAsync(ObtenerGestionesQueryHandler handler, ObtenerGestionesQuery consulta) =>
            (await handler.Handle(consulta, CancellationToken.None)).Elementos.Select(g => g.Id).ToList();

        (await IdsAsync(conCartera, new ObtenerGestionesQuery(null, null, null))).Should().BeEquivalentTo(
            [_propio.GestionDelHiloId, _propio.GestionManualId, _propio.GestionDeOtroHiloId],
            "control: sin filtros salen las tres del Tenant propietario de la sesión y ninguna del ajeno");
        (await IdsAsync(conCartera, new ObtenerGestionesQuery(null, null, null, MensajeOrigenIds: [_propio.MensajeId])))
            .Should().Equal(_propio.GestionDelHiloId);
        (await IdsAsync(conCartera, new ObtenerGestionesQuery(null, null, null, MensajeOrigenIds: [])))
            .Should().BeEmpty();
        (await IdsAsync(conCartera, new ObtenerGestionesQuery(null, null, null, MensajeOrigenIds: [_ajeno.MensajeId])))
            .Should().BeEmpty("el mensaje de origen es de otro Tenant propietario");
        (await IdsAsync(conCartera, new ObtenerGestionesQuery(null, null, null, GestionId: _propio.GestionManualId)))
            .Should().Equal(_propio.GestionManualId);
        (await IdsAsync(conCartera, new ObtenerGestionesQuery(null, null, null, GestionId: _ajeno.GestionDelHiloId)))
            .Should().BeEmpty();

        var sinCartera = Gestiones(runtime, SinCartera(_propio));
        (await IdsAsync(sinCartera, new ObtenerGestionesQuery(null, null, null, MensajeOrigenIds: [_propio.MensajeId])))
            .Should().BeEmpty();
        (await IdsAsync(sinCartera, new ObtenerGestionesQuery(null, null, null, GestionId: _propio.GestionDelHiloId)))
            .Should().BeEmpty();
    }

    [Fact]
    public async Task La_consulta_completa_compone_solo_lo_del_hilo_para_quien_tiene_cartera()
    {
        await using var runtime = ContextoRuntime();
        var alcance = ConCartera(_propio);

        var desdeHilo = await PreguntarAsync(runtime, alcance, new(ConversacionId: _propio.ConversacionId));
        var desdeGestion = await PreguntarAsync(runtime, alcance, new(GestionId: _propio.GestionDelHiloId));

        desdeHilo.Should().NotBeNull();
        desdeHilo!.Select(t => t.Tipo).Should().Equal(
            TipoTareaPorHacer.ContestarMensaje, TipoTareaPorHacer.AveriguarAccesoAlCentro,
            TipoTareaPorHacer.PedirDocumento, TipoTareaPorHacer.CompletarGestion);
        desdeHilo!.Single(t => t.Tipo == TipoTareaPorHacer.CompletarGestion).Fuente.Id.Should().Be(_propio.GestionDelHiloId);
        desdeGestion.Should().BeEquivalentTo(desdeHilo, o => o.WithStrictOrdering());

        (await PreguntarAsync(runtime, alcance, new(ConversacionId: _ajeno.ConversacionId))).Should().BeNull();
        (await PreguntarAsync(runtime, alcance, new(GestionId: _ajeno.GestionDelHiloId))).Should().BeNull();
    }

    [Fact]
    public async Task Sin_cartera_sobre_el_Centro_no_salen_Gestiones_ni_documentacion()
    {
        await using var runtime = ContextoRuntime();
        var alcance = SinCartera(_propio);

        var desdeHilo = await PreguntarAsync(runtime, alcance, new(ConversacionId: _propio.ConversacionId));

        desdeHilo.Should().NotBeNull();
        desdeHilo!.Select(t => t.Tipo).Should().Equal(TipoTareaPorHacer.ContestarMensaje);
        (await PreguntarAsync(runtime, alcance, new(GestionId: _propio.GestionDelHiloId))).Should().BeNull();
    }

    [Fact]
    public async Task Un_hilo_reasignado_entre_la_comprobacion_y_los_mensajes_no_enseña_lo_que_llega_despues()
    {
        var alLeerMensajes = new AlLeerPorPrimeraVez("FROM \"Mensajes\"", async () =>
        {
            using var ambito = AmbitoTenantExplicito.Establecer(_tenantSesion);
            await using var propietario = ContextoPropietario();
            var otroCliente = Empresa.CrearComoCliente("Cliente fuera de cartera S.L.", "B12345674", false, null, null);
            propietario.Empresas.Add(otroCliente);
            await propietario.SaveChangesAsync();
            var conversacion = await propietario.Conversaciones.SingleAsync(c => c.Id == _propio.ConversacionId);
            conversacion.AsignarCliente(otroCliente.Id);
            propietario.Mensajes.Add(new Mensaje(conversacion.Id, DireccionMensaje.Entrante, CanalConversacion.Correo,
                "obra@otro.local", "<p>Posterior a la reasignación</p>", DateTime.UtcNow));
            await propietario.SaveChangesAsync();
        });
        await using var runtime = ContextoRuntime(alLeerMensajes);

        var tareas = await PreguntarAsync(runtime, ConCartera(_propio), new(ConversacionId: _propio.ConversacionId));

        alLeerMensajes.Ejecutado.Should().BeTrue("control: la reasignación ocurre a mitad de la composición");
        tareas!.Single(t => t.Tipo == TipoTareaPorHacer.ContestarMensaje).Fuente.Id.Should().Be(_propio.MensajeId);
        alLeerMensajes.Transacciones.Should().ContainSingle("todas las consultas compuestas leen en la misma transacción")
            .Which.Should().NotBeNull();
        (await PreguntarAsync(runtime, ConCartera(_propio), new(ConversacionId: _propio.ConversacionId)))
            .Should().BeNull("control: fuera de la instantánea el hilo ya no está en la cartera");
    }

    [Fact]
    public async Task El_detalle_de_un_hilo_en_triaje_reasignado_a_mitad_de_lectura_no_trae_el_correo_que_entra_despues()
    {
        var hilo = await SembrarHiloEnTriajeAsync();
        var carrera = ReasignarYEscribirAlLeer("FROM \"Mensajes\"", hilo.ConversacionId);
        await using var runtime = ContextoRuntime(carrera);
        var emisor = new EmisorSobrePostgres(runtime, ConTriaje(), null);

        var detalle = await emisor.Send(new ObtenerConversacionPorIdQuery(hilo.ConversacionId));

        carrera.Ejecutado.Should().BeTrue("control: la reasignación ocurre entre la autorización y la lectura de los mensajes");
        var mensaje = detalle!.Mensajes.Should().ContainSingle("el correo posterior a la reasignación no se devuelve").Subject;
        mensaje.Id.Should().Be(hilo.MensajeId);
        mensaje.Adjuntos.Should().ContainSingle().Which.NombreArchivo.Should().Be("anterior.pdf");
        carrera.Transacciones.Should().ContainSingle("el detalle entero se lee en la misma transacción").Which.Should().NotBeNull();
        (await emisor.Send(new ObtenerConversacionPorIdQuery(hilo.ConversacionId)))
            .Should().BeNull("control: fuera de la instantánea el hilo ya no está en la Asignación de Cartera");
    }

    [Fact]
    public async Task El_reparto_de_un_hilo_en_triaje_reasignado_a_mitad_de_lectura_no_trae_el_adjunto_que_entra_despues()
    {
        var hilo = await SembrarHiloEnTriajeAsync();
        var carrera = ReasignarYEscribirAlLeer("FROM \"AdjuntosMensaje\"", hilo.ConversacionId);
        await using var runtime = ContextoRuntime(carrera);
        Task<IReadOnlyList<AdjuntoRepartoDto>> LeerAsync() => new ObtenerRepartoAdjuntosQueryHandler(
                runtime, ConTriaje(), PoliticaNotaInternaPruebas.Con("GestorCae"), runtime, runtime,
                new SesionPrivilegiadaAusente(), LecturaConVisibilidadPruebas.Sobre(runtime))
            .Handle(new ObtenerRepartoAdjuntosQuery(hilo.ConversacionId), CancellationToken.None);

        var reparto = await LeerAsync();

        carrera.Ejecutado.Should().BeTrue("control: la reasignación ocurre entre la autorización y la lectura de los adjuntos");
        reparto.Should().ContainSingle().Which.NombreArchivo.Should().Be("anterior.pdf");
        carrera.Transacciones.Should().ContainSingle().Which.Should().NotBeNull();
        (await LeerAsync()).Should().BeEmpty("control: fuera de la instantánea el hilo ya no está en la Asignación de Cartera");
    }

    [Fact]
    public async Task Las_notas_de_un_hilo_en_triaje_reasignado_a_mitad_de_lectura_no_traen_la_que_se_escribe_despues()
    {
        var hilo = await SembrarHiloEnTriajeAsync();
        var carrera = ReasignarYEscribirAlLeer("FROM \"NotasInternasConversacion\"", hilo.ConversacionId);
        await using var runtime = ContextoRuntime(carrera);
        Task<IReadOnlyList<NotaInternaDetalleDto>> LeerAsync() => new ObtenerNotasInternasConversacionQueryHandler(
                runtime, ConTriaje(), new CurrentUserServiceFalso(Guid.NewGuid(), "GestorCae", tenantOrigenId: _tenantSesion),
                new SesionPrivilegiadaAusente(), LecturaConVisibilidadPruebas.Sobre(runtime))
            .Handle(new ObtenerNotasInternasConversacionQuery(hilo.ConversacionId), CancellationToken.None);

        var notas = await LeerAsync();

        carrera.Ejecutado.Should().BeTrue("control: la reasignación ocurre entre la autorización y la lectura de las notas");
        notas.Should().ContainSingle().Which.Texto.Should().Be("Nota anterior");
        carrera.Transacciones.Should().ContainSingle().Which.Should().NotBeNull();
        (await LeerAsync()).Should().BeEmpty("control: fuera de la instantánea el hilo ya no está en la Asignación de Cartera");
    }

    /// <summary>
    /// Con el calendario de plazos de producción. La reasignación ocurre justo antes del recuento o justo antes de los mensajes, y
    /// detrás del correo posterior sale una respuesta: fuera de la instantánea el total bajaría en uno y la fila perdería su plazo.
    /// </summary>
    [Theory]
    [InlineData("SELECT count(*)")]
    [InlineData("FROM \"Mensajes\"")]
    public async Task La_bandeja_con_un_hilo_en_triaje_reasignado_a_mitad_de_lectura_no_trae_el_correo_que_entra_despues(string alLeer)
    {
        var hilo = await SembrarHiloEnTriajeAsync();
        // La Asignación de Operación raíz da el Operador CAE del hilo, y con él el calendario de su plazo.
        await SembrarCarteraUniversalAsync();
        var carrera = ReasignarYEscribirAlLeer(alLeer, hilo.ConversacionId, (propietario, posterior) =>
        {
            propietario.Mensajes.Add(new Mensaje(posterior.ConversacionId, DireccionMensaje.Saliente, CanalConversacion.Correo,
                "comunicaciones@operador.local", "<p>Respuesta posterior</p>", posterior.FechaUtc.AddMinutes(1)));
            return Task.CompletedTask;
        });
        async Task<(int Total, ConversacionListaDto? Fila)> LeerAsync(CaeManagerDbContext contexto)
        {
            var tenant = new TenantActualDeLaPeticion(_tenantSesion);
            // Resolver las operaciones no usa el directorio ni las notificaciones.
            var plazos = new PlazosConversacionService(
                new ContextoOperativoConversacionService(contexto, tenant, null!, null!, null!, null!),
                Options.Create(new CalendariosOperadorCaeOptions()));
            var pagina = await new ObtenerConversacionesQueryHandler(
                    contexto, contexto, contexto, contexto, contexto, contexto, ConTriaje(), new CurrentUserServiceFalso(rol: "GestorCae"),
                    tenant, LecturaConVisibilidadPruebas.Sobre(contexto), plazos)
                .Handle(new ObtenerConversacionesQuery(), CancellationToken.None);
            return (pagina.TotalElementos, pagina.Elementos.SingleOrDefault(c => c.Id == hilo.ConversacionId));
        }

        await using var sinCarrera = ContextoRuntime();
        var antes = await LeerAsync(sinCarrera);
        antes.Fila!.VencimientoSlaUtc.Should().NotBeNull("control: el hilo tiene plazo antes de la reasignación");
        await using var runtime = ContextoRuntime(carrera);

        var (total, fila) = await LeerAsync(runtime);

        carrera.Ejecutado.Should().BeTrue("control: la reasignación ocurre después de decidir la visibilidad");
        total.Should().Be(antes.Total, "el recuento es de la misma foto que la página");
        fila!.PreviewUltimoMensaje.Should().Contain("anterior.pdf");
        fila.TotalMensajes.Should().Be(1);
        fila.VencimientoSlaUtc.Should().Be(antes.Fila.VencimientoSlaUtc, "el plazo corre con los mensajes de la misma foto");
        carrera.Transacciones.Should().ContainSingle("la página entera se lee en la misma transacción").Which.Should().NotBeNull();
        var despues = await LeerAsync(runtime);
        despues.Fila.Should().BeNull("control: fuera de la instantánea el hilo ya no está en la Asignación de Cartera");
        despues.Total.Should().Be(antes.Total - 1);
    }

    [Fact]
    public async Task La_alerta_critica_de_un_hilo_en_triaje_reasignado_a_mitad_de_lectura_no_es_la_que_se_detecta_despues()
    {
        var hilo = await SembrarHiloEnTriajeAsync();
        using (AmbitoTenantExplicito.Establecer(_tenantSesion))
        {
            await using var siembra = ContextoPropietario();
            siembra.AlertasCriticasConversacion.Add(AlertaDe(
                await siembra.Mensajes.SingleAsync(m => m.Id == hilo.MensajeId), "Alerta anterior"));
            await siembra.SaveChangesAsync();
        }
        var carrera = ReasignarYEscribirAlLeer("FROM \"AlertasCriticasConversacion\"", hilo.ConversacionId, async (propietario, posterior) =>
        {
            // Una sola Pendiente por conversación: la anterior se resuelve antes de detectar la nueva.
            (await propietario.AlertasCriticasConversacion.SingleAsync(a => a.ConversacionId == hilo.ConversacionId))
                .Resolver(confirmarYDerivar: false, Guid.NewGuid(), DateTime.UtcNow);
            await propietario.SaveChangesAsync();
            propietario.AlertasCriticasConversacion.Add(AlertaDe(posterior, "Alerta posterior"));
        });
        await using var runtime = ContextoRuntime(carrera);
        var tenant = new TenantActualDeLaPeticion(_tenantSesion);
        var gestorCae = new CurrentUserServiceFalso(Guid.NewGuid(), "GestorCae", tenantOrigenId: _tenantSesion);
        // Un Gestor CAE no resuelve alertas: el directorio no se consulta.
        Task<AlertaCriticaDto?> LeerAsync() => new ObtenerAlertaCriticaQueryHandler(
                new AlertaCriticaRepository(runtime, tenant),
                new AccesoAlertaCritica(gestorCae, new SesionPrivilegiadaAusente(), tenant, runtime, ConTriaje(), directorio: null!),
                LecturaConVisibilidadPruebas.Sobre(runtime))
            .Handle(new ObtenerAlertaCriticaQuery(hilo.ConversacionId), CancellationToken.None);

        var alerta = await LeerAsync();

        carrera.Ejecutado.Should().BeTrue("control: la reasignación ocurre entre la autorización y la lectura de la alerta");
        alerta!.Texto.Should().Be("Alerta anterior");
        alerta.Estado.Should().Be(EstadoAlertaCritica.Pendiente);
        carrera.Transacciones.Should().ContainSingle().Which.Should().NotBeNull();
        (await LeerAsync()).Should().BeNull("control: fuera de la instantánea el hilo ya no está en la Asignación de Cartera");
    }

    [Fact]
    public async Task El_recordatorio_de_un_hilo_en_triaje_reasignado_a_mitad_de_lectura_no_va_al_remitente_que_escribe_despues()
    {
        var hilo = await SembrarHiloEnTriajeAsync();
        using (AmbitoTenantExplicito.Establecer(_tenantSesion))
        {
            await using var siembra = ContextoPropietario();
            var ahora = DateTime.UtcNow;
            var conversacion = await siembra.Conversaciones.SingleAsync(c => c.Id == hilo.ConversacionId);
            conversacion.CambiarEstado(EstadoConversacion.EsperandoRespuestaExterna, ahora.AddDays(-10)).EsExitoso.Should().BeTrue();
            siembra.PropuestasRecordatorioConversacion.Add(
                PropuestaRecordatorioConversacion.ProponerSiCorresponde(conversacion, ahora, new CalendarioLaboralOperadorCae([]))!);
            await siembra.SaveChangesAsync();
        }
        var carrera = ReasignarYEscribirAlLeer("FROM \"Mensajes\"", hilo.ConversacionId);
        await using var runtime = ContextoRuntime(carrera);
        Task<RecordatorioPropuestoDto?> LeerAsync() => new ObtenerRecordatorioPropuestoConversacionQueryHandler(
                runtime, ConTriaje(), LecturaConVisibilidadPruebas.Sobre(runtime))
            .Handle(new ObtenerRecordatorioPropuestoConversacionQuery(hilo.ConversacionId), CancellationToken.None);

        var recordatorio = await LeerAsync();

        carrera.Ejecutado.Should().BeTrue("control: la reasignación ocurre entre la autorización y la lectura del destinatario");
        recordatorio!.Destinatario.Should().Be("anterior@otro.local");
        carrera.Transacciones.Should().ContainSingle().Which.Should().NotBeNull();
        (await LeerAsync()).Should().BeNull("control: fuera de la instantánea el hilo ya no está en la Asignación de Cartera");
    }

    /// <summary>El buzón personal no se decide por Asignación de Cartera sino por su Gestor CAE propietario, que cambia a mitad.</summary>
    [Fact]
    public async Task El_buzon_personal_que_cambia_de_Gestor_CAE_a_mitad_de_lectura_no_trae_el_correo_que_entra_despues()
    {
        var gestorCaeId = Guid.NewGuid();
        Guid conversacionId;
        Guid buzonId;
        using (AmbitoTenantExplicito.Establecer(_tenantSesion))
        {
            await using var siembra = ContextoPropietario();
            var buzon = new ConexionIntegracion("gestora@operador.local", "Buzón personal", gestorPropietarioId: gestorCaeId);
            siembra.ConexionesIntegracion.Add(buzon);
            await siembra.SaveChangesAsync();
            var conversacion = new Conversacion("Correo del buzón personal");
            conversacion.AsociarConexion(buzon.Id, "hilo-personal");
            siembra.Conversaciones.Add(conversacion);
            await siembra.SaveChangesAsync();
            AgregarCorreoConAdjuntoYNota(siembra, conversacion.Id, "anterior.pdf", "Nota anterior", DateTime.UtcNow.AddHours(-1));
            await siembra.SaveChangesAsync();
            (conversacionId, buzonId) = (conversacion.Id, buzon.Id);
        }
        var carrera = new AlLeerPorPrimeraVez("FROM \"Mensajes\"", async () =>
        {
            using var ambito = AmbitoTenantExplicito.Establecer(_tenantSesion);
            await using var propietario = ContextoPropietario();
            (await propietario.ConexionesIntegracion.Where(c => c.Id == buzonId)
                .ExecuteUpdateAsync(s => s.SetProperty(c => c.GestorPropietarioId, (Guid?)Guid.NewGuid()))).Should().Be(1);
            AgregarCorreoConAdjuntoYNota(propietario, conversacionId, "posterior.pdf", "Nota posterior", DateTime.UtcNow);
            await propietario.SaveChangesAsync();
        });
        var gestorCae = new CurrentUserServiceFalso(gestorCaeId, "GestorCae", tenantOrigenId: _tenantSesion);
        await using var runtime = ContextoRuntimeDe(gestorCae, new SinClienteActivo(), carrera);
        Task<IReadOnlyList<MensajeBuzonPersonalDto>> LeerAsync() => new ObtenerMensajesBuzonPersonalQueryHandler(
                runtime, runtime, runtime, gestorCae, LecturaConVisibilidadPruebas.Sobre(runtime))
            .Handle(new ObtenerMensajesBuzonPersonalQuery(), CancellationToken.None);

        var mensajes = await LeerAsync();

        carrera.Ejecutado.Should().BeTrue("control: el buzón cambia de Gestor CAE entre la titularidad y la lectura de los mensajes");
        mensajes.Should().ContainSingle().Which.Remitente.Should().Be("anterior@otro.local");
        carrera.Transacciones.Should().ContainSingle().Which.Should().NotBeNull();
        (await LeerAsync()).Should().BeEmpty("control: fuera de la instantánea el buzón ya no es suyo");
    }

    private AlertaCriticaConversacion AlertaDe(Mensaje mensaje, string texto) =>
        new(mensaje, texto, "inspección", _tenantSesion, DateTime.UtcNow);

    /// <summary>Una conversación de un buzón, sin Cliente empresarial todavía, con un correo, su adjunto y una nota interna.</summary>
    private async Task<(Guid ConversacionId, Guid MensajeId)> SembrarHiloEnTriajeAsync()
    {
        using var ambito = AmbitoTenantExplicito.Establecer(_tenantSesion);
        await using var propietario = ContextoPropietario();
        var buzon = new ConexionIntegracion("comunicaciones@operador.local", "Buzón compartido");
        propietario.ConexionesIntegracion.Add(buzon);
        await propietario.SaveChangesAsync();
        var conversacion = new Conversacion("Sin Cliente empresarial todavía");
        conversacion.AsociarConexion(buzon.Id, "hilo-en-triaje");
        propietario.Conversaciones.Add(conversacion);
        await propietario.SaveChangesAsync();
        var mensaje = AgregarCorreoConAdjuntoYNota(propietario, conversacion.Id, "anterior.pdf", "Nota anterior", DateTime.UtcNow.AddHours(-1));
        await propietario.SaveChangesAsync();
        return (conversacion.Id, mensaje.Id);
    }

    /// <summary>
    /// Justo antes de la primera lectura que contiene <paramref name="texto"/>, por otra conexión: la conversación pasa a un
    /// Cliente empresarial fuera de la Asignación de Cartera de quien lee y le entran otro correo, otro adjunto y otra nota.
    /// </summary>
    /// <param name="ademas">Lo que además escribe la prueba a partir del correo que acaba de entrar.</param>
    private AlLeerPorPrimeraVez ReasignarYEscribirAlLeer(
        string texto, Guid conversacionId, Func<CaeManagerDbContext, Mensaje, Task>? ademas = null) => new(texto, async () =>
    {
        using var ambito = AmbitoTenantExplicito.Establecer(_tenantSesion);
        await using var propietario = ContextoPropietario();
        var otroCliente = Empresa.CrearComoCliente("Cliente fuera de cartera S.L.", "B12345674", false, null, null);
        propietario.Empresas.Add(otroCliente);
        await propietario.SaveChangesAsync();
        (await propietario.Conversaciones.SingleAsync(c => c.Id == conversacionId)).AsignarCliente(otroCliente.Id);
        var posterior = AgregarCorreoConAdjuntoYNota(propietario, conversacionId, "posterior.pdf", "Nota posterior", DateTime.UtcNow);
        await propietario.SaveChangesAsync();
        if (ademas is null) return;
        await ademas(propietario, posterior);
        await propietario.SaveChangesAsync();
    });

    /// <summary>El correo lleva id externo (a un entrante sin él no se le responde) y un remitente propio de cada archivo.</summary>
    private static Mensaje AgregarCorreoConAdjuntoYNota(
        CaeManagerDbContext propietario, Guid conversacionId, string archivo, string nota, DateTime fechaUtc)
    {
        var mensaje = new Mensaje(
            conversacionId, DireccionMensaje.Entrante, CanalConversacion.Correo,
            $"{Path.GetFileNameWithoutExtension(archivo)}@otro.local", $"<p>{archivo}</p>", fechaUtc, $"ext-{archivo}");
        mensaje.AgregarAdjunto(archivo, "application/pdf", 2, $"clave/{archivo}");
        propietario.Mensajes.Add(mensaje);
        propietario.NotasInternasConversacion.Add(new NotaInternaConversacion(conversacionId, Guid.NewGuid(), nota, fechaUtc));
        return mensaje;
    }

    /// <summary>Asignación de Cartera restringida al Cliente empresarial sembrado, con la cola de triaje abierta.</summary>
    private AlcanceDatosServiceFalso ConTriaje() =>
        new(clienteIds: [_propio.ClienteEmpresarialId], centroIds: [], empresaIds: [], trabajadorIds: [], triajeVisible: true);

    [Fact]
    public async Task Completar_una_Gestion_entre_dos_paginas_no_hace_desaparecer_otra()
    {
        var esperadas = new List<Guid> { _propio.GestionDelHiloId };
        using (AmbitoTenantExplicito.Establecer(_tenantSesion))
        {
            await using var siembra = ContextoPropietario();
            var origen = await siembra.Gestiones.SingleAsync(g => g.Id == _propio.GestionDelHiloId);
            var otras = Enumerable.Range(0, 100).Select(_ =>
                new Gestion(origen.TrabajadorId, origen.CentroId, origen.TipoDocumentoId, _propio.MensajeId)).ToList();
            siembra.Gestiones.AddRange(otras);
            await siembra.SaveChangesAsync();
            esperadas.AddRange(otras.Select(g => g.Id));
        }

        var completada = false;
        async Task CompletarLaPrimeraAsync()
        {
            if (completada) return;
            completada = true;
            using var ambito = AmbitoTenantExplicito.Establecer(_tenantSesion);
            await using var otra = ContextoPropietario();
            (await otra.Gestiones.SingleAsync(g => g.Id == _propio.GestionDelHiloId)).Completar(DateTime.UtcNow);
            await otra.SaveChangesAsync();
        }
        await using var runtime = ContextoRuntime();

        var tareas = await PreguntarAsync(
            runtime, ConCartera(_propio), new(ConversacionId: _propio.ConversacionId), CompletarLaPrimeraAsync);

        completada.Should().BeTrue();
        tareas!.Where(t => t.Tipo == TipoTareaPorHacer.CompletarGestion).Select(t => t.Fuente.Id)
            .Should().BeEquivalentTo(esperadas, "cada Gestión sale una vez: ninguna se pierde ni se repite entre páginas");
    }

    [Fact]
    public async Task Dentro_de_una_transaccion_READ_COMMITTED_falla_cerrado()
    {
        await using var runtime = ContextoRuntime();
        await using var ambiente = await runtime.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted);

        var preguntar = () => PreguntarAsync(runtime, ConCartera(_propio), new(ConversacionId: _propio.ConversacionId));

        await preguntar.Should().ThrowAsync<InvalidOperationException>().WithMessage("*REPEATABLE READ*");
    }

    [Fact]
    public async Task La_cartera_revocada_despues_de_memoizarla_ya_no_abre_el_hilo()
    {
        var (gestorCae, carteraId) = await SembrarCarteraUniversalAsync();
        var usuario = new CurrentUserServiceFalso(gestorCae, "GestorCae", tenantOrigenId: _tenantSesion);
        await using var runtime = ContextoRuntimeDe(usuario, new SinClienteActivo());
        var alcance = new AlcanceDatosService(
            runtime, usuario, new TenantActualDeLaPeticion(_tenantSesion), new SesionPrivilegiadaAusente());
        var consulta = new ObtenerQueHayQueHacerQuery(ConversacionId: _propio.ConversacionId);
        // Sin descartar: con el alcance real, la salida de esta consulta vaciaría la memo que mide el control siguiente.
        (await PreguntarAsync(runtime, alcance, consulta, invalidador: new SinMemoDeAlcance()))
            .Should().NotBeNull("control: con la Asignación de Cartera vigente el hilo es visible, y el alcance queda memoizado");

        await RevocarCarteraAsync(carteraId);

        (await PreguntarAsync(runtime, alcance, consulta, invalidador: new SinMemoDeAlcance()))
            .Should().NotBeNull("control: sin descartar la memo, el alcance sigue concediendo el hilo");
        var invalidador = new InvalidadorObservado(runtime, alcance);
        (await PreguntarAsync(runtime, alcance, consulta, invalidador: invalidador)).Should().BeNull();
        invalidador.Aislamientos.Should().Equal(
            [IsolationLevel.RepeatableRead, IsolationLevel.RepeatableRead], "se descarta al entrar y al salir, dentro de la instantánea");
    }

    /// <summary>
    /// La Asignación de Cartera se revoca por otra conexión con la lista a medias. La lista en curso es de la foto anterior;
    /// la apertura del hilo que viene después, en el mismo ámbito y sin descartar nada por su cuenta, ya no puede usarla. Sin el
    /// descarte (<paramref name="descarta"/> falso) la memo calculada dentro de la instantánea sigue concediendo el hilo.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task La_cartera_revocada_durante_la_lista_no_queda_memoizada_para_la_consulta_siguiente(bool descarta)
    {
        var (gestorCae, carteraId) = await SembrarCarteraUniversalAsync();
        var usuario = new CurrentUserServiceFalso(gestorCae, "GestorCae", tenantOrigenId: _tenantSesion);
        await using var runtime = ContextoRuntimeDe(usuario, new SinClienteActivo());
        var alcance = new AlcanceDatosService(
            runtime, usuario, new TenantActualDeLaPeticion(_tenantSesion), new SesionPrivilegiadaAusente());
        var revocada = false;
        async Task RevocarUnaVezAsync()
        {
            if (revocada) return;
            revocada = true;
            await RevocarCarteraAsync(carteraId);
        }

        var tareas = await PreguntarAsync(
            runtime, alcance, new(ConversacionId: _propio.ConversacionId), RevocarUnaVezAsync,
            invalidador: descarta ? alcance : new SinMemoDeAlcance());
        var hiloDespues = await new EmisorSobrePostgres(runtime, alcance, null)
            .Send(new ObtenerConversacionPorIdQuery(_propio.ConversacionId));

        revocada.Should().BeTrue("control: la revocación se confirmó con la lista a medias");
        tareas.Should().NotBeNull("la lista en curso es de la instantánea abierta antes de revocar");
        if (descarta)
            hiloDespues.Should().BeNull("lo calculado dentro de la instantánea no decide la consulta siguiente");
        else
            hiloDespues.Should().NotBeNull("control: sin descartar al salir, la memo de la instantánea sigue concediendo el hilo");
    }

    /// <summary>
    /// El criterio de Outbound tiene su propia memo, que <see cref="IInvalidadorAlcance"/> no toca. El Tenant propietario pasa a
    /// solo Inbound por otra conexión, antes de la lectura o con ella a medias: antes, la lectura ya lo ve cerrado; a medias, la
    /// lectura sigue en su foto. En los dos casos la consulta siguiente del mismo ámbito lo ve cerrado.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task El_criterio_de_Outbound_que_cambia_en_otra_conexion_no_se_decide_con_una_memo(bool antesDeLeer)
    {
        await using var runtime = ContextoRuntime();
        await using var servicios = ServiciosDelCriterioDeOutbound(runtime);
        var criterio = new CriterioDeOutbound(servicios);
        Task<bool> CierraAsync(CancellationToken ct = default) =>
            criterio.CierraPorSoloInboundAsync(PapelActivo.TenantDeOrigen, ct);
        (await CierraAsync()).Should().BeFalse("control: sin Producto Contratado que lo declare, no es solo Inbound");
        if (antesDeLeer)
        {
            await ContratarSoloInboundAsync();
            (await CierraAsync()).Should().BeFalse("control: la memo sigue contestando lo anterior");
        }
        var pieza = new LecturaConVisibilidad(
            runtime, new SinMemoDeAlcance(), [criterio], new SesionPrivilegiadaAusente(), new CoordenadaSesionPrivilegiadaAusente(),
            MemoriasDePrueba.Crear(criterio, PapelActivo.TenantDeOrigen));

        var dentro = await pieza.EjecutarAsync<(bool Cierra, bool Acotada)>(async ct =>
        {
            var cierra = await CierraAsync(ct);
            if (!antesDeLeer) await ContratarSoloInboundAsync();
            return (cierra, AmbitoComunicacionesSoloInbound.Activo);
        }, sinAcceso: (true, true), CancellationToken.None);

        dentro.Cierra.Should().Be(antesDeLeer);
        dentro.Acotada.Should().Be(antesDeLeer, "el marco de la lectura sale de la misma foto que el criterio");
        (await CierraAsync()).Should().BeTrue("la consulta siguiente del mismo ámbito lee la base");
    }

    /// <summary>
    /// La guarda de la petición decidió que el Tenant activo no es solo Inbound y su marco sigue puesto. El Producto Contratado
    /// cambia con el detalle a medias: el que está en curso sale entero de su foto; el siguiente, bajo el mismo marco, ya no abre
    /// un hilo anclado a un Cliente empresarial.
    /// </summary>
    [Fact]
    public async Task El_detalle_se_acota_a_solo_Inbound_con_lo_que_dice_su_foto_y_no_con_lo_que_decidio_la_guarda()
    {
        var carrera = new AlLeerPorPrimeraVez("FROM \"Mensajes\"", ContratarSoloInboundAsync);
        await using var runtime = ContextoRuntime(carrera);
        await using var servicios = ServiciosDelCriterioDeOutbound(runtime);
        // Un criterio por lectura: aquí no se mide su memo, sino con qué foto se decide.
        Task<ConversacionDetalleDto?> LeerAsync() => new EmisorSobrePostgres(
                runtime, ConCartera(_propio), null, MemoriasDePrueba.Crear(new CriterioDeOutbound(servicios), PapelActivo.TenantDeOrigen))
            .Send(new ObtenerConversacionPorIdQuery(_propio.ConversacionId));
        using var guarda = AmbitoComunicacionesSoloInbound.Fijar(false);

        var detalle = await LeerAsync();

        carrera.Ejecutado.Should().BeTrue("control: el Producto Contratado cambia entre la autorización y la lectura de los mensajes");
        detalle!.Mensajes.Should().ContainSingle().Which.Id.Should().Be(_propio.MensajeId);
        carrera.Transacciones.Should().ContainSingle("el criterio se lee en la misma transacción que el detalle").Which.Should().NotBeNull();
        (await LeerAsync()).Should().BeNull();
        AmbitoComunicacionesSoloInbound.Activo.Should().BeFalse("el marco de la guarda se restaura al salir de la lectura");
    }

    /// <summary>El criterio de producción sobre el contexto que lee: su consulta va por la misma transacción.</summary>
    private ServiceProvider ServiciosDelCriterioDeOutbound(CaeManagerDbContext contexto) => new ServiceCollection()
        .AddSingleton<ITenantActual>(new TenantActualDeLaPeticion(_tenantSesion))
        .AddSingleton<ITenantSoloInbound>(new TenantSoloInboundService(contexto, TimeProvider.System))
        .BuildServiceProvider();

    [Fact]
    public async Task Una_Sesion_Privilegiada_vigente_lee_la_lista_del_Tenant_objetivo()
    {
        var (tecnico, _, sesionId) = await AbrirSesionPrivilegiadaAsync();
        var seleccion = new SesionSeleccionada(_tenantSesion, sesionId);
        await using var runtime = ContextoRuntimeDe(tecnico, seleccion);
        var sesion = new SesionPrivilegiadaActual(runtime, seleccion, tecnico);
        var alcance = new AlcanceDatosService(runtime, tecnico, new TenantActualDeLaPeticion(_tenantSesion), sesion);

        var tareas = await PreguntarAsync(
            runtime, alcance, new(ConversacionId: _propio.ConversacionId), invalidador: alcance, sesion: sesion);

        tareas.Should().NotBeNull();
        tareas!.Where(t => t.Tipo == TipoTareaPorHacer.CompletarGestion).Select(t => t.Fuente.Id)
            .Should().Equal(_propio.GestionDelHiloId);
        (await PreguntarAsync(runtime, alcance, new(ConversacionId: _ajeno.ConversacionId), invalidador: alcance, sesion: sesion))
            .Should().BeNull("la sesión solo alcanza su Tenant objetivo");
    }

    /// <summary>Una entrada por caso: la primera consulta deja memoizado que la sesión ya no resuelve, y la segunda no probaría nada.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Revocada_la_concesion_la_Sesion_Privilegiada_memoizada_ya_no_da_la_lista(bool desdeLaGestion)
    {
        var (tecnico, concesionId, sesionId) = await AbrirSesionPrivilegiadaAsync();
        var seleccion = new SesionSeleccionada(_tenantSesion, sesionId);
        await using var runtime = ContextoRuntimeDe(tecnico, seleccion);
        var sesion = new SesionPrivilegiadaActual(runtime, seleccion, tecnico);
        var alcance = new AlcanceDatosService(runtime, tecnico, new TenantActualDeLaPeticion(_tenantSesion), sesion);
        (await sesion.ObtenerAsync()).Should().NotBeNull("control: la sesión resuelve y queda memoizada");

        await using (var otra = ContextoPropietario())
        {
            (await otra.ConcesionesPrivilegio.SingleAsync(c => c.Id == concesionId)).Revocar(DateTime.UtcNow);
            await otra.SaveChangesAsync();
        }

        (await sesion.ObtenerAsync()).Should().NotBeNull("control: la memo todavía concede");
        ObtenerQueHayQueHacerQuery consulta = desdeLaGestion
            ? new(GestionId: _propio.GestionDelHiloId)
            : new(ConversacionId: _propio.ConversacionId);
        (await PreguntarAsync(runtime, alcance, consulta, invalidador: alcance, sesion: sesion)).Should().BeNull();
    }

    [Fact]
    public async Task Una_propuesta_de_Gestion_ya_rastreada_y_resuelta_despues_no_vuelve_a_salir()
    {
        Guid detalleId;
        using (AmbitoTenantExplicito.Establecer(_tenantSesion))
        {
            await using var siembra = ContextoPropietario();
            var sugerencia = new SugerenciaGestionCorreo(_propio.MensajeId, "Piden la formación de Elena Soto", 90);
            detalleId = sugerencia.AgregarDetalle(_propio.TrabajadorId, null, 90, 40).Id;
            siembra.SugerenciasGestionCorreo.Add(sugerencia);
            await siembra.SaveChangesAsync();
        }
        await using var runtime = ContextoRuntime();
        var rastreado = await runtime.DetallesSugerenciaGestionCorreo.SingleAsync(d => d.Id == detalleId);
        var consulta = new ObtenerQueHayQueHacerQuery(ConversacionId: _propio.ConversacionId);
        (await PreguntarAsync(runtime, ConCartera(_propio), consulta))
            .Should().Contain(t => t.Tipo == TipoTareaPorHacer.RevisarGestionPropuesta, "control: está pendiente");

        using (AmbitoTenantExplicito.Establecer(_tenantSesion))
        {
            await using var otra = ContextoPropietario();
            (await otra.DetallesSugerenciaGestionCorreo.SingleAsync(d => d.Id == detalleId)).Resolver(ResolucionSugerencia.Descartada);
            await otra.SaveChangesAsync();
        }

        (await PreguntarAsync(runtime, ConCartera(_propio), consulta))
            .Should().NotBeNull().And.NotContain(t => t.Tipo == TipoTareaPorHacer.RevisarGestionPropuesta);
        rastreado.Resuelta.Should().BeFalse("control: el contexto conserva rastreado el valor anterior");
    }

    [Fact]
    public async Task Una_intencion_ya_rastreada_y_confirmada_despues_decide_con_su_valor_de_la_base()
    {
        var conversacionId = await SembrarHiloConIntencionAsync();
        await using var runtime = ContextoRuntime();
        var rastreada = await runtime.IntencionesConversacion.SingleAsync(i => i.ConversacionId == conversacionId);
        var consulta = new ObtenerQueHayQueHacerQuery(ConversacionId: conversacionId);
        (await PreguntarAsync(runtime, ConCartera(_propio), consulta))
            .Should().NotBeNull().And.NotContain(t => t.Tipo == TipoTareaPorHacer.AnotarVisitaPedida, "control: sin confirmar y sin confianza alta");

        using (AmbitoTenantExplicito.Establecer(_tenantSesion))
        {
            await using var otra = ContextoPropietario();
            (await otra.IntencionesConversacion.SingleAsync(i => i.ConversacionId == conversacionId))
                .Confirmar(IntencionCae.CoordinacionAcceso);
            await otra.SaveChangesAsync();
        }

        (await PreguntarAsync(runtime, ConCartera(_propio), consulta))
            .Should().Contain(t => t.Tipo == TipoTareaPorHacer.AnotarVisitaPedida);
        rastreada.ConfirmadaPorPersona.Should().BeFalse("control: el contexto conserva rastreado el valor anterior");
    }

    /// <summary>
    /// El circuito tiene el hilo rastreado con su Cliente empresarial anterior. Otra conexión lo reasigna fuera de la cartera y
    /// cambia la intención: deciden las anclas de la base, no las rastreadas.
    /// </summary>
    [Fact]
    public async Task La_intencion_de_un_hilo_ya_rastreado_y_reasignado_fuera_de_la_cartera_no_se_devuelve()
    {
        var conversacionId = await SembrarHiloConIntencionAsync();
        await using var runtime = ContextoRuntime();
        var rastreado = await runtime.Conversaciones.SingleAsync(c => c.Id == conversacionId);
        var consulta = new ObtenerIntencionConversacionQuery(conversacionId);
        Task<IntencionConversacionDto?> IntencionAsync(Bloque cartera) =>
            new EmisorSobrePostgres(runtime, ConCartera(cartera), null).Send(consulta);
        (await IntencionAsync(_propio))!.IntencionActual
            .Should().Be(IntencionCae.CoordinacionAcceso, "control: antes de reasignar, el hilo está en la cartera");

        Guid otroClienteEmpresarialId;
        using (AmbitoTenantExplicito.Establecer(_tenantSesion))
        {
            await using var otra = ContextoPropietario();
            var otroCliente = Empresa.CrearComoCliente("Cliente fuera de cartera S.L.", "B12345674", false, null, null);
            otra.Empresas.Add(otroCliente);
            await otra.SaveChangesAsync();
            (await otra.Conversaciones.SingleAsync(c => c.Id == conversacionId)).AsignarCliente(otroCliente.Id);
            (await otra.IntencionesConversacion.SingleAsync(i => i.ConversacionId == conversacionId))
                .Confirmar(IntencionCae.UrgenciaAcceso);
            await otra.SaveChangesAsync();
            otroClienteEmpresarialId = otroCliente.Id;
        }

        (await IntencionAsync(_propio)).Should().BeNull();
        rastreado.ClienteId.Should().Be(_propio.ClienteEmpresarialId, "control: el contexto conserva rastreada el ancla anterior");
        (await IntencionAsync(_propio with { ClienteEmpresarialId = otroClienteEmpresarialId }))!.IntencionActual
            .Should().Be(IntencionCae.UrgenciaAcceso, "control: la intención cambiada existe y la ve quien tiene el hilo en su cartera");
    }

    [Fact]
    public async Task Una_sugerencia_de_Visita_ya_rastreada_y_cambiada_despues_sale_en_el_detalle_con_su_valor_de_la_base()
    {
        Guid sugerenciaId;
        using (AmbitoTenantExplicito.Establecer(_tenantSesion))
        {
            await using var siembra = ContextoPropietario();
            var sugerencia = new SugerenciaVisitaCorreo(_propio.MensajeId, _propio.CentroId, null, null, "Resumen anterior", 90, 90, 0);
            siembra.SugerenciasVisitaCorreo.Add(sugerencia);
            await siembra.SaveChangesAsync();
            sugerenciaId = sugerencia.Id;
        }
        await using var runtime = ContextoRuntime();
        var rastreada = await runtime.SugerenciasVisitaCorreo.SingleAsync(s => s.Id == sugerenciaId);

        using (AmbitoTenantExplicito.Establecer(_tenantSesion))
        {
            await using var otra = ContextoPropietario();
            (await otra.SugerenciasVisitaCorreo.Where(s => s.Id == sugerenciaId)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.Resumen, "Resumen de la base"))).Should().Be(1);
        }

        var detalle = await new EmisorSobrePostgres(runtime, ConCartera(_propio), null)
            .Send(new ObtenerConversacionPorIdQuery(_propio.ConversacionId));

        detalle!.Mensajes.Should().ContainSingle().Which.SugerenciaVisita!.Resumen.Should().Be("Resumen de la base");
        rastreada.Resumen.Should().Be("Resumen anterior", "control: el contexto conserva rastreado el valor anterior");
    }

    [Fact]
    public async Task Las_conversaciones_abiertas_del_Cliente_empresarial_salen_con_su_estado_de_la_base_aunque_esten_rastreadas()
    {
        await using var runtime = ContextoRuntime();
        var rastreada = await runtime.Conversaciones.SingleAsync(c => c.Id == _propio.ConversacionId);

        using (AmbitoTenantExplicito.Establecer(_tenantSesion))
        {
            await using var otra = ContextoPropietario();
            (await otra.Conversaciones.SingleAsync(c => c.Id == _propio.ConversacionId))
                .CambiarEstado(EstadoConversacion.EsperandoRespuestaExterna, DateTime.UtcNow).EsExitoso.Should().BeTrue();
            await otra.SaveChangesAsync();
        }

        var abiertas = await new ConversacionRepository(runtime)
            .ObtenerAbiertasPorClienteAsync(_propio.ClienteEmpresarialId, excluirConversacionId: Guid.Empty);

        abiertas.Single(c => c.Id == _propio.ConversacionId).Estado.Should().Be(EstadoConversacion.EsperandoRespuestaExterna);
        rastreada.Estado.Should().Be(EstadoConversacion.Abierta, "control: el contexto conserva rastreado el estado anterior");
    }

    [Fact]
    public async Task Una_alerta_critica_ya_rastreada_y_resuelta_despues_sale_con_su_estado_de_la_base()
    {
        using (AmbitoTenantExplicito.Establecer(_tenantSesion))
        {
            await using var siembra = ContextoPropietario();
            siembra.AlertasCriticasConversacion.Add(AlertaDe(
                await siembra.Mensajes.SingleAsync(m => m.Id == _propio.MensajeId), "Alerta detectada"));
            await siembra.SaveChangesAsync();
        }
        await using var runtime = ContextoRuntime();
        var rastreada = await runtime.AlertasCriticasConversacion.SingleAsync(a => a.ConversacionId == _propio.ConversacionId);

        using (AmbitoTenantExplicito.Establecer(_tenantSesion))
        {
            await using var otra = ContextoPropietario();
            (await otra.AlertasCriticasConversacion.SingleAsync(a => a.Id == rastreada.Id))
                .Resolver(confirmarYDerivar: false, Guid.NewGuid(), DateTime.UtcNow);
            await otra.SaveChangesAsync();
        }

        var vigente = await new AlertaCriticaRepository(runtime, new TenantActualDeLaPeticion(_tenantSesion))
            .ObtenerVigentePorConversacionAsync(_propio.ConversacionId, CancellationToken.None);

        vigente!.Id.Should().Be(rastreada.Id);
        vigente.Estado.Should().Be(EstadoAlertaCritica.Descartada);
        rastreada.Estado.Should().Be(EstadoAlertaCritica.Pendiente, "control: el contexto conserva rastreado el estado anterior");
    }

    /// <summary>Un hilo del Cliente empresarial propio con un mensaje entrante y su intención sin confirmar, de confianza media.</summary>
    private async Task<Guid> SembrarHiloConIntencionAsync()
    {
        using var ambito = AmbitoTenantExplicito.Establecer(_tenantSesion);
        await using var siembra = ContextoPropietario();
        var conversacion = new Conversacion("Entrada a Nave Norte", _propio.ClienteEmpresarialId);
        siembra.Conversaciones.Add(conversacion);
        await siembra.SaveChangesAsync();
        var mensaje = new Mensaje(conversacion.Id, DireccionMensaje.Entrante, CanalConversacion.Correo,
            "obra@cliente.local", "<p>Queremos entrar</p>", DateTime.UtcNow.AddHours(-1));
        siembra.Mensajes.Add(mensaje);
        await siembra.SaveChangesAsync();
        siembra.IntencionesConversacion.Add(new IntencionConversacion(
            conversacion.Id, mensaje.Id, IntencionCae.CoordinacionAcceso, ConfianzaIntencion.Media));
        await siembra.SaveChangesAsync();
        return conversacion.Id;
    }

    /// <summary>Un Gestor CAE del propio Tenant con una Asignación de Cartera vigente sobre todo él.</summary>
    private async Task<(Guid GestorCaeId, Guid CarteraId)> SembrarCarteraUniversalAsync()
    {
        var gestorCae = Guid.NewGuid();
        using var ambito = AmbitoTenantExplicito.Establecer(_tenantSesion);
        await using var siembra = ContextoPropietario();
        var ahora = DateTime.UtcNow;
        var raiz = AsignacionOperacion.Raiz(_tenantSesion, ServicioCae.Outbound, ahora.AddDays(-2), ahora);
        var cartera = AsignacionCartera.Interna(raiz, gestorCae, AmbitoAsignacion.Universal, ahora.AddDays(-1), null, ahora);
        siembra.AsignacionesOperacion.Add(raiz);
        siembra.AsignacionesCartera.Add(cartera);
        await siembra.SaveChangesAsync();
        return (gestorCae, cartera.Id);
    }

    /// <summary>Por otra conexión, ya confirmado al volver.</summary>
    private async Task RevocarCarteraAsync(Guid carteraId)
    {
        using var ambito = AmbitoTenantExplicito.Establecer(_tenantSesion);
        await using var otra = ContextoPropietario();
        (await otra.AsignacionesCartera.SingleAsync(c => c.Id == carteraId)).Cerrar(MotivoCierreAsignacion.Revocada, DateTime.UtcNow);
        await otra.SaveChangesAsync();
    }

    /// <summary>Por otra conexión, ya confirmado al volver: la línea Inbound vigente con la declaración «solo Inbound».</summary>
    private async Task ContratarSoloInboundAsync()
    {
        using var ambito = AmbitoTenantExplicito.Establecer(_tenantSesion);
        await using var otra = ContextoPropietario();
        var ahora = DateTime.UtcNow;
        otra.ProductosContratados.Add(ProductoContratado.Contratar(
            LineaProductoContratado.Inbound, "cus_GD21soloInbound", TramoTrabajadoresActivos.De1A10, ModalidadSuscripcionAlta.Anual,
            ahora.AddDays(-30), ahoraUtc: ahora, declaraSoloInbound: true));
        await otra.SaveChangesAsync();
    }

    /// <summary>Una Sesión Privilegiada de lectura sobre el Tenant propietario de la sesión, abierta por un Actor de Plataforma.</summary>
    private async Task<(CurrentUserServiceFalso Tecnico, Guid ConcesionId, Guid SesionId)> AbrirSesionPrivilegiadaAsync()
    {
        var tecnicoId = Guid.NewGuid();
        var ahora = DateTime.UtcNow;
        var concesion = ConcesionPrivilegio.SobreTenants(
            tecnicoId, CapacidadPrivilegio.SoporteLectura, [_tenantSesion],
            vigenciaDesde: ahora.AddMinutes(-10), vigenciaHasta: ahora.AddHours(4),
            concedidaPorUsuarioId: tecnicoId, motivoConcesion: "Incidencia de prueba");
        var sesion = SesionPrivilegiada.Abrir(
            concesion, _tenantSesion, "Reproducir la incidencia", ahora.AddMinutes(-1), TimeSpan.FromHours(1));
        await using var propietario = ContextoPropietario();
        propietario.ConcesionesPrivilegio.Add(concesion);
        propietario.SesionesPrivilegiadas.Add(sesion);
        await propietario.SaveChangesAsync();
        return (new CurrentUserServiceFalso(tecnicoId, tenantOrigenId: Guid.NewGuid()), concesion.Id, sesion.Id);
    }

    private AlcanceDatosServiceFalso ConCartera(Bloque b) => new(
        clienteIds: [b.ClienteEmpresarialId, _ajeno.ClienteEmpresarialId], centroIds: [b.CentroId, _ajeno.CentroId],
        trabajadorIds: [b.TrabajadorId, _ajeno.TrabajadorId]);

    /// <summary>Ve la conversación por su Empresa en posición de Cliente empresarial, pero no el Centro.</summary>
    private AlcanceDatosServiceFalso SinCartera(Bloque b) => new(
        clienteIds: [b.ClienteEmpresarialId, _ajeno.ClienteEmpresarialId], centroIds: [], trabajadorIds: []);

    private static ObtenerGestionesQueryHandler Gestiones(CaeManagerDbContext contexto, IAlcanceDatosService alcance) =>
        new(contexto, contexto, contexto, contexto, alcance);

    private Task<IReadOnlyList<TareaPorHacerDto>?> PreguntarAsync(
        CaeManagerDbContext contexto, IAlcanceDatosService alcance, ObtenerQueHayQueHacerQuery consulta,
        Func<Task>? trasCadaPaginaDeGestiones = null, IInvalidadorAlcance? invalidador = null,
        SesionPrivilegiadaActual? sesion = null) =>
        new ObtenerQueHayQueHacerQueryHandler(
                new EmisorSobrePostgres(contexto, alcance, trasCadaPaginaDeGestiones), contexto, contexto,
                new TenantActualDeLaPeticion(_tenantSesion), new TenantSoloInboundService(contexto, TimeProvider.System),
                new LecturaConVisibilidad(
                    contexto, invalidador ?? new SinMemoDeAlcance(), [],
                    sesion ?? (ISesionPrivilegiadaActual)new SesionPrivilegiadaAusente(),
                    sesion ?? (ICoordenadaSesionPrivilegiada)new CoordenadaSesionPrivilegiadaAusente(),
                    MemoriasDePrueba.Crear()))
            .Handle(consulta, CancellationToken.None);

    private CaeManagerDbContext ContextoRuntime(params IInterceptor[] interceptores) =>
        ContextoRuntimeDe(
            new CurrentUserServiceFalso(Guid.NewGuid(), tenantOrigenId: _tenantSesion), new SinClienteActivo(), interceptores);

    private CaeManagerDbContext ContextoRuntimeDe(
        ICurrentUserService usuario, IClienteActivoSeleccionado seleccion, params IInterceptor[] interceptores)
    {
        var tenantDeLaPeticion = new TenantActualDeLaPeticion(_tenantSesion);
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>()
            // Con reintentos, como producción: la instantánea se abre dentro de la estrategia de ejecución.
            .UseNpgsql(BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadenaConexion), npgsql => npgsql.EnableRetryOnFailure())
            .AddInterceptors(interceptores)
            .AddInterceptors(
                new TenantSelladoInterceptor(tenantDeLaPeticion),
                new TenantRlsConnectionInterceptor(tenantDeLaPeticion, seleccion, usuario, BaseDatosPostgresDePruebas.FirmanteContextoRls))
            .Options;
        return new CaeManagerDbContext(opciones, new EphemeralDataProtectionProvider(), tenantDeLaPeticion);
    }

    private static async Task<Bloque> SembrarAsync(CaeManagerDbContext propietario, Guid tenantId)
    {
        using var ambito = AmbitoTenantExplicito.Establecer(tenantId);
        var hoy = DiaDeNegocio.Hoy();

        propietario.ParametrosSistema.Add(new ParametroSistema(umbralAmbarDias: 30, umbralRojoDias: 15));
        var tipo = new TipoDocumento(
            "Formación específica de riesgo eléctrico", null, aplicaVencimientoAutomatico: false, 1,
            AmbitoAplicacion.Trabajador, requerido: RequisitoDocumental.Si);
        propietario.TiposDocumento.Add(tipo);
        var cliente = Empresa.CrearComoCliente("Cliente empresarial S.L.", "B10380194", false, null, null);
        var empresa = new Empresa("Empresa contratista S.L.", "B10380186");
        propietario.Empresas.AddRange(cliente, empresa);
        await propietario.SaveChangesAsync();

        var centro = new Centro(cliente.Id, empresa.Id, "Nave Norte");
        var trabajador = Trabajador.DeEmpresa(empresa.Id, "Elena", "Soto", "11223344B");
        propietario.Centros.Add(centro);
        propietario.Trabajadores.Add(trabajador);
        var conversacion = new Conversacion("Trabajos en Nave Norte", cliente.Id);
        var otroHilo = new Conversacion("Otro asunto", cliente.Id);
        propietario.Conversaciones.AddRange(conversacion, otroHilo);
        await propietario.SaveChangesAsync();

        var mensaje = new Mensaje(conversacion.Id, DireccionMensaje.Entrante, CanalConversacion.Correo,
            "obra@cliente.local", "<p>¿Podéis entrar la semana que viene?</p>", DateTime.UtcNow.AddHours(-2));
        var mensajeDeOtroHilo = new Mensaje(otroHilo.Id, DireccionMensaje.Entrante, CanalConversacion.Correo,
            "obra@cliente.local", "<p>Otra cosa</p>", DateTime.UtcNow.AddHours(-1));
        propietario.Mensajes.AddRange(mensaje, mensajeDeOtroHilo);
        var visita = new Visita(centro.Id, hoy.AddDays(3), hoy.AddDays(3), null, OrigenVisita.Correo);
        propietario.Visitas.Add(visita);
        await propietario.SaveChangesAsync();

        propietario.VisitasTrabajadores.Add(new VisitaTrabajador(visita.Id, trabajador));
        propietario.EventosConversacion.Add(new EventoConversacion(
            conversacion.Id, TipoEventoConversacion.VisitaCreada, visita.Id, DateTime.UtcNow));
        var delHilo = new Gestion(trabajador.Id, centro.Id, tipo.Id, mensaje.Id);
        var manual = new Gestion(trabajador.Id, centro.Id, tipo.Id, mensajeOrigenId: null);
        var deOtroHilo = new Gestion(trabajador.Id, centro.Id, tipo.Id, mensajeDeOtroHilo.Id);
        propietario.Gestiones.AddRange(delHilo, manual, deOtroHilo);
        await propietario.SaveChangesAsync();

        return new Bloque(cliente.Id, centro.Id, trabajador.Id, conversacion.Id, mensaje.Id,
            delHilo.Id, manual.Id, deOtroHilo.Id);
    }

    private sealed record Bloque(
        Guid ClienteEmpresarialId, Guid CentroId, Guid TrabajadorId, Guid ConversacionId, Guid MensajeId,
        Guid GestionDelHiloId, Guid GestionManualId, Guid GestionDeOtroHiloId);

    /// <summary>Las consultas de origen de verdad, sobre el mismo contexto y el mismo alcance.</summary>
    private sealed class EmisorSobrePostgres(
        CaeManagerDbContext contexto, IAlcanceDatosService alcance, Func<Task>? trasCadaPaginaDeGestiones,
        MemoriasDeAutorizacion? memorias = null) : ISender
    {
        public async Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            object? respuesta = request switch
            {
                ObtenerConversacionPorIdQuery q => await new ObtenerConversacionPorIdQueryHandler(
                    contexto, contexto, contexto, contexto, contexto,
                    ApplicationServiceCollectionExtensions.CrearLectorDocumentosLegibles(contexto, contexto, alcance),
                    contexto, contexto, alcance, new GanssSanitizadorHtmlService(),
                    new MotorCoincidenciaConversacionesService(new ConversacionRepository(contexto)),
                    PoliticaNotaInternaPruebas.Con("GestorCae"), LecturaConVisibilidadPruebas.Sobre(contexto, memorias)).Handle(q, cancellationToken),
                ObtenerGestionesQuery q => await Gestiones(contexto, alcance).Handle(q, cancellationToken),
                ObtenerDocumentacionVisitaQuery q => await new ObtenerDocumentacionVisitaQueryHandler(
                    contexto, contexto, contexto, contexto, contexto, contexto, contexto, alcance).Handle(q, cancellationToken),
                ObtenerIntencionConversacionQuery q => await new ObtenerIntencionConversacionQueryHandler(contexto, alcance)
                    .Handle(q, cancellationToken),
                ObtenerCanalesGestionDeCentroQuery q => await new ObtenerCanalesGestionDeCentroQueryHandler(
                    contexto, contexto, alcance,
                    new CaeManager.Application.Documentos.Acreditacion.AcreditacionesDelCanalService(contexto, new CaeManager.Infrastructure.Persistence.Repositories.AcreditacionDocumentoPlataformaRepository(contexto))).Handle(q, cancellationToken),
                _ => throw new NotSupportedException(request.GetType().Name)
            };
            // El listado de una sola fila es la apertura de la Gestión pedida, no una página de las del hilo.
            if (request is ObtenerGestionesQuery { GestionId: null } && trasCadaPaginaDeGestiones is not null)
                await trasCadaPaginaDeGestiones();
            return (TResponse)respuesta!;
        }

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest =>
            throw new NotSupportedException();
        public Task<object?> Send(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private sealed class SinMemoDeAlcance : IInvalidadorAlcance
    {
        public void Invalidar()
        {
        }
    }

    /// <summary>Descarta la memo real y anota en qué transacción del contexto se hizo; null, fuera de ninguna.</summary>
    private sealed class InvalidadorObservado(CaeManagerDbContext contexto, IInvalidadorAlcance real) : IInvalidadorAlcance
    {
        public List<IsolationLevel?> Aislamientos { get; } = [];

        public void Invalidar()
        {
            Aislamientos.Add(contexto.Database.CurrentTransaction?.GetDbTransaction().IsolationLevel);
            real.Invalidar();
        }
    }

    /// <summary>Ejecuta la acción justo antes de la primera lectura que contiene el texto, y anota en qué transacción va cada una.</summary>
    private sealed class AlLeerPorPrimeraVez(string texto, Func<Task> accion) : DbCommandInterceptor
    {
        private readonly List<DbTransaction?> _transacciones = [];

        public bool Ejecutado { get; private set; }

        /// <summary>Las transacciones distintas en las que han ido las lecturas hasta el momento de preguntar.</summary>
        public IReadOnlyList<DbTransaction?> Transacciones => _transacciones.Distinct().ToList();

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            _transacciones.Add(command.Transaction);
            if (!Ejecutado && command.CommandText.Contains(texto, StringComparison.Ordinal))
            {
                Ejecutado = true;
                await accion();
            }

            return result;
        }
    }

    private sealed class TenantActualPorAmbito : ITenantActual
    {
        public Guid? TenantId => AmbitoTenantExplicito.TenantIdActual;
    }

    /// <summary>Como el <c>TenantActual</c> real: primero el ámbito explícito, luego el Tenant de la sesión.</summary>
    private sealed class TenantActualDeLaPeticion(Guid tenantDeLaSesion) : ITenantActual
    {
        public Guid? TenantId => AmbitoTenantExplicito.TenantIdActual ?? tenantDeLaSesion;
    }

    private sealed class SesionSeleccionada(Guid tenantObjetivoId, Guid sesionId) : IClienteActivoSeleccionado
    {
        public Guid? TenantIdSeleccionado => tenantObjetivoId;
        public Guid? AsignacionOperacionIdSeleccionada => null;
        public Guid? SesionPrivilegiadaIdSeleccionada => sesionId;
    }

    private sealed class SinClienteActivo : IClienteActivoSeleccionado
    {
        public Guid? TenantIdSeleccionado => null;
        public Guid? AsignacionOperacionIdSeleccionada => null;
        public Guid? SesionPrivilegiadaIdSeleccionada => null;
    }
}
