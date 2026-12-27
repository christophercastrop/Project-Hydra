using CaeManager.Application.Centros.Queries.ObtenerCanalesGestionDeCentro;
using CaeManager.Application.Comercial.LineaOutbound;
using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones;
using CaeManager.Application.Plataforma;
using CaeManager.Application.Visitas.Queries.ObtenerComoSeEntraEnCentro;
using CaeManager.Application.Visitas.Queries.ObtenerVisitasAnterioresDeCentro;
using CaeManager.Domain.AltaAutonoma;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Comercial;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Operaciones;
using CaeManager.Domain.Plataforma;
using CaeManager.Domain.Tenants;
using CaeManager.Domain.Visitas;
using CaeManager.Infrastructure.Autorizacion;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Interceptors;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using SesionPrivilegiadaActual = CaeManager.Infrastructure.Plataforma.SesionPrivilegiadaActual;

namespace CaeManager.IntegrationTests.Visitas;

/// <summary>
/// «Cómo se entra aquí» (GD-2b) leída <b>como <c>cae_app_runtime</c></b> con los interceptores de producción y el
/// <see cref="AlcanceDatosService"/> real, por un Gestor CAE cuya Asignación de Cartera cubre un solo Cliente empresarial:
/// cartera ajena, otro Tenant propietario, reasignación del hilo a mitad de la lectura y acceso revocado (Asignación de Cartera y
/// Sesión Privilegiada) con el anterior memoizado. La siembra va como propietario de la base.
/// </summary>
public class ComoSeEntraEnCentroBajoRlsTests : IAsyncLifetime
{
    private readonly string _cadenaConexion = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly Guid _gestor = Guid.NewGuid();
    private CaeManagerDbContext _propietario = null!;
    private TenantActualDeLaPeticion _tenantDeLaPeticion = null!;
    private Guid _tenantSesion;
    private Guid _tenantAjeno;
    private Guid _clienteDeLaCartera;
    private Guid _clienteFuera;
    private Guid _centroDeLaCartera;
    private Guid _centroFuera;

    public async Task InitializeAsync()
    {
        _propietario = CrearPropietario();
        await _propietario.Database.MigrateAsync();

        var tenantSesion = new Tenant("Tenant propietario de la sesión");
        var tenantAjeno = new Tenant("Tenant propietario ajeno");
        _propietario.Tenants.AddRange(tenantSesion, tenantAjeno);
        await _propietario.SaveChangesAsync();
        (_tenantSesion, _tenantAjeno) = (tenantSesion.Id, tenantAjeno.Id);
        _tenantDeLaPeticion = new TenantActualDeLaPeticion(_tenantSesion);

        (_clienteDeLaCartera, _centroDeLaCartera) = await CentroAsync(_tenantSesion, "Planta Springfield", "B12345674");
        (_clienteFuera, _centroFuera) = await CentroAsync(_tenantSesion, "Planta Shelbyville", "B87654323");

        using var ambito = AmbitoTenantExplicito.Establecer(_tenantSesion);
        var ahora = DateTime.UtcNow;
        var operacion = AsignacionOperacion.Interna(
            _tenantSesion, ServicioCae.Outbound, AmbitoAsignacion.DeRelacionCliente(_clienteDeLaCartera), ahora, null, ahora);
        _propietario.AsignacionesOperacion.Add(operacion);
        _propietario.AsignacionesCartera.Add(AsignacionCartera.Interna(operacion, _gestor, AmbitoAsignacion.Universal, ahora, null, ahora));
        await _propietario.SaveChangesAsync();
    }

    public async Task DisposeAsync()
    {
        await _propietario.DisposeAsync();
        await BaseDatosPostgresDePruebas.EliminarAsync(_cadenaConexion);
    }

    [Fact]
    public async Task Con_el_hilo_en_su_cartera_devuelve_la_conversacion_y_sus_adjuntos()
    {
        var hilo = await HiloAsync(_tenantSesion, _clienteDeLaCartera, "solicitud.pdf");
        await VisitaAsync(_tenantSesion, _centroDeLaCartera, hilo);

        var conversacion = (await LeerAsync(_centroDeLaCartera))!.UltimaVisita!.Conversacion!;

        conversacion.ConversacionId.Should().Be(hilo);
        conversacion.AdjuntosEnviados!.Select(a => a.NombreArchivo).Should().Equal("solicitud.pdf");
    }

