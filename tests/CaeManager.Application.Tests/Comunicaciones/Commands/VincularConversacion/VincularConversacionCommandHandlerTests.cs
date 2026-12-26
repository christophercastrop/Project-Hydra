using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones.Commands.VincularConversacion;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Comunicaciones;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Comunicaciones.Commands.VincularConversacion;

public class VincularConversacionCommandHandlerTests
{
    [Fact]
    public async Task Fusiona_los_mensajes_del_origen_en_el_destino_y_cierra_el_origen()
    {
        var clienteId = Guid.NewGuid();
        var conversacionRepositorio = new ConversacionRepositorioFalso();

        var origen = Conversacion.CrearWhatsApp("+34600111222", Guid.NewGuid(), clienteId, Guid.NewGuid());
        var mensajeWhatsApp = origen.AgregarMensaje(DireccionMensaje.Entrante, CanalConversacion.WhatsApp, "+34600111222", "Hola");
        conversacionRepositorio.Agregar(origen);

        var destino = new Conversacion("Consulta por correo", clienteId);
        conversacionRepositorio.Agregar(destino);

        var eventoRepositorio = new EventoConversacionRepositorioFalso();
        var unitOfWork = new UnitOfWorkFalso();
        var handler = new VincularConversacionCommandHandler(
            conversacionRepositorio, eventoRepositorio, new AlcanceDatosServiceFalso(), new TransaccionDeComandoFalsa(), unitOfWork);

        var resultado = await handler.Handle(
            new VincularConversacionCommand(origen.Id, destino.Id), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        destino.Mensajes.Should().Contain(m => m.Id == mensajeWhatsApp.Id);
        origen.Mensajes.Should().BeEmpty();
        origen.Estado.Should().Be(EstadoConversacion.Cerrada);
        eventoRepositorio.Eventos.Should().ContainSingle(e =>
            e.ConversacionId == destino.Id && e.Tipo == TipoEventoConversacion.ConversacionVinculada && e.ReferenciaId == origen.Id);
        unitOfWork.VecesGuardado.Should().Be(2, "primero se bloquea el origen y después se guarda la vinculación");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Sin_asignacion_de_cartera_no_se_cierra_el_origen_ni_se_trasladan_mensajes(bool pierdeCarteraAlEntrar)
    {
        var clienteEmpresarial = Guid.NewGuid();
        var origen = Conversacion.CrearWhatsApp("+34600111222", Guid.NewGuid(), clienteEmpresarial, Guid.NewGuid());
        var mensaje = origen.AgregarMensaje(DireccionMensaje.Entrante, CanalConversacion.WhatsApp, "+34600111222", "Consulta");
        var destino = new Conversacion("Consulta por correo", clienteEmpresarial);
        var conversaciones = new ConversacionRepositorioFalso();
        conversaciones.Agregar(origen);
        conversaciones.Agregar(destino);
        var estado = origen.Estado;
        var versionOrigen = origen.Version;
        var versionDestino = destino.Version;
        var eventos = new EventoConversacionRepositorioFalso();
        var unidad = new UnitOfWorkFalso();
        List<Guid> visibles = pierdeCarteraAlEntrar ? [clienteEmpresarial] : [];
        var cartera = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: visibles);
        var transaccion = new TransaccionConRetiradaDeCartera(visibles);
        var handler = new VincularConversacionCommandHandler(conversaciones, eventos, cartera, transaccion, unidad);

        var resultado = await handler.Handle(new(origen.Id, destino.Id), default);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Conversacion.NoEncontrada");
        transaccion.Iniciada.Should().Be(pierdeCarteraAlEntrar);
        origen.Estado.Should().Be(estado);
        origen.Version.Should().Be(versionOrigen);
        origen.Mensajes.Should().ContainSingle().Which.Should().BeSameAs(mensaje);
        mensaje.ConversacionId.Should().Be(origen.Id);
        destino.Mensajes.Should().BeEmpty();
        destino.Version.Should().Be(versionDestino);
        conversaciones.ConVersionExigida.Should().BeEmpty();
        eventos.Eventos.Should().BeEmpty();
        unidad.VecesGuardado.Should().Be(0);
    }

    private sealed class TransaccionConRetiradaDeCartera(List<Guid> visibles) : ITransaccionDeComando
    {
        public bool Iniciada { get; private set; }

        public Task<Result> EjecutarAsync(Func<CancellationToken, Task<Result>> operacion, CancellationToken cancellationToken = default)
        {
            Iniciada = true;
            visibles.Clear();
            return operacion(cancellationToken);
        }
    }

    [Fact]
    public async Task Rechaza_vincular_una_conversacion_de_correo_como_origen()
    {
        var clienteId = Guid.NewGuid();
        var conversacionRepositorio = new ConversacionRepositorioFalso();

        var origenCorreo = new Conversacion("Consulta por correo", clienteId);
        conversacionRepositorio.Agregar(origenCorreo);
        var destino = new Conversacion("Otra consulta", clienteId);
        conversacionRepositorio.Agregar(destino);

        var unitOfWork = new UnitOfWorkFalso();
        var handler = new VincularConversacionCommandHandler(
            conversacionRepositorio, new EventoConversacionRepositorioFalso(), new AlcanceDatosServiceFalso(), new TransaccionDeComandoFalsa(), unitOfWork);

        var resultado = await handler.Handle(
            new VincularConversacionCommand(origenCorreo.Id, destino.Id), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Conversacion.CanalInvalido");
        unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Rechaza_un_destino_de_otro_cliente()
    {
        var conversacionRepositorio = new ConversacionRepositorioFalso();

        var origen = Conversacion.CrearWhatsApp("+34600111222", Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        conversacionRepositorio.Agregar(origen);

        var destinoDeOtroCliente = new Conversacion("Consulta de otro cliente", Guid.NewGuid());
        conversacionRepositorio.Agregar(destinoDeOtroCliente);

        var unitOfWork = new UnitOfWorkFalso();
        var handler = new VincularConversacionCommandHandler(
            conversacionRepositorio, new EventoConversacionRepositorioFalso(), new AlcanceDatosServiceFalso(), new TransaccionDeComandoFalsa(), unitOfWork);

        var resultado = await handler.Handle(
            new VincularConversacionCommand(origen.Id, destinoDeOtroCliente.Id), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Conversacion.DestinoNoEncontrado");
        unitOfWork.VecesGuardado.Should().Be(0);
    }

    /// <summary>
    /// Auditoría módulo 6: compartir Cliente no basta — si el destino cuelga
    /// de un buzón personal de otro gestor (ConexionIntegracionVisibleAsync
    /// en falso), la vinculación debe rechazarse igual que si no existiera.
    /// </summary>
    [Fact]
    public async Task Rechaza_un_destino_atado_a_un_buzon_personal_ajeno()
    {
        var clienteId = Guid.NewGuid();
        var conversacionRepositorio = new ConversacionRepositorioFalso();

        var origen = Conversacion.CrearWhatsApp("+34600111222", Guid.NewGuid(), clienteId, Guid.NewGuid());
        conversacionRepositorio.Agregar(origen);

        var conexionAjenaId = Guid.NewGuid();
        var destino = new Conversacion("Consulta por correo", clienteId);
        destino.AsociarConexion(conexionAjenaId, "hilo-externo-ajeno");
        conversacionRepositorio.Agregar(destino);

        var unitOfWork = new UnitOfWorkFalso();
        var handler = new VincularConversacionCommandHandler(
            conversacionRepositorio, new EventoConversacionRepositorioFalso(),
            new AlcanceDatosServiceFalso(conexionesIntegracionAjenas: [conexionAjenaId]), new TransaccionDeComandoFalsa(), unitOfWork);

        var resultado = await handler.Handle(
            new VincularConversacionCommand(origen.Id, destino.Id), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Conversacion.DestinoNoEncontrado");
        unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Theory]
    [InlineData(EstadoConversacion.EsperandoRespuestaExterna)]
    [InlineData(EstadoConversacion.EnEsperaDeTercero)]
    public async Task Acepta_como_destino_una_conversacion_viva_en_espera(EstadoConversacion estadoDestino)
    {
        var clienteId = Guid.NewGuid();
        var conversacionRepositorio = new ConversacionRepositorioFalso();

        var origen = Conversacion.CrearWhatsApp("+34600111222", Guid.NewGuid(), clienteId, Guid.NewGuid());
        conversacionRepositorio.Agregar(origen);

        var destino = new Conversacion("Consulta por correo", clienteId);
        destino.CambiarEstado(estadoDestino);
        conversacionRepositorio.Agregar(destino);

        var unitOfWork = new UnitOfWorkFalso();
        var handler = new VincularConversacionCommandHandler(
            conversacionRepositorio, new EventoConversacionRepositorioFalso(), new AlcanceDatosServiceFalso(), new TransaccionDeComandoFalsa(), unitOfWork);

        var resultado = await handler.Handle(
            new VincularConversacionCommand(origen.Id, destino.Id), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        origen.Estado.Should().Be(EstadoConversacion.Cerrada);
        unitOfWork.VecesGuardado.Should().Be(2, "primero se bloquea el origen y después se guarda la vinculación");
    }

    [Fact]
    public async Task Un_origen_que_ya_estaba_cerrado_se_vincula_sin_fallar_por_cerrarlo_otra_vez()
    {
        var clienteId = Guid.NewGuid();
        var conversacionRepositorio = new ConversacionRepositorioFalso();

        var origen = Conversacion.CrearWhatsApp("+34600111222", Guid.NewGuid(), clienteId, Guid.NewGuid());
        origen.CambiarEstado(EstadoConversacion.Cerrada);
        conversacionRepositorio.Agregar(origen);
        var destino = new Conversacion("Consulta por correo", clienteId);
        conversacionRepositorio.Agregar(destino);

        var unitOfWork = new UnitOfWorkFalso();
        var handler = new VincularConversacionCommandHandler(
            conversacionRepositorio, new EventoConversacionRepositorioFalso(), new AlcanceDatosServiceFalso(), new TransaccionDeComandoFalsa(), unitOfWork);

        var resultado = await handler.Handle(
            new VincularConversacionCommand(origen.Id, destino.Id), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        origen.Estado.Should().Be(EstadoConversacion.Cerrada);
        origen.CambiosEstado.Should().HaveCount(1, "no se registra un cierre que no ocurrió");
    }

    [Fact]
    public async Task Un_origen_que_ya_se_vinculo_a_otra_no_repite_la_vinculacion()
    {
        var clienteEmpresarialId = Guid.NewGuid();
        var conversacionRepositorio = new ConversacionRepositorioFalso();
        var origen = Conversacion.CrearWhatsApp("+34600111222", Guid.NewGuid(), clienteEmpresarialId, Guid.NewGuid());
        origen.CambiarEstado(EstadoConversacion.Cerrada);
        conversacionRepositorio.Agregar(origen);
        conversacionRepositorio.Absorbidas.Add(origen.Id);
        var destino = new Conversacion("Consulta por correo", clienteEmpresarialId);
        conversacionRepositorio.Agregar(destino);
        var eventos = new EventoConversacionRepositorioFalso();
        var transaccion = new TransaccionDeComandoFalsa();

        var resultado = await new VincularConversacionCommandHandler(
            conversacionRepositorio, eventos, new AlcanceDatosServiceFalso(), transaccion, new UnitOfWorkFalso())
            .Handle(new VincularConversacionCommand(origen.Id, destino.Id), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Conversacion.OrigenYaVinculado");
        eventos.Eventos.Should().BeEmpty();
        transaccion.Deshechas.Should().Be(1, "el guardado que bloquea el origen no se confirma");
    }

    [Fact]
    public async Task Rechaza_un_destino_ya_cerrado()
    {
        var clienteId = Guid.NewGuid();
        var conversacionRepositorio = new ConversacionRepositorioFalso();

        var origen = Conversacion.CrearWhatsApp("+34600111222", Guid.NewGuid(), clienteId, Guid.NewGuid());
        conversacionRepositorio.Agregar(origen);

        var destinoCerrado = new Conversacion("Consulta ya resuelta", clienteId);
        destinoCerrado.CambiarEstado(EstadoConversacion.Cerrada);
        conversacionRepositorio.Agregar(destinoCerrado);

        var unitOfWork = new UnitOfWorkFalso();
        var handler = new VincularConversacionCommandHandler(
            conversacionRepositorio, new EventoConversacionRepositorioFalso(), new AlcanceDatosServiceFalso(), new TransaccionDeComandoFalsa(), unitOfWork);

        var resultado = await handler.Handle(
            new VincularConversacionCommand(origen.Id, destinoCerrado.Id), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Conversacion.DestinoNoDisponible");
        unitOfWork.VecesGuardado.Should().Be(0);
    }
}
