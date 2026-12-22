using CaeManager.Application.Centros.Queries.ObtenerCanalesGestionDeCentro;
using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones.Matching;
using CaeManager.Application.Comunicaciones.Queries.ObtenerConversacionPorId;
using CaeManager.Application.Comunicaciones.Queries.ObtenerIntencionConversacion;
using CaeManager.Application.Comunicaciones.Queries.ObtenerQueHayQueHacer;
using CaeManager.Application.DependencyInjection;
using CaeManager.Application.Gestiones.Queries.ObtenerGestiones;
using CaeManager.Application.Visitas.Queries.ObtenerDocumentacionVisita;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Configuracion;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Gestiones;
using CaeManager.Domain.Tenants;
using CaeManager.Domain.Trabajadores;
using CaeManager.Domain.Visitas;
using CaeManager.Infrastructure.Comunicaciones;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Interceptors;
using CaeManager.Infrastructure.Persistence.Repositories;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CaeManager.IntegrationTests.Comunicaciones;

/// <summary>
/// GD-21, «Qué hay que hacer»: los filtros del listado de Gestiones (<c>GestionId</c> y <c>MensajeOrigenIds</c>) y la
/// consulta completa contra PostgreSQL, leyendo <b>como <c>cae_app_runtime</c></b> con los interceptores de sellado y de
/// sesión RLS de producción. La siembra va como propietario de la base, porque no es lo que se mide.
///
/// Dos Tenants propietarios con los mismos datos. En cada uno, además de la Gestión nacida del mensaje, hay una manual del
/// mismo Centro y otra nacida de otro hilo: sin el filtro, la lista las traería. El Gestor CAE sin Asignación de Cartera
/// sobre el Centro abre el hilo, pero no ve sus Gestiones ni su documentación.
/// </summary>
public class QueHayQueHacerBajoRlsTests : IAsyncLifetime
{
    private readonly string _cadenaConexion = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private Guid _tenantSesion;
    private Bloque _propio = null!;
    private Bloque _ajeno = null!;

    public async Task InitializeAsync()
    {
        var tenantPorAmbito = new TenantActualPorAmbito();
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(_cadenaConexion, npgsql => npgsql.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"))
            .AddInterceptors(new TenantSelladoInterceptor(tenantPorAmbito))
            .Options;
        await using var propietario = new CaeManagerDbContext(opciones, new EphemeralDataProtectionProvider(), tenantPorAmbito);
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

    private static AlcanceDatosServiceFalso ConCartera(Bloque b) => new(
        clienteIds: [b.ClienteEmpresarialId], centroIds: [b.CentroId], trabajadorIds: [b.TrabajadorId]);

    /// <summary>Ve la conversación por su Empresa en posición de Cliente empresarial, pero no el Centro.</summary>
    private static AlcanceDatosServiceFalso SinCartera(Bloque b) => new(
        clienteIds: [b.ClienteEmpresarialId], centroIds: [], trabajadorIds: []);

    private static ObtenerGestionesQueryHandler Gestiones(CaeManagerDbContext contexto, AlcanceDatosServiceFalso alcance) =>
        new(contexto, contexto, contexto, contexto, alcance);

    private static Task<IReadOnlyList<TareaPorHacerDto>?> PreguntarAsync(
        CaeManagerDbContext contexto, AlcanceDatosServiceFalso alcance, ObtenerQueHayQueHacerQuery consulta) =>
        new ObtenerQueHayQueHacerQueryHandler(new EmisorSobrePostgres(contexto, alcance), contexto, contexto)
            .Handle(consulta, CancellationToken.None);

    private CaeManagerDbContext ContextoRuntime()
    {
        var tenantDeLaPeticion = new TenantActualDeLaPeticion(_tenantSesion);
        var usuario = new CurrentUserServiceFalso(Guid.NewGuid(), tenantOrigenId: _tenantSesion);
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadenaConexion))
            .AddInterceptors(
                new TenantSelladoInterceptor(tenantDeLaPeticion),
                new TenantRlsConnectionInterceptor(tenantDeLaPeticion, new SinClienteActivo(), usuario, BaseDatosPostgresDePruebas.FirmanteContextoRls))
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
    private sealed class EmisorSobrePostgres(CaeManagerDbContext contexto, AlcanceDatosServiceFalso alcance) : ISender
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
                    PoliticaNotaInternaPruebas.Con("GestorCae")).Handle(q, cancellationToken),
                ObtenerGestionesQuery q => await Gestiones(contexto, alcance).Handle(q, cancellationToken),
                ObtenerDocumentacionVisitaQuery q => await new ObtenerDocumentacionVisitaQueryHandler(
                    contexto, contexto, contexto, contexto, contexto, contexto, contexto, alcance).Handle(q, cancellationToken),
                ObtenerIntencionConversacionQuery q => await new ObtenerIntencionConversacionQueryHandler(
                    new ConversacionRepository(contexto), new IntencionConversacionRepository(contexto), alcance)
                    .Handle(q, cancellationToken),
                ObtenerCanalesGestionDeCentroQuery q => await new ObtenerCanalesGestionDeCentroQueryHandler(
                    contexto, contexto, alcance).Handle(q, cancellationToken),
                _ => throw new NotSupportedException(request.GetType().Name)
            };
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

    private sealed class TenantActualPorAmbito : ITenantActual
    {
        public Guid? TenantId => AmbitoTenantExplicito.TenantIdActual;
    }

    /// <summary>Como el <c>TenantActual</c> real: primero el ámbito explícito, luego el Tenant de la sesión.</summary>
    private sealed class TenantActualDeLaPeticion(Guid tenantDeLaSesion) : ITenantActual
    {
        public Guid? TenantId => AmbitoTenantExplicito.TenantIdActual ?? tenantDeLaSesion;
    }

    private sealed class SinClienteActivo : IClienteActivoSeleccionado
    {
        public Guid? TenantIdSeleccionado => null;
        public Guid? AsignacionOperacionIdSeleccionada => null;
        public Guid? SesionPrivilegiadaIdSeleccionada => null;
    }
}
