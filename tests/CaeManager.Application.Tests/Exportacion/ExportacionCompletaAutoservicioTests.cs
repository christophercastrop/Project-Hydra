using CaeManager.Application.Common;
using CaeManager.Application.Exportacion;
using CaeManager.Application.Plataforma;
using CaeManager.Application.Tenants;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Comercial;
using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Common;
using CaeManager.Domain.Exportacion;
using CaeManager.Domain.Tenants;
using FluentAssertions;

namespace CaeManager.Application.Tests.Exportacion;

/// <summary>
/// Solicitud y descarga de la exportación completa en autoservicio (#2008, D-8): solo el Administrador del Tenant
/// propietario, actuando él mismo y con TOTP reciente; una cada 24 horas por Tenant; la contraseña sale una vez; la
/// descarga solo antes de caducar. El candado y el índice único los prueba la integración en CI.
/// </summary>
public class ExportacionCompletaAutoservicioTests
{
    private static readonly DateTime Ahora = new(2026, 11, 16, 10, 0, 0, DateTimeKind.Utc);

    private readonly Tenant _tenant = new("Refrielectric");
    private readonly Guid _usuarioId = Guid.NewGuid();
    private readonly RepositorioEnMemoria _repositorio = new();
    private readonly UnitOfWorkFalso _unidad = new();
    private readonly RelojFijo _reloj = new(Ahora);
    private readonly PuertaAccesoDatos _puerta = new();

    private sealed record Escenario(
        string? Rol = "Administrador",
        bool SuperoTotp = true,
        bool OrigenAjeno = false,
        bool AdministradorEnBase = true,
        SesionPrivilegiadaActiva? Sesion = null,
        Guid? UsuarioSimulado = null,
        TipoViaAcceso Via = TipoViaAcceso.Normal,
        Guid? EncargoId = null,
        Guid? ActorReal = null,
        bool TenantDePlataforma = false);

    private SolicitarExportacionCompletaCommandHandler Solicitud(Escenario e) => new(
        Usuario(e), new TenantFijo(_tenant.Id), Actor(e), new SesionFija(e.Sesion), new AdministradorFijo(e.AdministradorEnBase),
        Tenants(e), new CandadoDirecto(), _repositorio, new ProtectorFalso(), _unidad, _reloj);

    private DescargarExportacionCompletaCommandHandler Descarga(Escenario e, AlmacenEnMemoria almacen) => new(
        Usuario(e), new TenantFijo(_tenant.Id), Actor(e), new SesionFija(e.Sesion), new AdministradorFijo(e.AdministradorEnBase),
        Tenants(e), _repositorio, almacen, _unidad, _reloj, _puerta);

    private CurrentUserServiceFalso Usuario(Escenario e) =>
        new(_usuarioId, e.Rol, e.OrigenAjeno ? Guid.NewGuid() : _tenant.Id, superoTotp: e.SuperoTotp);

    private ActorFijo Actor(Escenario e) =>
        new(new ActorAuditoria(e.ActorReal ?? _usuarioId, e.UsuarioSimulado, e.Via, e.Via == TipoViaAcceso.Normal ? null : Guid.NewGuid(), e.EncargoId));

    private TenantsQueryContextFalso Tenants(Escenario e)
    {
        if (e.TenantDePlataforma)
            _tenant.MarcarComoPlataforma();
        var tenants = new TenantsQueryContextFalso();
        tenants.ListaTenants.Add(_tenant);
        return tenants;
    }

    // ---- Solicitud ----