    [Fact]
    public async Task Ni_el_Centro_ni_el_hilo_de_otra_cartera_se_leen()
    {
        var hiloAjenoALaCartera = await HiloAsync(_tenantSesion, _clienteFuera, "de-otra-cartera.pdf");
        await VisitaAsync(_tenantSesion, _centroDeLaCartera, hiloAjenoALaCartera);
        await VisitaAsync(_tenantSesion, _centroFuera, await HiloAsync(_tenantSesion, _clienteFuera, "otro.pdf"));

        (await LeerAsync(_centroFuera)).Should().BeNull("el Centro es de un Cliente empresarial fuera de su cartera");
        var dto = (await LeerAsync(_centroDeLaCartera))!;
        dto.UltimaVisita!.Conversacion.Should().BeNull("la Visita es suya, pero el hilo está en otra cartera");
        dto.UltimosHilos.Should().BeEmpty();
    }

    [Fact]
    public async Task Ni_el_Centro_ni_el_hilo_de_otro_Tenant_propietario_se_leen()
    {
        var (clienteAjeno, centroAjeno) = await CentroAsync(_tenantAjeno, "Planta Ogdenville", "B10000016");
        var hiloAjeno = await HiloAsync(_tenantAjeno, clienteAjeno, "ajeno.pdf");
        await VisitaAsync(_tenantAjeno, centroAjeno, hiloAjeno);
        await VisitaAsync(_tenantSesion, _centroDeLaCartera, hiloAjeno);

        (await LeerAsync(centroAjeno)).Should().BeNull();
        var dto = (await LeerAsync(_centroDeLaCartera))!;
        dto.UltimaVisita!.Conversacion.Should().BeNull("el identificador es exacto, pero el hilo es de otro Tenant propietario");
        dto.UltimosHilos.Should().BeEmpty();

        // Control del instrumento: el hilo y su adjunto existen; sin el filtro global de EF solo RLS puede ocultarlos.
        (await _propietario.Conversaciones.IgnoreQueryFilters().CountAsync(c => c.Id == hiloAjeno)).Should().Be(1);
        await using var runtime = CrearRuntime(Gestor());
        (await runtime.Conversaciones.IgnoreQueryFilters().CountAsync(c => c.Id == hiloAjeno)).Should().Be(0);
        (await runtime.Centros.IgnoreQueryFilters().CountAsync(c => c.Id == centroAjeno)).Should().Be(0);
    }

    [Fact]
    public async Task Una_reasignacion_del_hilo_a_mitad_de_la_lectura_no_trae_lo_escrito_despues()
    {
        var hilo = await HiloAsync(_tenantSesion, _clienteDeLaCartera, "solicitud.pdf");
        await VisitaAsync(_tenantSesion, _centroDeLaCartera, hilo);

        // Entre la comprobación de visibilidad (última Visita) y la lectura de adjuntos, otra conexión mueve el hilo a otra
        // cartera y añade un envío de esa cartera.
        var dto = await LeerAsync(_centroDeLaCartera, async () =>
        {
            using var ambito = AmbitoTenantExplicito.Establecer(_tenantSesion);
            var conversacion = await _propietario.Conversaciones.SingleAsync(c => c.Id == hilo);
            conversacion.AsignarCliente(_clienteFuera);
            _propietario.Mensajes.Add(Envio(hilo, "de-la-otra-cartera.pdf"));
            await _propietario.SaveChangesAsync();
        });

        dto!.UltimaVisita!.Conversacion!.AdjuntosEnviados!.Select(a => a.NombreArchivo).Should().Equal("solicitud.pdf");

        // Control: el cambio se confirmó, y una lectura nueva ya no enlaza el hilo.
        (await LeerAsync(_centroDeLaCartera))!.UltimaVisita!.Conversacion.Should().BeNull();
    }

    [Fact]
    public async Task La_Asignacion_de_Cartera_revocada_despues_de_memoizarla_ya_no_da_el_Centro()
    {
        await VisitaAsync(_tenantSesion, _centroDeLaCartera, await HiloAsync(_tenantSesion, _clienteDeLaCartera, "solicitud.pdf"));
        var usuario = Gestor();
        await using var runtime = CrearRuntime(usuario);
        var alcance = new AlcanceDatosService(runtime, usuario, _tenantDeLaPeticion, new SesionPrivilegiadaAusente());
        (await alcance.CentroVisibleAsync(_centroDeLaCartera)).Should().BeTrue("control: el alcance queda memoizado");

        await RevocarCarteraAsync();

        (await alcance.CentroVisibleAsync(_centroDeLaCartera)).Should().BeTrue("control: la memo todavía concede");
        (await LeerConAsync(runtime, usuario, alcance, _centroDeLaCartera)).Should().BeNull();
    }

