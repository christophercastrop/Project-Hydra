using CaeManager.Application.Common;
using CaeManager.Application.Integraciones;
using CaeManager.Application.Integraciones.Commands.ConectarBuzonMicrosoft365;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Domain.Common;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Integraciones;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CaeManager.Application.Tests.Integraciones;

public class ConectarBuzonMicrosoft365CommandHandlerTests
{
    private static readonly Guid TenantId = Guid.NewGuid();

    private static ConectarBuzonMicrosoft365CommandHandler CrearHandler(
        ConexionIntegracionRepositorioFalso conexionRepositorio,
        CredencialIntegracionRepositorioFalso credencialRepositorio,
        SuscripcionWebhookRepositorioFalso suscripcionRepositorio,
        ReclamacionBuzonIntegracionRepositorioFalso reclamacionRepositorio,
        EmpresaRepositorioFalso clienteRepositorio,
        AlcanceDatosServiceFalso alcanceDatos,
        Microsoft365GraphClientFalso graphClient,
        DirectorioUsuariosServiceFalso? directorioUsuarios = null,
        IntegracionesQueryContextFalso? queryContext = null, string? rol = "Administrador",
        ILogger<ConectarBuzonMicrosoft365CommandHandler>? logger = null, CerrojoVerificacionBuzonFalso? cerrojo = null) =>
        new(conexionRepositorio, credencialRepositorio, suscripcionRepositorio, reclamacionRepositorio,
            queryContext ?? new IntegracionesQueryContextFalso(), clienteRepositorio, alcanceDatos,
            new CurrentUserServiceFalso(Guid.NewGuid(), rol),
            directorioUsuarios ?? new DirectorioUsuariosServiceFalso(), graphClient, new TenantActualFalso(TenantId),
            cerrojo ?? new CerrojoVerificacionBuzonFalso(),
            new SuscripcionAlRehabilitarService(suscripcionRepositorio, graphClient, new UnitOfWorkFalso(),
                new DescarteFalso(), NullLogger<SuscripcionAlRehabilitarService>.Instance), new DescarteFalso(),
            logger ?? NullLogger<ConectarBuzonMicrosoft365CommandHandler>.Instance);

    private sealed class DescarteFalso : IDescarteCambiosPendientes
    {
        public void DescartarCambiosPendientes() { }
    }

    private static ConectarBuzonMicrosoft365Command AltaPropia() =>
        new("piloto@tenant.com", "Buzón piloto", null, "nuevo", "renovado", "https://app.operador.test", "inbox-x");

