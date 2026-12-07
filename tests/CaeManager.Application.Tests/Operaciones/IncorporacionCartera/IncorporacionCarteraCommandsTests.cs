using CaeManager.Application.Operaciones.IncorporacionCartera;
using CaeManager.Application.Operaciones.IncorporacionCartera.Commands;
using CaeManager.Application.Tests.Comercial;
using CaeManager.Application.Tests.Notificaciones;
using CaeManager.Domain.Operaciones;
using CaeManager.Domain.Tenants;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CaeManager.Application.Tests.Operaciones.IncorporacionCartera;

/// <summary>
/// Autorización y orquestación de la solicitud de incorporación a cartera
/// (contrato de Mi trabajo Gen2 multi-Tenant § 13): solo un Gestor CAE pide,
/// solo un Coordinador CAE del mismo Operador CAE resuelve y nunca la suya,
/// el Coordinador CAE solo revoca incorporaciones con Asignación de Cartera vigente,
/// y el Gestor CAE solo revoca la suya. Los roles se leen en el Tenant de origen del usuario.
/// </summary>
public class IncorporacionCarteraCommandsTests
{
    private readonly Guid _operador = Guid.NewGuid();
    private readonly Guid _gestor = Guid.NewGuid();
    private readonly Guid _coordinador = Guid.NewGuid();
    private readonly Tenant _empresa = new("Refrigeración Levante Demo");
    private readonly AsignacionOperacion _operacion;

    private readonly CatalogoIncorporacionCarteraFalso _catalogo = new();
    private readonly SolicitudIncorporacionCarteraRepositorioFalso _repositorio = new();
    private readonly NotificacionUsuarioRepositorioFalso _notificaciones = new();
    private readonly TenantsQueryContextFalso _tenants = new();
    private readonly UnitOfWorkConAmbito _unitOfWork = new();
    private readonly DirectorioRolesEnOrigen _directorio = new();
    private readonly CaeManager.Application.Tests.Clientes.BloqueoCarteraUsuarioFalso _bloqueo = new();
    private OutboundCerradoTenantTecFijo _outbound = OutboundCerradoTenantTecFijo.Abierto();

    public IncorporacionCarteraCommandsTests()
    {
        _operacion = AsignacionOperacion.Externa(
            _empresa.Id, _operador, ServicioCae.Outbound, AmbitoAsignacion.Universal,
            DateTime.UtcNow.AddDays(-30), null, DateTime.UtcNow);
        _catalogo.RegistrarCandidato(_operador, _gestor, _operacion, _empresa.Nombre);
        _tenants.ListaTenants.Add(_empresa);
        _directorio.Asignar(_gestor, _operador, "GestorCae");
    }

    // rolEnOrigen es el de la cuenta en su organización (Identity) y el de la sesión en ese ámbito;
    // rolFuera, el de la cartera en el Workspace operativo derivado abierto. Con uno abierto, el
    // claim de sesión es rolFuera (RolEfectivoDelWorkspaceMiddleware), pero en el ámbito de origen
    // el rol efectivo es el rol de sesión en origen conservado (decisión P7).
    private CurrentUserServicePorAmbito Como(Guid usuario, string? rolEnOrigen, string? rolFuera = null)
    {
        _directorio.Asignar(usuario, _operador, rolEnOrigen);
        return new(usuario, _operador, rolEnOrigen, rolFuera);
    }

    private SolicitarIncorporacionCarteraCommandHandler Solicitar(CurrentUserServicePorAmbito usuario) =>
        new(usuario, _directorio, _catalogo, _repositorio, _outbound);

    private AceptarSolicitudIncorporacionCarteraCommandHandler Aceptar(
        CurrentUserServicePorAmbito usuario, bool solicitanteActivo = true,
        ILogger<AceptarSolicitudIncorporacionCarteraCommandHandler>? registro = null)
    {
        if (!solicitanteActivo)
            _directorio.Desactivar(_gestor);
        return new(usuario, _catalogo, _repositorio, _directorio,
            _notificaciones, _tenants, _unitOfWork, registro ?? NullLogger<AceptarSolicitudIncorporacionCarteraCommandHandler>.Instance,
            new CaeManager.Application.Tests.Clientes.TransaccionDeComandoFalsa(),
            _bloqueo, _outbound);
    }

    private RechazarSolicitudIncorporacionCarteraCommandHandler Rechazar(CurrentUserServicePorAmbito usuario) =>
        new(usuario, _directorio, _catalogo, _repositorio, _notificaciones, _tenants);

    private RevocarIncorporacionCarteraCommandHandler Revocar(
        CurrentUserServicePorAmbito usuario, CaeManager.Application.Clientes.DestinoCartera? cuentaDelGestor = null,
        ILogger<RevocarIncorporacionCarteraCommandHandler>? registro = null) =>
        new(usuario, _directorio, _catalogo, _repositorio, _notificaciones, _tenants, _unitOfWork,
            registro ?? NullLogger<RevocarIncorporacionCarteraCommandHandler>.Instance,
            new CaeManager.Application.Tests.Clientes.TransaccionDeComandoFalsa(),
            new CaeManager.Application.Tests.Clientes.DirectorioDestinosCarteraFalso(cuentaDelGestor),
            _bloqueo);

    private SolicitudIncorporacionCartera Pendiente(Guid? solicitante = null)
    {
        var solicitud = SolicitudIncorporacionCartera.Crear(_operacion, solicitante ?? _gestor, "Llevo sus centros", DateTime.UtcNow);
        _repositorio.Agregar(solicitud);
        return solicitud;
    }

