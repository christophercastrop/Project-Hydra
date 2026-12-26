using CaeManager.Application.Clientes;
using CaeManager.Application.Clientes.Commands.ReasignarEjecutivoCliente;
using CaeManager.Application.Common;
using Microsoft.EntityFrameworkCore;
using CaeManager.Application.Tests.Notificaciones;
using CaeManager.Application.Tests.Operaciones;
using CaeManager.Application.Tests.TiposDocumento;
using CaeManager.Domain.Common;
using CaeManager.Domain.Empresas;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Clientes;

public class ReasignarEjecutivoClienteCommandHandlerTests
{
    /// <summary>Quien reasigna en todos los tests: el Coordinador CAE de los destinos que da por buenos el directorio falso.</summary>
    private static readonly Guid ActorId = Guid.NewGuid();

    private static ReasignarEjecutivoClienteCommandHandler CrearHandler(
        EmpresaRepositorioFalso clienteRepositorio,
        ConfiguracionIaDocumentoClienteRepositorioFalso configuracionIaRepositorio,
        NotificacionUsuarioRepositorioFalso notificacionRepositorio,
        UnitOfWorkFalso unitOfWork,
        string? rol,
        AlcanceDatosServiceFalso? alcanceDatos = null,
        DirectorioDestinosCarteraFalso? directorio = null,
        DescarteCambiosPendientesFalso? descarte = null,
        BloqueoCarteraUsuarioFalso? bloqueo = null,
        TransaccionDeComandoFalsa? transaccion = null) =>
        CrearHandlerCon(new CurrentUserServiceFalso(ActorId, rol), clienteRepositorio, configuracionIaRepositorio,
            notificacionRepositorio, unitOfWork, alcanceDatos, directorio, descarte, bloqueo, transaccion);

    private static ReasignarEjecutivoClienteCommandHandler CrearHandlerCon(
        CurrentUserServiceFalso usuario,
        EmpresaRepositorioFalso clienteRepositorio,
        ConfiguracionIaDocumentoClienteRepositorioFalso configuracionIaRepositorio,
        NotificacionUsuarioRepositorioFalso notificacionRepositorio,
        UnitOfWorkFalso unitOfWork,
        AlcanceDatosServiceFalso? alcanceDatos,
        DirectorioDestinosCarteraFalso? directorio,
        DescarteCambiosPendientesFalso? descarte,
        BloqueoCarteraUsuarioFalso? bloqueo,
        TransaccionDeComandoFalsa? transaccion) =>
        new(Reasignador(usuario, clienteRepositorio, configuracionIaRepositorio, notificacionRepositorio,
                alcanceDatos, directorio, bloqueo),
            unitOfWork, usuario, descarte ?? new DescarteCambiosPendientesFalso(), transaccion ?? new TransaccionDeComandoFalsa());

    internal static ReasignadorCarteraCliente Reasignador(
        CurrentUserServiceFalso usuario,
        EmpresaRepositorioFalso clienteRepositorio,
        ConfiguracionIaDocumentoClienteRepositorioFalso? configuracionIaRepositorio = null,
        NotificacionUsuarioRepositorioFalso? notificacionRepositorio = null,
        AlcanceDatosServiceFalso? alcanceDatos = null,
        DirectorioDestinosCarteraFalso? directorio = null,
        BloqueoCarteraUsuarioFalso? bloqueo = null) =>
        new(clienteRepositorio, configuracionIaRepositorio ?? new ConfiguracionIaDocumentoClienteRepositorioFalso(),
            notificacionRepositorio ?? new NotificacionUsuarioRepositorioFalso(), usuario,
            alcanceDatos ?? new AlcanceDatosServiceFalso(),
            directorio ?? new DirectorioDestinosCarteraFalso(new DestinoCartera(true, "GestorCae", ActorId, false)),
            bloqueo ?? new BloqueoCarteraUsuarioFalso());

