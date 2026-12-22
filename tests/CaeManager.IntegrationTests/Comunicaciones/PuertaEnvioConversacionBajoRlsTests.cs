using System.Reflection;
using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones.Commands.AsignarClienteConversacion;
using CaeManager.Application.Comunicaciones.Commands.ResponderConversacion;
using CaeManager.Application.Comunicaciones.Commands.ResponderConversacionWhatsApp;
using CaeManager.Application.Comunicaciones.Commands.VincularConversacion;
using CaeManager.Application.Integraciones;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Integraciones;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Interceptors;
using CaeManager.Infrastructure.Persistence.Repositories;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace CaeManager.IntegrationTests.Comunicaciones;

/// <summary>
/// La puerta de envío de una conversación <b>como <c>cae_app_runtime</c></b>, con los interceptores de sellado, de sesión RLS
/// y de concurrencia, y dos contextos del mismo Tenant propietario: el del circuito de quien envía, que ya tenía la
/// conversación cargada, y el de otra persona que la cambia mientras tanto. El alcance de quien envía es un doble acotado a
/// un Cliente empresarial: lo que se mide es con qué datos se decide, no cómo se resuelve la Asignación de Cartera.
/// </summary>
public class PuertaEnvioConversacionBajoRlsTests : IAsyncLifetime
{
    private const string Telefono = "+34600111222";

    private readonly string _cadenaConexion = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly EphemeralDataProtectionProvider _proteccion = new();
    private readonly WhatsAppQueCuenta _whatsApp = new();
    private TenantActualDeLaPeticion _tenantDeLaPeticion = null!;
    private Guid _tenant;
    private Guid _clientePropio;
    private Guid _otroCliente;
    private Guid _linea;

    public async Task InitializeAsync()
    {
        await using var propietario = CrearPropietario();
        await propietario.Database.MigrateAsync();

        var tenant = new Tenant("Tenant propietario de la conversación");
        propietario.Tenants.Add(tenant);
        await propietario.SaveChangesAsync();
        _tenant = tenant.Id;
        _tenantDeLaPeticion = new TenantActualDeLaPeticion(_tenant);

        using var ambito = AmbitoTenantExplicito.Establecer(_tenant);
        var clientePropio = Empresa.CrearComoCliente("Montajes Springfield", "B12345674", false, null, null);
        var otroCliente = Empresa.CrearComoCliente("Montajes Shelbyville", "B10380194", false, null, null);
        var conexion = new ConexionIntegracion("+34600000001", "Línea de prueba", proveedor: ProveedorIntegracion.WhatsApp);
        propietario.Empresas.AddRange(clientePropio, otroCliente);
        propietario.ConexionesIntegracion.Add(conexion);
        propietario.LineasWhatsApp.Add(new LineaWhatsApp(
            conexion.Id, "123", "456", "+34600000001", "token-de-prueba", ModoAsignacionLinea.GestorFijo, Guid.NewGuid()));
        await propietario.SaveChangesAsync();
        (_clientePropio, _otroCliente, _linea) = (clientePropio.Id, otroCliente.Id, conexion.Id);
    }

    public Task DisposeAsync() => BaseDatosPostgresDePruebas.EliminarAsync(_cadenaConexion);

