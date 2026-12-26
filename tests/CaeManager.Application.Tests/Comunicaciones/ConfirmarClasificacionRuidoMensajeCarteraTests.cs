using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones.Commands.ConfirmarClasificacionRuidoMensaje;
using CaeManager.Application.Plataforma;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
using FluentAssertions;

namespace CaeManager.Application.Tests.Comunicaciones;

public class ConfirmarClasificacionRuidoMensajeCarteraTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task El_Gestor_CAE_solo_confirma_el_mensaje_y_su_detalle_si_la_cartera_cubre_el_hilo(
        bool porClienteEmpresarial)
    {
        var ancla = Guid.NewGuid();
        var hilo = porClienteEmpresarial
            ? new Conversacion("Documentación pendiente", clienteId: ancla)
            : new Conversacion("Documentación pendiente", empresaId: ancla);
        var mensaje = hilo.AgregarMensaje(DireccionMensaje.Entrante, CanalConversacion.Correo,
            "origen@ejemplo.test", "<p>Documentación adjunta.</p>", new DateTime(2026, 11, 18, 9, 0, 0, DateTimeKind.Utc));
        var sugerencia = new SugerenciaGestionCorreo(mensaje.Id, "Revisar el documento", 80);
        var detalle = sugerencia.AgregarDetalle(Guid.NewGuid(), Guid.NewGuid(), 80, 80);
        var contexto = new ComunicacionesQueryContextFalso();
        contexto.ListaConversaciones.Add(hilo);
        contexto.ListaMensajes.Add(mensaje);
        contexto.ListaSugerenciasGestionCorreo.Add(sugerencia);
        contexto.ListaDetallesSugerenciaGestionCorreo.Add(detalle);
        var conversaciones = new ConversacionRepositorioFalso();
        conversaciones.Agregar(hilo);
        var delMensaje = new ClasificacionRuidoMensaje(mensaje.Id, esNotificacionAutomatica: true, proveedorPlataformaCaeId: null);
        var delDetalle = new ClasificacionRuidoDetalleGestion(detalle.Id, Guid.NewGuid());
        var clasificaciones = new ClasificacionRuidoMensajeRepositorioFalso();
        clasificaciones.Agregar(delMensaje);

        var clientesEmpresariales = new List<Guid> { Guid.NewGuid() };
        var empresasParaGestion = new List<Guid> { Guid.NewGuid() };
        var cartera = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: clientesEmpresariales,
            empresaIdsVisibles: [ancla], empresaIdsParaGestion: empresasParaGestion);
        var unidad = new UnitOfWorkFalso();
        var handler = new ConfirmarClasificacionRuidoMensajeCommandHandler(
            clasificaciones, new ClasificacionesDeDetalle(delDetalle), contexto, conversaciones, cartera, unidad,
            new DescarteCambiosPendientesFalso());
        var tenant = Guid.NewGuid();
        var escritura = new AutorizacionEscrituraBehavior<ConfirmarClasificacionRuidoMensajeCommand, Result>(
            new CurrentUserServiceFalso(Guid.NewGuid(), "GestorCae", tenant),
            new SesionPrivilegiadaAusente(), new TenantActualFijoFalso(tenant));
        var comando = new ConfirmarClasificacionRuidoMensajeCommand(mensaje.Id);
        Task<Result> Confirmar() => escritura.Handle(comando, ct => handler.Handle(comando, ct), CancellationToken.None);

        var denegada = await Confirmar();

        denegada.EsFallido.Should().BeTrue();
        denegada.Error.Codigo.Should().Be("ClasificacionRuidoMensaje.NoEncontrada");
        conversaciones.VecesLeidaAncla.Should().BeGreaterThan(0);
        conversaciones.ConVersionExigida.Should().BeEmpty();
        delMensaje.ConfirmadaManualmente.Should().BeFalse();
        delDetalle.ConfirmadaManualmente.Should().BeFalse();
        unidad.VecesGuardado.Should().Be(0);

        (porClienteEmpresarial ? clientesEmpresariales : empresasParaGestion).Add(ancla);
        var permitida = await Confirmar();

        permitida.EsExitoso.Should().BeTrue();
        delMensaje.ConfirmadaManualmente.Should().BeTrue();
        delDetalle.ConfirmadaManualmente.Should().BeTrue();
        conversaciones.ConVersionExigida.Should().Equal(hilo.Id);
        unidad.VecesGuardado.Should().Be(1);
    }

    private sealed class ClasificacionesDeDetalle(ClasificacionRuidoDetalleGestion guardada)
        : IClasificacionRuidoDetalleGestionRepository
    {
        public void Agregar(ClasificacionRuidoDetalleGestion clasificacion) => throw new NotSupportedException();

        public Task<ClasificacionRuidoDetalleGestion?> ObtenerPorDetalleIdAsync(
            Guid detalleSugerenciaGestionCorreoId, CancellationToken cancellationToken = default) =>
            Task.FromResult(guardada.DetalleSugerenciaGestionCorreoId == detalleSugerenciaGestionCorreoId ? guardada : null);
    }
}