    [Fact]
    public async Task Reasigna_y_avisa_al_gestor_anterior_y_al_nuevo()
    {
        var gestorAnteriorId = Guid.NewGuid();
        var gestorNuevoId = Guid.NewGuid();
        var cliente = Empresa.CrearComoCliente("Cadena Industrial Iberia", "B12345674", false, null, gestorAnteriorId);

        var clienteRepositorio = new EmpresaRepositorioFalso();
        clienteRepositorio.Agregar(cliente);
        var configuracionIaRepositorio = new ConfiguracionIaDocumentoClienteRepositorioFalso();
        var notificacionRepositorio = new NotificacionUsuarioRepositorioFalso();
        var unitOfWork = new UnitOfWorkFalso();
        var handler = CrearHandler(clienteRepositorio, configuracionIaRepositorio, notificacionRepositorio, unitOfWork, "CoordinadorCae");

        var resultado = await handler.Handle(new ReasignarEjecutivoClienteCommand(cliente.Id, gestorNuevoId), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        cliente.EjecutivoUsuarioId.Should().Be(gestorNuevoId);
        unitOfWork.VecesGuardado.Should().Be(1);

        notificacionRepositorio.Notificaciones.Should().Contain(n => n.UsuarioDestinatarioId == gestorAnteriorId && n.Mensaje.Contains("Ya no eres"));
        notificacionRepositorio.Notificaciones.Should().Contain(n => n.UsuarioDestinatarioId == gestorNuevoId && n.Mensaje.Contains("Eres ahora"));
    }

    [Fact]
    public async Task Avisa_al_nuevo_gestor_de_los_tipos_de_documento_sin_lectura_ia()
    {
        var gestorNuevoId = Guid.NewGuid();
        var cliente = Empresa.CrearComoCliente("Cadena Industrial Iberia", "B12345674", false, null, null);
        var tipoDocumentoId = Guid.NewGuid();

        var clienteRepositorio = new EmpresaRepositorioFalso();
        clienteRepositorio.Agregar(cliente);
        var configuracionIaRepositorio = new ConfiguracionIaDocumentoClienteRepositorioFalso();
        configuracionIaRepositorio.NombresTipoDocumento[tipoDocumentoId] = "ITA";
        configuracionIaRepositorio.Agregar(new CaeManager.Domain.Documentos.ConfiguracionIaDocumentoCliente(cliente.Id, tipoDocumentoId, activa: false));
        var notificacionRepositorio = new NotificacionUsuarioRepositorioFalso();
        var unitOfWork = new UnitOfWorkFalso();
        var handler = CrearHandler(clienteRepositorio, configuracionIaRepositorio, notificacionRepositorio, unitOfWork, "Administrador");

        await handler.Handle(new ReasignarEjecutivoClienteCommand(cliente.Id, gestorNuevoId), CancellationToken.None);

        var aviso = notificacionRepositorio.Notificaciones.Should()
            .ContainSingle(n => n.UsuarioDestinatarioId == gestorNuevoId && n.UrlAccion != null).Subject;
        aviso.Mensaje.Should().Contain("ITA");
        aviso.UrlAccion.Should().Be($"/clientes/{cliente.Id}/lectura-ia");
    }

    [Theory]
    [InlineData("GestorCae")]
    [InlineData((string?)null)]
    public async Task Roles_sin_permiso_no_pueden_reasignar(string? rol)
    {
        var cliente = Empresa.CrearComoCliente("Cadena Industrial Iberia", "B12345674", false, null, null);
        var clienteRepositorio = new EmpresaRepositorioFalso();
        clienteRepositorio.Agregar(cliente);
        var configuracionIaRepositorio = new ConfiguracionIaDocumentoClienteRepositorioFalso();
        var notificacionRepositorio = new NotificacionUsuarioRepositorioFalso();
        var unitOfWork = new UnitOfWorkFalso();
        var handler = CrearHandler(clienteRepositorio, configuracionIaRepositorio, notificacionRepositorio, unitOfWork, rol);

        var resultado = await handler.Handle(new ReasignarEjecutivoClienteCommand(cliente.Id, Guid.NewGuid()), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Cliente.SinPermisoReasignar");
        cliente.EjecutivoUsuarioId.Should().BeNull();
        unitOfWork.VecesGuardado.Should().Be(0);
    }

    // ── D-001: CoordinadorCae acotado por su ambito de supervision ─────────

    [Fact]
    public async Task CoordinadorCae_reasigna_un_cliente_dentro_de_su_ambito_de_supervision()
    {
        var cliente = Empresa.CrearComoCliente("Cadena Industrial Iberia", "B12345674", false, null, null);
        var clienteRepositorio = new EmpresaRepositorioFalso();
        clienteRepositorio.Agregar(cliente);
        var configuracionIaRepositorio = new ConfiguracionIaDocumentoClienteRepositorioFalso();
        var notificacionRepositorio = new NotificacionUsuarioRepositorioFalso();
        var unitOfWork = new UnitOfWorkFalso();
        var alcanceDatos = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: [cliente.Id]);
        var handler = CrearHandler(
            clienteRepositorio, configuracionIaRepositorio, notificacionRepositorio, unitOfWork, "CoordinadorCae", alcanceDatos);

        var resultado = await handler.Handle(
            new ReasignarEjecutivoClienteCommand(cliente.Id, Guid.NewGuid()), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue("el cliente está dentro de la cartera que supervisa");
        unitOfWork.VecesGuardado.Should().Be(1);
    }

    [Fact]
    public async Task CoordinadorCae_no_puede_reasignar_un_cliente_fuera_de_su_ambito_de_supervision()
    {
        var cliente = Empresa.CrearComoCliente("Cadena Industrial Iberia", "B12345674", false, null, null);
        var clienteRepositorio = new EmpresaRepositorioFalso();
        clienteRepositorio.Agregar(cliente);
        var configuracionIaRepositorio = new ConfiguracionIaDocumentoClienteRepositorioFalso();
        var notificacionRepositorio = new NotificacionUsuarioRepositorioFalso();
        var unitOfWork = new UnitOfWorkFalso();
        // Cartera vacia: el cliente existe, pero ningun Gestor que reporte a
        // este Coordinador lo tiene asignado.
        var alcanceDatos = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: []);
        var handler = CrearHandler(
            clienteRepositorio, configuracionIaRepositorio, notificacionRepositorio, unitOfWork, "CoordinadorCae", alcanceDatos);

        var resultado = await handler.Handle(
            new ReasignarEjecutivoClienteCommand(cliente.Id, Guid.NewGuid()), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Cliente.NoEncontrado",
            "una denegación por ámbito no puede distinguirse de una fila inexistente");
        cliente.EjecutivoUsuarioId.Should().BeNull("no debe escribirse nada");
        notificacionRepositorio.Notificaciones.Should().BeEmpty();
        unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Theory]
    [InlineData("Administrador")]
    [InlineData("DireccionCae")]
    public async Task Reasigna_sin_restriccion_por_equipo_con_autoridad_sobre_el_Tenant(string rolActor)
    {
        var cliente = Empresa.CrearComoCliente("Cadena Industrial Iberia", "B12345674", false, null, null);
        var clienteRepositorio = new EmpresaRepositorioFalso();
        clienteRepositorio.Agregar(cliente);
        var configuracionIaRepositorio = new ConfiguracionIaDocumentoClienteRepositorioFalso();
        var notificacionRepositorio = new NotificacionUsuarioRepositorioFalso();
        var unitOfWork = new UnitOfWorkFalso();
        var alcanceDatos = new AlcanceDatosServiceFalso(tieneAccesoTotal: true);
        var destino = new DestinoCartera(true, "GestorCae", Guid.NewGuid(), false);
        var destinoId = Guid.NewGuid();
        var handler = CrearHandler(
            clienteRepositorio, configuracionIaRepositorio, notificacionRepositorio, unitOfWork, rolActor, alcanceDatos,
            directorio: new DirectorioDestinosCarteraFalso(destino));

        var resultado = await handler.Handle(
            new ReasignarEjecutivoClienteCommand(cliente.Id, destinoId), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        cliente.EjecutivoUsuarioId.Should().Be(destinoId);
        unitOfWork.VecesGuardado.Should().Be(1);
    }

    [Fact]
    public async Task No_hace_nada_si_el_gestor_no_cambia()
    {
        var gestorId = Guid.NewGuid();
        var cliente = Empresa.CrearComoCliente("Cadena Industrial Iberia", "B12345674", false, null, gestorId);
        var clienteRepositorio = new EmpresaRepositorioFalso();
        clienteRepositorio.Agregar(cliente);
        var configuracionIaRepositorio = new ConfiguracionIaDocumentoClienteRepositorioFalso();
        var notificacionRepositorio = new NotificacionUsuarioRepositorioFalso();
        var unitOfWork = new UnitOfWorkFalso();
        var handler = CrearHandler(clienteRepositorio, configuracionIaRepositorio, notificacionRepositorio, unitOfWork, "Administrador");

        var resultado = await handler.Handle(new ReasignarEjecutivoClienteCommand(cliente.Id, gestorId), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        notificacionRepositorio.Notificaciones.Should().BeEmpty();
        unitOfWork.VecesGuardado.Should().Be(0);
    }

    // ── Destino de la cartera (revisión Codex de la PR #931) ────────────────

    public static TheoryData<string, DestinoCartera?, string> DestinosInvalidos => new()
    {
        { "Administrador", null, "Cliente.DestinoNoAlcanzable" },
        { "Administrador", new DestinoCartera(false, "GestorCae", ActorId, false), "Cliente.DestinoInactivo" },
        { "Administrador", new DestinoCartera(true, "CoordinadorCae", ActorId, false), "Cliente.DestinoNoEsGestorCae" },
        { "Administrador", new DestinoCartera(true, "Consulta", ActorId, false), "Cliente.DestinoNoEsGestorCae" },
        { "Administrador", new DestinoCartera(true, "Administrador", ActorId, false), "Cliente.DestinoNoEsGestorCae" },
        { "Administrador", new DestinoCartera(true, null, ActorId, false), "Cliente.DestinoNoEsGestorCae" },
        { "Administrador", new DestinoCartera(true, "CoordinadorCae", ActorId, true), "Cliente.DestinoNoEsGestorCae" },
        { "Administrador", new DestinoCartera(true, "Consulta", ActorId, true), "Cliente.DestinoNoEsGestorCae" },
        { "Administrador", new DestinoCartera(false, "GestorCae", ActorId, true), "Cliente.DestinoInactivo" },
        { "CoordinadorCae", null, "Cliente.DestinoNoAlcanzable" },
        { "CoordinadorCae", new DestinoCartera(true, "GestorCae", Guid.NewGuid(), false), "Cliente.DestinoNoAlcanzable" },
        { "CoordinadorCae", new DestinoCartera(false, "GestorCae", Guid.NewGuid(), false), "Cliente.DestinoNoAlcanzable" },
        { "CoordinadorCae", new DestinoCartera(true, "Consulta", Guid.NewGuid(), false), "Cliente.DestinoNoAlcanzable" },
        { "CoordinadorCae", new DestinoCartera(true, "GestorCae", null, false), "Cliente.DestinoNoAlcanzable" },
        { "CoordinadorCae", new DestinoCartera(true, "GestorCae", Guid.NewGuid(), true), "Cliente.DestinoNoAlcanzable" },
        { "CoordinadorCae", new DestinoCartera(false, "GestorCae", ActorId, false), "Cliente.DestinoInactivo" },
        { "CoordinadorCae", new DestinoCartera(true, "Consulta", ActorId, false), "Cliente.DestinoNoEsGestorCae" },
    };

    [Theory]
    [MemberData(nameof(DestinosInvalidos))]
    public async Task Rechaza_un_destino_que_no_puede_llevar_la_cartera_sin_escribir_nada(
        string rolActor, DestinoCartera? destino, string codigoEsperado)
    {
        var gestorAnteriorId = Guid.NewGuid();
        var cliente = Empresa.CrearComoCliente("Cadena Industrial Iberia", "B12345674", false, null, gestorAnteriorId);
        var clienteRepositorio = new EmpresaRepositorioFalso();
        clienteRepositorio.Agregar(cliente);
        var notificacionRepositorio = new NotificacionUsuarioRepositorioFalso();
        var unitOfWork = new UnitOfWorkFalso();
        var directorio = new DirectorioDestinosCarteraFalso(destino);
        var handler = CrearHandler(
            clienteRepositorio, new ConfiguracionIaDocumentoClienteRepositorioFalso(), notificacionRepositorio, unitOfWork,
            rolActor, directorio: directorio);
        var destinoId = Guid.NewGuid();

        var resultado = await handler.Handle(new ReasignarEjecutivoClienteCommand(cliente.Id, destinoId), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be(codigoEsperado);
        directorio.Consultados.Should().Equal(destinoId);
        cliente.EjecutivoUsuarioId.Should().Be(gestorAnteriorId, "el cliente no cambia de manos");
        notificacionRepositorio.Notificaciones.Should().BeEmpty();
        unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CoordinadorCae_pasa_la_cartera_a_un_Gestor_CAE_activo_que_le_reporta(bool esOperadorDelegado)
    {
        var cliente = Empresa.CrearComoCliente("Cadena Industrial Iberia", "B12345674", false, null, Guid.NewGuid());
        var clienteRepositorio = new EmpresaRepositorioFalso();
        clienteRepositorio.Agregar(cliente);
        var unitOfWork = new UnitOfWorkFalso();
        var handler = CrearHandler(
            clienteRepositorio, new ConfiguracionIaDocumentoClienteRepositorioFalso(), new NotificacionUsuarioRepositorioFalso(),
            unitOfWork, "CoordinadorCae",
            directorio: new DirectorioDestinosCarteraFalso(new DestinoCartera(true, "GestorCae", ActorId, esOperadorDelegado)));
        var destinoId = Guid.NewGuid();

        var resultado = await handler.Handle(new ReasignarEjecutivoClienteCommand(cliente.Id, destinoId), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        cliente.EjecutivoUsuarioId.Should().Be(destinoId);
        unitOfWork.VecesGuardado.Should().Be(1);
    }

    [Fact]
    public async Task Quitar_el_Gestor_CAE_no_consulta_ningun_destino()
    {
        var cliente = Empresa.CrearComoCliente("Cadena Industrial Iberia", "B12345674", false, null, Guid.NewGuid());
        var clienteRepositorio = new EmpresaRepositorioFalso();
        clienteRepositorio.Agregar(cliente);
        var directorio = new DirectorioDestinosCarteraFalso(null);
        var handler = CrearHandler(
            clienteRepositorio, new ConfiguracionIaDocumentoClienteRepositorioFalso(), new NotificacionUsuarioRepositorioFalso(),
            new UnitOfWorkFalso(), "Administrador", directorio: directorio);

        var resultado = await handler.Handle(new ReasignarEjecutivoClienteCommand(cliente.Id, null), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        cliente.EjecutivoUsuarioId.Should().BeNull();
        directorio.Consultados.Should().BeEmpty();
    }

    /// <summary>
    /// Revisión Codex del incremento B (P1): la reasignación toma el candado compartido del
    /// Gestor CAE anterior y del destino, dentro de una transacción que dura hasta el guardado,
    /// y antes de validar el destino.
    /// </summary>
    [Fact]
    public async Task Reasigna_en_una_transaccion_con_el_candado_compartido_de_las_dos_cuentas()
    {
        var gestorAnteriorId = Guid.NewGuid();
        var cliente = Empresa.CrearComoCliente("Cadena Industrial Iberia", "B12345674", false, null, gestorAnteriorId);
        var clienteRepositorio = new EmpresaRepositorioFalso();
        clienteRepositorio.Agregar(cliente);
        var eventos = new List<string>();
        var bloqueo = new BloqueoCarteraUsuarioFalso { Eventos = eventos };
        var directorio = new DirectorioDestinosCarteraFalso(new DestinoCartera(true, "GestorCae", ActorId, false)) { Eventos = eventos };
        var transaccion = new TransaccionDeComandoFalsa();
        var destinoId = Guid.NewGuid();
        var handler = CrearHandler(
            clienteRepositorio, new ConfiguracionIaDocumentoClienteRepositorioFalso(), new NotificacionUsuarioRepositorioFalso(),
            new UnitOfWorkFalso(), "Administrador", directorio: directorio, bloqueo: bloqueo, transaccion: transaccion);

        var resultado = await handler.Handle(new ReasignarEjecutivoClienteCommand(cliente.Id, destinoId), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        transaccion.Confirmadas.Should().Be(1);
        bloqueo.Compartidos.Should().BeEquivalentTo([gestorAnteriorId, destinoId]);
        eventos.Should().StartWith("compartido", "el destino se valida después de esperar a una desactivación en curso");
    }

    [Fact]
    public async Task Un_conflicto_al_guardar_descarta_los_cambios_pendientes_del_contexto()
    {
        var cliente = Empresa.CrearComoCliente("Cadena Industrial Iberia", "B12345674", false, null, Guid.NewGuid());
        var clienteRepositorio = new EmpresaRepositorioFalso();
        clienteRepositorio.Agregar(cliente);
        var unitOfWork = new UnitOfWorkFalso { ExcepcionAlGuardar = new DbUpdateException("índice único de responsable vigente") };
        var descarte = new DescarteCambiosPendientesFalso();
        var handler = CrearHandler(
            clienteRepositorio, new ConfiguracionIaDocumentoClienteRepositorioFalso(), new NotificacionUsuarioRepositorioFalso(),
            unitOfWork, "Administrador", descarte: descarte);

        var resultado = await handler.Handle(new ReasignarEjecutivoClienteCommand(cliente.Id, Guid.NewGuid()), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Cliente.ConflictoDeReasignacion");
        descarte.VecesDescartado.Should().Be(1);
    }
}

public class DirectorioDestinosCarteraFalso(DestinoCartera? destino) : IDirectorioDestinosCartera
{
    public List<Guid> Consultados { get; } = [];

    /// <summary>Registro compartido con <see cref="BloqueoCarteraUsuarioFalso"/> para comprobar el orden.</summary>
    public List<string>? Eventos { get; init; }

    public Task<DestinoCartera?> ObtenerAsync(Guid usuarioId, CancellationToken cancellationToken = default)
    {
        Consultados.Add(usuarioId);
        Eventos?.Add("leer-destino");
        return Task.FromResult(destino);
    }
}

/// <param name="conversaciones">Si se da, soltar también quita de sus conversaciones los mensajes sin guardar, como la relectura real.</param>
public class DescarteCambiosPendientesFalso(Comunicaciones.ConversacionRepositorioFalso? conversaciones = null) : IDescarteCambiosPendientes
{
    public int VecesDescartado { get; private set; }

    /// <summary>El circuito se cerró y con él su contexto: descartar lanza.</summary>
    public bool Liberado { get; init; }

    public void DescartarCambiosPendientes()
    {
        VecesDescartado++;
        ObjectDisposedException.ThrowIf(Liberado, this);
        conversaciones?.SoltarMensajesSinGuardar();
    }
}

public class BloqueoCarteraUsuarioFalso : IBloqueoCarteraUsuario
{
    public List<Guid> Exclusivos { get; } = [];
    public List<Guid> Compartidos { get; } = [];
    public List<string>? Eventos { get; set; }

    /// <summary>
    /// Lo que confirmó quien tenía el candado en exclusiva (un cambio de Asignación de Cartera) mientras este esperaba el
    /// compartido: se ejecuta al tomarlo.
    /// </summary>
    public Action? AlTomarElCompartido { get; set; }

    /// <summary>Lo que confirmó otra escritura mientras este esperaba el candado exclusivo: se ejecuta al tomarlo.</summary>
    public Action? AlBloquearExclusivo { get; set; }

    public Task BloquearExclusivoAsync(Guid usuarioId, CancellationToken cancellationToken = default)
    {
        Exclusivos.Add(usuarioId);
        Eventos?.Add("exclusivo");
        AlBloquearExclusivo?.Invoke();
        return Task.CompletedTask;
    }

    public Task BloquearCompartidoAsync(IReadOnlyCollection<Guid> usuarioIds, CancellationToken cancellationToken = default)
    {
        Compartidos.AddRange(usuarioIds);
        Eventos?.Add("compartido");
        AlTomarElCompartido?.Invoke();
        return Task.CompletedTask;
    }
}

/// <summary>
/// Doble de <see cref="ITransaccionDeComando"/>: ejecuta la operación y anota si se habría
/// confirmado o deshecho. Que el rollback deshaga de verdad lo prueba la integración.
/// </summary>
public class TransaccionDeComandoFalsa : ITransaccionDeComando
{
    public int Ejecutadas { get; private set; }
    public int Confirmadas { get; private set; }
    public int Deshechas { get; private set; }

    /// <summary>Se invoca al deshacer: los repositorios en memoria no sueltan solos lo que no llegó a guardarse.</summary>
    public Action? AlDeshacer { get; set; }

    public async Task<Result> EjecutarAsync(Func<CancellationToken, Task<Result>> operacion, CancellationToken cancellationToken = default)
    {
        Ejecutadas++;
        try
        {
            var resultado = await operacion(cancellationToken);
            if (resultado.EsFallido) Deshacer();
            else Confirmadas++;
            return resultado;
        }
        catch
        {
            Deshacer();
            throw;
        }
    }

    private void Deshacer()
    {
        Deshechas++;
        AlDeshacer?.Invoke();
    }
}