    [Fact]
    public async Task Reasignada_a_otro_Cliente_empresarial_entre_la_carga_y_el_envio_no_sale_por_WhatsApp()
    {
        var id = await SembrarAsync(horasDesdeElEntrante: 1);
        await using var circuito = CrearRuntime();
        var cargada = await new ConversacionRepository(circuito).ObtenerPorIdAsync(id);

        await ReasignarDesdeOtroContextoAsync(id);

        cargada!.ClienteId.Should().Be(_clientePropio, "control del instrumento: el circuito sigue teniendo la versión de antes");
        var resultado = await Responder(circuito).Handle(new ResponderConversacionWhatsAppCommand(id, "Hola"), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("Conversacion.NoEncontrada");
        _whatsApp.Envios.Should().BeEmpty();
        (await MensajesGuardadosAsync(id)).Should().Be(1, "solo el entrante sembrado");
    }

    [Fact]
    public async Task Reasignada_a_otro_Cliente_empresarial_entre_la_carga_y_el_envio_no_sale_por_correo()
    {
        var id = await SembrarAsync(horasDesdeElEntrante: 1);
        await using var circuito = CrearRuntime();
        await new ConversacionRepository(circuito).ObtenerPorIdAsync(id);
        await ReasignarDesdeOtroContextoAsync(id);

        // Cualquier llamada a Graph lanza: la denegación llega antes de pedir siquiera el token.
        var graph = DispatchProxy.Create<IMicrosoft365GraphClient, GraphQueNoSeLlama>();
        var resultado = await new ResponderConversacionCommandHandler(
                new ConversacionRepository(circuito), circuito, new ConexionIntegracionRepository(circuito), AlcanceAcotado(), graph,
                new AccesoGraphService(new CredencialIntegracionRepository(circuito), graph), null!,
                Options.Create(new ComunicacionesRemitenteOptions { PermitirRemitenteSimulado = true }), circuito,
                NullLogger<ResponderConversacionCommandHandler>.Instance, new RegistroSalidaDePrueba(), circuito)
            .Handle(new ResponderConversacionCommand(id, "<p>Hola</p>"), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("Conversacion.NoEncontrada");
        (await MensajesGuardadosAsync(id)).Should().Be(1);
    }

    /// <summary>La reasignación llega con la puerta ya abierta, mientras se registra la salida: la segunda comprobación la ve.</summary>
    [Fact]
    public async Task Reasignada_despues_de_abrir_la_puerta_y_antes_de_llamar_a_Meta_no_sale()
    {
        var id = await SembrarAsync(horasDesdeElEntrante: 1);
        await using var circuito = CrearRuntime();

        var resultado = await Responder(circuito, new RegistroSalidaDePrueba(() => ReasignarDesdeOtroContextoAsync(id)))
            .Handle(new ResponderConversacionWhatsAppCommand(id, "Hola"), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("Conversacion.NoEncontrada");
        _whatsApp.Envios.Should().BeEmpty();
    }

    [Fact]
    public async Task Un_entrante_nuevo_que_reabre_la_ventana_deja_enviar_y_el_mensaje_queda_registrado()
    {
        var id = await SembrarAsync(horasDesdeElEntrante: 30);
        await using var circuito = CrearRuntime();
        var cargada = await new ConversacionRepository(circuito).ObtenerPorIdAsync(id);

        await using (var ingesta = CrearRuntime())
        {
            var conversacion = (await new ConversacionRepository(ingesta).ObtenerPorIdAsync(id))!;
            conversacion.AgregarMensaje(DireccionMensaje.Entrante, CanalConversacion.WhatsApp, Telefono, "¿Seguís ahí?",
                DateTime.UtcNow.AddMinutes(-5), "wamid.nuevo");
            await ingesta.SaveChangesAsync();
        }

        cargada!.VentanaServicioAbierta(DateTime.UtcNow).Should().BeFalse("control del instrumento: el circuito no ha visto el entrante");
        var resultado = await Responder(circuito).Handle(new ResponderConversacionWhatsAppCommand(id, "Aquí estamos"), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        _whatsApp.Envios.Should().Equal(Telefono);
        (await MensajesGuardadosAsync(id)).Should().Be(3,
            "los dos entrantes y la respuesta: con la versión desfasada el registro habría chocado con el token de concurrencia");
    }

    /// <summary>
    /// Vincular mueve los mensajes de una conversación a otra. Con las dos cargadas en el circuito, la relectura trae el
    /// mensaje movido, no deja nada marcado para guardar y conserva el trabajo pendiente en otra conversación.
    /// </summary>
    [Fact]
    public async Task La_relectura_trae_los_mensajes_movidos_al_vincular_y_no_pierde_trabajo_pendiente_ajeno()
    {
        var destino = await SembrarAsync(horasDesdeElEntrante: 30);
        var origen = await SembrarAsync(horasDesdeElEntrante: 1, telefono: "+34600333444");
        var ajena = await SembrarAsync(horasDesdeElEntrante: 2, telefono: "+34600555666");
        await using var circuito = CrearRuntime();
        var repositorio = new ConversacionRepository(circuito);
        await repositorio.ObtenerPorIdAsync(destino);
        await repositorio.ObtenerPorIdAsync(origen);
        var conTrabajo = (await repositorio.ObtenerPorIdAsync(ajena))!;
        var ejecutivo = Guid.NewGuid();
        conTrabajo.Asignar(ejecutivo);

        await using (var otra = CrearRuntime())
            (await new VincularConversacionCommandHandler(
                    new ConversacionRepository(otra), new EventoConversacionRepository(otra), new AlcanceDatosServiceFalso(), otra)
                .Handle(new VincularConversacionCommand(origen, destino), CancellationToken.None)).EsExitoso.Should().BeTrue();

        var actual = (await repositorio.ObtenerActualPorIdAsync(destino))!;

        actual.Mensajes.Should().HaveCount(2);
        actual.Version.Should().Be((await repositorio.ObtenerAnclaGuardadaAsync(destino))!.Version);
        circuito.ChangeTracker.Entries().Where(e => e.State != EntityState.Unchanged).Select(e => e.Entity)
            .Should().Equal([conTrabajo], "la relectura no marca nada y no suelta lo que el circuito tenía pendiente");
        conTrabajo.EjecutivoAsignadoId.Should().Be(ejecutivo);
    }

    [Fact]
    public async Task Con_cambios_propios_pendientes_en_la_conversacion_no_se_pierden_y_no_sale_nada()
    {
        var id = await SembrarAsync(horasDesdeElEntrante: 1);
        await using var circuito = CrearRuntime();
        var cargada = (await new ConversacionRepository(circuito).ObtenerPorIdAsync(id))!;
        var ejecutivo = Guid.NewGuid();
        cargada.Asignar(ejecutivo);
        await using (var otra = CrearRuntime())
        {
            (await new ConversacionRepository(otra).ObtenerPorIdAsync(id))!.Asignar(Guid.NewGuid());
            await otra.SaveChangesAsync();
        }

        var resultado = await Responder(circuito).Handle(new ResponderConversacionWhatsAppCommand(id, "Hola"), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("Conversacion.CambioAntesDeEnviar");
        _whatsApp.Envios.Should().BeEmpty();
        cargada.EjecutivoAsignadoId.Should().Be(ejecutivo);
        circuito.Entry(cargada).State.Should().Be(EntityState.Modified);
    }

    private AlcanceDatosServiceFalso AlcanceAcotado() => new(clienteIds: [_clientePropio]);

    private ResponderConversacionWhatsAppCommandHandler Responder(CaeManagerDbContext circuito, RegistroSalidaDePrueba? registro = null) => new(
        new ConversacionRepository(circuito), circuito, new ConexionIntegracionRepository(circuito), new LineaWhatsAppRepository(circuito),
        AlcanceAcotado(), _whatsApp, circuito, NullLogger<ResponderConversacionWhatsAppCommandHandler>.Instance,
        registro ?? new RegistroSalidaDePrueba(), circuito);

    /// <summary>Otra persona, con acceso a los dos Clientes empresariales, lo cambia con el comando real y en su propio contexto.</summary>
    private async Task ReasignarDesdeOtroContextoAsync(Guid conversacionId)
    {
        await using var otra = CrearRuntime();
        (await new AsignarClienteConversacionCommandHandler(
                new ConversacionRepository(otra), new EmpresaRepository(otra), new ContactoWhatsAppRepository(otra),
                new AlcanceDatosServiceFalso(), otra)
            .Handle(new AsignarClienteConversacionCommand(conversacionId, _otroCliente), CancellationToken.None))
            .EsExitoso.Should().BeTrue();
    }

    private async Task<Guid> SembrarAsync(int horasDesdeElEntrante, string telefono = Telefono)
    {
        await using var propietario = CrearPropietario();
        using var ambito = AmbitoTenantExplicito.Establecer(_tenant);
        var conversacion = Conversacion.CrearWhatsApp(telefono, _linea, _clientePropio, null);
        conversacion.AgregarMensaje(DireccionMensaje.Entrante, CanalConversacion.WhatsApp, telefono, "Hola",
            DateTime.UtcNow.AddHours(-horasDesdeElEntrante), $"wamid.{Guid.NewGuid():N}");
        propietario.Conversaciones.Add(conversacion);
        await propietario.SaveChangesAsync();
        return conversacion.Id;
    }

    private async Task<int> MensajesGuardadosAsync(Guid conversacionId)
    {
        await using var propietario = CrearPropietario();
        return await propietario.Mensajes.IgnoreQueryFilters().CountAsync(m => m.ConversacionId == conversacionId);
    }

    private CaeManagerDbContext CrearPropietario()
    {
        var tenant = new TenantActualPorAmbito();
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(_cadenaConexion, npgsql => npgsql.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"))
            .AddInterceptors(new TenantSelladoInterceptor(tenant))
            .Options;
        return new CaeManagerDbContext(opciones, _proteccion, tenant);
    }

    private CaeManagerDbContext CrearRuntime()
    {
        var usuario = new CurrentUserServiceFalso(Guid.NewGuid(), Roles.Administrador, tenantOrigenId: _tenant);
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadenaConexion))
            .AddInterceptors(
                new TenantSelladoInterceptor(_tenantDeLaPeticion),
                new ConcurrenciaOptimistaInterceptor(),
                new TenantRlsConnectionInterceptor(_tenantDeLaPeticion, new SinClienteActivo(), usuario, BaseDatosPostgresDePruebas.FirmanteContextoRls))
            .Options;
        return new CaeManagerDbContext(opciones, _proteccion, _tenantDeLaPeticion);
    }

    private sealed class RegistroSalidaDePrueba(Func<Task>? alRegistrar = null) : IRegistroExportacionService
    {
        public Task RegistrarAsync(string entidadTipo, int filas, IReadOnlyDictionary<string, string> criterios,
            CancellationToken cancellationToken = default) => alRegistrar?.Invoke() ?? Task.CompletedTask;
    }

    private sealed class WhatsAppQueCuenta : IWhatsAppCloudApiClient
    {
        public List<string> Envios { get; } = [];

        public Task<Result<string>> EnviarTextoAsync(
            string tokenAcceso, string phoneNumberId, string telefonoDestino, string texto, CancellationToken cancellationToken)
        {
            Envios.Add(telefonoDestino);
            return Task.FromResult(Result.Exito($"wamid.enviado-{Envios.Count}"));
        }

        public IReadOnlyList<string> ExtraerPhoneNumberIds(string payloadJson) => throw new NotSupportedException();
        public IReadOnlyList<FragmentoWebhookWhatsAppDto> ParticionarPorPhoneNumberId(string payloadJson) => throw new NotSupportedException();
        public NotificacionWhatsAppDto ExtraerNotificacion(string payloadJson, string phoneNumberId) => throw new NotSupportedException();
        public Task<Result<MediaDescargadoWhatsAppDto>> DescargarMediaAsync(
            string tokenAcceso, string mediaId, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    public class GraphQueNoSeLlama : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
            throw new InvalidOperationException($"No se debía llamar a Graph: {targetMethod?.Name}.");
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
}