    private static ConexionIntegracion Desconectada(ConectarBuzonMicrosoft365Command alta, Guid? propietario = null)
    {
        var conexion = alta.DirectorioEntraId is { } directorio
            ? ConexionIntegracion.CrearBuzonCompartido(alta.BuzonEmail, alta.Nombre, directorio, alta.ConsentidoPorUsuarioId!.Value)
            : new ConexionIntegracion(alta.BuzonEmail, alta.Nombre, alta.ClienteId,
                gestorPropietarioId: alta.GestorPropietarioId, consentidoPorUsuarioId: alta.ConsentidoPorUsuarioId);
        typeof(EntidadConTenant).GetProperty(nameof(EntidadConTenant.TenantId))!.SetValue(conexion, propietario ?? TenantId);
        conexion.FijarIdentidadBuzon(alta.IdentidadBuzon);
        conexion.Deshabilitar();
        return conexion;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Reutiliza_la_fila_y_sustituye_la_suscripcion_que_desconectar_borro_en_Graph(bool compartido)
    {
        var alta = compartido ? ComandoCompartido() : AltaPropia();
        var consentidoPor = Guid.NewGuid();
        var anterior = Desconectada(alta with
        {
            BuzonEmail = "PILOTO@tenant.com",
            Nombre = "Nombre original",
            ConsentidoPorUsuarioId = consentidoPor
        });
        var conexiones = new ConexionIntegracionRepositorioFalso { Conexiones = { anterior } };
        var consulta = new IntegracionesQueryContextFalso { ConexionesLista = { anterior } };
        var credenciales = new CredencialIntegracionRepositorioFalso();
        if (!compartido)
        {
            var credencial = new CredencialIntegracion(anterior.Id, "antes");
            credencial.ActualizarAccessTokenCacheado("antiguo", DateTime.UtcNow.AddHours(1));
            credenciales.Agregar(credencial);
        }
        var suscripciones = new SuscripcionWebhookRepositorioFalso();
        suscripciones.Agregar(new SuscripcionWebhook(anterior.Id, "borrada", "estado", DateTime.UtcNow.AddDays(1)));
        var graph = new Microsoft365GraphClientFalso();
        graph.ErroresRenovacion["borrada"] = Error.Crear("NoExiste", "La suscripción ya no existe.");
        var reclamaciones = new ReclamacionBuzonIntegracionRepositorioFalso();
        var handler = CrearHandler(conexiones, credenciales, suscripciones, reclamaciones, new EmpresaRepositorioFalso(),
            new AlcanceDatosServiceFalso(), graph, queryContext: consulta);

        var resultado = await handler.Handle(alta, CancellationToken.None);

        resultado.Valor.Should().Be(anterior.Id);
        anterior.Nombre.Should().Be("Nombre original");
        anterior.ConsentidoPorUsuarioId.Should().Be(consentidoPor);
        conexiones.Conexiones.Should().ContainSingle();
        anterior.OperativaVerificada(DateTime.UtcNow).Should().BeTrue();
        graph.SuscripcionesRenovadas.Should().Equal("borrada");
        graph.VecesSuscrito.Should().Be(1);
        suscripciones.Suscripciones.Should().ContainSingle().Which.GraphSubscriptionId.Should().Be("suscripcion-falsa");
        reclamaciones.Reclamaciones.Should().ContainSingle(r => r.ConexionIntegracionId == anterior.Id &&
            r.IdentidadBuzon == alta.IdentidadBuzon && r.TenantPropietarioId == TenantId && r.EsBuzonCompartido == compartido);
        if (compartido)
            credenciales.Credenciales.Should().BeEmpty();
        else
        {
            var actual = credenciales.Credenciales.Should().ContainSingle().Which;
            actual.RefreshToken.Should().Be("renovado");
            actual.TieneAccessTokenVigente(DateTime.UtcNow).Should().BeFalse();
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Sin_suscripcion_vigente_no_habilita_ni_sustituye_la_credencial(bool transitorio)
    {
        var alta = AltaPropia();
        var anterior = Desconectada(alta);
        var conexiones = new ConexionIntegracionRepositorioFalso { Conexiones = { anterior } };
        var credenciales = new CredencialIntegracionRepositorioFalso();
        credenciales.Agregar(new CredencialIntegracion(anterior.Id, "antes"));
        var suscripciones = new SuscripcionWebhookRepositorioFalso();
        suscripciones.Agregar(new SuscripcionWebhook(anterior.Id, "previa", "estado", DateTime.UtcNow.AddDays(1)));
        var graph = new Microsoft365GraphClientFalso { FallaCreacionSuscripcion = true };
        graph.ErroresRenovacion["previa"] = Error.Crear(transitorio ? CodigosErrorMicrosoft365.Transitorio : "NoExiste", "Fallo");
        var reclamaciones = new ReclamacionBuzonIntegracionRepositorioFalso();
        var handler = CrearHandler(conexiones, credenciales, suscripciones, reclamaciones, new EmpresaRepositorioFalso(),
            new AlcanceDatosServiceFalso(), graph,
            queryContext: new IntegracionesQueryContextFalso { ConexionesLista = { anterior } });

        var resultado = await handler.Handle(alta, CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        graph.SuscripcionesRenovadas.Should().Equal("previa");
        graph.VecesSuscrito.Should().Be(transitorio ? 0 : 1);
        reclamaciones.Reclamaciones.Should().BeEmpty();
        anterior.Estado.Should().Be(EstadoConexionIntegracion.Deshabilitada);
        credenciales.Credenciales.Should().ContainSingle().Which.RefreshToken.Should().Be("antes");
        suscripciones.Suscripciones.Should().ContainSingle().Which.GraphSubscriptionId.Should().Be("previa");
    }

    [Theory]
    [InlineData("identidad")]
    [InlineData("direccion")]
    [InlineData("propiedad")]
    [InlineData("personal")]
    [InlineData("empresa")]
    [InlineData("compartido")]
    [InlineData("directorio")]
    [InlineData("invisible")]
    [InlineData("concurrente")]
    public async Task Un_nombre_igual_no_autoriza_a_reutilizar_otra_conexion(string caso)
    {
        var alta = caso == "directorio" ? ComandoCompartido() : AltaPropia();
        var anterior = caso switch
        {
            "identidad" => Desconectada(alta with { IdentidadBuzon = "inbox-distinta" }),
            "direccion" => Desconectada(alta with { BuzonEmail = "alias@tenant.com" }),
            "propiedad" => Desconectada(alta, Guid.NewGuid()),
            "personal" => Desconectada(alta with { GestorPropietarioId = Guid.NewGuid() }),
            "empresa" => Desconectada(alta with { ClienteId = Guid.NewGuid() }),
            "compartido" => Desconectada(ComandoCompartido()),
            "directorio" => Desconectada(alta with { DirectorioEntraId = Guid.NewGuid().ToString() }),
            _ => Desconectada(alta)
        };
        var cerrojo = new CerrojoVerificacionBuzonFalso();
        var graph = new Microsoft365GraphClientFalso();
        var conexiones = new ConexionIntegracionRepositorioFalso { Conexiones = { anterior } };
        if (caso == "concurrente")
            cerrojo.AlTomar = _ => conexiones.AlLeerActual = _ => anterior.Rehabilitar();
        var reclamaciones = new ReclamacionBuzonIntegracionRepositorioFalso();
        var handler = CrearHandler(conexiones, new CredencialIntegracionRepositorioFalso(), new SuscripcionWebhookRepositorioFalso(),
            reclamaciones, new EmpresaRepositorioFalso(),
            new AlcanceDatosServiceFalso(conexionIntegracionVisible: caso != "invisible"),
            graph, queryContext: new IntegracionesQueryContextFalso { ConexionesLista = { anterior } }, cerrojo: cerrojo);

        var resultado = await handler.Handle(alta, CancellationToken.None);

        resultado.Error.Codigo.Should().Be(ConectarBuzonMicrosoft365CommandHandler.CodigoNombreOcupado);
        if (caso == "concurrente")
        {
            cerrojo.Pedidos.Should().Equal(anterior.Id);
            conexiones.VecesLeidaActual.Should().Be(1);
            anterior.Estado.Should().Be(EstadoConexionIntegracion.Habilitada);
        }
        conexiones.Conexiones.Should().ContainSingle();
        reclamaciones.Reclamaciones.Should().BeEmpty();
        graph.VecesSuscrito.Should().Be(0);
        graph.SuscripcionesRenovadas.Should().BeEmpty();
    }

    [Fact]
    public async Task Si_dos_historiales_coinciden_no_se_elige_uno_por_orden_ni_por_nombre()
    {
        var alta = AltaPropia();
        var primera = Desconectada(alta);
        var segunda = Desconectada(alta with { Nombre = "Otra conexión" });
        var consulta = new IntegracionesQueryContextFalso { ConexionesLista = { primera, segunda } };
        var conexiones = new ConexionIntegracionRepositorioFalso { Conexiones = { primera, segunda } };
        var graph = new Microsoft365GraphClientFalso();
        var cerrojo = new CerrojoVerificacionBuzonFalso();
        var handler = CrearHandler(conexiones, new CredencialIntegracionRepositorioFalso(),
            new SuscripcionWebhookRepositorioFalso(), new ReclamacionBuzonIntegracionRepositorioFalso(),
            new EmpresaRepositorioFalso(), new AlcanceDatosServiceFalso(), graph,
            queryContext: consulta, cerrojo: cerrojo);

        var resultado = await handler.Handle(alta, CancellationToken.None);

        resultado.Error.Codigo.Should().Be(ConectarBuzonMicrosoft365CommandHandler.CodigoNombreOcupado);
        cerrojo.Pedidos.Should().BeEmpty();
        graph.VecesSuscrito.Should().Be(0);
        graph.SuscripcionesRenovadas.Should().BeEmpty();
    }

    [Fact]
    public async Task Si_Graph_rechaza_la_compensacion_al_reconectar_queda_aviso_sin_el_mensaje_externo()
    {
        var alta = AltaPropia();
        var anterior = Desconectada(alta);
        var graph = new Microsoft365GraphClientFalso
        {
            ErrorEliminacion = Error.Crear("NoEliminada", $"Error de Graph para {alta.BuzonEmail}")
        };
        var registro = new RegistroQueCapturaTodo<ConectarBuzonMicrosoft365CommandHandler>();
        var handler = CrearHandler(
            new ConexionIntegracionRepositorioFalso { Conexiones = { anterior } },
            new CredencialIntegracionRepositorioFalso(), new SuscripcionWebhookRepositorioFalso(),
            new ReclamacionBuzonIntegracionRepositorioFalso { BuzonYaReclamado = true },
            new EmpresaRepositorioFalso(), new AlcanceDatosServiceFalso(), graph,
            queryContext: new IntegracionesQueryContextFalso { ConexionesLista = { anterior } }, logger: registro);

        var resultado = await handler.Handle(alta, CancellationToken.None);

        resultado.Error.Codigo.Should().Be(ConectarBuzonMicrosoft365CommandHandler.CodigoBuzonYaConectado);
        var suscripcion = graph.SuscripcionesEliminadas.Should().ContainSingle().Which;
        registro.DebeEstarLimpioDeDatosPersonales(alta.BuzonEmail);
        registro.Entradas.Should().ContainSingle(e => e.Nivel == LogLevel.Warning).Which.Contenido
            .Should().Contain($"SubscriptionId={suscripcion}");
    }

    [Fact]
    public async Task Si_el_nombre_se_ocupa_durante_el_alta_compensa_y_distingue_el_conflicto()
    {
        var graph = new Microsoft365GraphClientFalso();
        var reclamaciones = new ReclamacionBuzonIntegracionRepositorioFalso
        {
            ExcepcionAlGuardar = new NombreConexionOcupadoException(new DbUpdateException())
        };
        var handler = CrearHandler(new ConexionIntegracionRepositorioFalso(), new CredencialIntegracionRepositorioFalso(),
            new SuscripcionWebhookRepositorioFalso(), reclamaciones, new EmpresaRepositorioFalso(),
            new AlcanceDatosServiceFalso(), graph);

        var resultado = await handler.Handle(AltaPropia(), CancellationToken.None);

        resultado.Error.Codigo.Should().Be(ConectarBuzonMicrosoft365CommandHandler.CodigoNombreOcupado);
        graph.SuscripcionesEliminadas.Should().Equal("suscripcion-falsa");
    }

    [Fact]
    public async Task Conecta_un_buzon_del_propio_tenant_y_persiste_conexion_credencial_y_suscripcion()
    {
        var conexionRepositorio = new ConexionIntegracionRepositorioFalso();
        var credencialRepositorio = new CredencialIntegracionRepositorioFalso();
        var suscripcionRepositorio = new SuscripcionWebhookRepositorioFalso();
        var reclamacionRepositorio = new ReclamacionBuzonIntegracionRepositorioFalso();
        var handler = CrearHandler(
            conexionRepositorio, credencialRepositorio, suscripcionRepositorio, reclamacionRepositorio,
            new EmpresaRepositorioFalso(), new AlcanceDatosServiceFalso(), new Microsoft365GraphClientFalso());

        var resultado = await handler.Handle(
            new ConectarBuzonMicrosoft365Command(
                "cae@tenant.com", "Buzón CAE", ClienteId: null, "access-token", "refresh-token", "https://hydra.local", "inbox-x"),
            CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        conexionRepositorio.Conexiones.Should().ContainSingle(c => c.BuzonEmail == "cae@tenant.com");
        credencialRepositorio.Credenciales.Should().ContainSingle(c => c.RefreshToken == "refresh-token");
        suscripcionRepositorio.Suscripciones.Should().ContainSingle();
        reclamacionRepositorio.Reclamaciones.Should().ContainSingle(
            r => r.BuzonEmail == "cae@tenant.com" && r.TenantPropietarioId == TenantId);
        reclamacionRepositorio.VecesGuardado.Should().Be(1);
    }

    /// <summary>
    /// El endpoint del callback exige el rol del claim de sesión; el handler exige el efectivo, que dentro de un Workspace
    /// operativo derivado puede ser otro. Sin Administrador efectivo no se lee ni se escribe nada, ni se llama a Graph.
    /// </summary>
    [Theory]
    [InlineData("DireccionCae")]
    [InlineData("CoordinadorCae")]
    [InlineData("GestorCae")]
    [InlineData("Consulta")]
    [InlineData(null)]
    public async Task Sin_rol_efectivo_Administrador_no_conecta_ni_toca_nada(string? rol)
    {
        var conexiones = new ConexionIntegracionRepositorioFalso();
        var credenciales = new CredencialIntegracionRepositorioFalso();
        var suscripciones = new SuscripcionWebhookRepositorioFalso();
        var reclamaciones = new ReclamacionBuzonIntegracionRepositorioFalso();
        var graph = new Microsoft365GraphClientFalso();
        var handler = CrearHandler(conexiones, credenciales, suscripciones, reclamaciones,
            new EmpresaRepositorioFalso(), new AlcanceDatosServiceFalso(), graph, rol: rol);

        var resultado = await handler.Handle(
            new ConectarBuzonMicrosoft365Command(
                "cae@tenant.com", "Buzón CAE", ClienteId: null, "access-token", "refresh-token", "https://hydra.local", "inbox-x"),
            CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Integraciones.Buzon.SoloAdministrador");
        conexiones.Conexiones.Should().BeEmpty();
        credenciales.Credenciales.Should().BeEmpty();
        suscripciones.Suscripciones.Should().BeEmpty();
        reclamaciones.Reclamaciones.Should().BeEmpty();
        reclamaciones.VecesGuardado.Should().Be(0);
        graph.VecesSuscrito.Should().Be(0);
    }

    /// <summary>
    /// El rol se mira antes de comprobar la Empresa y el Gestor CAE: sin Administrador efectivo no se distingue una
    /// Empresa inexistente o un Gestor CAE ajeno de unos válidos.
    /// </summary>
    [Fact]
    public async Task Sin_rol_efectivo_Administrador_el_rechazo_llega_antes_de_mirar_la_Empresa_y_el_Gestor()
    {
        var handler = CrearHandler(new ConexionIntegracionRepositorioFalso(), new CredencialIntegracionRepositorioFalso(),
            new SuscripcionWebhookRepositorioFalso(), new ReclamacionBuzonIntegracionRepositorioFalso(),
            new EmpresaRepositorioFalso(), new AlcanceDatosServiceFalso(), new Microsoft365GraphClientFalso(),
            new DirectorioUsuariosServiceFalso(esVisible: false), rol: "GestorCae");

        var conEmpresaInexistente = await handler.Handle(
            new ConectarBuzonMicrosoft365Command(
                "cae@tenant.com", "Buzón CAE", ClienteId: Guid.NewGuid(), "access-token", "refresh-token", "https://hydra.local", "inbox-x"),
            CancellationToken.None);
        var conGestorAjeno = await handler.Handle(
            new ConectarBuzonMicrosoft365Command(
                "cae@tenant.com", "Buzón CAE", ClienteId: null, "access-token", "refresh-token", "https://hydra.local", "inbox-x",
                GestorPropietarioId: Guid.NewGuid()),
            CancellationToken.None);

        conEmpresaInexistente.Error.Codigo.Should().Be(ConectarBuzonMicrosoft365CommandHandler.CodigoSoloAdministrador);
        conGestorAjeno.Error.Codigo.Should().Be(ConectarBuzonMicrosoft365CommandHandler.CodigoSoloAdministrador);
    }

    private const string Directorio = "11111111-2222-3333-4444-555555555555";

    private static ConectarBuzonMicrosoft365Command ComandoCompartido(Guid? gestorPropietarioId = null, string? refreshToken = null, Guid? consentidoPor = null) =>
        new("piloto@tenant.com", "Buzón piloto", ClienteId: null, "token-aplicacion", refreshToken, "https://hydra.local", "inbox-x",
            GestorPropietarioId: gestorPropietarioId, DirectorioEntraId: Directorio,
            ConsentidoPorUsuarioId: consentidoPor ?? Guid.NewGuid());

    // Ronda 10: guarda transitoria del alta de compartidos (ReclamacionBuzonIntegracion.CuentaParaGuardaTransitoria).

    [Fact]
    public async Task Guarda_transitoria_una_heredada_que_cuenta_rechaza_el_alta_compartida_sin_revelar_nada_y_compensa()
    {
        var reclamaciones = new ReclamacionBuzonIntegracionRepositorioFalso();
        reclamaciones.AgregarHeredada("heredado@operador.test", Guid.NewGuid());
        var graph = new Microsoft365GraphClientFalso();
        var conexiones = new ConexionIntegracionRepositorioFalso();
        var handler = CrearHandler(conexiones, new CredencialIntegracionRepositorioFalso(), new SuscripcionWebhookRepositorioFalso(),
            reclamaciones, new EmpresaRepositorioFalso(), new AlcanceDatosServiceFalso(), graph);

        var resultado = await handler.Handle(ComandoCompartido(), CancellationToken.None);

        resultado.Error.Codigo.Should().Be(ConectarBuzonMicrosoft365CommandHandler.CodigoAltaCompartidaEnPausa);
        resultado.Error.Mensaje.Should().Be(ConectarBuzonMicrosoft365CommandHandler.MensajeAltaCompartidaEnPausa);
        resultado.Error.Mensaje.Should().NotContain("heredado@operador.test");
        graph.SuscripcionesEliminadas.Should().ContainSingle("la suscripción creada se compensa");
        reclamaciones.Reclamaciones.Should().NotContain(r => r.EsBuzonCompartido);
    }

    [Fact]
    public async Task Guarda_transitoria_sin_heredadas_que_cuenten_el_alta_compartida_prospera()
    {
        var reclamaciones = new ReclamacionBuzonIntegracionRepositorioFalso();
        // Una nueva sin identidad (de un proveedor que no la tiene) nace fuera de la guarda.
        reclamaciones.Reclamar(new ReclamacionBuzonIntegracion("whatsapp@operador.test", null, Guid.NewGuid(), Guid.NewGuid(), DateTime.UtcNow));
        var handler = CrearHandler(new ConexionIntegracionRepositorioFalso(), new CredencialIntegracionRepositorioFalso(),
            new SuscripcionWebhookRepositorioFalso(), reclamaciones, new EmpresaRepositorioFalso(), new AlcanceDatosServiceFalso(),
            new Microsoft365GraphClientFalso());

        var resultado = await handler.Handle(ComandoCompartido(), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        reclamaciones.Reclamaciones.Should().ContainSingle(r => r.EsBuzonCompartido && r.IdentidadBuzon == "inbox-x");
    }

    [Fact]
    public async Task Guarda_transitoria_una_heredada_sacada_por_conexion_terminal_no_bloquea()
    {
        var reclamaciones = new ReclamacionBuzonIntegracionRepositorioFalso();
        var enError = reclamaciones.AgregarHeredada("error@operador.test", Guid.NewGuid());
        var desconectada = reclamaciones.AgregarHeredada("baja@operador.test", Guid.NewGuid());
        enError.SacarDeGuardaTransitoria(DateTime.UtcNow);
        desconectada.SacarDeGuardaTransitoria(DateTime.UtcNow);
        var handler = CrearHandler(new ConexionIntegracionRepositorioFalso(), new CredencialIntegracionRepositorioFalso(),
            new SuscripcionWebhookRepositorioFalso(), reclamaciones, new EmpresaRepositorioFalso(), new AlcanceDatosServiceFalso(),
            new Microsoft365GraphClientFalso());

        var resultado = await handler.Handle(ComandoCompartido(), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
    }

    [Fact]
    public async Task Guarda_transitoria_no_afecta_al_alta_de_un_buzon_propio()
    {
        var reclamaciones = new ReclamacionBuzonIntegracionRepositorioFalso();
        reclamaciones.AgregarHeredada("heredado@operador.test", Guid.NewGuid());
        var handler = CrearHandler(new ConexionIntegracionRepositorioFalso(), new CredencialIntegracionRepositorioFalso(),
            new SuscripcionWebhookRepositorioFalso(), reclamaciones, new EmpresaRepositorioFalso(), new AlcanceDatosServiceFalso(),
            new Microsoft365GraphClientFalso());

        var resultado = await handler.Handle(
            new ConectarBuzonMicrosoft365Command(
                "propio@operador.test", "Buzón CAE", ClienteId: null, "access-token", "refresh-token", "https://hydra.local", "inbox-p"),
            CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
    }

    /// <summary>
    /// Un buzón compartido es su propia Conexión en el Tenant propietario donde se conecta (DN-3): se reclama igual
    /// que cualquier buzón y se suscribe por <c>users/{buzón}</c>, pero no guarda el refresh token de nadie.
    /// </summary>
    [Fact]
    public async Task Conecta_un_buzon_compartido_con_suscripcion_reclamacion_global_y_sin_credencial()
    {
        var conexionRepositorio = new ConexionIntegracionRepositorioFalso();
        var credencialRepositorio = new CredencialIntegracionRepositorioFalso();
        var suscripcionRepositorio = new SuscripcionWebhookRepositorioFalso();
        var reclamacionRepositorio = new ReclamacionBuzonIntegracionRepositorioFalso();
        var graphClient = new Microsoft365GraphClientFalso();
        var handler = CrearHandler(
            conexionRepositorio, credencialRepositorio, suscripcionRepositorio, reclamacionRepositorio,
            new EmpresaRepositorioFalso(), new AlcanceDatosServiceFalso(), graphClient);
        var usuarioId = Guid.NewGuid();

        var resultado = await handler.Handle(ComandoCompartido(consentidoPor: usuarioId), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        conexionRepositorio.Conexiones.Should().ContainSingle(c =>
            c.BuzonEmail == "piloto@tenant.com" && c.EsBuzonCompartido && c.DirectorioEntraId == Directorio &&
            c.ConsentidoPorUsuarioId == usuarioId);
        credencialRepositorio.Credenciales.Should().BeEmpty("un buzón compartido se abre con el token de aplicación");
        suscripcionRepositorio.Suscripciones.Should().ContainSingle();
        graphClient.BuzonesUsados.Should().ContainSingle().Which.Should().Be(new BuzonGraph("piloto@tenant.com", EsCompartido: true));
        reclamacionRepositorio.Reclamaciones.Should().ContainSingle(
            r => r.BuzonEmail == "piloto@tenant.com" && r.TenantPropietarioId == TenantId);
    }

    [Fact]
    public void El_validador_rechaza_un_buzon_compartido_con_Gestor_propietario()
    {
        new ConectarBuzonMicrosoft365CommandValidator().Validate(ComandoCompartido(gestorPropietarioId: Guid.NewGuid()))
            .IsValid.Should().BeFalse();
    }

    /// <summary>Decisión R1 (2026-11-08): el compartido es el buzón del Tenant (en Outbound, el Tenant beneficiario), nunca de una Empresa.</summary>
    [Fact]
    public void El_validador_rechaza_un_buzon_compartido_de_una_Empresa()
    {
        new ConectarBuzonMicrosoft365CommandValidator().Validate(ComandoCompartido() with { ClienteId = Guid.NewGuid() })
            .IsValid.Should().BeFalse();
    }

    [Fact]
    public void El_validador_rechaza_un_buzon_compartido_que_trae_un_refresh_token()
    {
        new ConectarBuzonMicrosoft365CommandValidator().Validate(ComandoCompartido(refreshToken: "refresh-de-una-persona"))
            .IsValid.Should().BeFalse();
    }

    [Fact]
    public void El_validador_exige_el_refresh_token_al_buzon_propio()
    {
        new ConectarBuzonMicrosoft365CommandValidator().Validate(
                new ConectarBuzonMicrosoft365Command("cae@tenant.com", "Buzón CAE", null, "access-token", null, "https://hydra.local", "inbox-x"))
            .IsValid.Should().BeFalse();
    }

    /// <summary>
    /// Hallazgo de la revisión puente (Codex sin cuota, 2026-09-23): el índice
    /// único global de <see cref="ReclamacionBuzonIntegracion"/> no distingue
    /// "otro Tenant" de "el mismo Tenant que ya lo tiene reclamado" — sin esta
    /// comprobación previa, repetir el flujo OAuth para un buzón ya conectado
    /// por uno mismo caería en el mensaje "conectado en otra organización",
    /// que es falso.
    /// </summary>
    [Fact]
    public async Task Rechaza_reconectar_un_buzon_que_el_propio_tenant_ya_tiene_activo_con_mensaje_preciso()
    {
        var conexionExistente = new ConexionIntegracion("CAE@Tenant.com", "Buzón CAE ya conectado");
        var queryContext = new IntegracionesQueryContextFalso();
        queryContext.ConexionesLista.Add(conexionExistente);
        var conexionRepositorio = new ConexionIntegracionRepositorioFalso();
        var reclamacionRepositorio = new ReclamacionBuzonIntegracionRepositorioFalso();
        var handler = CrearHandler(
            conexionRepositorio, new CredencialIntegracionRepositorioFalso(), new SuscripcionWebhookRepositorioFalso(), reclamacionRepositorio,
            new EmpresaRepositorioFalso(), new AlcanceDatosServiceFalso(), new Microsoft365GraphClientFalso(),
            queryContext: queryContext);

        var resultado = await handler.Handle(
            new ConectarBuzonMicrosoft365Command(
                "cae@tenant.com", "Buzón CAE (repetido)", ClienteId: null, "access-token", "refresh-token", "https://hydra.local", "inbox-x"),
            CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Integraciones.Microsoft365.BuzonYaConectadoEnEstaOrganizacion");
        conexionRepositorio.Conexiones.Should().BeEmpty("no debe crear una segunda conexión duplicada");
        reclamacionRepositorio.VecesGuardado.Should().Be(0, "debe fallar antes de intentar la reclamación global");
    }

    /// <summary>
    /// La identidad estable del buzón (ImmutableId de su Inbox) es la clave que cierra el paso a un alias: se
    /// guarda en la conexión y en la reclamación global, cuyo índice único la cubre.
    /// </summary>
    [Fact]
    public async Task Guarda_la_identidad_del_buzon_en_la_conexion_y_en_la_reclamacion()
    {
        var conexionRepositorio = new ConexionIntegracionRepositorioFalso();
        var reclamacionRepositorio = new ReclamacionBuzonIntegracionRepositorioFalso();
        var handler = CrearHandler(
            conexionRepositorio, new CredencialIntegracionRepositorioFalso(), new SuscripcionWebhookRepositorioFalso(), reclamacionRepositorio,
            new EmpresaRepositorioFalso(), new AlcanceDatosServiceFalso(), new Microsoft365GraphClientFalso());

        var resultado = await handler.Handle(ComandoCompartido() with { IdentidadBuzon = "inbox-piloto" }, CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        conexionRepositorio.Conexiones.Should().ContainSingle().Which.IdentidadBuzon.Should().Be("inbox-piloto");
        reclamacionRepositorio.Reclamaciones.Should().ContainSingle().Which.IdentidadBuzon.Should().Be("inbox-piloto");
    }

    /// <summary>Un alias (UPN, dirección proxy) del buzón que el Tenant ya tiene activo es el mismo buzón.</summary>
    [Fact]
    public async Task Rechaza_un_alias_del_buzon_que_el_propio_tenant_ya_tiene_activo()
    {
        var conexionExistente = ConexionIntegracion.CrearBuzonCompartido("cae@tenant.com", "Buzón CAE", Directorio, Guid.NewGuid());
        conexionExistente.FijarIdentidadBuzon("inbox-piloto");
        var queryContext = new IntegracionesQueryContextFalso();
        queryContext.ConexionesLista.Add(conexionExistente);
        var conexionRepositorio = new ConexionIntegracionRepositorioFalso();
        var reclamacionRepositorio = new ReclamacionBuzonIntegracionRepositorioFalso();
        var handler = CrearHandler(
            conexionRepositorio, new CredencialIntegracionRepositorioFalso(), new SuscripcionWebhookRepositorioFalso(), reclamacionRepositorio,
            new EmpresaRepositorioFalso(), new AlcanceDatosServiceFalso(), new Microsoft365GraphClientFalso(),
            queryContext: queryContext);

        var resultado = await handler.Handle(ComandoCompartido() with { IdentidadBuzon = "inbox-piloto" }, CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Integraciones.Microsoft365.BuzonYaConectadoEnEstaOrganizacion");
        conexionRepositorio.Conexiones.Should().BeEmpty();
        reclamacionRepositorio.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public void El_validador_exige_la_identidad_del_buzon()
    {
        new ConectarBuzonMicrosoft365CommandValidator().Validate(ComandoCompartido() with { IdentidadBuzon = "" })
            .IsValid.Should().BeFalse();
    }

    /// <summary>
    /// Una fila heredada sin identidad no se reutiliza. Con otro nombre libre
    /// el alta puede crear una conexión independiente y reclamar el buzón.
    /// </summary>
    [Fact]
    public async Task Permite_reconectar_un_buzon_cuya_unica_conexion_previa_esta_deshabilitada()
    {
        var conexionDeshabilitada = new ConexionIntegracion("CAE@Tenant.com", "Buzón CAE desconectado");
        typeof(EntidadConTenant).GetProperty(nameof(EntidadConTenant.TenantId))!
            .SetValue(conexionDeshabilitada, TenantId);
        conexionDeshabilitada.Deshabilitar();
        var queryContext = new IntegracionesQueryContextFalso();
        queryContext.ConexionesLista.Add(conexionDeshabilitada);
        var conexionRepositorio = new ConexionIntegracionRepositorioFalso();
        var reclamacionRepositorio = new ReclamacionBuzonIntegracionRepositorioFalso();
        var handler = CrearHandler(
            conexionRepositorio, new CredencialIntegracionRepositorioFalso(), new SuscripcionWebhookRepositorioFalso(), reclamacionRepositorio,
            new EmpresaRepositorioFalso(), new AlcanceDatosServiceFalso(), new Microsoft365GraphClientFalso(),
            queryContext: queryContext);

        var resultado = await handler.Handle(
            new ConectarBuzonMicrosoft365Command(
                "cae@tenant.com", "Buzón CAE (reconectado)", ClienteId: null, "access-token", "refresh-token", "https://hydra.local", "inbox-x"),
            CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue("una conexión Deshabilitada no debe bloquear la reconexión desde cero");
        conexionRepositorio.Conexiones.Should().ContainSingle(c => c.BuzonEmail == "cae@tenant.com");
        resultado.Valor.Should().NotBe(conexionDeshabilitada.Id);
        conexionDeshabilitada.Estado.Should().Be(EstadoConexionIntegracion.Deshabilitada);
        reclamacionRepositorio.VecesGuardado.Should().Be(1);
    }

    [Fact]
    public async Task Rechaza_un_clienteId_fuera_de_la_cartera()
    {
        var clienteAjeno = Empresa.CrearComoCliente("Empresa Ajena", "B12345674", false, null, null);
        var clienteRepositorio = new EmpresaRepositorioFalso();
        clienteRepositorio.Agregar(clienteAjeno);
        var conexionRepositorio = new ConexionIntegracionRepositorioFalso();
        var reclamacionRepositorio = new ReclamacionBuzonIntegracionRepositorioFalso();
        var handler = CrearHandler(
            conexionRepositorio, new CredencialIntegracionRepositorioFalso(), new SuscripcionWebhookRepositorioFalso(), reclamacionRepositorio,
            clienteRepositorio, new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: [Guid.NewGuid()]),
            new Microsoft365GraphClientFalso());

        var resultado = await handler.Handle(
            new ConectarBuzonMicrosoft365Command(
                "cae@cliente.com", "Buzón CAE", clienteAjeno.Id, "access-token", "refresh-token", "https://hydra.local", "inbox-x"),
            CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Cliente.NoEncontrado");
        conexionRepositorio.Conexiones.Should().BeEmpty();
        reclamacionRepositorio.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Conecta_un_buzon_personal_de_un_gestor()
    {
        var conexionRepositorio = new ConexionIntegracionRepositorioFalso();
        var gestorId = Guid.NewGuid();
        var handler = CrearHandler(
            conexionRepositorio, new CredencialIntegracionRepositorioFalso(), new SuscripcionWebhookRepositorioFalso(),
            new ReclamacionBuzonIntegracionRepositorioFalso(),
            new EmpresaRepositorioFalso(), new AlcanceDatosServiceFalso(), new Microsoft365GraphClientFalso());

        var resultado = await handler.Handle(
            new ConectarBuzonMicrosoft365Command(
                "gestor@arcosspa.com", "Buzón personal", ClienteId: null, "access-token", "refresh-token", "https://hydra.local", "inbox-x",
                GestorPropietarioId: gestorId),
            CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        conexionRepositorio.Conexiones.Should().ContainSingle(c => c.GestorPropietarioId == gestorId);
    }

    [Fact]
    public async Task Rechaza_un_gestorPropietarioId_no_visible_en_el_tenant()
    {
        var conexionRepositorio = new ConexionIntegracionRepositorioFalso();
        var reclamacionRepositorio = new ReclamacionBuzonIntegracionRepositorioFalso();
        var handler = CrearHandler(
            conexionRepositorio, new CredencialIntegracionRepositorioFalso(), new SuscripcionWebhookRepositorioFalso(), reclamacionRepositorio,
            new EmpresaRepositorioFalso(), new AlcanceDatosServiceFalso(), new Microsoft365GraphClientFalso(),
            new DirectorioUsuariosServiceFalso(esVisible: false));

        var resultado = await handler.Handle(
            new ConectarBuzonMicrosoft365Command(
                "gestor@arcosspa.com", "Buzón personal", ClienteId: null, "access-token", "refresh-token", "https://hydra.local", "inbox-x",
                GestorPropietarioId: Guid.NewGuid()),
            CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Integraciones.Microsoft365.GestorNoVisible");
        conexionRepositorio.Conexiones.Should().BeEmpty();
        reclamacionRepositorio.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task No_persiste_nada_si_la_creacion_de_la_suscripcion_en_Graph_falla()
    {
        var conexionRepositorio = new ConexionIntegracionRepositorioFalso();
        var reclamacionRepositorio = new ReclamacionBuzonIntegracionRepositorioFalso();
        var graphClient = new Microsoft365GraphClientFalso { FallaCreacionSuscripcion = true };
        var handler = CrearHandler(
            conexionRepositorio, new CredencialIntegracionRepositorioFalso(), new SuscripcionWebhookRepositorioFalso(), reclamacionRepositorio,
            new EmpresaRepositorioFalso(), new AlcanceDatosServiceFalso(), graphClient);

        var resultado = await handler.Handle(
            new ConectarBuzonMicrosoft365Command(
                "cae@tenant.com", "Buzón CAE", ClienteId: null, "access-token", "refresh-token", "https://hydra.local", "inbox-x"),
            CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        reclamacionRepositorio.VecesGuardado.Should().Be(0);
    }

    /// <summary>
    /// Auditoría módulo 6: la suscripción en Graph se crea ANTES del commit
    /// local. Si el guardado falla, no debe quedar una suscripción huérfana
    /// en Graph de la que Hydra nunca sabrá — el handler debe compensar
    /// (best-effort) eliminándola antes de propagar el fallo.
    /// </summary>
    [Fact]
    public async Task Si_el_guardado_local_falla_elimina_la_suscripcion_ya_creada_en_Graph()
    {
        var conexionRepositorio = new ConexionIntegracionRepositorioFalso();
        var graphClient = new Microsoft365GraphClientFalso();
        var reclamacionRepositorio = new ReclamacionBuzonIntegracionRepositorioFalso
        {
            ExcepcionAlGuardar = new InvalidOperationException("Fallo simulado de guardado.")
        };
        var handler = CrearHandler(
            conexionRepositorio, new CredencialIntegracionRepositorioFalso(), new SuscripcionWebhookRepositorioFalso(), reclamacionRepositorio,
            new EmpresaRepositorioFalso(), new AlcanceDatosServiceFalso(), graphClient);

        var accion = () => handler.Handle(
            new ConectarBuzonMicrosoft365Command(
                "cae@tenant.com", "Buzón CAE", ClienteId: null, "access-token", "refresh-token", "https://hydra.local", "inbox-x"),
            CancellationToken.None);

        await accion.Should().ThrowAsync<InvalidOperationException>("el fallo original de guardado no debe quedar enmascarado");
        graphClient.SuscripcionesEliminadas.Should().ContainSingle("la suscripción creada en Graph no debe quedar huérfana");
    }

    /// <summary>
    /// Incremento 1 de PROPUESTA-BUZONES-COMPARTIDOS-M365 § 5.4: la unicidad
    /// de buzón cruza Tenants — a diferencia del fallo de guardado de arriba,
    /// aquí el guardado NO lanza, devuelve "buzón ya reclamado" (equivalente
    /// al 23505 real del índice único de ReclamacionBuzonIntegracion). La
    /// compensación de la suscripción huérfana en Graph debe ocurrir igual.
    /// </summary>
    [Fact]
    public async Task Rechaza_un_buzon_ya_conectado_por_otro_tenant_y_elimina_la_suscripcion_huerfana_en_Graph()
    {
        var conexionRepositorio = new ConexionIntegracionRepositorioFalso();
        var graphClient = new Microsoft365GraphClientFalso();
        var reclamacionRepositorio = new ReclamacionBuzonIntegracionRepositorioFalso { BuzonYaReclamado = true };
        var handler = CrearHandler(
            conexionRepositorio, new CredencialIntegracionRepositorioFalso(), new SuscripcionWebhookRepositorioFalso(), reclamacionRepositorio,
            new EmpresaRepositorioFalso(), new AlcanceDatosServiceFalso(), graphClient);

        var resultado = await handler.Handle(
            new ConectarBuzonMicrosoft365Command(
                "cae@arcosspa.com", "Buzón CAE", ClienteId: null, "access-token", "refresh-token", "https://hydra.local", "inbox-x"),
            CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Integraciones.Microsoft365.BuzonYaConectado");
        reclamacionRepositorio.VecesGuardado.Should().Be(0);
        graphClient.SuscripcionesEliminadas.Should().ContainSingle("la suscripción creada en Graph no debe quedar huérfana");
    }

    [Fact]
    public async Task El_fallo_al_compensar_un_alta_registra_la_suscripcion_sin_datos_personales()
    {
        const string correo = "persona@ejemplo.test";
        var graph = new Microsoft365GraphClientFalso
        {
            ExcepcionEliminacion = new InvalidOperationException($"No se pudo eliminar la suscripción de {correo}.")
        };
        var registro = new RegistroQueCapturaTodo<ConectarBuzonMicrosoft365CommandHandler>();
        var handler = CrearHandler(
            new ConexionIntegracionRepositorioFalso(), new CredencialIntegracionRepositorioFalso(), new SuscripcionWebhookRepositorioFalso(),
            new ReclamacionBuzonIntegracionRepositorioFalso { BuzonYaReclamado = true },
            new EmpresaRepositorioFalso(), new AlcanceDatosServiceFalso(), graph, logger: registro);

        var resultado = await handler.Handle(
            new ConectarBuzonMicrosoft365Command(
                "cae@tenant.test", "Buzón CAE", ClienteId: null, "access-token", "refresh-token", "https://hydra.local", "inbox-x"),
            CancellationToken.None);

        resultado.Error.Codigo.Should().Be(ConectarBuzonMicrosoft365CommandHandler.CodigoBuzonYaConectado);
        var suscripcion = graph.SuscripcionesEliminadas.Should().ContainSingle().Which;
        registro.DebeEstarLimpioDeDatosPersonales(correo);
        registro.Entradas.Should().ContainSingle(e => e.Nivel == LogLevel.Warning).Which.Contenido
            .Should().Contain("No se pudo eliminar la suscripción huérfana")
            .And.Contain($"SubscriptionId={suscripcion}")
            .And.Contain("Diagnostico=InvalidOperationException");
    }

    private sealed class TenantActualFalso(Guid? tenantId) : ITenantActual
    {
        public Guid? TenantId => tenantId;
    }
}