    private SolicitudIncorporacionCartera Aceptada(Guid? solicitante = null)
    {
        var solicitud = Pendiente(solicitante);
        var cartera = AsignacionCartera.Externa(
            _operacion, solicitud.SolicitanteUsuarioId, "GestorCae", AmbitoAsignacion.Universal,
            DateTime.UtcNow, null, DateTime.UtcNow);
        solicitud.Aceptar(_coordinador, cartera, Guid.NewGuid(), DateTime.UtcNow);
        _catalogo.CarterasVigentes.Add(cartera.Id);
        return solicitud;
    }

    // ── D3: Outbound cerrado para el Tenant beneficiario ─────────────────

    /// <summary>
    /// D3 (DN-4): el Tenant beneficiario de la cartera es el de la Empresa, no el Tenant activo (el del Operador CAE
    /// externo). Si el Tenant beneficiario es un Tenant TEC participante sin línea Outbound vigente, no se pide.
    /// </summary>
    [Fact]
    public async Task D3_no_se_solicita_una_cartera_sobre_un_Tenant_beneficiario_con_Outbound_cerrado()
    {
        _outbound = new OutboundCerradoTenantTecFijo(t => t == _empresa.Id);

        var resultado = await Solicitar(Como(_gestor, "GestorCae"))
            .Handle(new SolicitarIncorporacionCarteraCommand(_empresa.Id, "Llevo sus centros"), CancellationToken.None);

        resultado.Error.Codigo.Should().Be(CaeManager.Application.Comercial.LineaOutbound.ErroresLimiteTenantTec.OutboundCerrado.Codigo);
        _outbound.Preguntados.Should().Equal([_empresa.Id],
            "EP-4 cierra si lo está el Tenant beneficiario o el Operador CAE; con el Tenant beneficiario cerrado ya no hace " +
            "falta preguntar por el Operador CAE");
        _repositorio.Solicitudes.Should().BeEmpty();
    }

    /// <summary>
    /// D3 (EP-4): también se cierra si el Tenant beneficiario está abierto y el cerrado es el Tenant de origen del Operador
    /// CAE. Fija que el handler pregunta por los dos, no solo por el Tenant beneficiario.
    /// </summary>
    [Fact]
    public async Task D3_no_se_solicita_una_cartera_si_el_Operador_CAE_tiene_Outbound_cerrado()
    {
        _outbound = new OutboundCerradoTenantTecFijo(t => t == _operador);

        var resultado = await Solicitar(Como(_gestor, "GestorCae"))
            .Handle(new SolicitarIncorporacionCarteraCommand(_empresa.Id, "Llevo sus centros"), CancellationToken.None);

        resultado.Error.Codigo.Should().Be(CaeManager.Application.Comercial.LineaOutbound.ErroresLimiteTenantTec.OutboundCerrado.Codigo);
        _outbound.Preguntados.Should().Equal([_empresa.Id, _operador]);
        _repositorio.Solicitudes.Should().BeEmpty();
    }

    [Fact]
    public async Task D3_no_se_acepta_una_cartera_si_el_Operador_CAE_tiene_Outbound_cerrado()
    {
        var solicitud = Pendiente();
        _outbound = new OutboundCerradoTenantTecFijo(t => t == _operador);

        var resultado = await Aceptar(Como(_coordinador, "CoordinadorCae"))
            .Handle(new AceptarSolicitudIncorporacionCarteraCommand(solicitud.Id), CancellationToken.None);

        resultado.Error.Codigo.Should().Be(CaeManager.Application.Comercial.LineaOutbound.ErroresLimiteTenantTec.OutboundCerrado.Codigo);
        _outbound.Preguntados.Should().Equal([_empresa.Id, _operador]);
        solicitud.Estado.Should().Be(EstadoSolicitudIncorporacionCartera.Pendiente);
        _catalogo.TenantsAlIncorporar.Should().BeEmpty();
    }

    [Fact]
    public async Task D3_no_se_acepta_una_cartera_sobre_un_Tenant_beneficiario_con_Outbound_cerrado()
    {
        var solicitud = Pendiente();
        _outbound = new OutboundCerradoTenantTecFijo(t => t == _empresa.Id);

        var resultado = await Aceptar(Como(_coordinador, "CoordinadorCae"))
            .Handle(new AceptarSolicitudIncorporacionCarteraCommand(solicitud.Id), CancellationToken.None);

        resultado.Error.Codigo.Should().Be(CaeManager.Application.Comercial.LineaOutbound.ErroresLimiteTenantTec.OutboundCerrado.Codigo);
        _outbound.Preguntados.Should().Equal([_empresa.Id]);
        solicitud.Estado.Should().Be(EstadoSolicitudIncorporacionCartera.Pendiente);
        _catalogo.TenantsAlIncorporar.Should().BeEmpty();
    }

    // ── Solicitar ────────────────────────────────────────────────────────

