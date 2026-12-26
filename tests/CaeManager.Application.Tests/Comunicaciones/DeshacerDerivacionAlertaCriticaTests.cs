using CaeManager.Application.Comunicaciones.AlertasCriticas;
using CaeManager.Application.Comunicaciones.Deteccion;
using CaeManager.Application.Plataforma;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Configuracion;
using CaeManager.Application.Tests.Incidencias;
using CaeManager.Application.Tests.Notificaciones;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Incidencias;
using CaeManager.Domain.Notificaciones;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Comunicaciones;

public class DeshacerDerivacionAlertaCriticaTests
{
    private readonly Guid _tenant = Guid.NewGuid();
    private readonly Guid _persona = Guid.NewGuid();
    private readonly Guid _clienteEmpresarial = Guid.NewGuid();
    private readonly Incidencia _incidencia = new(Guid.NewGuid(), null, TipoIncidencia.Incumplimiento,
        GravedadIncidencia.Grave, new DateOnly(2026, 3, 5), "Inspección de Trabajo");
    private readonly ConversacionRepositorioFalso _conversaciones = new();
    private readonly ComunicacionesQueryContextFalso _consultas = new();
    private readonly IncidenciaRepositorioFalso _incidencias = new();
    private readonly NotificacionUsuarioRepositorioFalso _avisos = new();
    private readonly UnitOfWorkFalso _unidad = new();
    private readonly AlertaCriticaConversacion _alerta;

    public DeshacerDerivacionAlertaCriticaTests()
    {
        var conversacion = new Conversacion("Requerimiento", _clienteEmpresarial);
        var mensaje = conversacion.AgregarMensaje(DireccionMensaje.Entrante, CanalConversacion.Correo,
            "empresa@example.test", "Inspección de Trabajo");
        _consultas.ListaConversaciones.Add(conversacion);
        _conversaciones.Agregar(conversacion);
        _incidencias.Agregar(_incidencia);
        var ahora = DateTime.UtcNow;
        _alerta = new AlertaCriticaConversacion(mensaje, "Inspección de Trabajo", "Inspección", _tenant, ahora);
        _alerta.Resolver(true, _persona, ahora, _incidencia.Id);
        _avisos.Agregar(new NotificacionUsuario(_persona, "Incidencia", "Derivada", eventoOrigenId: _incidencia.Id));
    }

    private DeshacerDerivacionAlertaCriticaCommandHandler Crear(string rol, Guid origen, AlcanceDatosServiceFalso cartera)
    {
        var acceso = new AccesoAlertaCritica(new CurrentUserServiceFalso(_persona, rol, origen),
            new SinSesionPrivilegiada(), new TenantActualFijo(_tenant), _consultas, cartera,
            new DirectorioUsuariosServiceFalso());
        return new(new Alertas(_alerta), acceso, _incidencias, cartera, _avisos, _conversaciones,
            _unidad, new DescarteCambiosPendientesFalso());
    }

    private DeshacerDerivacionAlertaCriticaCommand Comando => new(_alerta.ConversacionId, _alerta.Id, _incidencia.Id);

    private async Task ComprobarRechazoAsync(DeshacerDerivacionAlertaCriticaCommandHandler handler, string codigo)
    {
        var version = _alerta.Version;
        var decision = _alerta.DecisionEnUtc;

        var resultado = await handler.Handle(Comando, default);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be(codigo);
        _alerta.Version.Should().Be(version);
        _alerta.Estado.Should().Be(EstadoAlertaCritica.ConfirmadaYDerivada);
        _alerta.IncidenciaId.Should().Be(_incidencia.Id);
        _alerta.DecisionPorUsuarioId.Should().Be(_persona);
        _alerta.DecisionEnUtc.Should().Be(decision);
        _incidencia.EstaEliminado.Should().BeFalse();
        _avisos.Notificaciones.Should().ContainSingle().Which.Leida.Should().BeFalse();
        _conversaciones.ConVersionExigida.Should().BeEmpty();
        _unidad.VecesGuardado.Should().Be(0);
    }

    [Theory]
    [InlineData("GestorCae")]
    [InlineData("Administrador")]
    [InlineData("Consulta")]
    public Task Quien_derivo_no_puede_deshacer_si_su_rol_actual_no_lo_permite(string rol) =>
        ComprobarRechazoAsync(Crear(rol, _tenant, new AlcanceDatosServiceFalso()), "AlertaCritica.SinPermiso");

