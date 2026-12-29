using CaeManager.Application.Clientes;
using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones.Commands.AsignarEjecutivoConversacion;
using CaeManager.Application.Comunicaciones.Commands.CambiarEstadoConversacion;
using CaeManager.Application.Comunicaciones.Commands.ResponderConversacion;
using CaeManager.Application.Integraciones;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Common;
using CaeManager.Application.Tests.Integraciones;
using CaeManager.Domain.Comunicaciones;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace CaeManager.Application.Tests.Comunicaciones;

/// <summary>
/// Regresión del hallazgo N-3 de Project-Hydra-Negocio/seguridad/INFORME-AUDITORIA-2.md: los comandos del
/// módulo cargaban la conversación por un repositorio filtrado por tenant
/// —así que el cruce entre tenants estaba cerrado— pero no comprobaban el
/// alcance *dentro* del tenant, que el lado de lectura sí comprobaba.
///
/// El escenario es real, no hipotético: la cartera se reasigna
/// (ReasignarEjecutivoClienteCommand existe), así que un gestor conserva
/// Guids de conversaciones de clientes que ya no lleva.
/// </summary>
public class AlcanceEscrituraConversacionTests
{
    private static readonly Guid ClienteAjeno = Guid.NewGuid();

    // Cartera restringida que no incluye ClienteAjeno.
    private static AlcanceDatosServiceFalso AlcanceSinElClienteAjeno() =>
        new(tieneAccesoTotal: false, clienteIdsVisibles: [Guid.NewGuid()]);

    private static ResponderConversacionCommandHandler CrearHandlerResponder(
        ConversacionRepositorioFalso repositorio, AlcanceDatosServiceFalso alcance, UnitOfWorkFalso unitOfWork,
        bool permitirRemitenteSimulado = false)
    {
        var graphClient = new Microsoft365GraphClientFalso();
        var accesoGraph = new AccesoGraphService(new CredencialIntegracionRepositorioFalso(), graphClient);
        var opciones = Options.Create(new ComunicacionesRemitenteOptions { PermitirRemitenteSimulado = permitirRemitenteSimulado });
        return new ResponderConversacionCommandHandler(
            repositorio, new ComunicacionesQueryContextFalso(), new ConexionIntegracionRepositorioFalso(), alcance, graphClient, accesoGraph,
            new FileStorageServiceFalso(), new FileStorageServiceFalso().ConApunte(), opciones, unitOfWork, NullLogger<ResponderConversacionCommandHandler>.Instance, new RegistroExportacionFalso(), new CaeManager.Application.Tests.Clientes.DescarteCambiosPendientesFalso(), MemoriasDePrueba.Crear(), new ActorAuditoriaFijoFalso(), new TenantActualFijoFalso(), new CaeManager.Application.Tests.Clientes.TransaccionDeComandoFalsa());
    }