    [Fact]
    public async Task El_Administrador_del_Tenant_propietario_con_TOTP_reciente_la_pide_y_recibe_la_contrasena_una_vez()
    {
        var resultado = await Solicitud(new Escenario()).Handle(new SolicitarExportacionCompletaCommand(), default);

        resultado.EsExitoso.Should().BeTrue();
        resultado.Valor.Contrasena.Should().NotBeNullOrWhiteSpace();
        var solicitud = _repositorio.Solicitudes.Should().ContainSingle().Subject;
        solicitud.Id.Should().Be(resultado.Valor.SolicitudId);
        solicitud.SolicitadaPorUsuarioId.Should().Be(_usuarioId);
        solicitud.Estado.Should().Be(EstadoSolicitudExportacionCompleta.Pendiente);
        // En la fila solo protegida, y la protección se puede deshacer solo con el protector propio.
        solicitud.ContrasenaProtegida.Should().NotBe(resultado.Valor.Contrasena);
        new ProtectorFalso().Desproteger(solicitud.ContrasenaProtegida!).Should().Be(resultado.Valor.Contrasena);
        _unidad.VecesGuardado.Should().Be(1);

        var auditoria = _repositorio.Auditoria.Should().ContainSingle().Subject;
        auditoria.Accion.Should().Be(RegistroAuditoria.AccionExportacion);
        auditoria.EntidadId.Should().Be(solicitud.Id);
        auditoria.DatosDespues.Should().Contain(AuditoriaExportacionCompleta.FaseSolicitada)
            .And.NotContain(resultado.Valor.Contrasena);
        resultado.Valor.ToString().Should().NotContain(resultado.Valor.Contrasena);
    }

    [Fact]
    public async Task Sin_TOTP_reciente_se_rechaza()
    {
        var resultado = await Solicitud(new Escenario(SuperoTotp: false)).Handle(new SolicitarExportacionCompletaCommand(), default);

        resultado.EsExitoso.Should().BeFalse();
        resultado.Error.Should().Be(AutoridadExportacionCompleta.TotpReciente);
        NadaRegistrado();
    }

    [Fact]
    public async Task Un_usuario_en_contexto_cruzado_se_rechaza_aunque_su_rol_efectivo_sea_Administrador()
    {
        // Un Gestor CAE del Operador CAE externo cuyo perfil de origen es Administrador: su Tenant de origen no es el
        // Tenant beneficiario en curso.
        var resultado = await Solicitud(new Escenario(OrigenAjeno: true)).Handle(new SolicitarExportacionCompletaCommand(), default);

        resultado.Error.Should().Be(AutoridadExportacionCompleta.SoloAdministradorDelTenant);
        NadaRegistrado();
    }

    [Fact]
    public async Task Por_Asignacion_de_Operacion_del_Operador_CAE_externo_se_rechaza()
    {
        var resultado = await Solicitud(new Escenario(OrigenAjeno: true, Via: TipoViaAcceso.OperacionDelegada))
            .Handle(new SolicitarExportacionCompletaCommand(), default);

        resultado.EsExitoso.Should().BeFalse();
        NadaRegistrado();
    }

    [Fact]
    public async Task Por_Asignacion_de_Operacion_se_rechaza_aunque_el_origen_sea_el_propio_Tenant()
    {
        // Aísla la regla de la vía: sin contexto cruzado, solo Via != Normal la rechaza.
        var resultado = await Solicitud(new Escenario(Via: TipoViaAcceso.OperacionDelegada))
            .Handle(new SolicitarExportacionCompletaCommand(), default);

        resultado.Error.Should().Be(AutoridadExportacionCompleta.SinSesionPrivilegiadaNiSuplantacion);
        NadaRegistrado();
    }

    [Fact]
    public async Task Un_Actor_real_distinto_del_usuario_autenticado_se_rechaza()
    {
        var resultado = await Solicitud(new Escenario(ActorReal: Guid.NewGuid()))
            .Handle(new SolicitarExportacionCompletaCommand(), default);

        resultado.Error.Should().Be(AutoridadExportacionCompleta.SoloAdministradorDelTenant);
        NadaRegistrado();
    }

    [Fact]
    public async Task En_el_Tenant_de_plataforma_TALVEG_se_rechaza()
    {
        var resultado = await Solicitud(new Escenario(TenantDePlataforma: true))
            .Handle(new SolicitarExportacionCompletaCommand(), default);

        resultado.Error.Should().Be(AutoridadExportacionCompleta.SoloAdministradorDelTenant);
        NadaRegistrado();
    }

    [Fact]
    public async Task Bajo_un_Encargo_de_administracion_se_rechaza()
    {
        var resultado = await Solicitud(new Escenario(EncargoId: Guid.NewGuid())).Handle(new SolicitarExportacionCompletaCommand(), default);

        resultado.Error.Should().Be(AutoridadExportacionCompleta.SinSesionPrivilegiadaNiSuplantacion);
        NadaRegistrado();
    }