    [Theory]
    [InlineData("DireccionCae")]
    [InlineData("CoordinadorCae")]
    public Task No_se_puede_deshacer_una_derivacion_fuera_del_Tenant_de_origen(string rol) =>
        ComprobarRechazoAsync(Crear(rol, Guid.NewGuid(), new AlcanceDatosServiceFalso()), "AlertaCritica.SinPermiso");

    [Fact]
    public async Task El_Coordinador_CAE_sin_visibilidad_del_hilo_conserva_la_derivacion_aunque_gestione_el_Centro()
    {
        var cartera = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, centroIdsParaGestion: [_incidencia.CentroId]);

        await ComprobarRechazoAsync(Crear("CoordinadorCae", _tenant, cartera), "AlertaCritica.SinPermiso");
        _conversaciones.VecesLeidaAncla.Should().Be(0);
    }

    [Fact]
    public async Task El_Coordinador_CAE_conserva_la_derivacion_si_el_hilo_pasa_a_otro_Cliente_empresarial_fuera_de_su_cartera()
    {
        var cartera = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: [_clienteEmpresarial],
            centroIdsVisibles: [_incidencia.CentroId], centroIdsParaGestion: [_incidencia.CentroId]);
        var rastreada = _consultas.ListaConversaciones.Single();
        var guardada = new Conversacion(rastreada.Asunto, clienteId: Guid.NewGuid());
        _conversaciones.AlLeerAncla = _ => _conversaciones.DejarDesfasada(rastreada, guardada);

        await ComprobarRechazoAsync(Crear("CoordinadorCae", _tenant, cartera), "AlertaCritica.SinPermiso");
        _conversaciones.VecesLeidaAncla.Should().Be(1);
    }

    [Fact]
    public Task Ver_el_hilo_sin_poder_gestionar_el_Centro_no_permite_eliminar_la_incidencia()
    {
        var cartera = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: [_clienteEmpresarial],
            centroIdsVisibles: [_incidencia.CentroId], centroIdsParaGestion: []);
        return ComprobarRechazoAsync(Crear("CoordinadorCae", _tenant, cartera), "AlertaCritica.IncidenciaNoDisponible");
    }

    [Fact]
    public async Task El_Coordinador_CAE_que_derivo_puede_deshacer_si_ve_el_hilo_y_gestiona_el_Centro()
    {
        var cartera = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: [_clienteEmpresarial],
            centroIdsVisibles: [_incidencia.CentroId], centroIdsParaGestion: [_incidencia.CentroId]);

        var resultado = await Crear("CoordinadorCae", _tenant, cartera).Handle(Comando, default);

        resultado.EsExitoso.Should().BeTrue();
        _alerta.Estado.Should().Be(EstadoAlertaCritica.Pendiente);
        _incidencia.EstaEliminado.Should().BeTrue();
        _avisos.Notificaciones.Should().ContainSingle().Which.Leida.Should().BeTrue();
        _unidad.VecesGuardado.Should().Be(1);
    }

    private sealed class SinSesionPrivilegiada : ISesionPrivilegiadaActual
    {
        public Task<SesionPrivilegiadaActiva?> ObtenerAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<SesionPrivilegiadaActiva?>(null);

        public Task<SesionPrivilegiadaActiva?> RevalidarAsync(CancellationToken cancellationToken = default) =>
            ObtenerAsync(cancellationToken);
    }

    private sealed class Alertas(AlertaCriticaConversacion alerta) : IAlertaCriticaRepository
    {
        public Task<AlertaCriticaConversacion?> ObtenerPorIdAsync(Guid id, CancellationToken ct) =>
            Task.FromResult(alerta.Id == id ? alerta : null);

        public Task<AlertaCriticaConversacion?> ObtenerPendientePorConversacionAsync(Guid conversacionId, CancellationToken ct) =>
            Task.FromResult(alerta.ConversacionId == conversacionId && alerta.Estado == EstadoAlertaCritica.Pendiente ? alerta : null);

        public Task<AlertaCriticaConversacion?> ObtenerVigentePorConversacionAsync(Guid conversacionId, CancellationToken ct) =>
            Task.FromResult(alerta.ConversacionId == conversacionId ? alerta : null);

        public Task<IReadOnlyList<string>> ObtenerCuerposResueltosAsync(
            Guid conversacionId, Guid mensajeActualId, CancellationToken ct) => throw new InvalidOperationException();

        public void Agregar(AlertaCriticaConversacion nueva) => throw new InvalidOperationException();
    }
}
