using System.Data.Common;
using System.Reflection;
using CaeManager.Application.Comercial.LineaOutbound;
using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones.Commands.AsignarClienteConversacion;
using CaeManager.Application.Comunicaciones.Commands.CrearNotaInternaConversacion;
using CaeManager.Application.Comunicaciones.Commands.ResponderConversacion;
using CaeManager.Application.Comunicaciones.Commands.ResponderConversacionWhatsApp;
using CaeManager.Application.Comunicaciones.Commands.VincularConversacion;
using CaeManager.Application.Integraciones;
using CaeManager.Application.Plataforma;
using CaeManager.Domain.AltaAutonoma;
using CaeManager.Domain.Comercial;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Integraciones;
using CaeManager.Domain.Operaciones;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.Autorizacion;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Interceptors;
using CaeManager.Infrastructure.Persistence.Repositories;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace CaeManager.IntegrationTests.Comunicaciones;

/// <summary>
/// La puerta de envío de una conversación <b>como <c>cae_app_runtime</c></b>, con los interceptores de sellado, de sesión RLS
/// y de concurrencia, y dos contextos del mismo Tenant propietario: el del circuito de quien envía, que ya tenía la
/// conversación cargada, y el de otra persona que la cambia mientras tanto. En casi todas las pruebas el alcance de quien
/// envía es un doble acotado a un Cliente empresarial, porque miden con qué datos se decide; las del final resuelven la
/// Asignación de Cartera con el <see cref="AlcanceDatosService"/> real y otro Tenant propietario en la misma base.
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
        var resultado = await Responder(circuito).Handle(new ResponderConversacionWhatsAppCommand(id, "Hola", await VersionGuardadaAsync(id)), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("Conversacion.NoEncontrada");
        _whatsApp.Envios.Should().BeEmpty();
        (await MensajesGuardadosAsync(id)).Should().Be(1, "solo el entrante sembrado");
    }

    /// <summary>
    /// Dos personas asignan a la vez y el teléfono aún no tiene contacto: con PostgreSQL, a la segunda la para el índice único del
    /// teléfono antes que la versión. El conflicto solo se responde si cambió su conversación.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Con_el_telefono_registrado_a_la_vez_solo_hay_conflicto_si_cambio_esta_conversacion(bool enLaMisma)
    {
        var id = await SembrarAsync(horasDesdeElEntrante: 1);
        var laOtra = enLaMisma ? id : await SembrarAsync(horasDesdeElEntrante: 2);
        var version = await VersionGuardadaAsync(id);
        await using var circuito = CrearRuntime();
        var guardado = new GuardadoTrasOtraPersona(circuito, () => ReasignarDesdeOtroContextoAsync(laOtra));

        var resultado = await new AsignarClienteConversacionCommandHandler(
                new ConversacionRepository(circuito), new EmpresaRepository(circuito), new ContactoWhatsAppRepository(circuito),
                new AlcanceDatosServiceFalso(), guardado, circuito, new TransaccionDeComando(circuito))
            .Handle(new AsignarClienteConversacionCommand(id, _clientePropio, version), CancellationToken.None);

        guardado.Rechazo.Should().BeOfType<DbUpdateException>("lo para el índice, no la versión");
        resultado.EsExitoso.Should().Be(!enLaMisma);
        if (enLaMisma) resultado.Error.Codigo.Should().Be(ConcurrenciaOptimista.CodigoConflicto);
        await using var propietario = CrearPropietario();
        var queda = enLaMisma ? _otroCliente : _clientePropio;
        (await propietario.Conversaciones.IgnoreQueryFilters().AsNoTracking().SingleAsync(c => c.Id == id)).ClienteId.Should().Be(queda);
        (await propietario.ContactosWhatsApp.IgnoreQueryFilters().AsNoTracking().ToListAsync())
            .Should().ContainSingle(c => c.Telefono == Telefono).Which.ClienteId.Should().Be(queda);
    }

    /// <summary>
    /// El mismo choque con la Asignación de Cartera leída de la base. Si se revoca antes del segundo intento, lo que se resolvió
    /// para el primero ya no autoriza.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Con_la_cartera_real_revocada_entre_los_dos_intentos_no_se_asigna(bool revocada)
    {
        var gestor = await OtorgarCarteraAsync(_tenant, _clientePropio);
        var id = await SembrarAsync(horasDesdeElEntrante: 1);
        var laOtra = await SembrarAsync(horasDesdeElEntrante: 2);
        var version = await VersionGuardadaAsync(id);
        await using var circuito = CrearRuntime(gestor, Roles.GestorCae);
        var alcance = new AlcanceDatosService(
            circuito, new CurrentUserServiceFalso(gestor, Roles.GestorCae, tenantOrigenId: _tenant), _tenantDeLaPeticion,
            new SesionPrivilegiadaAusente());
        var guardado = new GuardadoTrasOtraPersona(circuito, async () =>
        {
            await ReasignarDesdeOtroContextoAsync(laOtra);
            if (revocada) await RevocarCarteraAsync(gestor);
        });

        var resultado = await new AsignarClienteConversacionCommandHandler(
                new ConversacionRepository(circuito), new EmpresaRepository(circuito), new ContactoWhatsAppRepository(circuito),
                alcance, guardado, circuito, new TransaccionDeComando(circuito, alcance))
            .Handle(new AsignarClienteConversacionCommand(id, _clientePropio, version), CancellationToken.None);

        guardado.Rechazo.Should().BeOfType<DbUpdateException>("la prueba necesita un segundo intento");
        resultado.EsExitoso.Should().Be(!revocada);
        if (revocada) resultado.Error.Codigo.Should().Be("Cliente.NoEncontrado");
        // El contacto y no la conversación: la siembra ya la deja con ese Cliente empresarial, así que asignarla no la modifica.
        await using var propietario = CrearPropietario();
        (await propietario.ContactosWhatsApp.IgnoreQueryFilters().AsNoTracking().ToListAsync())
            .Should().ContainSingle(c => c.Telefono == Telefono).Which.ClienteId.Should().Be(revocada ? _otroCliente : _clientePropio);
    }

    /// <summary>Guarda en el circuito después de que otra persona haya guardado lo suyo, solo la primera vez, y anota el rechazo.</summary>
    private sealed class GuardadoTrasOtraPersona(CaeManagerDbContext circuito, Func<Task> otraPersona) : IUnitOfWork
    {
        private bool _hecho;

        public Exception? Rechazo { get; private set; }

        public async Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
        {
            if (!_hecho)
            {
                _hecho = true;
                await otraPersona();
            }

            try
            {
                return await circuito.SaveChangesAsync(cancellationToken);
            }
            catch (Exception excepcion)
            {
                Rechazo ??= excepcion;
                throw;
            }
        }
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
                new AccesoGraphService(new CredencialIntegracionRepository(circuito), graph), null!, null!,
                Options.Create(new ComunicacionesRemitenteOptions { PermitirRemitenteSimulado = true }), circuito,
                NullLogger<ResponderConversacionCommandHandler>.Instance, new RegistroSalidaDePrueba(), circuito, MemoriasSinNadaQueDescartar(),
                new ActorAuditoriaFijoFalso(), _tenantDeLaPeticion, new TransaccionDeComando(circuito))
            .Handle(new ResponderConversacionCommand(id, "<p>Hola</p>", Guid.NewGuid()), CancellationToken.None);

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
            .Handle(new ResponderConversacionWhatsAppCommand(id, "Hola", await VersionGuardadaAsync(id)), CancellationToken.None);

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
        var resultado = await Responder(circuito).Handle(new ResponderConversacionWhatsAppCommand(id, "Aquí estamos", await VersionGuardadaAsync(id)), CancellationToken.None);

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
                    new ConversacionRepository(otra), new EventoConversacionRepository(otra), new AlcanceDatosServiceFalso(),
                    new TransaccionDeComando(otra), otra)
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

        var resultado = await Responder(circuito).Handle(new ResponderConversacionWhatsAppCommand(id, "Hola", await VersionGuardadaAsync(id)), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("Conversacion.CambiosSinGuardar");
        _whatsApp.Envios.Should().BeEmpty();
        cargada.EjecutivoAsignadoId.Should().Be(ejecutivo);
        circuito.Entry(cargada).State.Should().Be(EntityState.Modified);
    }

    /// <summary>El token de concurrencia solo cambia al guardar: con la misma versión, lo pendiente se ve en el rastreo.</summary>
    [Fact]
    public async Task Con_cambios_propios_pendientes_y_la_misma_version_no_sale_nada_ni_se_guardan()
    {
        var id = await SembrarAsync(horasDesdeElEntrante: 1);
        await using var circuito = CrearRuntime();
        (await new ConversacionRepository(circuito).ObtenerPorIdAsync(id))!.Asignar(Guid.NewGuid());

        var resultado = await Responder(circuito).Handle(new ResponderConversacionWhatsAppCommand(id, "Hola", await VersionGuardadaAsync(id)), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("Conversacion.CambiosSinGuardar");
        _whatsApp.Envios.Should().BeEmpty();
        await using var propietario = CrearPropietario();
        (await propietario.Conversaciones.IgnoreQueryFilters().SingleAsync(c => c.Id == id)).EjecutivoAsignadoId.Should().BeNull();
    }
    /// <summary>
    /// Anotar compara la versión de la conversación sin renovarla: quien la tenía cargada para registrar un mensaje que ya
    /// salió guarda después sin chocar.
    /// </summary>
    [Fact]
    public async Task Anotar_compara_la_version_sin_renovarla_y_no_choca_con_quien_la_tenia_cargada()
    {
        var id = await SembrarAsync(horasDesdeElEntrante: 1);
        var inicial = await VersionGuardadaAsync(id);
        await using var circuito = CrearRuntime();
        var cargada = (await new ConversacionRepository(circuito).ObtenerPorIdAsync(id))!;

        await using (var otra = CrearRuntime())
        {
            (await new CrearNotaInternaConversacionCommandHandler(
                    EscrituraConVisibilidadPruebas.Sobre(otra, AlcanceAcotado()), new NotaInternaConversacionRepository(otra),
                    new CurrentUserServiceFalso(Guid.NewGuid(), tenantOrigenId: _tenant), otra)
                .Handle(new CrearNotaInternaConversacionCommand(id, "Llamar antes de las diez."), CancellationToken.None))
                .EsExitoso.Should().BeTrue();
        }

        (await VersionGuardadaAsync(id)).Should().Be(inicial);
        (await NotasGuardadasAsync(id)).Should().Be(1);

        cargada.AgregarMensaje(DireccionMensaje.Saliente, CanalConversacion.WhatsApp, "+34600000001", "Hola");
        await circuito.SaveChangesAsync();
        (await VersionGuardadaAsync(id)).Should().NotBe(inicial, "control del instrumento: el interceptor sí la renueva al escribirla");
    }

    /// <summary>
    /// Otra persona reasigna la conversación cuando «Anotar» ya la ha cargado y aún no ha guardado: la nota, que va a otra tabla,
    /// tampoco entra.
    /// </summary>
    [Fact]
    public async Task Con_la_conversacion_guardada_por_otra_persona_la_comparacion_de_version_rechaza_el_guardado()
    {
        var id = await SembrarAsync(horasDesdeElEntrante: 1);
        await using var circuito = CrearRuntime();
        Guid? reasignada = null;
        var autor = new UsuarioConAviso(_tenant, async () =>
        {
            await ReasignarDesdeOtroContextoAsync(id);
            reasignada = await VersionGuardadaAsync(id);
        });
        var handler = new CrearNotaInternaConversacionCommandHandler(
            EscrituraConVisibilidadPruebas.Sobre(circuito, AlcanceAcotado()), new NotaInternaConversacionRepository(circuito),
            autor, circuito);

        var anotar = () => handler.Handle(
            new CrearNotaInternaConversacionCommand(id, "Llamar antes de las diez."), CancellationToken.None);

        await anotar.Should().ThrowAsync<DbUpdateConcurrencyException>();
        reasignada.Should().NotBeNull("control del instrumento: la reasignación cayó dentro del Command");
        (await NotasGuardadasAsync(id)).Should().Be(0);
        (await VersionGuardadaAsync(id)).Should().Be(reasignada!.Value);
    }

    /// <summary>
    /// La renovación de la credencial de un buzón se guarda en un contexto aparte, con la misma sesión RLS y el mismo token de
    /// concurrencia: no arrastra lo pendiente del circuito, y una segunda renovación que partía de la anterior choca.
    /// </summary>
    [Fact]
    public async Task La_renovacion_de_la_credencial_se_guarda_sola_y_choca_con_otra_simultanea()
    {
        var id = await SembrarAsync(horasDesdeElEntrante: 1);
        Guid buzonId;
        await using (var propietario = CrearPropietario())
        {
            using var ambito = AmbitoTenantExplicito.Establecer(_tenant);
            var buzon = new ConexionIntegracion("cae@ejemplo.es", "Buzón CAE");
            propietario.ConexionesIntegracion.Add(buzon);
            propietario.CredencialesIntegracion.Add(new CredencialIntegracion(buzon.Id, "refresco-inicial"));
            await propietario.SaveChangesAsync();
            buzonId = buzon.Id;
        }

        await using var circuito = CrearRuntime();
        await using var simultaneo = CrearRuntime();
        var conversacion = (await new ConversacionRepository(circuito).ObtenerPorIdAsync(id))!;
        conversacion.Asignar(Guid.NewGuid());
        var credenciales = new CredencialIntegracionRepository(circuito);
        var credencial = (await credenciales.ObtenerPorConexionAsync(buzonId))!;
        var credencialesSimultaneas = new CredencialIntegracionRepository(simultaneo);
        var laMisma = (await credencialesSimultaneas.ObtenerPorConexionAsync(buzonId))!;

        credencial.ActualizarRefreshToken("refresco-nuevo");
        credencial.ActualizarAccessTokenCacheado("token-nuevo", DateTime.UtcNow.AddHours(1));
        await credenciales.GuardarRenovacionAsync(credencial);
        laMisma.ActualizarRefreshToken("refresco-simultaneo");
        laMisma.ActualizarAccessTokenCacheado("token-simultaneo", DateTime.UtcNow.AddHours(1));
        var guardarLaSegunda = () => credencialesSimultaneas.GuardarRenovacionAsync(laMisma);

        await guardarLaSegunda.Should().ThrowAsync<DbUpdateConcurrencyException>();
        simultaneo.ChangeTracker.HasChanges().Should().BeFalse();
        circuito.Entry(conversacion).State.Should().Be(EntityState.Modified);
        var releida = (await credenciales.ObtenerPorConexionAsync(buzonId))!;
        (releida.RefreshToken, releida.AccessToken).Should().Be(("refresco-nuevo", "token-nuevo"));
        await using var lectura = CrearPropietario();
        (await lectura.Conversaciones.IgnoreQueryFilters().AsNoTracking().SingleAsync(c => c.Id == id)).EjecutivoAsignadoId.Should().BeNull();
    }

    [Fact]
    public async Task Desde_una_conversacion_vinculada_a_otra_no_sale_y_desde_una_Cerrada_que_no_se_vinculo_si()
    {
        var destino = await SembrarAsync(horasDesdeElEntrante: 1);
        var origen = await SembrarAsync(horasDesdeElEntrante: 1, telefono: "+34600333444");
        var cerrada = await SembrarAsync(horasDesdeElEntrante: 1, telefono: "+34600555666");
        await using (var otra = CrearRuntime())
        {
            (await new VincularConversacionCommandHandler(
                    new ConversacionRepository(otra), new EventoConversacionRepository(otra), new AlcanceDatosServiceFalso(),
                    new TransaccionDeComando(otra), otra)
                .Handle(new VincularConversacionCommand(origen, destino), CancellationToken.None)).EsExitoso.Should().BeTrue();
            (await new ConversacionRepository(otra).ObtenerPorIdAsync(cerrada))!
                .CambiarEstado(EstadoConversacion.Cerrada, DateTime.UtcNow).EsExitoso.Should().BeTrue();
            await otra.SaveChangesAsync();
        }

        await using var circuito = CrearRuntime();
        (await Responder(circuito).Handle(new ResponderConversacionWhatsAppCommand(origen, "Hola", await VersionGuardadaAsync(origen)), CancellationToken.None))
            .Error.Codigo.Should().Be("Conversacion.VinculadaAOtra");
        _whatsApp.Envios.Should().BeEmpty();

        (await Responder(circuito).Handle(new ResponderConversacionWhatsAppCommand(destino, "Hola", await VersionGuardadaAsync(destino)), CancellationToken.None))
            .EsExitoso.Should().BeTrue("la de destino es la que sigue viva");
        (await Responder(circuito).Handle(new ResponderConversacionWhatsAppCommand(cerrada, "Hola", await VersionGuardadaAsync(cerrada)), CancellationToken.None))
            .EsExitoso.Should().BeTrue("un hilo Cerrado que no se vinculó a otro admite respuesta");
    }

    /// <summary>La respuesta sale mientras otra persona vincula la conversación: consta una vez, en la que se quedó con sus mensajes.</summary>
    [Fact]
    public async Task Vinculada_a_otra_mientras_Meta_acepta_la_respuesta_consta_en_la_de_destino()
    {
        var destino = await SembrarAsync(horasDesdeElEntrante: 2);
        var origen = await SembrarAsync(horasDesdeElEntrante: 1, telefono: "+34600333444");
        _whatsApp.AlAceptar = () => VincularDesdeOtroContextoAsync(origen, destino);
        await using var circuito = CrearRuntime();

        (await Responder(circuito).Handle(new ResponderConversacionWhatsAppCommand(origen, "Hola", await VersionGuardadaAsync(origen)), CancellationToken.None))
            .EsExitoso.Should().BeTrue();

        _whatsApp.Envios.Should().ContainSingle();
        (await MensajesGuardadosAsync(origen)).Should().Be(0);
        (await MensajesGuardadosAsync(destino)).Should().Be(3, "los dos entrantes y la respuesta");
    }

    /// <summary>
    /// El intento que no compara la versión bloquea también la de destino: quien la tenía cargada para reasignarla choca, en vez
    /// de llevarse a otra cartera una respuesta que no conocía.
    /// </summary>
    [Fact]
    public async Task Vinculada_antes_del_ultimo_intento_la_de_destino_queda_bloqueada_hasta_que_consta_la_respuesta()
    {
        var destino = await SembrarAsync(horasDesdeElEntrante: 2);
        var origen = await SembrarAsync(horasDesdeElEntrante: 1, telefono: "+34600333444");
        await using var circuito = CrearRuntime();
        await using var otra = CrearRuntime();
        Task? reasignacion = null;
        var guardado = new GuardadoConAviso(circuito, async numero =>
        {
            if (numero < 3)
                await AsignarDesdeOtroContextoAsync(origen);
            else if (numero == 3)
                await VincularDesdeOtroContextoAsync(origen, destino);
            else
            {
                (await new ConversacionRepository(otra).ObtenerPorIdAsync(destino))!.AsignarCliente(_otroCliente);
                reasignacion = otra.SaveChangesAsync();
            }
        });

        (await Responder(circuito, unidad: guardado).Handle(new ResponderConversacionWhatsAppCommand(origen, "Hola", await VersionGuardadaAsync(origen)), CancellationToken.None))
            .EsExitoso.Should().BeTrue();

        guardado.Guardados.Should().Be(4, "control del instrumento: tres choques y el que no compara la versión");
        var esperar = () => reasignacion!.WaitAsync(TimeSpan.FromSeconds(30));
        await esperar.Should().ThrowAsync<DbUpdateConcurrencyException>();
        (await MensajesGuardadosAsync(origen)).Should().Be(0);
        (await MensajesGuardadosAsync(destino)).Should().Be(3, "los dos entrantes y la respuesta");
        await using var propietario = CrearPropietario();
        (await propietario.Conversaciones.IgnoreQueryFilters().AsNoTracking().SingleAsync(c => c.Id == destino)).ClienteId.Should().Be(_clientePropio);
    }

    /// <summary>Un error de la base al bloquear la de destino aborta la transacción: la respuesta consta en la suya, en otra.</summary>
    [Fact]
    public async Task Si_la_base_falla_al_bloquear_la_de_destino_la_respuesta_consta_en_la_suya()
    {
        var destino = await SembrarAsync(horasDesdeElEntrante: 2);
        var origen = await SembrarAsync(horasDesdeElEntrante: 1, telefono: "+34600333444");
        var fallo = new ErrorAlBloquear(destino);
        await using var circuito = CrearRuntime(ademas: fallo);
        var guardado = new GuardadoConAviso(circuito, numero => numero switch
        {
            < 3 => AsignarDesdeOtroContextoAsync(origen),
            3 => VincularDesdeOtroContextoAsync(origen, destino),
            _ => Task.CompletedTask
        });

        (await Responder(circuito, unidad: guardado).Handle(new ResponderConversacionWhatsAppCommand(origen, "Hola", await VersionGuardadaAsync(origen)), CancellationToken.None))
            .EsExitoso.Should().BeTrue();

        (guardado.Guardados, fallo.Errores).Should().Be((4, 1), "control del instrumento: tres choques, el error y el que escribe en la suya");
        (await MensajesGuardadosAsync(origen)).Should().Be(1);
        (await MensajesGuardadosAsync(destino)).Should().Be(2, "los dos entrantes");
    }

    /// <summary>
    /// Con el <see cref="AlcanceDatosService"/> real y dos Tenants propietarios: el Gestor CAE con Asignación de Cartera sobre
    /// un solo Cliente empresarial envía por la línea general y por la de ese Cliente empresarial, no por la dedicada a otro,
    /// y la conversación del otro Tenant propietario no existe para él.
    /// </summary>
    [Fact]
    public async Task Con_la_cartera_real_solo_sale_por_una_linea_suya_y_nunca_en_otro_Tenant_propietario()
    {
        var gestor = await OtorgarCarteraAsync(_tenant, _clientePropio);
        var porLaGeneral = await SembrarAsync(horasDesdeElEntrante: 1);
        var porLaPropia = await SembrarAsync(1, "+34600333444", await SembrarLineaAsync(_tenant, "+34600000002", _clientePropio));
        var porLaAjena = await SembrarAsync(1, "+34600555666", await SembrarLineaAsync(_tenant, "+34600000003", _otroCliente));
        var (otroTenant, conversacionDelOtroTenant) = await SembrarOtroTenantPropietarioAsync();
        await OtorgarCarteraAsync(otroTenant.Id, otroTenant.ClienteEmpresarial, gestor);

        await using var circuito = CrearRuntime(gestor, Roles.GestorCae);
        var (handler, _) = ResponderConCarteraReal(circuito, gestor);

        (await handler.Handle(new ResponderConversacionWhatsAppCommand(porLaAjena, "Hola", await VersionGuardadaAsync(porLaAjena)), CancellationToken.None))
            .Error.Codigo.Should().Be("ConversacionWhatsApp.LineaFueraDeCartera", "ve la conversación, pero no puede usar esa línea");
        (await handler.Handle(new ResponderConversacionWhatsAppCommand(conversacionDelOtroTenant, "Hola", await VersionGuardadaAsync(conversacionDelOtroTenant)), CancellationToken.None))
            .Error.Codigo.Should().Be("Conversacion.NoEncontrada",
                "tener cartera también en el otro Tenant propietario no abre sus datos desde este");
        _whatsApp.Envios.Should().BeEmpty();

        (await handler.Handle(new ResponderConversacionWhatsAppCommand(porLaGeneral, "Hola", await VersionGuardadaAsync(porLaGeneral)), CancellationToken.None)).EsExitoso.Should().BeTrue();
        (await handler.Handle(new ResponderConversacionWhatsAppCommand(porLaPropia, "Hola", await VersionGuardadaAsync(porLaPropia)), CancellationToken.None)).EsExitoso.Should().BeTrue();
        _whatsApp.Envios.Should().Equal(Telefono, "+34600333444");
    }

    /// <summary>
    /// El <see cref="AlcanceDatosService"/> real memoiza la cartera durante el comando: si se revoca con la puerta ya abierta,
    /// solo se ve si la última comprobación descarta esa memoria.
    /// </summary>
    [Fact]
    public async Task Con_la_cartera_real_revocada_antes_de_llamar_a_Meta_no_sale()
    {
        var gestor = await OtorgarCarteraAsync(_tenant, _clientePropio);
        var id = await SembrarAsync(horasDesdeElEntrante: 1);
        await using var circuito = CrearRuntime(gestor, Roles.GestorCae);
        var (handler, alcance) = ResponderConCarteraReal(circuito, gestor, new RegistroSalidaDePrueba(() => RevocarCarteraAsync(gestor)));

        var resultado = await handler.Handle(new ResponderConversacionWhatsAppCommand(id, "Hola", await VersionGuardadaAsync(id)), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("Conversacion.NoEncontrada");
        _whatsApp.Envios.Should().BeEmpty();
        (await alcance.ObtenerClienteIdsVisiblesAsync()).Should().BeEmpty("control del instrumento: la revocación está guardada");
    }

    /// <summary>
    /// El Producto Contratado de verdad, leído bajo RLS y memorizado por el <see cref="CriterioDeOutbound"/> real durante el
    /// comando: si el Tenant propietario pasa a ser solo Inbound con la puerta ya abierta, la conversación de un Cliente
    /// empresarial deja de verse, y solo se nota si la última comprobación descarta esa memoria.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Con_el_Producto_Contratado_real_que_pasa_a_solo_Inbound_antes_de_llamar_a_Meta_no_sale(bool contrataSoloInbound)
    {
        var administrador = Guid.NewGuid();
        var id = await SembrarAsync(horasDesdeElEntrante: 1);
        await using var circuito = CrearRuntime(administrador);
        var usuario = new CurrentUserServiceFalso(
            administrador, Roles.Administrador, tenantOrigenId: _tenant, papel: PapelActivo.TenantDeOrigen);
        var criterio = new CriterioDeOutbound(new ServiceCollection()
            .AddSingleton<ITenantActual>(_tenantDeLaPeticion)
            .AddSingleton<ITenantSoloInbound>(new TenantSoloInboundService(circuito, TimeProvider.System))
            .BuildServiceProvider());
        var alcance = new AlcanceDatosService(
            circuito, usuario, _tenantDeLaPeticion, new SesionPrivilegiadaAusente(), criterioDeOutbound: criterio);
        (await criterio.CierraPorSoloInboundAsync(PapelActivo.TenantDeOrigen))
            .Should().BeFalse("control del instrumento: se memoriza antes de contratar, como hace la guarda del pipeline");
        var registro = new RegistroSalidaDePrueba(() => contrataSoloInbound ? ContratarSoloInboundAsync() : Task.CompletedTask);

        var resultado = await Responder(circuito, registro, alcance, new MemoriasDeAutorizacion(alcance, [criterio], usuario, criterio))
            .Handle(new ResponderConversacionWhatsAppCommand(id, "Hola", await VersionGuardadaAsync(id)), CancellationToken.None);

        if (contrataSoloInbound)
        {
            resultado.Error.Codigo.Should().Be("Conversacion.NoEncontrada");
            _whatsApp.Envios.Should().BeEmpty();
            (await MensajesGuardadosAsync(id)).Should().Be(1, "solo el entrante sembrado");
        }
        else
        {
            resultado.EsExitoso.Should().BeTrue("control: sin ese cambio, la misma composición envía");
            _whatsApp.Envios.Should().Equal(Telefono);
        }
    }

    /// <summary>La línea se siembra con el contexto RLS firmado del Tenant, como SoloInboundGuardaYAlcanceBajoRuntimeTests.</summary>
    private async Task ContratarSoloInboundAsync()
    {
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(_cadenaConexion)
            .AddInterceptors(
                new TenantSelladoInterceptor(_tenantDeLaPeticion),
                new TenantRlsConnectionInterceptor(_tenantDeLaPeticion, new SinClienteActivo(),
                    new CurrentUserServiceFalso(Guid.NewGuid(), tenantOrigenId: _tenant), BaseDatosPostgresDePruebas.FirmanteContextoRls))
            .Options;
        await using var siembra = new CaeManagerDbContext(opciones, _proteccion, _tenantDeLaPeticion);
        var hoy = DateTime.UtcNow;
        siembra.ProductosContratados.Add(ProductoContratado.Contratar(
            LineaProductoContratado.Inbound, "cus_InboundPuertaEnvio", TramoTrabajadoresActivos.De1A10,
            ModalidadSuscripcionAlta.Anual, hoy.AddDays(-30), ahoraUtc: hoy, declaraSoloInbound: true));
        await siembra.SaveChangesAsync();
    }

    private (ResponderConversacionWhatsAppCommandHandler Handler, AlcanceDatosService Alcance) ResponderConCarteraReal(
        CaeManagerDbContext circuito, Guid gestor, RegistroSalidaDePrueba? registro = null)
    {
        var usuario = new CurrentUserServiceFalso(gestor, Roles.GestorCae, tenantOrigenId: _tenant);
        var alcance = new AlcanceDatosService(circuito, usuario, _tenantDeLaPeticion, new SesionPrivilegiadaAusente());
        return (Responder(circuito, registro, alcance, new MemoriasDeAutorizacion(alcance, [], usuario, new CriterioConOutbound())), alcance);
    }

    /// <summary>La cartera es el Tenant entero (D-7); lo que la acota a un Cliente empresarial es la Asignación de Operación.</summary>
    private async Task<Guid> OtorgarCarteraAsync(Guid tenant, Guid clienteEmpresarial, Guid? usuario = null)
    {
        await using var propietario = CrearPropietario();
        using var ambito = AmbitoTenantExplicito.Establecer(tenant);
        var gestor = usuario ?? Guid.NewGuid();
        var ahora = DateTime.UtcNow;
        var operacion = AsignacionOperacion.Interna(
            tenant, ServicioCae.Outbound, AmbitoAsignacion.DeRelacionCliente(clienteEmpresarial), ahora.AddDays(-1), null, ahora);
        propietario.AsignacionesOperacion.Add(operacion);
        propietario.AsignacionesCartera.Add(AsignacionCartera.Interna(
            operacion, gestor, AmbitoAsignacion.Universal, ahora.AddDays(-1), null, ahora));
        await propietario.SaveChangesAsync();
        return gestor;
    }

    private async Task RevocarCarteraAsync(Guid gestor)
    {
        await using var propietario = CrearPropietario();
        using var ambito = AmbitoTenantExplicito.Establecer(_tenant);
        (await propietario.AsignacionesCartera.SingleAsync(a => a.UsuarioId == gestor))
            .Cerrar(MotivoCierreAsignacion.Revocada, DateTime.UtcNow);
        await propietario.SaveChangesAsync();
    }

    private async Task<Guid> SembrarLineaAsync(Guid tenant, string telefono, Guid? clienteEmpresarial)
    {
        await using var propietario = CrearPropietario();
        using var ambito = AmbitoTenantExplicito.Establecer(tenant);
        var conexion = new ConexionIntegracion(telefono, $"Línea dedicada {telefono}", clienteEmpresarial, ProveedorIntegracion.WhatsApp);
        propietario.ConexionesIntegracion.Add(conexion);
        propietario.LineasWhatsApp.Add(new LineaWhatsApp(
            conexion.Id, $"phone-{telefono}", $"waba-{telefono}", telefono, "token-de-prueba", ModoAsignacionLinea.GestorFijo, Guid.NewGuid()));
        await propietario.SaveChangesAsync();
        return conexion.Id;
    }

    private async Task<((Guid Id, Guid ClienteEmpresarial) Tenant, Guid Conversacion)> SembrarOtroTenantPropietarioAsync()
    {
        Guid tenant, cliente;
        await using (var propietario = CrearPropietario())
        {
            var otro = new Tenant("Otro Tenant propietario");
            propietario.Tenants.Add(otro);
            await propietario.SaveChangesAsync();
            using var ambito = AmbitoTenantExplicito.Establecer(otro.Id);
            var empresa = Empresa.CrearComoCliente("Montajes Capital City", "B10380202", false, null, null);
            propietario.Empresas.Add(empresa);
            await propietario.SaveChangesAsync();
            (tenant, cliente) = (otro.Id, empresa.Id);
        }

        var linea = await SembrarLineaAsync(tenant, "+34600000009", null);
        return ((tenant, cliente), await SembrarAsync(1, "+34600777888", linea, tenant, cliente));
    }

    private AlcanceDatosServiceFalso AlcanceAcotado() => new(clienteIds: [_clientePropio]);

    private static MemoriasDeAutorizacion MemoriasSinNadaQueDescartar() =>
        new(new InvalidadorAlcanceInerte(), [], new CurrentUserServiceFalso(), new CriterioConOutbound());

    private ResponderConversacionWhatsAppCommandHandler Responder(
        CaeManagerDbContext circuito, RegistroSalidaDePrueba? registro = null, IAlcanceDatosService? alcance = null,
        MemoriasDeAutorizacion? memorias = null, IUnitOfWork? unidad = null) => new(
        new ConversacionRepository(circuito), circuito, new ConexionIntegracionRepository(circuito), new LineaWhatsAppRepository(circuito),
        alcance ?? AlcanceAcotado(), _whatsApp, unidad ?? circuito, NullLogger<ResponderConversacionWhatsAppCommandHandler>.Instance,
        registro ?? new RegistroSalidaDePrueba(), circuito, memorias ?? MemoriasSinNadaQueDescartar(), new ActorAuditoriaFijoFalso(), _tenantDeLaPeticion,
        new TransaccionDeComando(circuito));

    /// <summary>Otra persona, con acceso a los dos Clientes empresariales, lo cambia con el comando real y en su propio contexto.</summary>
    private async Task ReasignarDesdeOtroContextoAsync(Guid conversacionId)
    {
        await using var otra = CrearRuntime();
        (await new AsignarClienteConversacionCommandHandler(
                new ConversacionRepository(otra), new EmpresaRepository(otra), new ContactoWhatsAppRepository(otra),
                new AlcanceDatosServiceFalso(), otra, otra, new TransaccionDeComando(otra))
            .Handle(new AsignarClienteConversacionCommand(conversacionId, _otroCliente, await VersionGuardadaAsync(conversacionId)), CancellationToken.None))
            .EsExitoso.Should().BeTrue();
    }

    private async Task AsignarDesdeOtroContextoAsync(Guid conversacionId)
    {
        await using var otra = CrearRuntime();
        (await new ConversacionRepository(otra).ObtenerPorIdAsync(conversacionId))!.Asignar(Guid.NewGuid());
        await otra.SaveChangesAsync();
    }

    private async Task VincularDesdeOtroContextoAsync(Guid origen, Guid destino)
    {
        await using var otra = CrearRuntime();
        (await new VincularConversacionCommandHandler(
                new ConversacionRepository(otra), new EventoConversacionRepository(otra), new AlcanceDatosServiceFalso(),
                new TransaccionDeComando(otra), otra)
            .Handle(new VincularConversacionCommand(origen, destino), CancellationToken.None)).EsExitoso.Should().BeTrue();
    }

    private async Task<Guid> SembrarAsync(
        int horasDesdeElEntrante, string telefono = Telefono, Guid? linea = null, Guid? tenant = null, Guid? clienteEmpresarial = null)
    {
        await using var propietario = CrearPropietario();
        using var ambito = AmbitoTenantExplicito.Establecer(tenant ?? _tenant);
        var conversacion = Conversacion.CrearWhatsApp(telefono, linea ?? _linea, clienteEmpresarial ?? _clientePropio, null);
        conversacion.AgregarMensaje(DireccionMensaje.Entrante, CanalConversacion.WhatsApp, telefono, "Hola",
            DateTime.UtcNow.AddHours(-horasDesdeElEntrante), $"wamid.{Guid.NewGuid():N}");
        propietario.Conversaciones.Add(conversacion);
        await propietario.SaveChangesAsync();
        return conversacion.Id;
    }

    private async Task<Guid> VersionGuardadaAsync(Guid conversacionId)
    {
        await using var propietario = CrearPropietario();
        return (await propietario.Conversaciones.IgnoreQueryFilters().AsNoTracking().SingleAsync(c => c.Id == conversacionId)).Version;
    }

    private async Task<int> NotasGuardadasAsync(Guid conversacionId)
    {
        await using var propietario = CrearPropietario();
        return await propietario.NotasInternasConversacion.IgnoreQueryFilters().CountAsync(n => n.ConversacionId == conversacionId);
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

    private CaeManagerDbContext CrearRuntime(Guid? usuarioId = null, string rol = Roles.Administrador, IInterceptor? ademas = null)
    {
        IInterceptor[] otros = ademas is null ? [] : [ademas];
        var usuario = new CurrentUserServiceFalso(usuarioId ?? Guid.NewGuid(), rol, tenantOrigenId: _tenant);
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadenaConexion))
            .AddInterceptors(
                new TenantSelladoInterceptor(_tenantDeLaPeticion),
                new ConcurrenciaOptimistaInterceptor(),
                new TenantRlsConnectionInterceptor(_tenantDeLaPeticion, new SinClienteActivo(), usuario, BaseDatosPostgresDePruebas.FirmanteContextoRls))
            .AddInterceptors(otros)
            .Options;
        return new CaeManagerDbContext(opciones, _proteccion, _tenantDeLaPeticion);
    }

    /// <summary>La primera vez que se bloquea esa conversación, la base devuelve un error de verdad.</summary>
    private sealed class ErrorAlBloquear(Guid conversacionId) : DbCommandInterceptor
    {
        public int Errores { get; private set; }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Errores == 0 && eventData.CommandSource == CommandSource.ExecuteUpdate
                && command.Parameters.Cast<DbParameter>().Any(p => Equals(p.Value, conversacionId)))
            {
                Errores++;
                command.CommandText = "SELECT 1/0";
            }

            return ValueTask.FromResult(result);
        }
    }

    /// <summary>«Anotar» pregunta quién es el autor con la conversación ya cargada y sin guardar: ahí ocurre lo de otra persona.</summary>
    private sealed class UsuarioConAviso(Guid tenantOrigenId, Func<Task> alIdentificarlo)
        : CurrentUserServiceFalso(Guid.NewGuid(), tenantOrigenId: tenantOrigenId), ICurrentUserService
    {
        public new async Task<Guid?> ObtenerUsuarioActualIdAsync()
        {
            await alIdentificarlo();
            return await base.ObtenerUsuarioActualIdAsync();
        }
    }

    private sealed class RegistroSalidaDePrueba(Func<Task>? alRegistrar = null) : IRegistroExportacionService
    {
        public Task RegistrarAsync(string entidadTipo, int filas, IReadOnlyDictionary<string, string> criterios,
            CancellationToken cancellationToken = default) => alRegistrar?.Invoke() ?? Task.CompletedTask;
    }

    /// <summary>Avisa antes de cada guardado del circuito, con su número.</summary>
    private sealed class GuardadoConAviso(IUnitOfWork real, Func<int, Task> alGuardar) : IUnitOfWork
    {
        public int Guardados { get; private set; }

        public async Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
        {
            await alGuardar(++Guardados);
            return await real.SaveChangesAsync(cancellationToken);
        }
    }

    private sealed class WhatsAppQueCuenta : IWhatsAppCloudApiClient
    {
        public List<string> Envios { get; } = [];

        /// <summary>Lo que hace otra persona cuando Meta ya aceptó el mensaje y todavía no consta.</summary>
        public Func<Task>? AlAceptar { get; set; }

        public async Task<Result<string?>> EnviarTextoAsync(
            string tokenAcceso, string phoneNumberId, string telefonoDestino, string texto, CancellationToken cancellationToken)
        {
            Envios.Add(telefonoDestino);
            if (AlAceptar is not null)
                await AlAceptar();
            return Result.Exito<string?>($"wamid.enviado-{Envios.Count}");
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

    /// <summary>El Tenant propietario de estas pruebas tiene Outbound: el Producto Contratado no acota Comunicaciones.</summary>
    private sealed class CriterioConOutbound : ICriterioDeOutbound
    {
        public Task<bool> AdmiteOutboundAsync(PapelActivo papel, CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task<bool> CierraPorSoloInboundAsync(PapelActivo papel, CancellationToken cancellationToken = default) => Task.FromResult(false);
    }

    private sealed class SinClienteActivo : IClienteActivoSeleccionado
    {
        public Guid? TenantIdSeleccionado => null;
        public Guid? AsignacionOperacionIdSeleccionada => null;
        public Guid? SesionPrivilegiadaIdSeleccionada => null;
    }
}