    [Theory]
    [InlineData("DireccionCae")]
    [InlineData("CoordinadorCae")]
    [InlineData("GestorCae")]
    [InlineData("Consulta")]
    [InlineData("Cliente")]
    [InlineData(null)]
    public async Task Un_rol_distinto_de_Administrador_se_rechaza(string? rol)
    {
        var resultado = await Solicitud(new Escenario(Rol: rol)).Handle(new SolicitarExportacionCompletaCommand(), default);

        resultado.Error.Should().Be(AutoridadExportacionCompleta.SoloAdministradorDelTenant);
        NadaRegistrado();
    }

    [Fact]
    public async Task Administrador_en_la_claim_pero_no_en_la_base_se_rechaza()
    {
        var resultado = await Solicitud(new Escenario(AdministradorEnBase: false)).Handle(new SolicitarExportacionCompletaCommand(), default);

        resultado.Error.Should().Be(AutoridadExportacionCompleta.SoloAdministradorDelTenant);
        NadaRegistrado();
    }

    [Fact]
    public async Task Bajo_una_Sesion_Privilegiada_se_rechaza()
    {
        var sesion = new SesionPrivilegiadaActiva(Guid.NewGuid(), Guid.NewGuid(), _tenant.Id, default, null);

        var resultado = await Solicitud(new Escenario(Sesion: sesion)).Handle(new SolicitarExportacionCompletaCommand(), default);

        resultado.Error.Should().Be(AutoridadExportacionCompleta.SinSesionPrivilegiadaNiSuplantacion);
        NadaRegistrado();
    }

    [Fact]
    public async Task Bajo_una_impersonacion_se_rechaza()
    {
        var resultado = await Solicitud(new Escenario(UsuarioSimulado: Guid.NewGuid())).Handle(new SolicitarExportacionCompletaCommand(), default);

        resultado.Error.Should().Be(AutoridadExportacionCompleta.SinSesionPrivilegiadaNiSuplantacion);
        NadaRegistrado();
    }

    [Fact]
    public async Task Una_segunda_solicitud_en_24_horas_se_rechaza()
    {
        (await Solicitud(new Escenario()).Handle(new SolicitarExportacionCompletaCommand(), default)).EsExitoso.Should().BeTrue();
        _reloj.Avanzar(TimeSpan.FromHours(23) + TimeSpan.FromMinutes(59));

        var segunda = await Solicitud(new Escenario()).Handle(new SolicitarExportacionCompletaCommand(), default);

        segunda.Error.Should().Be(ErroresSolicitudExportacionCompleta.UnaCadaVeinticuatroHoras);
        _repositorio.Solicitudes.Should().ContainSingle();
        _repositorio.Auditoria.Should().ContainSingle();
    }