    /// <summary>La lectura en curso es de la foto anterior a la revocación; lo que memoizó no puede decidir la consulta siguiente.</summary>
    [Fact]
    public async Task La_Asignacion_de_Cartera_revocada_durante_la_lectura_no_queda_memoizada_para_la_siguiente()
    {
        var hilo = await HiloAsync(_tenantSesion, _clienteDeLaCartera, "solicitud.pdf");
        await VisitaAsync(_tenantSesion, _centroDeLaCartera, hilo);
        var usuario = Gestor();
        await using var runtime = CrearRuntime(usuario);
        var alcance = new AlcanceDatosService(runtime, usuario, _tenantDeLaPeticion, new SesionPrivilegiadaAusente());

        var dto = await LeerConAsync(runtime, usuario, alcance, _centroDeLaCartera, trasResolverLaUltimaVisita: RevocarCarteraAsync);

        dto!.UltimaVisita!.Conversacion!.ConversacionId.Should().Be(hilo, "la visibilidad y los adjuntos son de la misma foto");
        (await alcance.CentroVisibleAsync(_centroDeLaCartera)).Should().BeFalse("la consulta siguiente del mismo ámbito lee la base");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Una_Sesion_Privilegiada_memoizada_solo_lee_si_su_concesion_sigue_vigente(bool revocada)
    {
        var visita = await VisitaAsync(
            _tenantSesion, _centroDeLaCartera, await HiloAsync(_tenantSesion, _clienteDeLaCartera, "solicitud.pdf"));
        var tecnicoId = Guid.NewGuid();
        var ahora = DateTime.UtcNow;
        var concesion = ConcesionPrivilegio.SobreTenants(
            tecnicoId, CapacidadPrivilegio.SoporteLectura, [_tenantSesion],
            vigenciaDesde: ahora.AddMinutes(-10), vigenciaHasta: ahora.AddHours(4),
            concedidaPorUsuarioId: tecnicoId, motivoConcesion: "Incidencia de prueba");
        var abierta = SesionPrivilegiada.Abrir(
            concesion, _tenantSesion, "Reproducir la incidencia", ahora.AddMinutes(-1), TimeSpan.FromHours(1));
        _propietario.ConcesionesPrivilegio.Add(concesion);
        _propietario.SesionesPrivilegiadas.Add(abierta);
        await _propietario.SaveChangesAsync();
        var tecnico = new CurrentUserServiceFalso(tecnicoId, tenantOrigenId: Guid.NewGuid());
        var seleccion = new SesionSeleccionada(_tenantSesion, abierta.Id);
        await using var runtime = CrearRuntime(tecnico, seleccion);
        var sesion = new SesionPrivilegiadaActual(runtime, seleccion, tecnico);
        var alcance = new AlcanceDatosService(runtime, tecnico, _tenantDeLaPeticion, sesion);
        (await sesion.ObtenerAsync()).Should().NotBeNull("control: la sesión resuelve y queda memoizada");

        if (revocada)
        {
            concesion.Revocar(DateTime.UtcNow);
            await _propietario.SaveChangesAsync();
            (await sesion.ObtenerAsync()).Should().NotBeNull("control: la memo todavía concede");
        }

        var dto = await LeerConAsync(runtime, tecnico, alcance, _centroDeLaCartera, sesion: sesion);

        (dto?.UltimaVisita?.VisitaId).Should().Be(revocada ? (Guid?)null : visita);
        (dto is null).Should().Be(revocada);
    }

    /// <summary>
    /// Con el marco que <see cref="AmbitoInboundBehavior{TRequest,TResponse}"/> fija a esta petición, el
    /// <see cref="CriterioDeOutbound"/> real y el Producto Contratado leído por la conexión de runtime.
    /// </summary>
    [Fact]
    public async Task Cuando_el_Tenant_pasa_a_solo_Inbound_la_consulta_siguiente_ya_no_da_nada()
    {
        var usuario = new CurrentUserServiceFalso(
            _gestor, Roles.GestorCae, tenantOrigenId: _tenantSesion, papel: PapelActivo.TenantDeOrigen);
        await using var runtime = CrearRuntime(usuario);
        await using var servicios = new ServiceCollection()
            .AddSingleton<ITenantActual>(_tenantDeLaPeticion)
            .AddSingleton<ITenantSoloInbound>(new TenantSoloInboundService(runtime, TimeProvider.System))
            .BuildServiceProvider();
        var criterio = new CriterioDeOutbound(servicios);
        var alcance = new AlcanceDatosService(
            runtime, usuario, _tenantDeLaPeticion, new SesionPrivilegiadaAusente(), criterioDeOutbound: criterio);
        Task<ComoSeEntraEnCentroDto?> PreguntarAsync() =>
            new AmbitoInboundBehavior<ObtenerComoSeEntraEnCentroQuery, ComoSeEntraEnCentroDto?>().Handle(
                new(_centroDeLaCartera),
                _ => LeerConAsync(runtime, usuario, alcance, _centroDeLaCartera, memos: [criterio]), CancellationToken.None);
        (await PreguntarAsync()).Should().NotBeNull("control: sin ninguna línea contratada conserva Outbound");
        (await criterio.CierraPorSoloInboundAsync(PapelActivo.TenantDeOrigen)).Should().BeFalse();

        using (AmbitoTenantExplicito.Establecer(_tenantSesion))
        {
            var ahora = DateTime.UtcNow;
            _propietario.ProductosContratados.Add(ProductoContratado.Contratar(
                LineaProductoContratado.Inbound, "cus_SoloInbound", TramoTrabajadoresActivos.De1A10, ModalidadSuscripcionAlta.Anual,
                ahora.AddDays(-30), ahoraUtc: ahora, declaraSoloInbound: true));
            await _propietario.SaveChangesAsync();
        }

        (await criterio.CierraPorSoloInboundAsync(PapelActivo.TenantDeOrigen)).Should().BeFalse("control: la memo sigue abierta");
        (await PreguntarAsync()).Should().BeNull();
    }

    /// <summary>
    /// Alguien descartó la sugerencia con el formulario abierto, la Visita se creó igual, su evento no llegó a escribirse y luego
    /// se eliminó: en el hilo solo queda de ella la sugerencia descartada.
    /// </summary>
    [Fact]
    public async Task Una_Visita_eliminada_sin_evento_y_de_una_sugerencia_descartada_tambien_impide_atribuir()
    {
        var hilo = await HiloAsync(_tenantSesion, _clienteDeLaCartera, "solicitud.pdf");
        var queda = await VisitaAsync(_tenantSesion, _centroDeLaCartera, hilo, diasAtras: 2);
        (await LeerAsync(_centroDeLaCartera))!.UltimaVisita!.Conversacion!.AdjuntosEnviados.Should().NotBeNull("control: sola se atribuye");

        await VisitaAsync(_tenantSesion, _centroDeLaCartera, hilo, eliminada: true, conEvento: false,
            resolucion: ResolucionSugerencia.Descartada);

        var ultima = (await LeerAsync(_centroDeLaCartera))!.UltimaVisita!;
        ultima.VisitaId.Should().Be(queda);
        ultima.Conversacion!.ConversacionId.Should().Be(hilo);
        ultima.Conversacion.AdjuntosEnviados.Should().BeNull();
        ultima.Conversacion.PrimerEntranteDelHiloUtc.Should().BeNull();
    }

    /// <summary>
    /// De la misma sugerencia salió otra Visita, sin evento y ya eliminada: solo queda de ella el paquete que se adjuntó al crearla.
    /// </summary>
    [Fact]
    public async Task Un_segundo_paquete_automatico_en_el_hilo_impide_atribuir()
    {
        var hilo = await HiloAsync(_tenantSesion, _clienteDeLaCartera, "solicitud.pdf");
        await VisitaAsync(_tenantSesion, _centroDeLaCartera, hilo);
        (await LeerAsync(_centroDeLaCartera))!.UltimaVisita!.Conversacion!.AdjuntosEnviados.Should().NotBeNull("control: con uno se atribuye");

        using (AmbitoTenantExplicito.Establecer(_tenantSesion))
        {
            _propietario.Mensajes.Add(Envio(hilo, "paquete.zip", RemitentesSinEnvioReal.PaqueteAutomatico));
            await _propietario.SaveChangesAsync();
        }

        var conversacion = (await LeerAsync(_centroDeLaCartera))!.UltimaVisita!.Conversacion!;
        conversacion.ConversacionId.Should().Be(hilo);
        conversacion.AdjuntosEnviados.Should().BeNull();
        conversacion.PrimerEntranteDelHiloUtc.Should().BeNull();
    }

    [Fact]
    public async Task Una_Visita_eliminada_del_mismo_hilo_impide_atribuir_sus_envios_a_la_que_queda()
    {
        var hilo = await HiloAsync(_tenantSesion, _clienteDeLaCartera, "solicitud.pdf");
        var queda = await VisitaAsync(_tenantSesion, _centroDeLaCartera, hilo, diasAtras: 2);
        // Más reciente que la otra: si saliera en el historial, sería la última.
        var eliminada = await VisitaAsync(_tenantSesion, _centroDeLaCartera, hilo, eliminada: true);

        var dto = (await LeerAsync(_centroDeLaCartera))!;

        dto.UltimaVisita!.VisitaId.Should().Be(queda);
        dto.UltimosHilos.Select(h => h.VisitaId).Should().Equal(queda);
        dto.UltimaVisita.Conversacion!.ConversacionId.Should().Be(hilo);
        dto.UltimaVisita.Conversacion.AdjuntosEnviados.Should().BeNull("pudieron enviarse para la eliminada");
        dto.UltimaVisita.Conversacion.PrimerEntranteDelHiloUtc.Should().BeNull();

        // Control: la eliminada existe, y es el filtro de borrado lógico quien la quita.
        (await _propietario.Visitas.IgnoreQueryFilters().CountAsync(v => v.Id == eliminada && v.EstaEliminado)).Should().Be(1);
    }

    [Fact]
    public async Task Una_Visita_eliminada_de_otro_Tenant_propietario_no_cambia_lo_que_se_atribuye()
    {
        var hilo = await HiloAsync(_tenantSesion, _clienteDeLaCartera, "solicitud.pdf");
        await VisitaAsync(_tenantSesion, _centroDeLaCartera, hilo);
        var (_, centroAjeno) = await CentroAsync(_tenantAjeno, "Planta Ogdenville", "B10000016");
        // Con el identificador exacto del hilo, pero en otro Tenant propietario.
        await VisitaAsync(_tenantAjeno, centroAjeno, hilo, eliminada: true);

        var conversacion = (await LeerAsync(_centroDeLaCartera))!.UltimaVisita!.Conversacion!;

        conversacion.AdjuntosEnviados!.Select(a => a.NombreArchivo).Should().Equal("solicitud.pdf");

        // Control: hay dos Visitas y dos eventos con ese hilo, uno por Tenant propietario.
        (await _propietario.EventosConversacion.IgnoreQueryFilters().CountAsync(e => e.ConversacionId == hilo)).Should().Be(2);
        (await _propietario.Visitas.IgnoreQueryFilters().CountAsync(v => v.ConversacionOrigenId == hilo)).Should().Be(2);
    }

    private async Task<ComoSeEntraEnCentroDto?> LeerAsync(Guid centroId, Func<Task>? trasResolverLaUltimaVisita = null)
    {
        var usuario = Gestor();
        await using var runtime = CrearRuntime(usuario);
        var alcance = new AlcanceDatosService(runtime, usuario, _tenantDeLaPeticion, new SesionPrivilegiadaAusente());
        return await LeerConAsync(runtime, usuario, alcance, centroId, trasResolverLaUltimaVisita);
    }

    private Task<ComoSeEntraEnCentroDto?> LeerConAsync(
        CaeManagerDbContext runtime, ICurrentUserService usuario, AlcanceDatosService alcance, Guid centroId,
        Func<Task>? trasResolverLaUltimaVisita = null, SesionPrivilegiadaActual? sesion = null, IMemoPorContexto[]? memos = null) =>
        new ObtenerComoSeEntraEnCentroQueryHandler(
                new MediadorDeLasLecturas(runtime, alcance, usuario, _tenantDeLaPeticion, trasResolverLaUltimaVisita),
                runtime, runtime, runtime, alcance,
                new LecturaConVisibilidad(
                    runtime, alcance, memos ?? [],
                    sesion ?? (ISesionPrivilegiadaActual)new SesionPrivilegiadaAusente(),
                    sesion ?? (ICoordenadaSesionPrivilegiada)new CoordenadaSesionPrivilegiadaAusente(),
                    MemoriasDePrueba.Crear()))
            .Handle(new ObtenerComoSeEntraEnCentroQuery(centroId), CancellationToken.None);

    /// <summary>Por otra conexión, ya confirmado al volver.</summary>
    private async Task RevocarCarteraAsync()
    {
        using var ambito = AmbitoTenantExplicito.Establecer(_tenantSesion);
        (await _propietario.AsignacionesCartera.SingleAsync(c => c.UsuarioId == _gestor))
            .Cerrar(MotivoCierreAsignacion.Revocada, DateTime.UtcNow);
        await _propietario.SaveChangesAsync();
    }

    private CurrentUserServiceFalso Gestor() => new(_gestor, Roles.GestorCae, tenantOrigenId: _tenantSesion);

    private async Task<(Guid Cliente, Guid Centro)> CentroAsync(Guid tenantId, string nombre, string cif)
    {
        using var ambito = AmbitoTenantExplicito.Establecer(tenantId);
        var cliente = Empresa.CrearComoCliente($"Cliente de {nombre}", cif, false, null, null);
        var empresa = new Empresa($"Empresa de {nombre}");
        _propietario.Empresas.AddRange(cliente, empresa);
        await _propietario.SaveChangesAsync();

        var centro = new Centro(cliente.Id, empresa.Id, nombre);
        _propietario.Centros.Add(centro);
        await _propietario.SaveChangesAsync();
        return (cliente.Id, centro.Id);
    }

    private async Task<Guid> HiloAsync(Guid tenantId, Guid clienteId, string fichero)
    {
        using var ambito = AmbitoTenantExplicito.Establecer(tenantId);
        var conversacion = new Conversacion("Solicitud de acceso", clienteId);
        _propietario.Conversaciones.Add(conversacion);
        _propietario.Mensajes.Add(new Mensaje(conversacion.Id, DireccionMensaje.Entrante, CanalConversacion.Correo,
            "centro@buzon.test", "Pedimos una visita", DateTime.UtcNow.AddDays(-7)));
        _propietario.Mensajes.Add(Envio(conversacion.Id, fichero));
        // Con otro buzón del dominio reservado, como los paquetes automáticos antiguos: no salió de TALVEG.
        _propietario.Mensajes.Add(Envio(conversacion.Id, "paquete-antiguo.zip", "anterior-automatico@sistema.local"));
        await _propietario.SaveChangesAsync();
        return conversacion.Id;
    }

    private static Mensaje Envio(Guid conversacionId, string fichero, string remitente = "gestor@buzon.test")
    {
        var mensaje = new Mensaje(
            conversacionId, DireccionMensaje.Saliente, CanalConversacion.Correo, remitente, "Adjunto", DateTime.UtcNow.AddDays(-3));
        mensaje.AgregarAdjunto(fichero, "application/pdf", 1, "almacen/" + fichero);
        return mensaje;
    }

    private async Task<Guid> VisitaAsync(
        Guid tenantId, Guid centroId, Guid conversacionId, bool eliminada = false, int diasAtras = 1, bool conEvento = true,
        ResolucionSugerencia resolucion = ResolucionSugerencia.Confirmada)
    {
        using var ambito = AmbitoTenantExplicito.Establecer(tenantId);
        var hoy = DiaDeNegocio.Hoy();
        // Termina ayer o antes de ayer y la petición es de hace una semana: los envíos sembrados (hace tres días) caen dentro de la ventana.
        var visita = new Visita(centroId, hoy.AddDays(-diasAtras), hoy.AddDays(-diasAtras), null);
        visita.RegistrarOrigenSolicitud(conversacionId, DateTime.UtcNow.AddDays(-7));
        // La sugerencia resuelta y el evento son el rastro que deja CrearVisitaCommand en el hilo. Eliminar la Visita no lo borra.
        // Un hilo de otro Tenant propietario no se ve desde este, y su Visita queda sin sugerencia.
        var entrante = await _propietario.Mensajes
            .Where(m => m.ConversacionId == conversacionId && m.Direccion == DireccionMensaje.Entrante)
            .OrderBy(m => m.FechaUtc).Select(m => (Guid?)m.Id).FirstOrDefaultAsync();
        if (entrante is { } mensajeId)
        {
            var sugerencia = new SugerenciaVisitaCorreo(mensajeId, null, null, null, "Piden una visita", 80, 0, 0);
            sugerencia.Resolver(resolucion);
            _propietario.SugerenciasVisitaCorreo.Add(sugerencia);
        }

        if (conEvento)
            _propietario.EventosConversacion.Add(
                new EventoConversacion(conversacionId, TipoEventoConversacion.VisitaCreada, visita.Id, DateTime.UtcNow));
        if (eliminada)
            visita.MarcarComoEliminado(_gestor);
        _propietario.Visitas.Add(visita);
        await _propietario.SaveChangesAsync();
        return visita.Id;
    }

    private CaeManagerDbContext CrearPropietario()
    {
        var tenant = new TenantActualPorAmbito();
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(_cadenaConexion, npgsql => npgsql.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"))
            .AddInterceptors(new TenantSelladoInterceptor(tenant))
            .Options;
        return new CaeManagerDbContext(opciones, new EphemeralDataProtectionProvider(), tenant);
    }

    private CaeManagerDbContext CrearRuntime(ICurrentUserService usuario, IClienteActivoSeleccionado? seleccion = null)
    {
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadenaConexion))
            .AddInterceptors(
                new TenantSelladoInterceptor(_tenantDeLaPeticion),
                new TenantRlsConnectionInterceptor(_tenantDeLaPeticion, seleccion ?? new SinClienteActivo(), usuario, BaseDatosPostgresDePruebas.FirmanteContextoRls))
            .Options;
        return new CaeManagerDbContext(opciones, new EphemeralDataProtectionProvider(), _tenantDeLaPeticion);
    }