    [Fact]
    public async Task No_se_puede_responder_en_el_hilo_de_un_cliente_fuera_de_la_cartera()
    {
        var (conversacion, repositorio, unitOfWork) = Preparar();
        var handler = CrearHandlerResponder(repositorio, AlcanceSinElClienteAjeno(), unitOfWork);

        var resultado = await handler.Handle(
            new ResponderConversacionCommand(conversacion.Id, "<p>Me meto en tu hilo</p>", conversacion.Version), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        // "No encontrada", no "no autorizado": no se confirma que el hilo exista.
        resultado.Error.Codigo.Should().Be("Conversacion.NoEncontrada");
        conversacion.Mensajes.Should().BeEmpty();
        unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task No_se_puede_cerrar_el_hilo_de_un_cliente_fuera_de_la_cartera()
    {
        var (conversacion, repositorio, unitOfWork) = Preparar();
        var handler = new CambiarEstadoConversacionCommandHandler(repositorio, AlcanceSinElClienteAjeno(), unitOfWork);

        var resultado = await handler.Handle(
            new CambiarEstadoConversacionCommand(conversacion.Id, EstadoConversacion.Cerrada), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        conversacion.Estado.Should().Be(EstadoConversacion.Abierta);
        unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task No_se_puede_reasignar_el_hilo_de_un_cliente_fuera_de_la_cartera()
    {
        var (conversacion, repositorio, unitOfWork) = Preparar();
        var handler = new AsignarEjecutivoConversacionCommandHandler(
            repositorio, AlcanceSinElClienteAjeno(), new DirectorioUsuariosServiceFalso(),
            Retenida(null, ResponsableBuzonElegibleDePrueba.Con(null)), new TransaccionDeComandoFalsa(), unitOfWork);

        var resultado = await handler.Handle(
            new AsignarEjecutivoConversacionCommand(conversacion.Id, Guid.NewGuid(), conversacion.EjecutivoAsignadoId), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        conversacion.EjecutivoAsignadoId.Should().BeNull();
        unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task No_se_puede_asignar_la_conversacion_a_un_usuario_de_otra_organizacion()
    {
        // Hallazgo N-10: se justificaba no validar el Guid con "Web ya valida
        // que viene de un selector". Un selector no es una frontera de
        // autorización.
        var conversacion = new Conversacion("Consulta", clienteId: ClienteAjeno);
        var repositorio = new ConversacionRepositorioFalso();
        repositorio.Agregar(conversacion);
        var unitOfWork = new UnitOfWorkFalso();

        var handler = new AsignarEjecutivoConversacionCommandHandler(
            repositorio,
            new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: [ClienteAjeno]),
            new DirectorioUsuariosServiceFalso(esVisible: false),
            Retenida(null, ResponsableBuzonElegibleDePrueba.Con(null)),
            new TransaccionDeComandoFalsa(),
            unitOfWork);

        var resultado = await handler.Handle(
            new AsignarEjecutivoConversacionCommand(conversacion.Id, Guid.NewGuid(), conversacion.EjecutivoAsignadoId), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        conversacion.EjecutivoAsignadoId.Should().BeNull();
        unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Desasignar_el_ejecutivo_sigue_siendo_posible()
    {
        // null no es un usuario que validar: es "quitar el asignado".
        var conversacion = new Conversacion("Consulta", clienteId: ClienteAjeno);
        var repositorio = new ConversacionRepositorioFalso();
        repositorio.Agregar(conversacion);
        var unitOfWork = new UnitOfWorkFalso();

        var handler = new AsignarEjecutivoConversacionCommandHandler(
            repositorio,
            new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: [ClienteAjeno]),
            new DirectorioUsuariosServiceFalso(esVisible: false),
            Retenida(null, ResponsableBuzonElegibleDePrueba.Con(null)),
            new TransaccionDeComandoFalsa(),
            unitOfWork);

        var resultado = await handler.Handle(
            new AsignarEjecutivoConversacionCommand(conversacion.Id, null, conversacion.EjecutivoAsignadoId), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WhatsApp_conserva_la_asignacion_hasta_elegir_a_quien_puede_atender_la_conversacion(bool conClienteEmpresarial)
    {
        var propietario = Guid.NewGuid();
        var conCartera = Guid.NewGuid();
        var sinCartera = Guid.NewGuid();
        var anterior = Guid.NewGuid();
        var empresa = ResponsableBuzonElegibleDePrueba.ClienteEmpresarial();
        var conversacion = Conversacion.CrearWhatsApp(
            "+34600000001", Guid.NewGuid(), conClienteEmpresarial ? empresa.Id : null, anterior);
        var correo = new Conversacion("Consulta", clienteId: empresa.Id);
        var repositorio = new ConversacionRepositorioFalso();
        repositorio.Agregar(conversacion);
        repositorio.Agregar(correo);
        var unitOfWork = new UnitOfWorkFalso();
        var destino = new DestinoCartera(true, "GestorCae", null, false, propietario);
        var elegibilidad = ResponsableBuzonElegibleDePrueba.Con(
            destino,
            ResponsableBuzonElegibleDePrueba.CarteraUniversal(propietario, conCartera), propietario,
            empresas: ResponsableBuzonElegibleDePrueba.EmpresasDelTenant(empresa));
        var handler = new AsignarEjecutivoConversacionCommandHandler(
            repositorio, new AlcanceDatosServiceFalso(), new DirectorioUsuariosServiceFalso(),
            Retenida(destino, elegibilidad), new TransaccionDeComandoFalsa(), unitOfWork);

        var asignar = new AsignarEjecutivoConversacionCommand(conversacion.Id, sinCartera, anterior);
        var rechazo = await handler.Handle(asignar, CancellationToken.None);

        rechazo.Error.Codigo.Should().Be("AsignarEjecutivoConversacion.NoPuedeAtender");
        conversacion.EjecutivoAsignadoId.Should().Be(anterior);
        unitOfWork.VecesGuardado.Should().Be(0);

        (await handler.Handle(asignar with { EjecutivoId = conCartera }, CancellationToken.None)).EsExitoso.Should().BeTrue();
        conversacion.EjecutivoAsignadoId.Should().Be(conCartera);
        (await handler.Handle(asignar with { EjecutivoId = null, EjecutivoVisto = conCartera }, CancellationToken.None)).EsExitoso.Should().BeTrue();
        conversacion.EjecutivoAsignadoId.Should().BeNull();

        (await handler.Handle(asignar with { ConversacionId = correo.Id, EjecutivoVisto = null }, CancellationToken.None)).EsExitoso.Should().BeTrue();
        correo.EjecutivoAsignadoId.Should().Be(sinCartera);
        unitOfWork.VecesGuardado.Should().Be(3);
    }

    [Theory]
    [InlineData(CanalConversacion.WhatsApp)]
    [InlineData(CanalConversacion.Correo)]
    public async Task Reasignar_desde_una_pantalla_antigua_no_pisa_lo_que_hizo_otra_persona(CanalConversacion canal)
    {
        var (vista, actual, propuesta) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var conversacion = canal == CanalConversacion.WhatsApp
            ? Conversacion.CrearWhatsApp("+34600000001", Guid.NewGuid(), null, actual)
            : new Conversacion("Consulta");
        conversacion.Asignar(actual);
        var repositorio = new ConversacionRepositorioFalso();
        repositorio.Agregar(conversacion);
        var unitOfWork = new UnitOfWorkFalso();
        var cuentas = new CuentasActivasSalvo();
        var handler = new AsignarEjecutivoConversacionCommandHandler(
            repositorio, new AlcanceDatosServiceFalso(), new DirectorioUsuariosServiceFalso(),
            ResponsableBuzonElegibleDePrueba.Reteniendo(
                cuentas, ResponsableBuzonElegibleDePrueba.ConCuentas(cuentas), new BloqueoDeCuentaFalso()),
            new TransaccionDeComandoFalsa(), unitOfWork);

        var rechazo = await handler.Handle(
            new AsignarEjecutivoConversacionCommand(conversacion.Id, propuesta, vista), CancellationToken.None);

        rechazo.Error.Codigo.Should().Be(AsignarEjecutivoConversacionCommandHandler.CodigoYaReasignada);
        conversacion.EjecutivoAsignadoId.Should().Be(actual);
        unitOfWork.VecesGuardado.Should().Be(0);

        (await handler.Handle(new AsignarEjecutivoConversacionCommand(conversacion.Id, actual, vista), CancellationToken.None))
            .EsExitoso.Should().BeTrue("ya la atiende quien se pedía");
        (await handler.Handle(new AsignarEjecutivoConversacionCommand(conversacion.Id, propuesta, actual), CancellationToken.None))
            .EsExitoso.Should().BeTrue();
        conversacion.EjecutivoAsignadoId.Should().Be(propuesta);
    }

    /// <summary>La cuenta deja de poder atender mientras se espera a quien le está cambiando el acceso.</summary>
    [Theory]
    [InlineData(false, "AsignarEjecutivoConversacion.NoPuedeAtender")]
    [InlineData(true, "AsignarEjecutivoConversacion.CambioEnCurso")]
    public async Task WhatsApp_no_se_asigna_a_quien_pierde_el_acceso_mientras_se_guarda(bool sinTerminar, string codigo)
    {
        var destinatario = Guid.NewGuid();
        var conversacion = Conversacion.CrearWhatsApp("+34600000001", Guid.NewGuid(), null, null);
        var repositorio = new ConversacionRepositorioFalso();
        repositorio.Agregar(conversacion);
        var unitOfWork = new UnitOfWorkFalso();
        var transaccion = new TransaccionDeComandoFalsa();
        var cuentas = new CuentasActivasSalvo();
        var bloqueo = new BloqueoDeCuentaFalso
        {
            CambioEnCurso = sinTerminar,
            AntesDeRetener = cuenta => cuentas.Distintas[cuenta] = new DestinoCartera(false, "Administrador", null, false),
        };
        var handler = new AsignarEjecutivoConversacionCommandHandler(
            repositorio, new AlcanceDatosServiceFalso(), new DirectorioUsuariosServiceFalso(),
            ResponsableBuzonElegibleDePrueba.Reteniendo(cuentas, ResponsableBuzonElegibleDePrueba.ConCuentas(cuentas), bloqueo),
            transaccion, unitOfWork);

        var resultado = await handler.Handle(
            new AsignarEjecutivoConversacionCommand(conversacion.Id, destinatario, null), CancellationToken.None);

        resultado.Error.Codigo.Should().Be(codigo);
        conversacion.EjecutivoAsignadoId.Should().BeNull();
        unitOfWork.VecesGuardado.Should().Be(0);
        transaccion.Deshechas.Should().Be(1);
        bloqueo.Retenidas.Should().ContainSingle().Which.Usuario.Should().Be(destinatario);
    }

    private static ElegibilidadRetenida Retenida(DestinoCartera? destino, ResponsableBuzonElegible elegibilidad) =>
        ResponsableBuzonElegibleDePrueba.Reteniendo(new DirectorioDestinosCarteraFalso(destino), elegibilidad);

    [Fact]
    public async Task Con_el_cliente_en_la_cartera_la_respuesta_sigue_funcionando()
    {
        // Contrapeso: el alcance no puede romper el uso normal del módulo.
        var (conversacion, repositorio, unitOfWork) = Preparar();
        var alcance = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: [ClienteAjeno]);
        var handler = CrearHandlerResponder(repositorio, alcance, unitOfWork, permitirRemitenteSimulado: true);

        var resultado = await handler.Handle(
            new ResponderConversacionCommand(conversacion.Id, "<p>Respondo lo mío</p>", conversacion.Version), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        conversacion.Mensajes.Should().ContainSingle();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task La_cola_de_triage_la_escribe_solo_quien_ve_el_triaje(bool triajeVisible)
    {
        // Una conversación sin cliente resuelto no pertenece a ninguna cartera: la decide
        // IAlcanceDatosService.TriajeVisibleAsync (D-6 b, R-3a). Con el Tenant entero (Gestor CAE con cartera
        // universal) se puede triar; con un ámbito acotado, no (A-16).
        var conversacion = new Conversacion("Correo sin remitente reconocido");
        var repositorio = new ConversacionRepositorioFalso();
        repositorio.Agregar(conversacion);
        var unitOfWork = new UnitOfWorkFalso();
        var alcance = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: [Guid.NewGuid()], triajeVisible: triajeVisible);
        var handler = CrearHandlerResponder(repositorio, alcance, unitOfWork, permitirRemitenteSimulado: true);

        var resultado = await handler.Handle(
            new ResponderConversacionCommand(conversacion.Id, "<p>Pido datos</p>", conversacion.Version), CancellationToken.None);

        resultado.EsExitoso.Should().Be(triajeVisible);
    }

    private static (Conversacion, ConversacionRepositorioFalso, UnitOfWorkFalso) Preparar()
    {
        var conversacion = new Conversacion("Documentación pendiente", clienteId: ClienteAjeno);
        var repositorio = new ConversacionRepositorioFalso();
        repositorio.Agregar(conversacion);

        return (conversacion, repositorio, new UnitOfWorkFalso());
    }
}