    [Fact]
    public async Task Pasadas_24_horas_se_puede_pedir_otra()
    {
        (await Solicitud(new Escenario()).Handle(new SolicitarExportacionCompletaCommand(), default)).EsExitoso.Should().BeTrue();
        _repositorio.Solicitudes.Single().MarcarFallida("SinEspacio", Ahora);
        _reloj.Avanzar(SolicitudExportacionCompleta.IntervaloMinimo);

        (await Solicitud(new Escenario()).Handle(new SolicitarExportacionCompletaCommand(), default)).EsExitoso.Should().BeTrue();

        _repositorio.Solicitudes.Should().HaveCount(2);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Tras_24_horas_una_solicitud_sin_finalizar_sigue_bloqueando_otra(bool enCurso)
    {
        await Solicitud(new Escenario()).Handle(new SolicitarExportacionCompletaCommand(), default);
        if (enCurso) _repositorio.Solicitudes.Single().MarcarEnCurso(Ahora);
        _reloj.Avanzar(TimeSpan.FromHours(25));

        var segunda = await Solicitud(new Escenario()).Handle(new SolicitarExportacionCompletaCommand(), default);

        segunda.Error.Should().Be(ErroresSolicitudExportacionCompleta.EnPreparacion);
        _repositorio.Solicitudes.Should().ContainSingle();
        _repositorio.Auditoria.Should().ContainSingle();
        _unidad.VecesGuardado.Should().Be(1);
    }

    [Fact]
    public async Task Una_solicitud_fallida_tambien_cuenta_para_el_limite()
    {
        // OWASP API4:2023: si una fallida no contara, un fallo repetible (sin espacio) abriría reintentos sin límite.
        (await Solicitud(new Escenario()).Handle(new SolicitarExportacionCompletaCommand(), default)).EsExitoso.Should().BeTrue();
        _repositorio.Solicitudes[0].MarcarFallida("SinEspacio", Ahora);

        var segunda = await Solicitud(new Escenario()).Handle(new SolicitarExportacionCompletaCommand(), default);

        segunda.Error.Should().Be(ErroresSolicitudExportacionCompleta.UnaCadaVeinticuatroHoras);
        _repositorio.Solicitudes.Should().ContainSingle();
    }

    [Fact]
    public async Task La_contrasena_no_queda_en_la_fila_al_estar_lista_ni_al_fallar()
    {
        await Solicitud(new Escenario()).Handle(new SolicitarExportacionCompletaCommand(), default);
        var lista = _repositorio.Solicitudes[0];
        lista.MarcarEnCurso(Ahora);
        lista.MarcarLista("x/y.zip", 10, Ahora);
        lista.ContrasenaProtegida.Should().BeNull();

        var fallida = new SolicitudExportacionCompleta(_usuarioId, "protegida", Ahora);
        fallida.MarcarEnCurso(Ahora);
        fallida.MarcarFallida("GeneracionFallida", Ahora);
        fallida.ContrasenaProtegida.Should().BeNull();
    }

    private sealed class Seleccion(SeleccionNoVigente? motivo) : IGuardaSeleccionVigente
    {
        public SeleccionNoVigente? Comprobar() => motivo;
    }

    private ConsultaExportacionesCompletas Consulta(Escenario e, SeleccionNoVigente? motivo = null) => new(
        Usuario(e), new TenantFijo(_tenant.Id), Actor(e), new SesionFija(e.Sesion), new AdministradorFijo(e.AdministradorEnBase),
        Tenants(e), _repositorio, _reloj, new Seleccion(motivo), _puerta);

    [Fact]
    public async Task La_consulta_espera_a_la_operacion_del_circuito_antes_de_leer()
    {
        var liberar = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var operacion = _puerta.EjecutarAsync(() => liberar.Task);
        var consulta = Consulta(new Escenario()).ConsultarAsync(default);
        try
        {
            consulta.IsCompleted.Should().BeFalse();
            _repositorio.Lecturas.Should().Be(0);
        }
        finally
        {
            liberar.SetResult();
            await operacion;
        }

        (await consulta).EsExitoso.Should().BeTrue();
        _repositorio.Lecturas.Should().Be(1);
    }

    [Fact]
    public async Task La_consulta_aplica_la_misma_autoridad_antes_de_leer()
    {
        (await Consulta(new Escenario(SuperoTotp: false)).ConsultarAsync(default))
            .Error.Should().Be(AutoridadExportacionCompleta.TotpReciente);
        (await Consulta(new Escenario(AdministradorEnBase: false)).ConsultarAsync(default))
            .Error.Should().Be(AutoridadExportacionCompleta.SoloAdministradorDelTenant);
        (await Consulta(new Escenario(OrigenAjeno: true)).ConsultarAsync(default))
            .Error.Should().Be(AutoridadExportacionCompleta.SoloAdministradorDelTenant);
        (await Consulta(new Escenario(UsuarioSimulado: _usuarioId)).ConsultarAsync(default))
            .Error.Should().Be(AutoridadExportacionCompleta.SinSesionPrivilegiadaNiSuplantacion);
        (await Consulta(new Escenario(), SeleccionNoVigente.CambiadaEnOtraPestana).ConsultarAsync(default))
            .Error.Should().Be(AutoridadExportacionCompleta.SoloAdministradorDelTenant);
        _tenant.Suspender();
        (await Consulta(new Escenario()).ConsultarAsync(default))
            .Error.Should().Be(AutoridadExportacionCompleta.SoloAdministradorDelTenant);
        _repositorio.Lecturas.Should().Be(0);
    }

    [Fact]
    public async Task La_consulta_solo_ofrece_la_descarga_vigente_del_Tenant_propietario()
    {
        var (propia, _) = ExportacionLista();
        ExportacionLista(Guid.NewGuid());
        var resultado = await Consulta(new Escenario()).ConsultarAsync(default);
        resultado.Valor.Should().ContainSingle().Which.Should().Be(new EstadoExportacionCompletaDto(
            propia.Id, propia.SolicitadaEnUtc, propia.Estado, propia.CaducaEnUtc));
        _reloj.Avanzar(SolicitudExportacionCompleta.Vigencia);
        var caducada = await Consulta(new Escenario()).ConsultarAsync(default);
        caducada.Valor.Should().ContainSingle().Which.DescargableHastaUtc.Should().BeNull();
        _repositorio.Auditoria.Should().BeEmpty();
    }

    // ---- Descarga ----

    [Theory]
    [InlineData(2)]
    [InlineData(4)]
    public async Task El_zip_de_longitud_distinta_se_cierra_sin_auditar_una_descarga(int longitud)
    {
        var (solicitud, almacen) = ExportacionLista();
        almacen.Longitud = longitud;
        var resultado = await Descarga(new Escenario(), almacen).Handle(new DescargarExportacionCompletaCommand(solicitud.Id), default);

        resultado.Error.Should().Be(ErroresDescargaExportacionCompleta.NoDisponible);
        almacen.UltimoFlujo!.CanRead.Should().BeFalse();
        _repositorio.Auditoria.Should().BeEmpty();
        _unidad.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task La_descarga_vigente_entrega_el_fichero_y_queda_auditada()
    {
        var (solicitud, almacen) = ExportacionLista();

        var resultado = await Descarga(new Escenario(), almacen).Handle(new DescargarExportacionCompletaCommand(solicitud.Id), default);

        resultado.EsExitoso.Should().BeTrue();
        await using (resultado.Valor.Contenido)
            resultado.Valor.Contenido.Length.Should().Be(3);
        resultado.Valor.TamanoBytes.Should().Be(3);
        var auditoria = _repositorio.Auditoria.Should().ContainSingle().Subject;
        auditoria.EntidadId.Should().Be(solicitud.Id);
        auditoria.DatosDespues.Should().Contain(AuditoriaExportacionCompleta.FaseDescargada);
        auditoria.ActorRealUsuarioId.Should().Be(_usuarioId);
        _unidad.VecesGuardado.Should().Be(1);
    }

    [Theory]
    [InlineData(true, "EnlaceOfrecido")]
    [InlineData(false, "VistaRetirada")]
    [InlineData(null, null)]
    public async Task La_autorizacion_precede_al_resultado_y_sin_respuesta_queda_sin_confirmar(bool? respuesta, string? esperado)
    {
        var (solicitud, almacen) = ExportacionLista();
        var resultado = await Descarga(new Escenario(), almacen).Handle(new DescargarExportacionCompletaCommand(solicitud.Id), default);
        await using var contenido = resultado.Valor.Contenido;
        var previa = _repositorio.Auditoria.Should().ContainSingle().Subject;
        previa.DatosDespues.Should().Contain("FlujoAutorizado").And.Contain("SinConfirmar");
        using var json = System.Text.Json.JsonDocument.Parse(previa.DatosDespues!);
        var intentoId = json.RootElement.GetProperty("datos").GetProperty("intentoId").GetGuid();

        (await resultado.Valor.TransferirAsync(() => Task.FromResult(respuesta))).Should().Be(respuesta == true);

        if (esperado is null)
            _repositorio.Auditoria.Should().ContainSingle();
        else
        {
            _repositorio.Auditoria.Should().HaveCount(2);
            var registro = _repositorio.Auditoria.Last();
            registro.ActorRealUsuarioId.Should().Be(_usuarioId);
            registro.EntidadId.Should().Be(solicitud.Id);
            registro.DatosDespues.Should().Contain(intentoId.ToString()).And.Contain(esperado);
        }
    }

    [Fact]
    public async Task Una_transferencia_cancelada_no_se_confirma_ni_se_puede_reintentar_con_la_misma_autorizacion()
    {
        var (solicitud, almacen) = ExportacionLista();
        var resultado = await Descarga(new Escenario(), almacen).Handle(new DescargarExportacionCompletaCommand(solicitud.Id), default);
        await using var contenido = resultado.Valor.Contenido;

        var cancelar = () => resultado.Valor.TransferirAsync(() => throw new OperationCanceledException());
        await cancelar.Should().ThrowAsync<OperationCanceledException>();
        var ofrecido = false;
        var repetir = () => resultado.Valor.TransferirAsync(() =>
        {
            ofrecido = true;
            return Task.FromResult<bool?>(true);
        });

        await repetir.Should().ThrowAsync<InvalidOperationException>();
        ofrecido.Should().BeFalse();
        _repositorio.Auditoria.Should().ContainSingle().Which.DatosDespues.Should().Contain("SinConfirmar");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task No_se_atribuye_el_resultado_de_la_transferencia_a_otro_Tenant_o_Actor_real(bool cambiaTenant)
    {
        var (solicitud, almacen) = ExportacionLista();
        var escenario = new Escenario();
        var contexto = new ContextoTransferencia(_tenant.Id, await Actor(escenario).ObtenerAsync());
        var handler = new DescargarExportacionCompletaCommandHandler(
            Usuario(escenario), contexto, contexto, new SesionFija(null), new AdministradorFijo(true),
            Tenants(escenario), _repositorio, almacen, _unidad, _reloj, _puerta);
        var resultado = await handler.Handle(new DescargarExportacionCompletaCommand(solicitud.Id), default);
        await using var contenido = resultado.Valor.Contenido;

        var transferir = () => resultado.Valor.TransferirAsync(() =>
        {
            if (cambiaTenant)
                contexto.TenantId = Guid.NewGuid();
            else
                contexto.Actor = contexto.Actor with { ActorRealUsuarioId = Guid.NewGuid() };
            return Task.FromResult<bool?>(true);
        });

        await transferir.Should().ThrowAsync<InvalidOperationException>();
        _repositorio.Auditoria.Should().ContainSingle().Which.DatosDespues.Should().Contain("SinConfirmar");
    }

    private sealed class ContextoTransferencia(Guid tenantId, ActorAuditoria actor) : ITenantActual, IActorAuditoria
    {
        public Guid? TenantId { get; set; } = tenantId;
        public ActorAuditoria Actor { get; set; } = actor;
        public Task<ActorAuditoria> ObtenerAsync() => Task.FromResult(Actor);
        public ActorAuditoria? ObtenerSiYaEstaResuelto() => Actor;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Un_zip_del_tamano_correcto_debe_permitir_verificar_que_se_lee_desde_el_inicio(bool desplazado)
    {
        var (solicitud, almacen) = ExportacionLista();
        almacen.CrearFlujo = longitud => desplazado
            ? new MemoryStream(new byte[longitud]) { Position = 1 }
            : new FlujoSinPosicion(longitud);

        var resultado = await Descarga(new Escenario(), almacen).Handle(new DescargarExportacionCompletaCommand(solicitud.Id), default);

        resultado.Error.Should().Be(ErroresDescargaExportacionCompleta.NoDisponible);
        almacen.UltimoFlujo!.CanRead.Should().BeFalse();
        _repositorio.Auditoria.Should().BeEmpty();
        _unidad.VecesGuardado.Should().Be(0);
    }

    private sealed class FlujoSinPosicion(int longitud) : MemoryStream(new byte[longitud])
    {
        public override bool CanSeek => false;
    }

    [Fact]
    public async Task La_descarga_caducada_se_rechaza()
    {
        var (solicitud, almacen) = ExportacionLista();
        _reloj.Avanzar(SolicitudExportacionCompleta.Vigencia);

        var resultado = await Descarga(new Escenario(), almacen).Handle(new DescargarExportacionCompletaCommand(solicitud.Id), default);

        resultado.Error.Should().Be(ErroresDescargaExportacionCompleta.NoDisponible);
        almacen.Aperturas.Should().Be(0);
        _repositorio.Auditoria.Should().BeEmpty();
    }

    [Fact]
    public async Task La_descarga_sin_TOTP_reciente_se_rechaza()
    {
        var (solicitud, almacen) = ExportacionLista();

        var resultado = await Descarga(new Escenario(SuperoTotp: false), almacen).Handle(new DescargarExportacionCompletaCommand(solicitud.Id), default);

        resultado.Error.Should().Be(AutoridadExportacionCompleta.TotpReciente);
        almacen.Aperturas.Should().Be(0);
    }

    [Theory]
    [InlineData("GestorCae", false)]
    [InlineData("Administrador", true)]
    public async Task La_descarga_de_quien_no_es_el_Administrador_del_Tenant_propietario_se_rechaza(string rol, bool origenAjeno)
    {
        var (solicitud, almacen) = ExportacionLista();

        var resultado = await Descarga(new Escenario(Rol: rol, OrigenAjeno: origenAjeno), almacen)
            .Handle(new DescargarExportacionCompletaCommand(solicitud.Id), default);

        resultado.Error.Should().Be(AutoridadExportacionCompleta.SoloAdministradorDelTenant);
        almacen.Aperturas.Should().Be(0);
    }

    [Fact]
    public async Task La_descarga_bajo_Sesion_Privilegiada_se_rechaza()
    {
        var (solicitud, almacen) = ExportacionLista();
        var sesion = new SesionPrivilegiadaActiva(Guid.NewGuid(), Guid.NewGuid(), _tenant.Id, default, null);

        var resultado = await Descarga(new Escenario(Sesion: sesion), almacen).Handle(new DescargarExportacionCompletaCommand(solicitud.Id), default);

        resultado.Error.Should().Be(AutoridadExportacionCompleta.SinSesionPrivilegiadaNiSuplantacion);
        almacen.Aperturas.Should().Be(0);
    }

    [Fact]
    public async Task La_descarga_de_una_solicitud_de_otro_Tenant_se_rechaza()
    {
        var (solicitud, almacen) = ExportacionLista(tenantId: Guid.NewGuid());

        var resultado = await Descarga(new Escenario(), almacen).Handle(new DescargarExportacionCompletaCommand(solicitud.Id), default);

        resultado.Error.Should().Be(ErroresDescargaExportacionCompleta.NoDisponible);
        almacen.Aperturas.Should().Be(0);
    }

    [Fact]
    public async Task Si_la_auditoria_de_la_descarga_no_se_guarda_no_se_entrega_el_fichero()
    {
        var (solicitud, almacen) = ExportacionLista();
        _unidad.ExcepcionAlGuardar = new InvalidOperationException("sin auditoría");

        var accion = () => Descarga(new Escenario(), almacen).Handle(new DescargarExportacionCompletaCommand(solicitud.Id), default);

        await accion.Should().ThrowAsync<InvalidOperationException>();
        almacen.UltimoFlujo!.CanRead.Should().BeFalse("el flujo abierto se cierra si la auditoría falla");
    }

    private (SolicitudExportacionCompleta, AlmacenEnMemoria) ExportacionLista(Guid? tenantId = null)
    {
        var solicitud = new SolicitudExportacionCompleta(_usuarioId, "protegida", Ahora);
        typeof(EntidadConTenant).GetProperty(nameof(EntidadConTenant.TenantId))!.SetValue(solicitud, tenantId ?? _tenant.Id);
        solicitud.MarcarEnCurso(Ahora);
        solicitud.MarcarLista("t/s.zip", 3, Ahora);
        _repositorio.Solicitudes.Add(solicitud);
        return (solicitud, new AlmacenEnMemoria("t/s.zip"));
    }

    private void NadaRegistrado()
    {
        _repositorio.Solicitudes.Should().BeEmpty();
        _repositorio.Auditoria.Should().BeEmpty();
        _unidad.VecesGuardado.Should().Be(0);
    }

    private sealed class RepositorioEnMemoria : ISolicitudExportacionCompletaRepository
    {
        public List<SolicitudExportacionCompleta> Solicitudes { get; } = [];
        public List<RegistroAuditoria> Auditoria { get; } = [];

        public Task<bool> ExisteRegistradaDesdeAsync(DateTime desdeUtc, CancellationToken cancellationToken = default) =>
            Task.FromResult(Solicitudes.Any(s => s.SolicitadaEnUtc > desdeUtc));

        public Task<bool> ExisteSinFinalizarAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Solicitudes.Any(s => s.Estado is EstadoSolicitudExportacionCompleta.Pendiente or EstadoSolicitudExportacionCompleta.EnCurso));

        public int Lecturas { get; private set; }

        public Task<IReadOnlyList<SolicitudExportacionCompleta>> ListarActualesAsync(CancellationToken cancellationToken = default)
        {
            Lecturas++;
            return Task.FromResult<IReadOnlyList<SolicitudExportacionCompleta>>(Solicitudes);
        }

        public Task<SolicitudExportacionCompleta?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default) =>
            Task.FromResult(Solicitudes.SingleOrDefault(s => s.Id == id));

        public void Agregar(SolicitudExportacionCompleta solicitud) => Solicitudes.Add(solicitud);

        public void AgregarAuditoria(RegistroAuditoria registro) => Auditoria.Add(registro);

        public Task GuardarResultadoTransferenciaAsync(RegistroAuditoria registro, CancellationToken cancellationToken)
        {
            Auditoria.Add(registro);
            return Task.CompletedTask;
        }
    }

    private sealed class AlmacenEnMemoria(string ubicacion) : IAlmacenExportacionesCompletas
    {
        public int Aperturas { get; private set; }
        public MemoryStream? UltimoFlujo { get; private set; }
        public int Longitud { get; set; } = 3;
        public Func<int, MemoryStream> CrearFlujo { get; set; } = longitud => new MemoryStream(new byte[longitud]);

        public Task<Stream> AbrirAsync(Guid tenantId, string ubicacionPedida, CancellationToken cancellationToken = default)
        {
            if (ubicacionPedida != ubicacion)
                throw new FileNotFoundException();
            Aperturas++;
            UltimoFlujo = CrearFlujo(Longitud);
            return Task.FromResult<Stream>(UltimoFlujo);
        }
    }

    private sealed class ProtectorFalso : IProtectorContrasenaExportacion
    {
        public string Proteger(string contrasena) => "protegida:" + new string(contrasena.Reverse().ToArray());

        public string Desproteger(string contrasenaProtegida) =>
            new(contrasenaProtegida["protegida:".Length..].Reverse().ToArray());
    }

    private sealed class CandadoDirecto : ICandadoExportacionCompleta
    {
        public Task<Result> EjecutarAsync(Func<CancellationToken, Task<Result>> operacion, CancellationToken cancellationToken = default) =>
            operacion(cancellationToken);
    }

    private sealed class TenantFijo(Guid tenantId) : ITenantActual
    {
        public Guid? TenantId => tenantId;
    }

    private sealed class ActorFijo(ActorAuditoria actor) : IActorAuditoria
    {
        public Task<ActorAuditoria> ObtenerAsync() => Task.FromResult(actor);
        public ActorAuditoria? ObtenerSiYaEstaResuelto() => actor;
    }

    private sealed class SesionFija(SesionPrivilegiadaActiva? sesion) : ISesionPrivilegiadaActual
    {
        public Task<SesionPrivilegiadaActiva?> ObtenerAsync(CancellationToken cancellationToken = default) => Task.FromResult(sesion);
        public Task<SesionPrivilegiadaActiva?> RevalidarAsync(CancellationToken cancellationToken = default) => Task.FromResult(sesion);
    }

    private sealed class AdministradorFijo(bool es) : IAdministradorDelTenantPropietario
    {
        public Task<bool> EsAdministradorEnBaseAsync(Guid usuarioId, Guid tenantId, CancellationToken cancellationToken = default) =>
            Task.FromResult(es);
    }

    private sealed class RelojFijo(DateTime ahora) : TimeProvider
    {
        private DateTimeOffset _ahora = new(ahora);
        public void Avanzar(TimeSpan intervalo) => _ahora += intervalo;
        public override DateTimeOffset GetUtcNow() => _ahora;
    }
}