    /// <summary>Las dos lecturas de Centro 360 que reutiliza la consulta, sobre el mismo contexto y alcance, como en producción.</summary>
    private sealed class MediadorDeLasLecturas(
        CaeManagerDbContext runtime, AlcanceDatosService alcance, ICurrentUserService usuario, ITenantActual tenant,
        Func<Task>? trasResolverLaUltimaVisita) : ISender
    {
        public async Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            switch (request)
            {
                case ObtenerCanalesGestionDeCentroQuery canales:
                    return (TResponse)(object)await new ObtenerCanalesGestionDeCentroQueryHandler(runtime, runtime, alcance,
                        new CaeManager.Application.Documentos.Acreditacion.AcreditacionesDelCanalService(runtime, new CaeManager.Infrastructure.Persistence.Repositories.AcreditacionDocumentoPlataformaRepository(runtime)))
                        .Handle(canales, cancellationToken);
                case ObtenerVisitasAnterioresDeCentroQuery anteriores:
                    var visitas = await new ObtenerVisitasAnterioresDeCentroQueryHandler(runtime, runtime, alcance, runtime, runtime,
                            usuario, tenant, new ComunicacionesAbiertas(), PoliticaNotaInternaPruebas.Con(Roles.GestorCae))
                        .Handle(anteriores, cancellationToken);
                    if (anteriores.SoloRealizadas && trasResolverLaUltimaVisita is not null)
                        await trasResolverLaUltimaVisita();
                    return (TResponse)(object)visitas;
                default:
                    throw new NotSupportedException(request.GetType().Name);
            }
        }

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest =>
            throw new NotSupportedException();

        public Task<object?> Send(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private sealed class ComunicacionesAbiertas : IDisponibilidadComunicaciones
    {
        public bool EstaActivo => true;
    }

    private sealed class TenantActualPorAmbito : ITenantActual
    {
        public Guid? TenantId => AmbitoTenantExplicito.TenantIdActual;
    }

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

    private sealed class SesionSeleccionada(Guid tenantObjetivoId, Guid sesionId) : IClienteActivoSeleccionado
    {
        public Guid? TenantIdSeleccionado => tenantObjetivoId;
        public Guid? AsignacionOperacionIdSeleccionada => null;
        public Guid? SesionPrivilegiadaIdSeleccionada => sesionId;
    }

    private sealed class SesionPrivilegiadaAusente : ISesionPrivilegiadaActual
    {
        public Task<SesionPrivilegiadaActiva?> ObtenerAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<SesionPrivilegiadaActiva?>(null);

        public Task<SesionPrivilegiadaActiva?> RevalidarAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<SesionPrivilegiadaActiva?>(null);
    }
}