    [Fact]
    public async Task Un_Gestor_CAE_solicita_un_Tenant_candidato_y_queda_pendiente()
    {
        var resultado = await Solicitar(Como(_gestor, "GestorCae"))
            .Handle(new SolicitarIncorporacionCarteraCommand(_empresa.Id, "  Llevo sus centros  "), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        var solicitud = _repositorio.Solicitudes.Should().ContainSingle().Subject;
        solicitud.Id.Should().Be(resultado.Valor);
        solicitud.Estado.Should().Be(EstadoSolicitudIncorporacionCartera.Pendiente);
        solicitud.OperadorTenantId.Should().Be(_operador);
        solicitud.Mensaje.Should().Be("Llevo sus centros");
        _catalogo.ConsultasDeCandidatos.Should().ContainSingle().Which.Should().Be((_operador, _gestor),
            "los candidatos se calculan para el Operador CAE de origen y este usuario, no para el Tenant activo");
        _catalogo.TenantsAlGuardar.Should().Equal([_operador]);
    }

    [Theory]
    [InlineData("CoordinadorCae")]
    [InlineData("DireccionCae")]
    [InlineData("Administrador")]
    [InlineData("Consulta")]
    [InlineData(null)]
    public async Task Solo_un_Gestor_CAE_puede_solicitar(string? rol)
    {
        var resultado = await Solicitar(Como(_gestor, rol))
            .Handle(new SolicitarIncorporacionCarteraCommand(_empresa.Id, "Hola"), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("SolicitudCartera.SinPermiso");
        _repositorio.Solicitudes.Should().BeEmpty();
        _catalogo.TenantsAlGuardar.Should().BeEmpty();
    }

    [Fact]
    public async Task El_rol_se_lee_en_la_organizacion_de_origen_y_no_en_el_Tenant_abierto()
    {
        // Gestor CAE por cartera dentro del workspace que tiene abierto, pero
        // Consulta en su propia organización: no puede pedir.
        var resultado = await Solicitar(Como(_gestor, rolEnOrigen: "Consulta", rolFuera: "GestorCae"))
            .Handle(new SolicitarIncorporacionCarteraCommand(_empresa.Id, "Hola"), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("SolicitudCartera.SinPermiso");
    }

    [Fact]
    public async Task Sin_tenant_de_origen_no_se_solicita()
    {
        var resultado = await Solicitar(new CurrentUserServicePorAmbito(_gestor, null, "GestorCae"))
            .Handle(new SolicitarIncorporacionCarteraCommand(_empresa.Id, "Hola"), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("SolicitudCartera.SinTenantDeOrigen");
    }

    [Fact]
    public async Task Un_Tenant_que_no_es_candidato_para_este_usuario_se_rechaza()
    {
        // Candidato de OTRO Gestor CAE del mismo Operador CAE (p. ej. porque
        // este ya lo tiene en cartera): el Guid a secas no basta.
        var otroGestor = Guid.NewGuid();
        var resultado = await Solicitar(Como(otroGestor, "GestorCae"))
            .Handle(new SolicitarIncorporacionCarteraCommand(_empresa.Id, "Hola"), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("SolicitudCartera.TenantNoCandidato");
        _repositorio.Solicitudes.Should().BeEmpty();
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task El_mensaje_es_obligatorio(string mensaje)
    {
        var resultado = await Solicitar(Como(_gestor, "GestorCae"))
            .Handle(new SolicitarIncorporacionCarteraCommand(_empresa.Id, mensaje), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("SolicitudCartera.MensajeInvalido");
    }

    [Fact]
    public async Task El_mensaje_no_pasa_de_mil_caracteres()
    {
        var resultado = await Solicitar(Como(_gestor, "GestorCae"))
            .Handle(new SolicitarIncorporacionCarteraCommand(_empresa.Id, new string('a', 1001)), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("SolicitudCartera.MensajeInvalido");
    }

    [Fact]
    public async Task No_se_duplica_una_solicitud_pendiente()
    {
        Pendiente();

        var resultado = await Solicitar(Como(_gestor, "GestorCae"))
            .Handle(new SolicitarIncorporacionCarteraCommand(_empresa.Id, "Otra vez"), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("SolicitudCartera.YaPendiente");
        _repositorio.Solicitudes.Should().ContainSingle();
    }

    [Fact]
    public async Task Dos_envios_a_la_vez_dejan_uno_y_el_otro_ve_YaPendiente()
    {
        _catalogo.PierdeLaCarrera = true;

        var resultado = await Solicitar(Como(_gestor, "GestorCae"))
            .Handle(new SolicitarIncorporacionCarteraCommand(_empresa.Id, "Hola"), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("SolicitudCartera.YaPendiente");
    }

    // ── Aceptar ──────────────────────────────────────────────────────────

    [Fact]
    public async Task Un_Coordinador_CAE_acepta_y_la_cartera_se_escribe_en_el_Tenant_propietario()
    {
        var solicitud = Pendiente();

        var resultado = await Aceptar(Como(_coordinador, "CoordinadorCae"))
            .Handle(new AceptarSolicitudIncorporacionCarteraCommand(solicitud.Id), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        solicitud.Estado.Should().Be(EstadoSolicitudIncorporacionCartera.Aceptada);
        solicitud.ResueltaPorUsuarioId.Should().Be(_coordinador);
        solicitud.AsignacionCarteraId.Should().NotBeNull();
        _catalogo.TenantsAlIncorporar.Should().Equal([_empresa.Id],
            "la política RLS de la cartera solo deja escribir sobre el propietario contextual");
        _catalogo.TenantsAlGuardar.Should().Equal([_empresa.Id],
            "cartera, fila heredada y aceptación van en un único guardado dentro del ámbito del propietario");
    }

    [Fact]
    public async Task Aceptar_avisa_al_Gestor_CAE_desde_su_organizacion()
    {
        var solicitud = Pendiente();

        await Aceptar(Como(_coordinador, "CoordinadorCae"))
            .Handle(new AceptarSolicitudIncorporacionCarteraCommand(solicitud.Id), CancellationToken.None);

        var aviso = _notificaciones.Notificaciones.Should().ContainSingle().Subject;
        aviso.UsuarioDestinatarioId.Should().Be(_gestor);
        aviso.Mensaje.Should().Contain(_empresa.Nombre);
        aviso.UrlAccion.Should().Be(RutasIncorporacionCartera.Bandeja);
        _unitOfWork.TenantsAlGuardar.Should().Equal([_operador],
            "la notificación es del Gestor CAE y se sella con su organización, no con la del propietario");
    }

    [Theory]
    [InlineData("GestorCae")]
    [InlineData("DireccionCae")]
    [InlineData("Administrador")]
    [InlineData("Consulta")]
    [InlineData(null)]
    public async Task Solo_un_Coordinador_CAE_acepta(string? rol)
    {
        var solicitud = Pendiente();

        var resultado = await Aceptar(Como(_coordinador, rol))
            .Handle(new AceptarSolicitudIncorporacionCarteraCommand(solicitud.Id), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("SolicitudCartera.SinPermiso");
        solicitud.Estado.Should().Be(EstadoSolicitudIncorporacionCartera.Pendiente);
        _catalogo.TenantsAlIncorporar.Should().BeEmpty();
        _catalogo.TenantsAlGuardar.Should().BeEmpty();
    }

    [Fact]
    public async Task Un_Coordinador_CAE_solo_en_el_Tenant_abierto_no_acepta()
    {
        var solicitud = Pendiente();

        var resultado = await Aceptar(Como(_coordinador, rolEnOrigen: "GestorCae", rolFuera: "CoordinadorCae"))
            .Handle(new AceptarSolicitudIncorporacionCarteraCommand(solicitud.Id), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("SolicitudCartera.SinPermiso");
    }

    /// <summary>
    /// Hallazgo de Codex (P1) sobre este incremento, más ancho de lo que decía: dentro de un
    /// Workspace operativo derivado, RolEfectivoDelWorkspaceMiddleware sustituye el claim de rol
    /// por el de la cartera en ese Tenant propietario, y ObtenerRolActualAsync (hoy
    /// ObtenerRolEfectivoAsync) lo devolvía tal cual también en el ámbito de origen hasta la
    /// decisión P7. Un Coordinador CAE que opera ese Tenant como Gestor CAE
    /// sigue siendo Coordinador CAE de su Operador CAE: en el ámbito de origen manda el rol de
    /// sesión en origen conservado, e Identity lo confirma.
    /// </summary>
    [Fact]
    public async Task Un_Coordinador_CAE_que_opera_un_Tenant_como_Gestor_CAE_sigue_aceptando()
    {
        var solicitud = Pendiente();

        var resultado = await Aceptar(Como(_coordinador, rolEnOrigen: "CoordinadorCae", rolFuera: "GestorCae"))
            .Handle(new AceptarSolicitudIncorporacionCarteraCommand(solicitud.Id), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue(resultado.EsFallido ? resultado.Error.Codigo : null);
        solicitud.Estado.Should().Be(EstadoSolicitudIncorporacionCartera.Aceptada);
    }

    /// <summary>
    /// Sesión privilegiada de plataforma o delegación retirada: la sesión no tiene rol de negocio
    /// (ObtenerRolEfectivoAsync da null) y no opera, aunque la cuenta sea Coordinador CAE en Identity.
    /// </summary>
    [Fact]
    public async Task Sin_rol_de_negocio_en_la_sesion_no_acepta_aunque_la_cuenta_sea_Coordinador_CAE()
    {
        var solicitud = Pendiente();
        _directorio.Asignar(_coordinador, _operador, "CoordinadorCae");

        var resultado = await Aceptar(new CurrentUserServicePorAmbito(_coordinador, _operador, null))
            .Handle(new AceptarSolicitudIncorporacionCarteraCommand(solicitud.Id), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("SolicitudCartera.SinPermiso");
        solicitud.Estado.Should().Be(EstadoSolicitudIncorporacionCartera.Pendiente);
    }

    [Fact]
    public async Task Un_Coordinador_CAE_con_la_cuenta_desactivada_no_acepta()
    {
        var solicitud = Pendiente();
        var usuario = Como(_coordinador, "CoordinadorCae");
        _directorio.Desactivar(_coordinador);

        var resultado = await Aceptar(usuario)
            .Handle(new AceptarSolicitudIncorporacionCarteraCommand(solicitud.Id), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("SolicitudCartera.SinPermiso");
        solicitud.Estado.Should().Be(EstadoSolicitudIncorporacionCartera.Pendiente);
    }

    [Fact]
    public async Task Un_Coordinador_CAE_de_otro_Operador_CAE_no_encuentra_la_solicitud()
    {
        var solicitud = Pendiente();
        var otroOperador = Guid.NewGuid();
        _directorio.Asignar(_coordinador, otroOperador, "CoordinadorCae");
        var ajeno = new CurrentUserServicePorAmbito(_coordinador, otroOperador, "CoordinadorCae");

        var resultado = await Aceptar(ajeno)
            .Handle(new AceptarSolicitudIncorporacionCarteraCommand(solicitud.Id), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("SolicitudCartera.NoEncontrada");
        solicitud.Estado.Should().Be(EstadoSolicitudIncorporacionCartera.Pendiente);
    }

    [Fact]
    public async Task Nadie_acepta_su_propia_solicitud()
    {
        // El solicitante pasó a Coordinador CAE mientras esperaba.
        var solicitud = Pendiente(solicitante: _coordinador);

        var resultado = await Aceptar(Como(_coordinador, "CoordinadorCae"))
            .Handle(new AceptarSolicitudIncorporacionCarteraCommand(solicitud.Id), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("SolicitudCartera.PropiaSolicitud");
        solicitud.Estado.Should().Be(EstadoSolicitudIncorporacionCartera.Pendiente);
        _catalogo.TenantsAlIncorporar.Should().BeEmpty();
    }

    [Fact]
    public async Task Si_el_solicitante_ya_no_es_Gestor_CAE_activo_la_solicitud_se_anula_sin_cartera()
    {
        var solicitud = Pendiente();

        var resultado = await Aceptar(Como(_coordinador, "CoordinadorCae"), solicitanteActivo: false)
            .Handle(new AceptarSolicitudIncorporacionCarteraCommand(solicitud.Id), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("SolicitudCartera.SolicitanteNoDisponible");
        solicitud.Estado.Should().Be(EstadoSolicitudIncorporacionCartera.Anulada);
        solicitud.MotivoAnulacion.Should().Be(MotivoAnulacionSolicitudCartera.SolicitanteNoDisponible);
        _catalogo.TenantsAlIncorporar.Should().BeEmpty();
    }

    // Revisión de la PR A de la baja de un Gestor CAE: una desactivación del solicitante que se
    // confirma mientras la aceptación espera el candado compartido no puede dejarle una Asignación
    // de Cartera vigente. El candado se toma sobre el solicitante antes de comprobar que sigue
    // activo; sin él, la comprobación vería la cuenta activa y se concedería la cartera.
    [Fact]
    public async Task Una_desactivacion_confirmada_mientras_se_espera_el_candado_anula_la_solicitud_sin_cartera()
    {
        var solicitud = Pendiente();
        _bloqueo.AlTomarElCompartido = () => _directorio.Desactivar(_gestor);

        var resultado = await Aceptar(Como(_coordinador, "CoordinadorCae"))
            .Handle(new AceptarSolicitudIncorporacionCarteraCommand(solicitud.Id), CancellationToken.None);

        _bloqueo.Compartidos.Should().Equal(_gestor);
        resultado.Error.Codigo.Should().Be("SolicitudCartera.SolicitanteNoDisponible");
        solicitud.Estado.Should().Be(EstadoSolicitudIncorporacionCartera.Anulada);
        _catalogo.TenantsAlIncorporar.Should().BeEmpty();
    }

    [Theory]
    [InlineData(MotivoAnulacionSolicitudCartera.YaEnCartera, "SolicitudCartera.YaEnCartera")]
    [InlineData(MotivoAnulacionSolicitudCartera.OperacionNoVigente, "SolicitudCartera.OperacionNoVigente")]
    public async Task Si_ya_no_tiene_sentido_la_solicitud_se_anula(MotivoAnulacionSolicitudCartera motivo, string codigo)
    {
        var solicitud = Pendiente();
        _catalogo.AnularAlIncorporar = motivo;

        var resultado = await Aceptar(Como(_coordinador, "CoordinadorCae"))
            .Handle(new AceptarSolicitudIncorporacionCarteraCommand(solicitud.Id), CancellationToken.None);

        resultado.Error.Codigo.Should().Be(codigo);
        solicitud.Estado.Should().Be(EstadoSolicitudIncorporacionCartera.Anulada);
        solicitud.MotivoAnulacion.Should().Be(motivo);
        _notificaciones.Notificaciones.Should().BeEmpty();
    }

    [Fact]
    public async Task Una_solicitud_ya_resuelta_no_se_vuelve_a_aceptar()
    {
        var solicitud = Pendiente();
        solicitud.Rechazar(Guid.NewGuid(), DateTime.UtcNow);

        var resultado = await Aceptar(Como(_coordinador, "CoordinadorCae"))
            .Handle(new AceptarSolicitudIncorporacionCarteraCommand(solicitud.Id), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("SolicitudCartera.YaResuelta");
        _catalogo.TenantsAlIncorporar.Should().BeEmpty();
    }

    [Fact]
    public async Task Quien_pierde_la_carrera_de_aceptar_ve_YaResuelta_y_no_avisa()
    {
        var solicitud = Pendiente();
        _catalogo.PierdeLaCarrera = true;

        var resultado = await Aceptar(Como(_coordinador, "CoordinadorCae"))
            .Handle(new AceptarSolicitudIncorporacionCarteraCommand(solicitud.Id), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("SolicitudCartera.YaResuelta");
        _notificaciones.Notificaciones.Should().BeEmpty();
        _unitOfWork.TenantsAlGuardar.Should().BeEmpty();
    }

    [Fact]
    public async Task Un_fallo_al_avisar_no_deshace_la_aceptacion()
    {
        var solicitud = Pendiente();
        const string correo = "persona@ejemplo.test";
        var registro = new RegistroQueCapturaTodo<AceptarSolicitudIncorporacionCarteraCommandHandler>();
        _unitOfWork.ExcepcionAlGuardar = new InvalidOperationException(correo);

        var resultado = await Aceptar(Como(_coordinador, "CoordinadorCae"), registro: registro)
            .Handle(new AceptarSolicitudIncorporacionCarteraCommand(solicitud.Id), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        solicitud.Estado.Should().Be(EstadoSolicitudIncorporacionCartera.Aceptada);
        _catalogo.VecesDescartado.Should().Be(1, "el aviso fallido no puede colarse en el siguiente guardado");
        registro.DebeEstarLimpioDeDatosPersonales(correo);
        registro.Entradas.Should().ContainSingle(e => e.Nivel == LogLevel.Warning).Which.Contenido.Should()
            .Contain($"La solicitud de incorporación a cartera {solicitud.Id} se aceptó, pero no se pudo notificar al solicitante.")
            .And.Contain($"SolicitudId={solicitud.Id}").And.Contain("Diagnostico=InvalidOperationException");
    }

    // ── Rechazar ─────────────────────────────────────────────────────────

    [Fact]
    public async Task Un_Coordinador_CAE_rechaza_y_avisa_en_el_mismo_guardado()
    {
        var solicitud = Pendiente();

        var resultado = await Rechazar(Como(_coordinador, "CoordinadorCae"))
            .Handle(new RechazarSolicitudIncorporacionCarteraCommand(solicitud.Id), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        solicitud.Estado.Should().Be(EstadoSolicitudIncorporacionCartera.Rechazada);
        solicitud.ResueltaPorUsuarioId.Should().Be(_coordinador);
        _notificaciones.Notificaciones.Should().ContainSingle(n => n.UsuarioDestinatarioId == _gestor);
        _catalogo.TenantsAlGuardar.Should().Equal([_operador]);
        _catalogo.TenantsAlIncorporar.Should().BeEmpty();
    }

    [Theory]
    [InlineData("GestorCae")]
    [InlineData("DireccionCae")]
    [InlineData("Consulta")]
    [InlineData(null)]
    public async Task Solo_un_Coordinador_CAE_rechaza(string? rol)
    {
        var solicitud = Pendiente();

        var resultado = await Rechazar(Como(_coordinador, rol))
            .Handle(new RechazarSolicitudIncorporacionCarteraCommand(solicitud.Id), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("SolicitudCartera.SinPermiso");
        solicitud.Estado.Should().Be(EstadoSolicitudIncorporacionCartera.Pendiente);
        _catalogo.TenantsAlGuardar.Should().BeEmpty();
    }

    [Fact]
    public async Task Nadie_rechaza_su_propia_solicitud()
    {
        var solicitud = Pendiente(solicitante: _coordinador);

        var resultado = await Rechazar(Como(_coordinador, "CoordinadorCae"))
            .Handle(new RechazarSolicitudIncorporacionCarteraCommand(solicitud.Id), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("SolicitudCartera.PropiaSolicitud");
        solicitud.Estado.Should().Be(EstadoSolicitudIncorporacionCartera.Pendiente);
    }

    [Fact]
    public async Task Quien_pierde_la_carrera_de_rechazar_ve_YaResuelta()
    {
        var solicitud = Pendiente();
        _catalogo.PierdeLaCarrera = true;

        var resultado = await Rechazar(Como(_coordinador, "CoordinadorCae"))
            .Handle(new RechazarSolicitudIncorporacionCarteraCommand(solicitud.Id), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("SolicitudCartera.YaResuelta");
    }

    // ── Revocar ──────────────────────────────────────────────────────────

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Revocar_la_incorporacion_del_principal_pasa_la_marca_a_su_Coordinador_CAE_o_al_unico_del_Operador_CAE(bool tieneCoordinador)
    {
        var solicitud = Aceptada();
        var apoyo = Guid.NewGuid();
        _catalogo.CarterasVivas.Add((_operador, new CaeManager.Application.Operaciones.CarteraVivaDeOperacion(
            _operacion.Id, _empresa.Id, _empresa.Nombre, _gestor, "GestorCae", true, null)));
        _catalogo.CarterasVivas.Add((_operador, new CaeManager.Application.Operaciones.CarteraVivaDeOperacion(
            _operacion.Id, _empresa.Id, _empresa.Nombre, apoyo, "GestorCae", false, null)));
        var cuenta = new CaeManager.Application.Clientes.DestinoCartera(
            true, "GestorCae", tieneCoordinador ? _coordinador : null, EsOperadorDelegado: false);

        var resultado = await Revocar(Como(_coordinador, "CoordinadorCae"), cuenta)
            .Handle(new RevocarIncorporacionCarteraCommand(solicitud.Id), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue(resultado.EsFallido ? resultado.Error.Mensaje : "");
        var principal = _catalogo.CarterasVivas.Where(c => c.Cartera.EsPrincipal).Select(c => (Guid?)c.Cartera.UsuarioId).SingleOrDefault();
        // Con Coordinador CAE propio es el relevo de I2; sin él se escala (D-7) y aquí el
        // Operador CAE solo tiene un Coordinador CAE activo: recibe la marca igual.
        principal.Should().Be(_coordinador);
        _catalogo.CarterasVivas.Select(c => c.Cartera.UsuarioId).Should().BeEquivalentTo(
            [apoyo, _coordinador], "la cartera de apoyo no se toca");
        _bloqueo.Compartidos.Should().Equal([_coordinador],
            "el relevo espera a una desactivación en curso de quien va a recibir la marca");
        _catalogo.CambiosDeMarca.Where(c => c.Paso == "relevar").Should().ContainSingle()
            .Which.TenantActivo.Should().Be(_empresa.Id);
    }

    /// <summary>
    /// D3 (DECISION_LOG 2026-11-19, punto 2, y 2026-11-20, punto 6, R2): revocar es una baja (DN-7), y su relevo de
    /// principal sigue permitido con Outbound cerrado para el Tenant beneficiario o, por analogía, para el Tenant de origen
    /// del Operador CAE externo. Por la tubería de D3 (<see cref="CaeManager.Application.Common.LimiteTenantTecBehavior{TRequest,TResponse}"/>) con el
    /// puerto cerrado registrado: ni el behavior ni el handler lo deniegan, y el Coordinador CAE recibe la marca.
    /// </summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task D3_revocar_la_incorporacion_del_principal_releva_aunque_Outbound_este_cerrado(bool beneficiario, bool operador)
    {
        _outbound = new OutboundCerradoTenantTecFijo(t => (beneficiario && t == _empresa.Id) || (operador && t == _operador));
        var solicitud = Aceptada();
        _catalogo.CarterasVivas.Add((_operador, new CaeManager.Application.Operaciones.CarteraVivaDeOperacion(
            _operacion.Id, _empresa.Id, _empresa.Nombre, _gestor, "GestorCae", true, null)));
        var cuenta = new CaeManager.Application.Clientes.DestinoCartera(true, "GestorCae", _coordinador, EsOperadorDelegado: false);
        var handler = Revocar(Como(_coordinador, "CoordinadorCae"), cuenta);
        var comando = new RevocarIncorporacionCarteraCommand(solicitud.Id);

        var servicios = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
        Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions
            .AddSingleton<CaeManager.Application.Comercial.LineaOutbound.IOutboundCerradoTenantTec>(servicios, _outbound);
        await using var proveedor = Microsoft.Extensions.DependencyInjection.ServiceCollectionContainerBuilderExtensions
            .BuildServiceProvider(servicios);
        var resultado = await new CaeManager.Application.Common.LimiteTenantTecBehavior<RevocarIncorporacionCarteraCommand, CaeManager.Domain.Common.Result>(
                new CaeManager.Application.Tests.Configuracion.TenantActualFijo(_empresa.Id), proveedor)
            .Handle(comando, ct => handler.Handle(comando, ct), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue(resultado.EsFallido ? resultado.Error.Mensaje : "");

        _catalogo.CarterasVivas.Where(c => c.Cartera.EsPrincipal).Select(c => c.Cartera.UsuarioId).Should().Equal(
            [_coordinador], "el relevo como consecuencia de una baja sigue permitido");
        _catalogo.CambiosDeMarca.Where(c => c.Paso == "relevar").Should().ContainSingle();
    }

    [Fact]
    public async Task El_Coordinador_CAE_no_encuentra_la_incorporacion_sin_Asignacion_de_Cartera_vigente()
    {
        var solicitud = Aceptada();
        _catalogo.CarterasVigentes.Remove(solicitud.AsignacionCarteraId!.Value);
        Aceptada(Guid.NewGuid());

        var resultado = await Revocar(Como(_coordinador, "CoordinadorCae"))
            .Handle(new RevocarIncorporacionCarteraCommand(solicitud.Id), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("SolicitudCartera.NoEncontrada");
        _bloqueo.Exclusivos.Should().Equal([_gestor]);
        solicitud.Estado.Should().Be(EstadoSolicitudIncorporacionCartera.Aceptada);
        solicitud.RevocadaPorUsuarioId.Should().BeNull();
        _catalogo.TenantsAlRetirar.Should().BeEmpty();
        _catalogo.TenantsAlGuardar.Should().BeEmpty();
        _notificaciones.Notificaciones.Should().BeEmpty();
    }

    [Fact]
    public async Task Un_Coordinador_CAE_revoca_la_incorporacion_vigente_de_un_Gestor_CAE_y_le_avisa()
    {
        var solicitud = Aceptada();
        _catalogo.CarterasVigentes.Should().Contain(solicitud.AsignacionCarteraId!.Value);
        var eventos = new List<string>();
        _bloqueo.Eventos = eventos;
        _catalogo.Eventos = eventos;

        var resultado = await Revocar(Como(_coordinador, "CoordinadorCae"))
            .Handle(new RevocarIncorporacionCarteraCommand(solicitud.Id), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        solicitud.Estado.Should().Be(EstadoSolicitudIncorporacionCartera.Revocada);
        solicitud.RevocadaPorUsuarioId.Should().Be(_coordinador);
        _catalogo.TenantsAlRetirar.Should().Equal([_empresa.Id],
            "cerrar la cartera es escribir en ella: solo se puede desde el propietario contextual");
        _catalogo.TenantsAlGuardar.Should().Equal([_empresa.Id]);
        _catalogo.CarterasVigentes.Should().NotContain(solicitud.AsignacionCarteraId!.Value);
        _notificaciones.Notificaciones.Should().ContainSingle(n => n.UsuarioDestinatarioId == _gestor);
        _bloqueo.Exclusivos.Should().Equal([_gestor],
            "decidir si la fila heredada sobra exige serializar con otra revocación o con el job sobre la cartera de " +
            "la misma persona: el exclusivo es sobre el Gestor CAE solicitante, no sobre quien revoca (B-02a, ronda 5)");
        eventos.Should().Equal(["exclusivo", "filtrar", "retirar"],
            "el candado se toma antes de comprobar la vigencia y de retirar la Asignación de Cartera");
    }

    [Fact]
    public async Task Revocar_fuera_de_la_cartera_no_registra_la_solicitud_y_el_aviso_autorizado_usa_un_diagnostico_seguro()
    {
        const string correo = "persona@ejemplo.test";
        var solicitud = Aceptada();
        var registro = new RegistroQueCapturaTodo<RevocarIncorporacionCarteraCommandHandler>();
        _unitOfWork.ExcepcionAlGuardar = new InvalidOperationException(correo);
        var comando = new RevocarIncorporacionCarteraCommand(solicitud.Id);

        var ajeno = await Revocar(Como(Guid.NewGuid(), "GestorCae"), registro: registro).Handle(comando, default);

        ajeno.Error.Codigo.Should().Be("SolicitudCartera.NoEncontrada");
        solicitud.Estado.Should().Be(EstadoSolicitudIncorporacionCartera.Aceptada);
        _catalogo.TenantsAlRetirar.Should().BeEmpty();
        registro.Entradas.Should().BeEmpty();

        var autorizado = await Revocar(Como(_coordinador, "CoordinadorCae"), registro: registro).Handle(comando, default);

        autorizado.EsExitoso.Should().BeTrue();
        solicitud.Estado.Should().Be(EstadoSolicitudIncorporacionCartera.Revocada);
        registro.DebeEstarLimpioDeDatosPersonales(correo);
        registro.Entradas.Should().ContainSingle(e => e.Nivel == LogLevel.Warning).Which.Contenido.Should()
            .Contain($"La incorporación a cartera {solicitud.Id} se revocó, pero no se pudo avisar al Gestor CAE.")
            .And.Contain($"SolicitudId={solicitud.Id}").And.Contain("Diagnostico=InvalidOperationException");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task El_Gestor_CAE_revoca_la_suya_sin_avisarse_a_si_mismo(bool carteraVigente)
    {
        var solicitud = Aceptada();
        if (!carteraVigente)
            _catalogo.CarterasVigentes.Remove(solicitud.AsignacionCarteraId!.Value);

        var resultado = await Revocar(Como(_gestor, "GestorCae"))
            .Handle(new RevocarIncorporacionCarteraCommand(solicitud.Id), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        solicitud.Estado.Should().Be(EstadoSolicitudIncorporacionCartera.Revocada);
        solicitud.RevocadaPorUsuarioId.Should().Be(_gestor);
        _notificaciones.Notificaciones.Should().BeEmpty();
    }

    /// <summary>
    /// Hallazgo de Codex (P2, ronda 2): ser el solicitante no basta para revocar. Un Gestor CAE
    /// degradado en su Operador CAE (o sin rol) no revoca ni la suya, aunque la sesión conserve rol.
    /// </summary>
    [Theory]
    [InlineData("Consulta")]
    [InlineData(null)]
    public async Task El_solicitante_sin_rol_de_Gestor_CAE_en_su_organizacion_no_revoca_la_suya(string? rolEnOrigen)
    {
        var solicitud = Aceptada();
        _directorio.Asignar(_gestor, _operador, rolEnOrigen);

        var resultado = await Revocar(new CurrentUserServicePorAmbito(_gestor, _operador, "GestorCae"))
            .Handle(new RevocarIncorporacionCarteraCommand(solicitud.Id), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("SolicitudCartera.SinPermiso");
        solicitud.Estado.Should().Be(EstadoSolicitudIncorporacionCartera.Aceptada);
    }

    [Fact]
    public async Task El_solicitante_con_la_cuenta_desactivada_no_revoca_la_suya()
    {
        var solicitud = Aceptada();
        var usuario = Como(_gestor, "GestorCae");
        _directorio.Desactivar(_gestor);

        var resultado = await Revocar(usuario)
            .Handle(new RevocarIncorporacionCarteraCommand(solicitud.Id), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("SolicitudCartera.SinPermiso");
        solicitud.Estado.Should().Be(EstadoSolicitudIncorporacionCartera.Aceptada);
    }

    [Theory]
    [InlineData("DireccionCae")]
    [InlineData("Consulta")]
    public async Task Nadie_mas_revoca_la_de_otro(string rol)
    {
        var solicitud = Aceptada();
        var otro = Guid.NewGuid();

        var resultado = await Revocar(Como(otro, rol))
            .Handle(new RevocarIncorporacionCarteraCommand(solicitud.Id), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("SolicitudCartera.SinPermiso");
        solicitud.Estado.Should().Be(EstadoSolicitudIncorporacionCartera.Aceptada);
        _catalogo.TenantsAlRetirar.Should().BeEmpty();
    }

    [Fact]
    public async Task Revocar_la_incorporacion_aceptada_de_otro_Gestor_CAE_responde_como_si_no_existiera()
    {
        var solicitud = Aceptada();
        var handler = Revocar(Como(Guid.NewGuid(), "GestorCae"));

        var existente = await handler.Handle(new RevocarIncorporacionCarteraCommand(solicitud.Id), CancellationToken.None);
        var inexistente = await handler.Handle(new RevocarIncorporacionCarteraCommand(Guid.NewGuid()), CancellationToken.None);

        inexistente.Error.Codigo.Should().Be("SolicitudCartera.NoEncontrada");
        existente.Error.Should().Be(inexistente.Error);
        solicitud.Estado.Should().Be(EstadoSolicitudIncorporacionCartera.Aceptada);
        solicitud.RevocadaPorUsuarioId.Should().BeNull();
        _catalogo.CarterasVigentes.Should().Contain(solicitud.AsignacionCarteraId!.Value);
        _catalogo.TenantsAlRetirar.Should().BeEmpty();
        _catalogo.TenantsAlGuardar.Should().BeEmpty();
        _notificaciones.Notificaciones.Should().BeEmpty();
    }

    [Fact]
    public async Task Solo_se_revoca_una_incorporacion_aceptada()
    {
        var solicitud = Pendiente();

        var resultado = await Revocar(Como(_coordinador, "CoordinadorCae"))
            .Handle(new RevocarIncorporacionCarteraCommand(solicitud.Id), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("SolicitudCartera.NoRevocable");
        _catalogo.TenantsAlRetirar.Should().BeEmpty();
    }

    [Fact]
    public async Task Un_Coordinador_CAE_de_otro_Operador_CAE_no_revoca()
    {
        var solicitud = Aceptada();
        var otroOperador = Guid.NewGuid();
        _directorio.Asignar(_coordinador, otroOperador, "CoordinadorCae");
        var ajeno = new CurrentUserServicePorAmbito(_coordinador, otroOperador, "CoordinadorCae");

        var resultado = await Revocar(ajeno)
            .Handle(new RevocarIncorporacionCarteraCommand(solicitud.Id), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("SolicitudCartera.NoEncontrada");
        solicitud.Estado.Should().Be(EstadoSolicitudIncorporacionCartera.Aceptada);
    }
}
