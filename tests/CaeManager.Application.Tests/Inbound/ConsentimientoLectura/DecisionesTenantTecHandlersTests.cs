using System.Data.Common;
using System.Reflection;
using CaeManager.Application.Common;
using CaeManager.Application.Documentos;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.AutorizacionesLectura;
using CaeManager.Application.Inbound.ConsentimientoLectura;
using CaeManager.Application.Inbound.ConsentimientoLectura.Commands.AsignarTrabajadorContratoAcceso;
using CaeManager.Application.Inbound.ConsentimientoLectura.Commands.AsignarTrabajadoresContratoAcceso;
using CaeManager.Application.Inbound.ConsentimientoLectura.Commands.DecidirContratoAccesoTec;
using CaeManager.Application.Inbound.ConsentimientoLectura.Commands.DecidirTenantTce;
using CaeManager.Application.Inbound.ConsentimientoLectura.Commands.RetirarTrabajadorContratoAcceso;
using CaeManager.Application.Inbound.ConsentimientoLectura.Queries.ObtenerAsignacionesContratoTec;
using CaeManager.Application.Inbound.ConsentimientoLectura.Queries.ObtenerAvisosContratoNuevo;
using CaeManager.Application.Plataforma;
using CaeManager.Application.Tenants;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Inbound.AutorizacionesLectura;
using CaeManager.Application.Tests.Integraciones;
using CaeManager.Application.Trabajadores;
using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using CaeManager.Domain.Trabajadores;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CaeManager.Application.Tests.Inbound.ConsentimientoLectura;

/// <summary>
/// Lo que decide el Tenant TEC sobre los contratos de acceso, el par y las asignaciones (B-09b, PR 2), por código de error:
/// sin ParticipanteTec, sin rol Administrador, Gestor CAE, impersonación, contrato no vinculado, ya decidido, la base que
/// deniega y las carreras. Ninguna denegación escribe ni llega a leer los contratos vinculados.
/// </summary>
public class DecisionesTenantTecHandlersTests
{
    private const string Administrador = "Administrador";

    private readonly Guid _tenantPropio = Guid.NewGuid();
    private readonly Guid _tenantTce = Guid.NewGuid();
    private readonly Guid _otroTce = Guid.NewGuid();
    private readonly AdministradoresDelTenantFalsos _cuentas = new();
    private readonly RepositorioFalso _repositorio = new();
    private readonly LectorFalso _lector = new();
    private readonly DecisorFalso _decisor = new();
    private readonly AuditoriaFalsa _auditoria = new();
    private readonly UnitOfWorkQueAnota _unitOfWork = new();
    private readonly DescarteCambiosPendientesFalso _descarte = new();
    private readonly TransaccionDeComandoFalsa _transaccion = new();
    private readonly BloqueoQueAnota _bloqueo = new();
    private readonly List<Trabajador> _trabajadores = [];
    private ISesionPrivilegiadaActual _sesion = new SesionFija(obtener: null, revalidar: null);
    private readonly ContratoVinculadoTecDto _activo;
    private readonly ContratoVinculadoTecDto _pendiente;
    private readonly ContratoVinculadoTecDto _otroPendiente;

    public DecisionesTenantTecHandlersTests()
    {
        _activo = Contrato(_tenantTce, "Activo");
        _pendiente = Contrato(_tenantTce, "PendienteDeConfirmar");
        _otroPendiente = Contrato(_tenantTce, "PendienteDeConfirmar");
        _lector.Contratos.AddRange([_activo, _pendiente, _otroPendiente]);
    }

    /// <summary>Un Administrador con cuenta del propio Tenant TEC: sesión de ese Tenant y cuenta Administrador en la base (B9-2).</summary>
    private UsuarioConPapel Admin()
    {
        var id = Guid.NewGuid();
        _cuentas.Con(id, _tenantPropio);
        return new(id, Administrador, PapelActivo.TenantDeOrigen, _tenantPropio);
    }

    // ── Autoridad ─────────────────────────────────────────────────────────────────────

    [Theory, InlineData(false, true, false), InlineData(true, false, false), InlineData(true, true, true)]
    public async Task El_rotulo_del_original_solo_lee_contratos_con_cuenta_propia_y_documentos_especificos(
        bool cuentaPropia, bool hayEspecificos, bool lee)
    {
        var usuario = cuentaPropia ? Admin() : new UsuarioConPapel(Guid.NewGuid(), Administrador, PapelActivo.TenantDeOrigen, _tenantPropio);
        var servicio = new NombresDestinatariosTec(
            new PuertaQuePermite(), _sesion, new ActorFijo(ActorAuditoria.Normal(Guid.NewGuid())),
            usuario, new TenantActualFalso(_tenantPropio), _cuentas, _lector);
        var rotulos = await NombresDestinatariosDocumento.LeerAsync(servicio, hayEspecificos, default);

        _lector.Llamadas.Should().Be(lee ? 1 : 0);
        rotulos.Sufijo(_tenantTce, _activo.CentroId)!.Contains("Planta", StringComparison.Ordinal).Should().Be(lee);
    }

    [Theory]
    [InlineData("GestorCae")]
    [InlineData("Consulta")]
    public async Task Sin_ParticipanteTec_nadie_decide_ni_asigna_y_no_se_lee_nada(string rol)
    {
        var usuario = new UsuarioConPapel(Guid.NewGuid(), rol, PapelActivo.TenantDeOrigen);

        foreach (var resultado in await EjecutarTodosAsync(usuario, new AutorizacionInbound(usuario)))
            resultado.Codigo.Should().Be(AutorizacionInboundErrores.SinCapacidad.Codigo);

        AssertNadaEscritoNiLeido();
    }

    [Theory]
    [InlineData("GestorCae")]
    [InlineData("Consulta")]
    [InlineData(null)]
    public async Task Con_la_puerta_abierta_un_rol_que_no_es_Administrador_se_queda_en_SoloAdministrador(string? rol)
    {
        var usuario = new UsuarioConPapel(Guid.NewGuid(), rol, PapelActivo.TenantDeOrigen);

        foreach (var resultado in await EjecutarTodosAsync(usuario, new PuertaQuePermite()))
            resultado.Codigo.Should().Be(AutorizacionLecturaAutoridad.SoloAdministrador.Codigo);

        AssertNadaEscritoNiLeido();
    }

    [Fact]
    public async Task Bajo_impersonacion_ni_el_Administrador_decide_ni_asigna()
    {
        var actorReal = Guid.NewGuid();
        var actor = new ActorFijo(new ActorAuditoria(actorReal, Guid.NewGuid(), TipoViaAcceso.Normal, null));

        foreach (var resultado in await EjecutarTodosAsync(Admin(), new PuertaQuePermite(), actor))
            resultado.Codigo.Should().Be(DecisionesTenantTecErrores.SinActuarEnNombreDeOtro.Codigo);

        AssertNadaEscritoNiLeido();
    }

    [Fact]
    public async Task Con_una_Sesion_Privilegiada_activa_ni_el_Administrador_decide_ni_asigna()
    {
        // Solo la revalidación da la sesión: es la que vale en un punto de mutación.
        _sesion = new SesionFija(obtener: null, revalidar: SesionActiva(usuarioSimuladoId: null));

        foreach (var resultado in await EjecutarTodosAsync(Admin(), new PuertaQuePermite()))
            resultado.Codigo.Should().Be(DecisionesTenantTecErrores.SinActuarEnNombreDeOtro.Codigo);

        AssertNadaEscritoNiLeido();
    }

    [Fact]
    public async Task Con_una_Sesion_Privilegiada_de_impersonacion_ni_el_Administrador_decide_ni_asigna()
    {
        var actorReal = Guid.NewGuid();
        var simulado = Guid.NewGuid();
        var sesion = SesionActiva(usuarioSimuladoId: simulado);
        _sesion = new SesionFija(obtener: sesion, revalidar: sesion);
        var actor = new ActorFijo(new ActorAuditoria(actorReal, simulado, TipoViaAcceso.Normal, null));

        foreach (var resultado in await EjecutarTodosAsync(Admin(), new PuertaQuePermite(), actor))
            resultado.Codigo.Should().Be(DecisionesTenantTecErrores.SinActuarEnNombreDeOtro.Codigo);

        AssertNadaEscritoNiLeido();
    }

    [Fact]
    public async Task Bajo_impersonacion_sin_ParticipanteTec_la_capacidad_se_niega_primero_y_no_se_lee_nada()
    {
        var actor = new ActorFijo(new ActorAuditoria(Guid.NewGuid(), Guid.NewGuid(), TipoViaAcceso.Normal, null));
        var usuario = new UsuarioConPapel(Guid.NewGuid(), Administrador, PapelActivo.TenantDeOrigen);

        foreach (var resultado in await EjecutarTodosAsync(usuario, new PuertaQueNiega(), actor))
            resultado.Codigo.Should().Be(AutorizacionInboundErrores.SinCapacidad.Codigo);

        AssertNadaEscritoNiLeido();
    }

    /// <summary>
    /// Ata la exención de cartera de <c>AsignarTrabajadorContratoAccesoCommandHandler</c>
    /// (<c>EscriturasSobreEntidadesConCarteraTests.Exentos</c>) a su motivo: de los roles del sistema (los de
    /// <c>Roles.Todos</c>, que Application no puede referenciar) y sin rol, solo Administrador pasa
    /// <see cref="AutoridadDecisionTenantTec"/>. Si se amplía a un rol con cartera, este test falla y la exención se retira.
    /// </summary>
    [Fact]
    public async Task La_autoridad_de_las_decisiones_del_Tenant_TEC_es_solo_el_rol_Administrador()
    {
        string?[] roles = ["Administrador", "DireccionCae", "CoordinadorCae", "GestorCae", "Consulta", "Cliente", "ControlAcceso", null];

        var quePasan = new List<string?>();
        foreach (var rol in roles)
        {
            // Todos con cuenta del propio Tenant y Administrador en la base: lo único que cambia es el rol efectivo.
            var id = Guid.NewGuid();
            _cuentas.Con(id, _tenantPropio);
            var resultado = await AutoridadDecisionTenantTec.ComprobarAsync(
                new PuertaQuePermite(), new SesionFija(null, null), new ActorFijo(ActorAuditoria.Normal(id)),
                new UsuarioConPapel(id, rol, PapelActivo.TenantDeOrigen, _tenantPropio), new TenantActualFalso(_tenantPropio), _cuentas, default);
            if (resultado.EsExitoso)
                quePasan.Add(rol);
        }

        quePasan.Should().Equal(["Administrador"]);
    }

    /// <summary>
    /// B9-2 (Chris, 2026-12-03): el Administrador de un Operador CAE externo que opera el Tenant TEC, o quien lo administra
    /// por encargo, tiene rol efectivo Administrador, pero su sesión es de otro Tenant. No decide, no asigna y no retira, y
    /// ni siquiera se pregunta a la base por su cuenta.
    /// </summary>
    [Fact]
    public async Task El_Administrador_con_cuenta_de_otro_Tenant_que_opera_el_Tenant_TEC_ni_decide_ni_asigna()
    {
        var tenantDelOperador = Guid.NewGuid();
        var id = Guid.NewGuid();
        _cuentas.Con(id, tenantDelOperador);
        var operador = new UsuarioConPapel(id, Administrador, PapelActivo.TenantDeOrigen, tenantDelOperador);

        foreach (var resultado in await EjecutarTodosAsync(operador, new PuertaQuePermite()))
            resultado.Codigo.Should().Be(DecisionesTenantTecErrores.SoloAdministradorConCuentaPropia.Codigo);

        _cuentas.Consultas.Should().Be(0, "la sesión de otro Tenant se niega antes de consultar la cuenta");
        AssertNadaEscritoNiLeido();
    }

    /// <summary>
    /// La claim dice Administrador y la sesión es del propio Tenant, pero la base ya no: cuenta degradada o desactivada con
    /// la sesión abierta. También cubre a quien no tiene Tenant de origen en la sesión.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Una_cuenta_que_la_base_no_da_por_Administrador_del_Tenant_TEC_ni_decide_ni_asigna(bool conTenantDeOrigen)
    {
        var usuario = new UsuarioConPapel(
            Guid.NewGuid(), Administrador, PapelActivo.TenantDeOrigen, conTenantDeOrigen ? _tenantPropio : null);

        foreach (var resultado in await EjecutarTodosAsync(usuario, new PuertaQuePermite()))
            resultado.Codigo.Should().Be(DecisionesTenantTecErrores.SoloAdministradorConCuentaPropia.Codigo);

        AssertNadaEscritoNiLeido();
    }

    /// <summary>
    /// La cuenta deja de ser Administrador mientras la petición espera, hasta en su última escritura: la autoridad se comprueba
    /// otra vez antes de confirmar y la decisión falla.
    /// </summary>
    [Theory]
    [InlineData("asignar")]
    [InlineData("asignar en lote")]
    [InlineData("retirar")]
    [InlineData("rechazar el par")]
    [InlineData("confirmar el par")]
    public async Task La_autoridad_se_comprueba_otra_vez_antes_de_confirmar(string decision)
    {
        var usuario = Admin();
        var id = (await usuario.ObtenerUsuarioActualIdAsync())!.Value;
        void PerderElRol() => _cuentas.Retirar(id, _tenantPropio);
        var ana = NuevoTrabajador(_tenantPropio);
        var asignada = AsignacionTrabajadorContratoAcceso.Asignar(
            _tenantTce, _activo.ContratoAccesoId, _activo.CentroId, NuevoTrabajador(_tenantPropio).Id, Guid.NewGuid(), DateTime.UtcNow);
        _repositorio.Asignaciones.Add(asignada);
        if (decision == "confirmar el par")
            _decisor.ALaVez = PerderElRol;
        else
            _unitOfWork.AlGuardar = PerderElRol;

        var error = decision switch
        {
            "asignar" => (await Asignar(usuario).Handle(
                new AsignarTrabajadorContratoAccesoCommand(_activo.ContratoAccesoId, _activo.CentroId, ana.Id), default)).Error,
            "asignar en lote" => (await Lote(usuario).Handle(
                new AsignarTrabajadoresContratoAccesoCommand(_activo.ContratoAccesoId, _activo.CentroId, [ana.Id]), default)).Error,
            "retirar" => (await Retirar(usuario).Handle(
                new RetirarTrabajadorContratoAccesoCommand(asignada.Id,
                    EstadoAsignacionTrabajadorContrato.PendienteDeConfirmar), default)).Error,
            _ => (await Par(usuario).Handle(new DecidirTenantTceCommand(_tenantTce, decision == "confirmar el par"), default)).Error,
        };

        error.Codigo.Should().Be(DecisionesTenantTecErrores.SoloAdministradorConCuentaPropia.Codigo);
        _unitOfWork.VecesGuardado.Should().Be(1, "control: perdió el rol después de escribir");
        _transaccion.Confirmadas.Should().Be(0);
        _descarte.VecesDescartado.Should().Be(1);
    }

    // ── Decidir un contrato ───────────────────────────────────────────────────────────

    [Fact]
    public async Task Decidir_un_contrato_no_vinculado_o_que_ya_no_espera_no_llama_a_la_base()
    {
        (await Decidir().Handle(new DecidirContratoAccesoTecCommand(Guid.NewGuid(), DecisionContratoTec.Aceptar), default))
            .Error.Codigo.Should().Be(DecisionesTenantTecErrores.ContratoNoEncontrado.Codigo);
        (await Decidir().Handle(new DecidirContratoAccesoTecCommand(_activo.ContratoAccesoId, DecisionContratoTec.Rechazar), default))
            .Error.Codigo.Should().Be(DecisionesTenantTecErrores.ContratoNoPendiente.Codigo);

        _decisor.Llamadas.Should().BeEmpty();
        _auditoria.Registros.Should().BeEmpty();
    }

    [Theory]
    [InlineData(DecisionContratoTec.Aceptar, ResultadoDecisionContratoTec.Aceptado)]
    [InlineData(DecisionContratoTec.Rechazar, ResultadoDecisionContratoTec.Rechazado)]
    public async Task Al_decidir_un_contrato_la_autoridad_se_comprueba_otra_vez_antes_de_confirmar(
        DecisionContratoTec decision, ResultadoDecisionContratoTec respuesta)
    {
        var usuario = Admin();
        var id = (await usuario.ObtenerUsuarioActualIdAsync())!.Value;
        _decisor.Respuestas[_pendiente.ContratoAccesoId] = respuesta;
        _decisor.ALaVez = () => _cuentas.Retirar(id, _tenantPropio);

        (await Decidir(usuario).Handle(new DecidirContratoAccesoTecCommand(_pendiente.ContratoAccesoId, decision), default))
            .Error.Codigo.Should().Be(DecisionesTenantTecErrores.SoloAdministradorConCuentaPropia.Codigo);

        _decisor.Llamadas.Should().ContainSingle("control: perdió el rol mientras decidía");
        _auditoria.Registros.Should().ContainSingle("se comprueba después de la última escritura");
        _transaccion.Confirmadas.Should().Be(0);
    }

    // Rechazar es final: una petición sin decisión (el valor por defecto) o con un valor fuera del enum no decide nada.
    [Theory]
    [InlineData(default(DecisionContratoTec))]
    [InlineData((DecisionContratoTec)7)]
    public async Task Una_decision_sin_indicar_no_rechaza_el_contrato(DecisionContratoTec decision)
    {
        (await Decidir().Handle(new DecidirContratoAccesoTecCommand(_pendiente.ContratoAccesoId, decision), default))
            .Error.Codigo.Should().Be(DecisionesTenantTecErrores.DecisionSinIndicar.Codigo);
        new DecidirContratoAccesoTecCommandValidator().Validate(new DecidirContratoAccesoTecCommand(_pendiente.ContratoAccesoId, decision))
            .IsValid.Should().BeFalse();

        _decisor.Llamadas.Should().BeEmpty();
        _auditoria.Registros.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true, ResultadoDecisionContratoTec.Aceptado, RegistroAuditoria.AccionContratoAceptado)]
    [InlineData(false, ResultadoDecisionContratoTec.Rechazado, RegistroAuditoria.AccionContratoRechazado)]
    public async Task Decidir_un_contrato_pendiente_lo_cambia_y_lo_audita_en_la_misma_transaccion(
        bool aceptar, ResultadoDecisionContratoTec esperado, string accion)
    {
        _decisor.Respuestas[_pendiente.ContratoAccesoId] = esperado;

        var resultado = await Decidir().Handle(new DecidirContratoAccesoTecCommand(
            _pendiente.ContratoAccesoId, aceptar ? DecisionContratoTec.Aceptar : DecisionContratoTec.Rechazar), default);

        resultado.Valor.Should().Be(esperado);
        _decisor.Llamadas.Should().Equal((_pendiente.ContratoAccesoId, aceptar));
        var registro = _auditoria.Registros.Should().ContainSingle().Subject;
        registro.Accion.Should().Be(accion);
        registro.EntidadId.Should().Be(_pendiente.ContratoAccesoId);
        _transaccion.Confirmadas.Should().Be(1);
    }

    [Theory]
    [InlineData(ResultadoDecisionContratoTec.NadaQueDecidir, "DecisionesTenantTec.ContratoNoPendiente")]
    [InlineData(ResultadoDecisionContratoTec.DenegadoPorLaBase, "DecisionesTenantTec.SoloAdministradorConCuentaPropia")]
    public async Task Si_la_base_no_decide_no_hay_auditoria_y_la_transaccion_se_deshace(ResultadoDecisionContratoTec respuesta, string codigo)
    {
        _decisor.Respuestas[_pendiente.ContratoAccesoId] = respuesta;

        (await Decidir().Handle(new DecidirContratoAccesoTecCommand(_pendiente.ContratoAccesoId, DecisionContratoTec.Rechazar), default))
            .Error.Codigo.Should().Be(codigo);

        _auditoria.Registros.Should().BeEmpty();
        _transaccion.Deshechas.Should().Be(1);
    }

    /// <summary>
    /// Regla n.º 2 (R1-05, Chris, 2026-12-10): con el par rechazado («Cliente declinado») no se acepta un contrato suelto.
    /// No se llama a la base, no hay auditoría y la transacción se deshace.
    /// </summary>
    [Fact]
    public async Task Con_el_par_rechazado_no_se_acepta_un_contrato_suelto()
    {
        _repositorio.Confirmaciones.Add(ConfirmacionTenantTce.Rechazar(_tenantTce, Guid.NewGuid(), DateTime.UtcNow));
        _decisor.Respuestas[_pendiente.ContratoAccesoId] = ResultadoDecisionContratoTec.Aceptado;

        (await Decidir().Handle(new DecidirContratoAccesoTecCommand(_pendiente.ContratoAccesoId, DecisionContratoTec.Aceptar), default))
            .Error.Should().Be(DecisionesTenantTecErrores.ConfirmaAntesAlCliente);

        _decisor.Llamadas.Should().BeEmpty();
        _auditoria.Registros.Should().BeEmpty();
        _transaccion.Deshechas.Should().Be(1);
    }

    /// <summary>
    /// La carrera: el par se rechaza entre la lectura del handler y la función, que no acepta y devuelve NULL. La respuesta
    /// dice el motivo real (confirmar antes el par), no «ya no espera tu respuesta», porque el contrato sigue esperando.
    /// </summary>
    [Fact]
    public async Task Si_el_par_se_rechaza_a_la_vez_la_respuesta_es_confirmar_antes_y_no_que_ya_no_espera()
    {
        _decisor.ALaVez = () => _repositorio.Confirmaciones.Add(ConfirmacionTenantTce.Rechazar(_tenantTce, Guid.NewGuid(), DateTime.UtcNow));

        (await Decidir().Handle(new DecidirContratoAccesoTecCommand(_pendiente.ContratoAccesoId, DecisionContratoTec.Aceptar), default))
            .Error.Should().Be(DecisionesTenantTecErrores.ConfirmaAntesAlCliente);

        _decisor.Llamadas.Should().ContainSingle();
        _auditoria.Registros.Should().BeEmpty();
        _transaccion.Deshechas.Should().Be(1);
    }

    /// <summary>
    /// La regla solo mira el rechazo vigente del par de ese Tenant TCE y solo al aceptar: con el par confirmado, con un
    /// rechazo ya sustituido por una confirmación o con el rechazo de otro Tenant TCE se acepta; y rechazar el contrato con
    /// el par rechazado sigue llegando a la base.
    /// </summary>
    [Theory]
    [InlineData("Confirmado", true)]
    [InlineData("RechazoRevertido", true)]
    [InlineData("RechazoDeOtroTce", true)]
    [InlineData("Rechazado", false)]
    public async Task Fuera_de_la_regla_n2_la_decision_llega_a_la_base(string par, bool aceptar)
    {
        var ahora = DateTime.UtcNow;
        switch (par)
        {
            case "Confirmado":
                _repositorio.Confirmaciones.Add(ConfirmacionTenantTce.Confirmar(_tenantTce, Guid.NewGuid(), ahora));
                break;
            case "RechazoRevertido":
                var rechazo = ConfirmacionTenantTce.Rechazar(_tenantTce, Guid.NewGuid(), ahora);
                _repositorio.Confirmaciones.AddRange([rechazo, rechazo.CambiarDecision(Guid.NewGuid(), ahora.AddMinutes(1))]);
                break;
            case "RechazoDeOtroTce":
                _repositorio.Confirmaciones.Add(ConfirmacionTenantTce.Rechazar(_otroTce, Guid.NewGuid(), ahora));
                break;
            default:
                _repositorio.Confirmaciones.Add(ConfirmacionTenantTce.Rechazar(_tenantTce, Guid.NewGuid(), ahora));
                break;
        }

        var esperado = aceptar ? ResultadoDecisionContratoTec.Aceptado : ResultadoDecisionContratoTec.Rechazado;
        _decisor.Respuestas[_pendiente.ContratoAccesoId] = esperado;

        var resultado = await Decidir().Handle(new DecidirContratoAccesoTecCommand(
            _pendiente.ContratoAccesoId, aceptar ? DecisionContratoTec.Aceptar : DecisionContratoTec.Rechazar), default);

        resultado.Valor.Should().Be(esperado);
        _decisor.Llamadas.Should().Equal((_pendiente.ContratoAccesoId, aceptar));
        _transaccion.Confirmadas.Should().Be(1);
    }

    // ── Decidir el par ────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("cuenta")]
    [InlineData("propietario")]
    [InlineData("otro par")]
    [InlineData("contrato nuevo")]
    [InlineData("sustitución")]
    [InlineData("revocación")]
    [InlineData("rechazo")]
    public async Task El_aviso_de_Inicio_no_decide_ante_un_cambio_tras_la_ultima_lectura(string cambio)
    {
        var usuario = Admin();
        var visto = (await Avisos(usuario).Handle(new ObtenerAvisosContratoNuevoQuery(), default)).Valor.Single();
        switch (cambio)
        {
            case "cuenta": usuario = Admin(); break;
            case "propietario": visto = visto with { TenantTecId = Guid.NewGuid() }; break;
            case "otro par": visto = visto with { TenantTceId = _otroTce }; break;
            case "contrato nuevo": _lector.Contratos.Add(Contrato(_tenantTce, "PendienteDeConfirmar")); break;
            case "sustitución": _lector.Contratos[1] = _pendiente with { ContratoAccesoId = Guid.NewGuid() }; break;
            case "revocación":
                _repositorio.Revocaciones.Add(RevocacionLecturaTenantTce.Revocar(_tenantTce, Guid.NewGuid(), DateTime.UtcNow));
                break;
            case "rechazo":
                (await Par().Handle(new DecidirTenantTceCommand(_tenantTce, false), default)).EsExitoso.Should().BeTrue();
                break;
        }

        var respuesta = await Par(usuario).Handle(new DecidirTenantTceCommand(_tenantTce, true) { AvisoVisto = visto }, default);

        respuesta.Error.Codigo.Should().Be(DecisionesTenantTecErrores.DecididoALaVez.Codigo);
        _repositorio.Confirmaciones.Should().HaveCount(cambio == "rechazo" ? 1 : 0);
        if (cambio == "rechazo")
            _repositorio.Confirmaciones.Single().Estado.Should().Be(EstadoConfirmacionTenantTce.Rechazado);
        _decisor.Llamadas.Should().BeEmpty();
        _auditoria.Registros.Should().BeEmpty();
    }

    [Theory]
    [InlineData("sin cambios")]
    [InlineData("otro Centro")]
    [InlineData("ya decidido")]
    public async Task Desde_Inicio_solo_se_aceptan_los_pendientes_vistos_y_se_deshace_si_cambian_al_decidir(string caso)
    {
        var usuario = Admin();
        _lector.Contratos.Add(Contrato(_tenantTce, "PendienteDeConfirmar") with { FechaFin = new DateOnly(2026, 1, 2) });
        _lector.Contratos.Add(Contrato(_tenantTce, "PendienteDeConfirmar") with { FechaCierreReal = new DateOnly(2026, 1, 3) });
        var visto = (await Avisos(usuario).Handle(new ObtenerAvisosContratoNuevoQuery(), default)).Valor.Single();
        visto.Contratos.Should().HaveCount(3);
        _lector.Contratos.Reverse();
        _decisor.Respuestas[_pendiente.ContratoAccesoId] = ResultadoDecisionContratoTec.Aceptado;
        _decisor.Respuestas[_otroPendiente.ContratoAccesoId] = caso == "ya decidido"
            ? ResultadoDecisionContratoTec.NadaQueDecidir : ResultadoDecisionContratoTec.Aceptado;
        _decisor.ALaVez = () =>
        {
            var id = _decisor.Llamadas.Last().Contrato;
            var indice = _lector.Contratos.FindIndex(c => c.ContratoAccesoId == id);
            var fila = _lector.Contratos[indice];
            _lector.Contratos[indice] = fila with { Estado = "Activo", CentroId = caso == "otro Centro" ? Guid.NewGuid() : fila.CentroId };
        };

        var respuesta = await Par(usuario).Handle(new DecidirTenantTceCommand(_tenantTce, true) { AvisoVisto = visto }, default);

        if (caso == "sin cambios")
        {
            respuesta.Valor.ContratosAceptados.Should().Be(2);
            _decisor.Llamadas.Select(l => l.Contrato).Should().BeEquivalentTo([_pendiente.ContratoAccesoId, _otroPendiente.ContratoAccesoId]);
            _transaccion.Confirmadas.Should().Be(1);
        }
        else
        {
            respuesta.Error.Codigo.Should().Be(DecisionesTenantTecErrores.DecididoALaVez.Codigo);
            _transaccion.Confirmadas.Should().Be(0);
            _transaccion.Deshechas.Should().Be(1);
        }
    }

    [Fact]
    public async Task Confirmar_el_par_acepta_los_contratos_que_esperan_y_salta_el_que_ya_no_espera()
    {
        _decisor.Respuestas[_pendiente.ContratoAccesoId] = ResultadoDecisionContratoTec.Aceptado;
        _decisor.Respuestas[_otroPendiente.ContratoAccesoId] = ResultadoDecisionContratoTec.NadaQueDecidir;

        var resultado = await Par().Handle(new DecidirTenantTceCommand(_tenantTce, true), default);

        resultado.Valor.Should().Be(new DecisionTenantTceDto(EstadoConfirmacionTenantTce.Confirmado, 1));
        _repositorio.Confirmaciones.Should().ContainSingle().Which.DaLectura.Should().BeTrue();
        _decisor.Llamadas.Select(l => l.Contrato).Should().BeEquivalentTo([_pendiente.ContratoAccesoId, _otroPendiente.ContratoAccesoId],
            "solo los Pendientes de confirmar; el Activo no se toca");
        _decisor.Llamadas.Should().OnlyContain(l => l.Aceptar);
        _auditoria.Registros.Should().ContainSingle().Which.EntidadId.Should().Be(_pendiente.ContratoAccesoId);
    }

    [Fact]
    public async Task Si_la_base_deniega_un_contrato_al_confirmar_el_par_no_queda_nada()
    {
        _decisor.Respuestas[_pendiente.ContratoAccesoId] = ResultadoDecisionContratoTec.DenegadoPorLaBase;

        (await Par().Handle(new DecidirTenantTceCommand(_tenantTce, true), default))
            .Error.Codigo.Should().Be(DecisionesTenantTecErrores.SoloAdministradorConCuentaPropia.Codigo);

        _transaccion.Deshechas.Should().Be(1, "la confirmación del par y los contratos aceptados van juntos o no van");
    }

    [Fact]
    public async Task Rechazar_el_par_no_rechaza_contratos_y_revertirlo_los_acepta()
    {
        (await Par().Handle(new DecidirTenantTceCommand(_tenantTce, false), default)).Valor.Estado
            .Should().Be(EstadoConfirmacionTenantTce.Rechazado);
        _decisor.Llamadas.Should().BeEmpty("el rechazo de un contrato es final y el del par no: no se rechaza ninguno");

        (await Par().Handle(new DecidirTenantTceCommand(_tenantTce, false), default))
            .Error.Codigo.Should().Be(DecisionesTenantTecErrores.YaDecidido.Codigo);

        _decisor.Respuestas[_pendiente.ContratoAccesoId] = ResultadoDecisionContratoTec.Aceptado;
        _decisor.Respuestas[_otroPendiente.ContratoAccesoId] = ResultadoDecisionContratoTec.Aceptado;
        (await Par().Handle(new DecidirTenantTceCommand(_tenantTce, true), default)).Valor
            .Should().Be(new DecisionTenantTceDto(EstadoConfirmacionTenantTce.Confirmado, 2), "el Administrador revierte el rechazo del par");

        _repositorio.Confirmaciones.Should().HaveCount(2);
        _repositorio.Confirmaciones.Count(c => c.EstaVigente).Should().Be(1);
    }

    [Fact]
    public async Task El_par_con_un_Tenant_sin_contratos_o_con_el_propio_no_se_decide()
    {
        (await Par().Handle(new DecidirTenantTceCommand(_otroTce, true), default))
            .Error.Codigo.Should().Be(ConsentimientoLecturaErrores.SinContratoVinculado.Codigo);
        (await Par().Handle(new DecidirTenantTceCommand(_tenantPropio, true), default))
            .Error.Codigo.Should().Be(ConsentimientoLecturaErrores.SinContratoVinculado.Codigo);

        _repositorio.Confirmaciones.Should().BeEmpty();
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Dos_decisiones_del_par_a_la_vez_dejan_pasar_una()
    {
        _unitOfWork.LanzarAlGuardar = new DbUpdateException("carrera", new ExcepcionPostgresFalsa("23505"));

        (await Par().Handle(new DecidirTenantTceCommand(_tenantTce, false), default))
            .Error.Codigo.Should().Be(DecisionesTenantTecErrores.DecididoALaVez.Codigo, "quien pierde la carrera no sabe qué decisión quedó");

        _descarte.VecesDescartado.Should().Be(1);
    }

    // ── Asignar y retirar ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task Asignar_exige_contrato_vinculado_su_Centro_y_un_Trabajador_propio_vivo()
    {
        var ana = NuevoTrabajador(_tenantPropio);
        var ajeno = NuevoTrabajador(Guid.NewGuid());
        var eliminado = NuevoTrabajador(_tenantPropio);
        eliminado.MarcarComoEliminado(Guid.NewGuid());
        var anonimizado = NuevoTrabajador(_tenantPropio);
        anonimizado.Anonimizar(DateTime.UtcNow);

        (await Asignar().Handle(new AsignarTrabajadorContratoAccesoCommand(Guid.NewGuid(), _activo.CentroId, ana.Id), default))
            .Error.Codigo.Should().Be(DecisionesTenantTecErrores.ContratoNoEncontrado.Codigo);
        (await Asignar().Handle(new AsignarTrabajadorContratoAccesoCommand(_activo.ContratoAccesoId, Guid.NewGuid(), ana.Id), default))
            .Error.Codigo.Should().Be(DecisionesTenantTecErrores.CentroNoEsDelContrato.Codigo);
        foreach (var trabajador in new[] { ajeno.Id, eliminado.Id, anonimizado.Id, Guid.NewGuid() })
            (await Asignar().Handle(new AsignarTrabajadorContratoAccesoCommand(_activo.ContratoAccesoId, _activo.CentroId, trabajador), default))
                .Error.Codigo.Should().Be(AutorizacionLecturaAutoridad.TrabajadorNoEncontrado.Codigo);

        _repositorio.Asignaciones.Should().BeEmpty();

        var asignada = await Asignar().Handle(new AsignarTrabajadorContratoAccesoCommand(_activo.ContratoAccesoId, _activo.CentroId, ana.Id), default);
        var fila = _repositorio.Asignaciones.Should().ContainSingle().Subject;
        fila.Id.Should().Be(asignada.Valor);
        (fila.TenantTceId, fila.CentroId, fila.TrabajadorId).Should().Be((_tenantTce, _activo.CentroId, ana.Id));

        (await Asignar().Handle(new AsignarTrabajadorContratoAccesoCommand(_activo.ContratoAccesoId, _activo.CentroId, ana.Id), default))
            .Error.Codigo.Should().Be(DecisionesTenantTecErrores.YaAsignado.Codigo);
    }

    [Fact]
    public async Task Dos_asignaciones_a_la_vez_dejan_pasar_una()
    {
        var ana = NuevoTrabajador(_tenantPropio);
        _unitOfWork.LanzarAlGuardar = new DbUpdateException("carrera", new ExcepcionPostgresFalsa("23505"));

        (await Asignar().Handle(new AsignarTrabajadorContratoAccesoCommand(_activo.ContratoAccesoId, _activo.CentroId, ana.Id), default))
            .Error.Codigo.Should().Be(DecisionesTenantTecErrores.YaAsignado.Codigo);

        _descarte.VecesDescartado.Should().Be(1);
    }

    [Fact]
    public async Task Asignar_en_lote_guarda_todas_en_una_sola_escritura_y_devuelve_sus_Ids_en_orden()
    {
        var ana = NuevoTrabajador(_tenantPropio);
        var luis = NuevoTrabajador(_tenantPropio);

        var resultado = await Lote().Handle(
            new AsignarTrabajadoresContratoAccesoCommand(_activo.ContratoAccesoId, _activo.CentroId, [luis.Id, ana.Id]), default);

        resultado.EsExitoso.Should().BeTrue();
        _unitOfWork.VecesGuardado.Should().Be(1, "todo o nada: una sola escritura para la tanda");
        _repositorio.Asignaciones.Select(a => a.TrabajadorId).Should().Equal(luis.Id, ana.Id);
        resultado.Valor.Should().Equal(_repositorio.Asignaciones.Select(a => a.Id));
        _repositorio.Asignaciones.Should().AllSatisfy(a =>
        {
            (a.TenantTceId, a.ContratoAccesoId, a.CentroId).Should().Be((_tenantTce, _activo.ContratoAccesoId, _activo.CentroId));
            a.Estado.Should().Be(EstadoAsignacionTrabajadorContrato.PendienteDeConfirmar);
        });
    }

    /// <summary>Tablero 2.4, «Error»: la asignación es todo o nada. Un Trabajador que no vale deja la tanda entera sin guardar.</summary>
    [Fact]
    public async Task Asignar_en_lote_con_un_Trabajador_que_no_vale_no_guarda_ninguno()
    {
        var ana = NuevoTrabajador(_tenantPropio);
        var ajeno = NuevoTrabajador(Guid.NewGuid());
        var eliminado = NuevoTrabajador(_tenantPropio);
        eliminado.MarcarComoEliminado(Guid.NewGuid());
        var anonimizado = NuevoTrabajador(_tenantPropio);
        anonimizado.Anonimizar(DateTime.UtcNow);
        var yaAsignado = NuevoTrabajador(_tenantPropio);
        var propio = Contrato(_tenantPropio, "Activo");
        _lector.Contratos.Add(propio);
        var previa = AsignacionTrabajadorContratoAcceso.Asignar(
            _tenantTce, _activo.ContratoAccesoId, _activo.CentroId, yaAsignado.Id, Guid.NewGuid(), DateTime.UtcNow.AddMinutes(-5));
        _repositorio.Asignaciones.Add(previa);

        foreach (var (otro, codigo) in new[]
                 {
                     (ajeno.Id, AutorizacionLecturaAutoridad.TrabajadorNoEncontrado.Codigo),
                     (eliminado.Id, AutorizacionLecturaAutoridad.TrabajadorNoEncontrado.Codigo),
                     (anonimizado.Id, AutorizacionLecturaAutoridad.TrabajadorNoEncontrado.Codigo),
                     (Guid.NewGuid(), AutorizacionLecturaAutoridad.TrabajadorNoEncontrado.Codigo),
                     (yaAsignado.Id, DecisionesTenantTecErrores.YaAsignado.Codigo),
                 })
        {
            (await Lote().Handle(new AsignarTrabajadoresContratoAccesoCommand(_activo.ContratoAccesoId, _activo.CentroId, [ana.Id, otro]), default))
                .Error.Codigo.Should().Be(codigo);
        }

        (await Lote().Handle(new AsignarTrabajadoresContratoAccesoCommand(Guid.NewGuid(), _activo.CentroId, [ana.Id]), default))
            .Error.Codigo.Should().Be(DecisionesTenantTecErrores.ContratoNoEncontrado.Codigo);
        (await Lote().Handle(new AsignarTrabajadoresContratoAccesoCommand(propio.ContratoAccesoId, propio.CentroId, [ana.Id]), default))
            .Error.Codigo.Should().Be(DecisionesTenantTecErrores.ContratoNoEncontrado.Codigo, "un contrato del propio Tenant no se asigna desde aquí");
        (await Lote().Handle(new AsignarTrabajadoresContratoAccesoCommand(_activo.ContratoAccesoId, Guid.NewGuid(), [ana.Id]), default))
            .Error.Codigo.Should().Be(DecisionesTenantTecErrores.CentroNoEsDelContrato.Codigo);

        _repositorio.Asignaciones.Should().ContainSingle().Which.Should().BeSameAs(previa);
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Asignar_en_lote_a_la_vez_que_otra_asignacion_no_guarda_ninguna()
    {
        var ana = NuevoTrabajador(_tenantPropio);
        var luis = NuevoTrabajador(_tenantPropio);
        _unitOfWork.LanzarAlGuardar = new DbUpdateException("carrera", new ExcepcionPostgresFalsa("23505"));

        (await Lote().Handle(new AsignarTrabajadoresContratoAccesoCommand(_activo.ContratoAccesoId, _activo.CentroId, [ana.Id, luis.Id]), default))
            .Error.Codigo.Should().Be(DecisionesTenantTecErrores.YaAsignado.Codigo);

        _descarte.VecesDescartado.Should().Be(1);
    }

    /// <summary>
    /// Hallazgo 2 de Codex en la PR #483: lo que decide se lee después de bloquear. Una baja que se confirma mientras la
    /// asignación espera el bloqueo la ve la relectura, en el lote y en el singular, y no se guarda nada.
    /// </summary>
    [Fact]
    public async Task Los_Trabajadores_se_releen_despues_del_bloqueo_y_una_baja_durante_la_espera_no_deja_asignacion()
    {
        var ana = NuevoTrabajador(_tenantPropio);
        var luis = NuevoTrabajador(_tenantPropio);
        _bloqueo.AlBloquear = () => luis.MarcarComoEliminado(Guid.NewGuid());

        (await Lote().Handle(new AsignarTrabajadoresContratoAccesoCommand(_activo.ContratoAccesoId, _activo.CentroId, [ana.Id, luis.Id]), default))
            .Error.Codigo.Should().Be(AutorizacionLecturaAutoridad.TrabajadorNoEncontrado.Codigo);
        _bloqueo.Pedidos.Should().ContainSingle().Which.Should().Equal(ana.Id, luis.Id);

        var eva = NuevoTrabajador(_tenantPropio);
        _bloqueo.AlBloquear = () => eva.Anonimizar(DateTime.UtcNow);
        (await Asignar().Handle(new AsignarTrabajadorContratoAccesoCommand(_activo.ContratoAccesoId, _activo.CentroId, eva.Id), default))
            .Error.Codigo.Should().Be(AutorizacionLecturaAutoridad.TrabajadorNoEncontrado.Codigo);
        _bloqueo.Pedidos.Last().Should().Equal(eva.Id);

        _repositorio.Asignaciones.Should().BeEmpty();
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    /// <summary>Y una asignación que se confirma durante la espera la ve la relectura: YaAsignado, sin intentar guardar.</summary>
    [Fact]
    public async Task Una_asignacion_confirmada_durante_la_espera_del_bloqueo_se_ve_al_releer()
    {
        var ana = NuevoTrabajador(_tenantPropio);
        _bloqueo.AlBloquear = () => Asignada(ana.Id, _tenantPropio);

        (await Lote().Handle(new AsignarTrabajadoresContratoAccesoCommand(_activo.ContratoAccesoId, _activo.CentroId, [ana.Id]), default))
            .Error.Codigo.Should().Be(DecisionesTenantTecErrores.YaAsignado.Codigo);
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Theory]
    [InlineData(false, "límite de Trabajadores de tu empresa")]
    [InlineData(true, "límite de Trabajadores de esa subcontratista")]
    public async Task Con_un_limite_de_Trabajadores_superado_no_se_asigna_ni_en_lote_ni_en_singular(bool deSubcontratista, string texto)
    {
        var ana = NuevoTrabajador(_tenantPropio);
        _lector.Superados = [new LimiteTrabajadoresSuperado(deSubcontratista)];

        var lote = await Lote().Handle(new AsignarTrabajadoresContratoAccesoCommand(_activo.ContratoAccesoId, _activo.CentroId, [ana.Id]), default);
        var singular = await Asignar().Handle(new AsignarTrabajadorContratoAccesoCommand(_activo.ContratoAccesoId, _activo.CentroId, ana.Id), default);

        foreach (var error in new[] { lote.Error, singular.Error })
        {
            error.Codigo.Should().Be(deSubcontratista
                ? "DecisionesTenantTec.LimiteDeSubcontratistaAlcanzado" : "DecisionesTenantTec.LimiteAlcanzado");
            error.Mensaje.Should().Contain(texto);
        }
        _lector.LimitesPedidos.Should().HaveCount(2).And.OnlyContain(p => p.SequenceEqual(new[] { ana.Id }));
        _repositorio.Asignaciones.Should().BeEmpty();
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    /// <summary>
    /// Hallazgo 1 de Codex en la PR #483: el vínculo del contrato no basta para asignar. Si la base no lo da por asignable
    /// (Participación retirada o anulada, contrato terminal), ni el lote ni el singular bloquean ni guardan nada.
    /// </summary>
    [Fact]
    public async Task Un_contrato_vinculado_que_no_admite_asignaciones_no_se_asigna_ni_en_lote_ni_en_singular()
    {
        var ana = NuevoTrabajador(_tenantPropio);
        _lector.Asignables = [];

        (await Lote().Handle(new AsignarTrabajadoresContratoAccesoCommand(_activo.ContratoAccesoId, _activo.CentroId, [ana.Id]), default))
            .Error.Codigo.Should().Be(DecisionesTenantTecErrores.ContratoNoAdmiteAsignaciones.Codigo);
        (await Asignar().Handle(new AsignarTrabajadorContratoAccesoCommand(_activo.ContratoAccesoId, _activo.CentroId, ana.Id), default))
            .Error.Codigo.Should().Be(DecisionesTenantTecErrores.ContratoNoAdmiteAsignaciones.Codigo);

        _repositorio.Asignaciones.Should().BeEmpty();
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public void El_lote_exige_al_menos_un_Trabajador_sin_repetir_y_con_tope()
    {
        var validador = new AsignarTrabajadoresContratoAccesoCommandValidator();
        var id = Guid.NewGuid();

        validador.Validate(Comando([])).IsValid.Should().BeFalse();
        validador.Validate(Comando(null!)).IsValid.Should().BeFalse("una lista nula se rechaza sin llegar a contarla");
        validador.Validate(Comando([id, id])).IsValid.Should().BeFalse();
        validador.Validate(Comando([Guid.Empty])).IsValid.Should().BeFalse();
        validador.Validate(Comando(Enumerable.Range(0, AsignarTrabajadoresContratoAccesoCommandValidator.MaximoPorPeticion + 1)
            .Select(_ => Guid.NewGuid()).ToList())).IsValid.Should().BeFalse();
        validador.Validate(Comando([id])).IsValid.Should().BeTrue();

        static AsignarTrabajadoresContratoAccesoCommand Comando(IReadOnlyList<Guid> ids) => new(Guid.NewGuid(), Guid.NewGuid(), ids);
    }

    [Fact]
    public async Task Retirar_una_asignacion_una_vez_y_la_inexistente_responde_lo_mismo_que_la_ajena()
    {
        var asignacion = AsignacionTrabajadorContratoAcceso.Asignar(
            _tenantTce, _activo.ContratoAccesoId, _activo.CentroId, Guid.NewGuid(), Guid.NewGuid(), DateTime.UtcNow.AddMinutes(-5));
        _repositorio.Asignaciones.Add(asignacion);

        (await Retirar().Handle(
            new RetirarTrabajadorContratoAccesoCommand(Guid.NewGuid(), EstadoAsignacionTrabajadorContrato.PendienteDeConfirmar), default))
            .Error.Codigo.Should().Be(DecisionesTenantTecErrores.AsignacionNoEncontrada.Codigo);
        (await Retirar().Handle(
            new RetirarTrabajadorContratoAccesoCommand(asignacion.Id,
                EstadoAsignacionTrabajadorContrato.PendienteDeConfirmar), default)).EsExitoso.Should().BeTrue();
        asignacion.EstaVigente.Should().BeFalse();
        (await Retirar().Handle(
            new RetirarTrabajadorContratoAccesoCommand(asignacion.Id, EstadoAsignacionTrabajadorContrato.PendienteDeConfirmar), default))
            .Error.Codigo.Should().Be(DecisionesTenantTecErrores.YaRetirada.Codigo);
    }

    [Fact]
    public async Task Retirar_toma_el_cerrojo_de_la_pareja_dentro_de_la_transaccion_y_antes_de_retirar()
    {
        var trabajador = Guid.NewGuid();
        var asignacion = AsignacionTrabajadorContratoAcceso.Asignar(
            _tenantTce, _activo.ContratoAccesoId, _activo.CentroId, trabajador, Guid.NewGuid(), DateTime.UtcNow.AddMinutes(-5));
        _repositorio.Asignaciones.Add(asignacion);
        _repositorio.EnTransaccion = () => _transaccion.Ejecutadas > _transaccion.Confirmadas + _transaccion.Deshechas;

        (await Retirar().Handle(
            new RetirarTrabajadorContratoAccesoCommand(asignacion.Id,
                EstadoAsignacionTrabajadorContrato.PendienteDeConfirmar), default)).EsExitoso.Should().BeTrue();

        // La emisión de la credencial toma el mismo cerrojo compartido: sin él, podría guardarse con la asignación ya retirada.
        _repositorio.Bloqueos.Should().Equal([(_activo.ContratoAccesoId, trabajador, false, true)]);
        _transaccion.Confirmadas.Should().Be(1);
    }

    [Theory]
    [InlineData(EstadoAsignacionTrabajadorContrato.PendienteDeConfirmar, EstadoAsignacionTrabajadorContrato.Confirmada)]
    [InlineData(EstadoAsignacionTrabajadorContrato.PendienteDeConfirmar, EstadoAsignacionTrabajadorContrato.Rechazada)]
    [InlineData(EstadoAsignacionTrabajadorContrato.Confirmada, EstadoAsignacionTrabajadorContrato.Rechazada)]
    public async Task Retirar_descarta_la_confirmacion_anterior_a_una_decision_concurrente(
        EstadoAsignacionTrabajadorContrato visto, EstadoAsignacionTrabajadorContrato actual)
    {
        var fila = Asignada(Guid.NewGuid(), _tenantPropio);
        ConEstado(fila, visto);
        _repositorio.AlReleer = a => ConEstado(a, actual);

        var resultado = await Retirar().Handle(new RetirarTrabajadorContratoAccesoCommand(fila.Id, visto), default);

        resultado.Error.Should().Be(RetirarTrabajadorContratoAccesoCommand.EstadoCambiado);
        fila.Estado.Should().Be(actual);
        fila.EstaVigente.Should().BeTrue();
        _unitOfWork.VecesGuardado.Should().Be(0);
        _transaccion.Deshechas.Should().Be(1);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task La_relectura_distingue_la_retirada_previa_de_la_fila_que_ya_no_se_encuentra(bool retirada)
    {
        var fila = Asignada(Guid.NewGuid(), _tenantPropio);
        _repositorio.AlReleer = a =>
        {
            if (retirada)
                a.Retirar(Guid.NewGuid(), DateTime.UtcNow);
            else
                _repositorio.Asignaciones.Remove(a);
        };

        var comando = new RetirarTrabajadorContratoAccesoCommand(fila.Id, fila.Estado);
        var resultado = await Retirar().Handle(comando, default);

        resultado.Error.Should().Be(retirada
            ? DecisionesTenantTecErrores.YaRetirada
            : DecisionesTenantTecErrores.AsignacionNoEncontrada);
        _unitOfWork.VecesGuardado.Should().Be(0);
        _transaccion.Deshechas.Should().Be(1);
    }

    [Fact]
    public async Task Retirar_sin_asignacion_vigente_no_toma_el_cerrojo()
    {
        (await Retirar().Handle(
            new RetirarTrabajadorContratoAccesoCommand(Guid.NewGuid(), EstadoAsignacionTrabajadorContrato.PendienteDeConfirmar), default))
            .Error.Codigo.Should().Be(DecisionesTenantTecErrores.AsignacionNoEncontrada.Codigo);

        _repositorio.Bloqueos.Should().BeEmpty();
    }

    [Fact]
    public async Task Dos_retiradas_a_la_vez_dejan_pasar_una()
    {
        var asignacion = AsignacionTrabajadorContratoAcceso.Asignar(
            _tenantTce, _activo.ContratoAccesoId, _activo.CentroId, Guid.NewGuid(), Guid.NewGuid(), DateTime.UtcNow.AddMinutes(-5));
        _repositorio.Asignaciones.Add(asignacion);
        _unitOfWork.LanzarAlGuardar = new DbUpdateException("carrera", new ExcepcionPostgresFalsa("23514"));

        (await Retirar().Handle(
            new RetirarTrabajadorContratoAccesoCommand(asignacion.Id, EstadoAsignacionTrabajadorContrato.PendienteDeConfirmar), default))
            .Error.Codigo.Should().Be(DecisionesTenantTecErrores.YaRetirada.Codigo, "el disparador no deja retirar dos veces");

        _descarte.VecesDescartado.Should().Be(1);
    }

    // ── Aviso de contrato nuevo ───────────────────────────────────────────────────────

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task El_primer_contrato_activo_avisa_hasta_confirmar_o_rechazar_el_par(bool confirmar)
    {
        _lector.Contratos.Clear();
        _lector.Contratos.Add(_activo);

        var aviso = (await Avisos().Handle(new ObtenerAvisosContratoNuevoQuery(), default)).Valor.Should().ContainSingle().Subject;
        aviso.TenantTceId.Should().Be(_tenantTce);
        aviso.TienePendientes.Should().BeFalse();
        aviso.Contratos.Should().ContainSingle().Which.ContratoAccesoId.Should().Be(_activo.ContratoAccesoId);

        (await Par().Handle(new DecidirTenantTceCommand(_tenantTce, confirmar), default)).EsExitoso.Should().BeTrue();
        _decisor.Llamadas.Should().BeEmpty("el contrato ya estaba activo");
        SinAvisos(await Avisos().Handle(new ObtenerAvisosContratoNuevoQuery(), default));
    }

    [Fact]
    public async Task El_aviso_no_ofrece_un_contrato_con_el_Centro_de_baja()
    {
        _lector.Contratos.Clear();
        _lector.Contratos.AddRange([_activo, _pendiente with { CentroEliminado = true }]);

        var aviso = (await Avisos().Handle(new ObtenerAvisosContratoNuevoQuery(), default)).Valor.Should().ContainSingle().Subject;

        aviso.Contratos.Should().ContainSingle().Which.ContratoAccesoId.Should().Be(_activo.ContratoAccesoId);
        aviso.TienePendientes.Should().BeFalse();
    }

    [Fact]
    public async Task El_aviso_agrupa_los_contratos_activos_y_pendientes_del_par_y_se_va_al_confirmarlo()
    {
        var aviso = (await Avisos().Handle(new ObtenerAvisosContratoNuevoQuery(), default)).Valor.Should().ContainSingle().Subject;
        aviso.TenantTceId.Should().Be(_tenantTce);
        aviso.Nombre.Should().Be("Cliente S.A.");
        aviso.TienePendientes.Should().BeTrue();
        aviso.Contratos.Select(c => c.ContratoAccesoId).Should().BeEquivalentTo(
            [_activo.ContratoAccesoId, _pendiente.ContratoAccesoId, _otroPendiente.ContratoAccesoId]);
        aviso.Contratos.Where(c => c.PendienteDeConfirmar).Select(c => c.ContratoAccesoId).Should().BeEquivalentTo(
            [_pendiente.ContratoAccesoId, _otroPendiente.ContratoAccesoId]);

        _decisor.Respuestas[_pendiente.ContratoAccesoId] = ResultadoDecisionContratoTec.Aceptado;
        _decisor.Respuestas[_otroPendiente.ContratoAccesoId] = ResultadoDecisionContratoTec.Aceptado;
        (await Par().Handle(new DecidirTenantTceCommand(_tenantTce, true), default)).EsExitoso.Should().BeTrue();

        (await Avisos().Handle(new ObtenerAvisosContratoNuevoQuery(), default)).Valor.Should().BeEmpty("el par ya está decidido");
    }

    [Fact]
    public async Task Rechazar_el_par_desde_el_aviso_no_rechaza_ningun_contrato_y_el_aviso_no_vuelve()
    {
        (await Par().Handle(new DecidirTenantTceCommand(_tenantTce, false), default)).EsExitoso.Should().BeTrue();

        _decisor.Llamadas.Should().BeEmpty("el rechazo de un contrato es final y el del par no: el aviso no rechaza contratos");
        (await Avisos().Handle(new ObtenerAvisosContratoNuevoQuery(), default)).Valor.Should().BeEmpty("un par decidido no vuelve a avisar");
    }

    [Theory]
    [InlineData("Activo")]
    [InlineData("PendienteDeConfirmar")]
    public async Task El_ultimo_dia_avisa_hasta_la_medianoche_de_Madrid_aunque_en_UTC_siga_siendo_el_mismo_dia(string estado)
    {
        var fin = new DateOnly(2026, 7, 31);
        var medianoche = new DateTimeOffset(2026, 7, 31, 22, 0, 0, TimeSpan.Zero);
        _lector.Contratos.Clear();
        _lector.Contratos.Add(Contrato(_tenantTce, estado) with { FechaFin = fin });

        var antes = Avisos(reloj: new RelojFijo(medianoche.AddMinutes(-1)));
        (await antes.Handle(new ObtenerAvisosContratoNuevoQuery(), default)).Valor.Should().ContainSingle();

        var despues = Avisos(reloj: new RelojFijo(medianoche));
        SinAvisos(await despues.Handle(new ObtenerAvisosContratoNuevoQuery(), default));
    }

    [Fact]
    public async Task Los_pendientes_vencidos_o_con_cierre_real_no_abren_el_dialogo_del_par_con_un_activo()
    {
        var ayer = new DateOnly(2026, 7, 31);
        _lector.Contratos.Clear();
        _lector.Contratos.AddRange([
            _activo, _pendiente with { FechaFin = ayer }, _otroPendiente with { FechaCierreReal = ayer },
        ]);

        var consulta = Avisos(reloj: new RelojFijo(new DateTimeOffset(2026, 8, 1, 12, 0, 0, TimeSpan.Zero)));
        var aviso = (await consulta.Handle(new ObtenerAvisosContratoNuevoQuery(), default)).Valor.Should().ContainSingle().Subject;
        aviso.Contratos.Should().ContainSingle().Which.ContratoAccesoId.Should().Be(_activo.ContratoAccesoId);
        aviso.TienePendientes.Should().BeFalse();
    }

    [Fact]
    public async Task La_revocacion_sin_decision_solo_silencia_su_par_hasta_restablecer_la_lectura()
    {
        _lector.Contratos.Add(Contrato(_otroTce, "Activo"));
        var revocacion = RevocacionLecturaTenantTce.Revocar(_otroTce, Guid.NewGuid(), DateTime.UtcNow.AddMinutes(-5));
        _repositorio.Revocaciones.Add(revocacion);

        var antes = await Avisos().Handle(new ObtenerAvisosContratoNuevoQuery(), default);
        antes.Valor.Should().ContainSingle().Which.TenantTceId.Should().Be(_tenantTce);

        revocacion.Restablecer(Guid.NewGuid(), DateTime.UtcNow);
        var despues = await Avisos().Handle(new ObtenerAvisosContratoNuevoQuery(), default);
        despues.Valor.Select(a => a.TenantTceId).Should().BeEquivalentTo([_tenantTce, _otroTce]);
    }

    [Fact]
    public async Task No_avisan_los_contratos_cerrados_suspendidos_rechazados_cancelados_o_del_propio_Tenant()
    {
        _lector.Contratos.Clear();
        _lector.Contratos.AddRange([
            _activo with { FechaCierreReal = _activo.FechaInicio },
            Contrato(_tenantTce, "Finalizado"), Contrato(_tenantTce, "Suspendido"),
            Contrato(_tenantTce, "Rechazado"), Contrato(_tenantTce, "Cancelado"),
            Contrato(_tenantPropio, "PendienteDeConfirmar"), Contrato(_tenantPropio, "Activo"),
        ]);

        SinAvisos(await Avisos().Handle(new ObtenerAvisosContratoNuevoQuery(), default));
    }

    [Fact]
    public async Task Cada_Tenant_TCE_sin_decidir_tiene_su_aviso_y_el_ya_decidido_no()
    {
        var pendienteDeOtro = Contrato(_otroTce, "PendienteDeConfirmar");
        _lector.Contratos.Add(pendienteDeOtro);
        _repositorio.Confirmaciones.Add(ConfirmacionTenantTce.Confirmar(_tenantTce, Guid.NewGuid(), DateTime.UtcNow.AddDays(-1)));

        var aviso = (await Avisos().Handle(new ObtenerAvisosContratoNuevoQuery(), default)).Valor.Should().ContainSingle().Subject;
        aviso.TenantTceId.Should().Be(_otroTce);
        aviso.Contratos.Select(c => c.ContratoAccesoId).Should().Equal([pendienteDeOtro.ContratoAccesoId]);
    }

    /// <summary>
    /// B9-2: quien no puede responder el aviso no lo recibe, y tampoco se leen los contratos vinculados. El Administrador de
    /// un Operador CAE externo (o de otro Tenant TEC) tiene rol efectivo Administrador, con encargo pleno incluido, pero su
    /// cuenta es de otro Tenant.
    /// </summary>
    [Fact]
    public async Task El_Administrador_con_cuenta_de_otro_Tenant_no_recibe_el_aviso()
    {
        var tenantDelOperador = Guid.NewGuid();
        var id = Guid.NewGuid();
        _cuentas.Con(id, tenantDelOperador);
        var operador = new UsuarioConPapel(id, Administrador, PapelActivo.TenantDeOrigen, tenantDelOperador);

        SinAvisos(await Avisos(operador).Handle(new ObtenerAvisosContratoNuevoQuery(), default));

        _cuentas.Consultas.Should().Be(0, "la sesión de otro Tenant se niega antes de consultar la cuenta");
        _lector.Llamadas.Should().Be(0);
    }

    [Theory]
    [InlineData("GestorCae")]
    [InlineData("Consulta")]
    [InlineData(null)]
    public async Task Quien_no_es_Administrador_del_Tenant_TEC_no_recibe_el_aviso(string? rol)
    {
        var usuario = new UsuarioConPapel(Guid.NewGuid(), rol, PapelActivo.TenantDeOrigen, _tenantPropio);

        SinAvisos(await Avisos(usuario).Handle(new ObtenerAvisosContratoNuevoQuery(), default));
        _lector.Llamadas.Should().Be(0);
    }

    [Fact]
    public async Task Sin_ParticipanteTec_con_Sesion_Privilegiada_o_bajo_impersonacion_no_hay_aviso()
    {
        // La puerta de capacidad es la única denegación que sale como fallo (HandlersInboundDeniegaSinCapacidadTests).
        (await Avisos(puerta: new PuertaQueNiega()).Handle(new ObtenerAvisosContratoNuevoQuery(), default)).Error.Codigo.Should().Be(AutorizacionInboundErrores.SinCapacidad.Codigo);

        var actor = new ActorFijo(new ActorAuditoria(Guid.NewGuid(), Guid.NewGuid(), TipoViaAcceso.Normal, null));
        SinAvisos(await Avisos(actor: actor).Handle(new ObtenerAvisosContratoNuevoQuery(), default));

        _sesion = new SesionFija(obtener: null, revalidar: SesionActiva(usuarioSimuladoId: null));
        SinAvisos(await Avisos().Handle(new ObtenerAvisosContratoNuevoQuery(), default));

        _lector.Llamadas.Should().Be(0);
    }

    [Fact]
    public void Solo_las_denegaciones_de_quien_no_decide_el_par_se_responden_como_lista_vacia()
    {
        // Las tres denegaciones de AutoridadDecisionTenantTec que no son la puerta de capacidad; un código nuevo se propaga
        // como fallo hasta que alguien decida añadirlo aquí.
        ObtenerAvisosContratoNuevoQueryHandler.NoDecideElPar.Should().BeEquivalentTo(
        [
            DecisionesTenantTecErrores.SinActuarEnNombreDeOtro.Codigo,
            AutorizacionLecturaAutoridad.SoloAdministrador.Codigo,
            DecisionesTenantTecErrores.SoloAdministradorConCuentaPropia.Codigo,
        ]);
        ObtenerAvisosContratoNuevoQueryHandler.NoDecideElPar.Should().NotContain(AutorizacionInboundErrores.SinCapacidad.Codigo);
    }

    /// <summary>
    /// Quien no decide el par no tiene nada que confirmar: lista vacía con éxito, no un fallo que LoggingBehavior registraría
    /// en cada carga de Requerimientos.
    /// </summary>
    private static void SinAvisos(Result<IReadOnlyList<AvisoContratoNuevoDto>> resultado)
    {
        resultado.EsExitoso.Should().BeTrue("una denegación de la autoridad no es un fallo de la lectura");
        resultado.Valor.Should().BeEmpty();
    }

    /// <summary>
    /// Con encargo no pleno, la Query (área AutorizacionesLectura) está excluida del encargo: como responde un Result,
    /// <see cref="ExclusionesDelEncargoBehavior{TRequest,TResponse}"/> devuelve el fallo en vez de lanzar, y no llega a leer.
    /// Con encargo pleno pasa al handler, que la sigue negando a quien no tiene cuenta Administrador del propio Tenant TEC.
    /// </summary>
    [Fact]
    public async Task Por_el_pipeline_con_encargo_no_pleno_la_Query_responde_el_fallo_sin_lanzar_ni_leer()
    {
        var encargo = Guid.NewGuid();
        var handler = Avisos();
        var noPleno = new ExclusionesDelEncargoBehavior<ObtenerAvisosContratoNuevoQuery, Result<IReadOnlyList<AvisoContratoNuevoDto>>>(
            new EncargoFijo(encargo, pleno: false));

        var respuesta = await noPleno.Handle(
            new ObtenerAvisosContratoNuevoQuery(), ct => handler.Handle(new ObtenerAvisosContratoNuevoQuery(), ct), CancellationToken.None);

        respuesta.Error.Codigo.Should().Be(ErroresEncargoAdministracion.ActoExcluido.Codigo);
        _lector.Llamadas.Should().Be(0);

        var pleno = new ExclusionesDelEncargoBehavior<ObtenerAvisosContratoNuevoQuery, Result<IReadOnlyList<AvisoContratoNuevoDto>>>(
            new EncargoFijo(encargo, pleno: true));
        (await pleno.Handle(new ObtenerAvisosContratoNuevoQuery(), ct => handler.Handle(new ObtenerAvisosContratoNuevoQuery(), ct), CancellationToken.None))
            .Valor.Should().ContainSingle("con encargo pleno pasa al handler, y aquí quien pide es Administrador con cuenta propia");
    }

    private sealed class EncargoFijo(Guid encargo, bool pleno) : IEncargoDeAdministracionActual
    {
        public Task<Guid?> EncargoQueElevaAsync() => Task.FromResult<Guid?>(encargo);

        public Guid? EncargoDeLaUltimaResolucion(Guid asignacionOperacionId) => encargo;

        public Task<Guid?> EncargoPlenoAsync() => Task.FromResult<Guid?>(pleno ? encargo : null);

        public bool EncargoPlenoDeLaUltimaResolucion(Guid asignacionOperacionId) => pleno;
    }

    // ── Detalle del contrato (partida 1) ──────────────────────────────────────────────

    [Theory]
    [InlineData(false, Administrador)]
    [InlineData(true, "GestorCae")]
    [InlineData(true, null)]
    public async Task El_detalle_del_contrato_sin_ParticipanteTec_o_sin_rol_Administrador_es_null_sin_leer_contratos(bool puerta, string? rol)
    {
        var usuario = new UsuarioConPapel(Guid.NewGuid(), rol, PapelActivo.TenantDeOrigen, _tenantPropio);

        (await Detalle(usuario, puerta ? new PuertaQuePermite() : new PuertaQueNiega())
                .Handle(new(_activo.ContratoAccesoId), default))
            .Should().BeNull();

        _lector.Llamadas.Should().Be(0);
    }

    [Fact]
    public async Task El_detalle_de_un_contrato_no_vinculado_o_del_propio_Tenant_es_null()
    {
        var propio = Contrato(_tenantPropio, "Activo");
        _lector.Contratos.Add(propio);

        (await Detalle().Handle(new(Guid.NewGuid()), default)).Should().BeNull();
        (await Detalle().Handle(new(propio.ContratoAccesoId), default)).Should().BeNull();
    }

    [Fact]
    public async Task Solo_el_cotejo_explicito_de_una_asignacion_propia_vigente_entrega_la_identidad()
    {
        var fila = Asignada(NuevoTrabajador(_tenantPropio).Id, _tenantPropio);
        var consulta = new ObtenerAsignacionesContratoTecQuery(_activo.ContratoAccesoId);
        (await Detalle().Handle(consulta, default))!.Cotejo.Should().BeNull();
        var cotejo = consulta with { AsignacionParaCotejoId = fila.Id };
        var detalle = (await Detalle().Handle(cotejo, default))!;
        detalle.Cotejo!.Documento.Should().Be("60005301A");
        detalle.Asignaciones.Single().Documento.Should().Be("****301A");
        detalle.Trabajadores.Single().Documento.Should().Be("****301A");

        var id = Guid.NewGuid();
        _cuentas.Con(id, Guid.NewGuid());
        var externo = new UsuarioConPapel(id, Administrador, PapelActivo.TenantDeOrigen, _tenantPropio);
        (await Detalle(externo).Handle(cotejo, default))!.Cotejo.Should().BeNull();
        fila.Retirar(Guid.NewGuid(), DateTime.UtcNow);
        (await Detalle().Handle(cotejo, default))!.Cotejo.Should().BeNull();
    }

    [Fact]
    public async Task El_detalle_lista_solo_las_asignaciones_vigentes_propias_y_marca_los_Trabajadores_ya_asignados()
    {
        var ana = NuevoTrabajador(_tenantPropio);
        var luis = NuevoTrabajador(_tenantPropio);
        var eva = NuevoTrabajador(_tenantPropio);
        var eliminado = NuevoTrabajador(_tenantPropio);
        eliminado.MarcarComoEliminado(Guid.NewGuid());
        NuevoTrabajador(_tenantPropio).Anonimizar(DateTime.UtcNow);
        NuevoTrabajador(Guid.NewGuid());

        var confirmada = Asignada(ana.Id, _tenantPropio);
        ConEstado(confirmada, EstadoAsignacionTrabajadorContrato.Confirmada);
        var pendiente = Asignada(luis.Id, _tenantPropio);
        var retirada = Asignada(eva.Id, _tenantPropio, asignadaEnUtc: DateTime.UtcNow.AddMinutes(-30));
        retirada.Retirar(Guid.NewGuid(), DateTime.UtcNow);
        Asignada(eva.Id, Guid.NewGuid());
        var rechazada = Asignada(eva.Id, _tenantPropio, asignadaEnUtc: DateTime.UtcNow.AddMinutes(-20));
        ConEstado(rechazada, EstadoAsignacionTrabajadorContrato.Rechazada);

        var detalle = (await Detalle().Handle(new(_activo.ContratoAccesoId), default))!;

        (detalle.ContratoAccesoId, detalle.CentroId, detalle.NombreTce, detalle.Estado)
            .Should().Be((_activo.ContratoAccesoId, _activo.CentroId, "Cliente S.A.", "Activo"));
        detalle.Asignaciones.Select(a => (a.AsignacionId, a.Confirmada))
            .Should().Equal((confirmada.Id, true), (pendiente.Id, false), (rechazada.Id, false));
        detalle.Asignaciones.Select(a => a.Rechazada).Should().Equal(false, false, true);
        detalle.Asignaciones.Should().AllSatisfy(a => a.Documento.Should().Be("****301A"));
        detalle.Trabajadores.Should().AllSatisfy(t => t.Documento.Should().Be("****301A"));
        detalle.Trabajadores.Select(t => (t.TrabajadorId, t.YaAsignado))
            .Should().BeEquivalentTo([(ana.Id, true), (luis.Id, true), (eva.Id, false)],
                "ni el eliminado, ni el anonimizado, ni el de otro Tenant se pueden elegir, y Eva solo tiene asignaciones retiradas, rechazadas o ajenas");
    }

    [Fact]
    public async Task El_detalle_comunica_el_rechazo_con_su_dia_peninsular()
    {
        var ana = NuevoTrabajador(_tenantPropio);
        var rechazada = Asignada(ana.Id, _tenantPropio);
        ConEstado(rechazada, EstadoAsignacionTrabajadorContrato.Rechazada);
        // 23:30 UTC del día 5 es ya el día 6 en la península.
        DecididaEn(rechazada, new DateTime(2026, 12, 5, 23, 30, 0, DateTimeKind.Utc));

        var detalle = (await Detalle().Handle(new(_activo.ContratoAccesoId), default))!;

        var fila = detalle.Asignaciones.Should().ContainSingle().Which;
        (fila.Rechazada, fila.RechazadaEl, fila.Confirmada).Should().Be((true, new DateOnly(2026, 12, 6), false));
        detalle.Trabajadores.Should().ContainSingle().Which.YaAsignado.Should().BeFalse("tras un rechazo se puede volver a asignar");
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    public async Task El_cierre_entre_lecturas_no_resucita_el_rechazo_ni_mezcla_el_estado_del_contrato(int dias)
    {
        var ahora = new DateTimeOffset(2026, 12, 14, 12, 0, 0, TimeSpan.Zero);
        using var reloj = DiaDeNegocio.FijarRelojEnEsteFlujo(new RelojFijo(ahora));
        var ana = NuevoTrabajador(_tenantPropio);
        var anterior = Asignada(ana.Id, _tenantPropio, asignadaEnUtc: ahora.UtcDateTime.AddDays(-4));
        ConEstado(anterior, EstadoAsignacionTrabajadorContrato.Rechazada);
        var posterior = Asignada(ana.Id, _tenantPropio, asignadaEnUtc: ahora.UtcDateTime.AddDays(-3));
        ConEstado(posterior, EstadoAsignacionTrabajadorContrato.Confirmada);
        var cierre = DiaDeNegocio.Hoy().AddDays(dias);
        _lector.TrasPrimeraLectura = () =>
        {
            _lector.Contratos[0] = _activo with { FechaCierreReal = cierre, Estado = "Finalizado" };
            _lector.Asignables = [];
            typeof(AsignacionTrabajadorContratoAcceso).GetProperty(nameof(AsignacionTrabajadorContratoAcceso.FinPorCierre))!
                .SetValue(posterior, cierre);
        };

        var consulta = new ObtenerAsignacionesContratoTecQuery(_activo.ContratoAccesoId);
        var handler = Detalle();
        var durante = await handler.Handle(consulta, default);
        var despues = await handler.Handle(consulta, default);

        Guid[] esperadas = dias == 0 ? [posterior.Id] : [];
        foreach (var detalle in new[] { durante, despues })
        {
            detalle.Should().NotBeNull();
            detalle!.Asignaciones.Select(a => a.AsignacionId).Should().Equal(esperadas);
            detalle.Estado.Should().Be("Finalizado");
            detalle.PuedeAsignar.Should().BeFalse();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task El_detalle_no_resucita_un_rechazo_superado_por_una_asignacion_posterior(bool posteriorRetirada)
    {
        var ana = NuevoTrabajador(_tenantPropio);
        var rechazada = Asignada(ana.Id, _tenantPropio, asignadaEnUtc: DateTime.UtcNow.AddMinutes(-30));
        ConEstado(rechazada, EstadoAsignacionTrabajadorContrato.Rechazada);
        var posterior = Asignada(ana.Id, _tenantPropio, asignadaEnUtc: DateTime.UtcNow.AddMinutes(-10));
        if (posteriorRetirada)
            posterior.Retirar(Guid.NewGuid(), DateTime.UtcNow);

        var detalle = (await Detalle().Handle(new(_activo.ContratoAccesoId), default))!;

        Guid[] esperadas = posteriorRetirada ? [] : [posterior.Id];
        detalle.Asignaciones.Select(a => a.AsignacionId).Should().Equal(esperadas);
        detalle.Asignaciones.Should().NotContain(a => a.Rechazada);
    }

    [Theory]
    [InlineData(7, false, false)]
    [InlineData(7, true, false)]
    [InlineData(3, false, true)]
    [InlineData(3, true, true)]
    [InlineData(5, false, true)]
    [InlineData(5, true, true)]
    public async Task Con_la_misma_fecha_de_asignacion_manda_el_ultimo_hecho_registrado(
        int minutosHastaLaRetirada, bool retiradaPrimero, bool sigueElRechazo)
    {
        var ana = NuevoTrabajador(_tenantPropio);
        var instante = DateTime.UtcNow.AddMinutes(-10);
        var primera = Asignada(ana.Id, _tenantPropio, asignadaEnUtc: instante);
        var segunda = Asignada(ana.Id, _tenantPropio, asignadaEnUtc: instante);
        var (retirada, rechazada) = retiradaPrimero ? (primera, segunda) : (segunda, primera);
        ConEstado(rechazada, EstadoAsignacionTrabajadorContrato.Rechazada);
        DecididaEn(rechazada, instante.AddMinutes(5));
        ConEstado(retirada, EstadoAsignacionTrabajadorContrato.Confirmada);
        DecididaEn(retirada, instante.AddMinutes(1));
        retirada.Retirar(Guid.NewGuid(), instante.AddMinutes(minutosHastaLaRetirada));

        var detalle = (await Detalle().Handle(new(_activo.ContratoAccesoId), default))!;

        Guid[] esperadas = sigueElRechazo ? [rechazada.Id] : [];
        detalle.Asignaciones.Select(a => a.AsignacionId).Should().Equal(esperadas);
    }

    [Fact]
    public async Task El_detalle_identifica_la_Empresa_empleadora_tambien_si_es_una_subcontrata()
    {
        var propia = new CaeManager.Domain.Empresas.Empresa("Montajes Norte S.L.", "B10380194");
        var subcontrata = CaeManager.Domain.Empresas.Empresa.CrearComoContraparte("Montajes Sur S.L.", "B10380202");
        var ana = NuevoTrabajador(_tenantPropio, Trabajador.DeEmpresa(propia.Id, "Ana", "Alba", "60005301A"));
        var luis = NuevoTrabajador(_tenantPropio, Trabajador.DeSubcontrata(subcontrata.Id, "Luis", "Breña", "X1234567L"));
        Asignada(ana.Id, _tenantPropio);
        Asignada(luis.Id, _tenantPropio);

        var detalle = (await Detalle(empresas: new ConEmpresas(propia, subcontrata)).Handle(new(_activo.ContratoAccesoId), default))!;

        detalle.Asignaciones.Select(a => (a.TrabajadorId, a.Empresa))
            .Should().Equal((ana.Id, "Montajes Norte S.L."), (luis.Id, "Montajes Sur S.L."));
        detalle.Trabajadores.Select(t => (t.TrabajadorId, t.Empresa))
            .Should().BeEquivalentTo([(ana.Id, "Montajes Norte S.L."), (luis.Id, "Montajes Sur S.L.")]);
        detalle.EmpresaPropia.Should().Be("Montajes Norte S.L.", "la subcontrata no es una Empresa propia");
    }

    [Theory]
    [InlineData("60005301A", TipoDocumentoTrabajador.Dni)]
    [InlineData("X1234567L", TipoDocumentoTrabajador.Nie)]
    [InlineData("PAA123456", TipoDocumentoTrabajador.Pasaporte)]
    public async Task El_detalle_distingue_DNI_NIE_y_pasaporte_sin_dejar_de_enmascarar(string documento, TipoDocumentoTrabajador tipo)
    {
        var ana = NuevoTrabajador(_tenantPropio, Trabajador.DeEmpresa(Guid.NewGuid(), "Ana", "Alba", documento));
        Asignada(ana.Id, _tenantPropio);

        var detalle = (await Detalle().Handle(new(_activo.ContratoAccesoId), default))!;

        var fila = detalle.Asignaciones.Should().ContainSingle().Which;
        (fila.TipoDocumento, fila.Documento).Should().Be((tipo, "****" + documento[^4..]));
        var candidato = detalle.Trabajadores.Should().ContainSingle().Which;
        (candidato.TipoDocumento, candidato.Documento).Should().Be((tipo, "****" + documento[^4..]));
    }

    [Fact]
    public async Task El_detalle_ofrece_asignar_al_Administrador_con_cuenta_propia_y_da_la_razon_social_de_la_Empresa_propia_unica()
    {
        var detalle = (await Detalle(empresas: new ConEmpresas(
            new CaeManager.Domain.Empresas.Empresa("Montajes Norte S.L.", "B10380194"),
            CaeManager.Domain.Empresas.Empresa.CrearComoContraparte("Cliente S.A.", "B10380186"))).Handle(new(_activo.ContratoAccesoId), default))!;

        detalle.PuedeAsignar.Should().BeTrue();
        detalle.EmpresaPropia.Should().Be("Montajes Norte S.L.", "la contraparte no cuenta como Empresa propia");
    }

    [Fact]
    public async Task Con_dos_Empresas_propias_el_detalle_no_da_razon_social()
    {
        var detalle = (await Detalle(empresas: new ConEmpresas(
            new CaeManager.Domain.Empresas.Empresa("Montajes Norte S.L.", "B10380194"),
            new CaeManager.Domain.Empresas.Empresa("Montajes Sur S.L.", "B10380202"))).Handle(new(_activo.ContratoAccesoId), default))!;

        detalle.EmpresaPropia.Should().BeNull();
    }

    /// <summary>
    /// Hallazgo 3 de Codex en la PR #483: el Administrador de un Operador CAE externo (rol Administrador con cuenta de otro
    /// Tenant) lee el detalle, pero los Commands de asignar se lo niegan; la Query no se lo ofrece.
    /// </summary>
    [Fact]
    public async Task El_Administrador_con_cuenta_de_otro_Tenant_ve_el_detalle_sin_poder_asignar()
    {
        var id = Guid.NewGuid();
        _cuentas.Con(id, Guid.NewGuid());
        var operador = new UsuarioConPapel(id, Administrador, PapelActivo.TenantDeOrigen, _tenantPropio);

        Asignada(NuevoTrabajador(_tenantPropio).Id, _tenantPropio);
        var libre = NuevoTrabajador(_tenantPropio);

        var detalle = (await Detalle(operador).Handle(new(_activo.ContratoAccesoId), default))!;

        detalle.PuedeAsignar.Should().BeFalse();
        detalle.Asignaciones.Should().ContainSingle("sus asignaciones sí se leen");
        detalle.Trabajadores.Should().BeEmpty("sin poder asignar no se entregan candidatos, tampoco los que no están en el contrato");
        (await Lote(operador).Handle(
            new AsignarTrabajadoresContratoAccesoCommand(_activo.ContratoAccesoId, _activo.CentroId, [libre.Id]), default))
            .Error.Codigo.Should().Be(DecisionesTenantTecErrores.SoloAdministradorConCuentaPropia.Codigo, "la misma comprobación que el Command");
    }

    [Fact]
    public async Task Con_una_Sesion_Privilegiada_el_detalle_no_ofrece_asignar()
    {
        _sesion = new SesionFija(obtener: null, revalidar: SesionActiva(usuarioSimuladoId: null));

        (await Detalle().Handle(new(_activo.ContratoAccesoId), default))!.PuedeAsignar.Should().BeFalse();
    }

    /// <summary>
    /// Si la Participación se retira entre la lectura del contrato y la comprobación de asignaciones, la ficha ya no
    /// ofrece asignar. Una nueva consulta tampoco encuentra el contrato.
    /// </summary>
    [Fact]
    public async Task Con_el_contrato_fuera_de_los_asignables_el_detalle_no_ofrece_asignar()
    {
        _lector.Asignables = [];

        var detalle = await Detalle().Handle(new(_activo.ContratoAccesoId), default);

        detalle.Should().NotBeNull("la lectura del detalle no depende de poder asignar");
        detalle!.PuedeAsignar.Should().BeFalse();
        (await Lote().Handle(
            new AsignarTrabajadoresContratoAccesoCommand(_activo.ContratoAccesoId, _activo.CentroId, [NuevoTrabajador(_tenantPropio).Id]), default))
            .Error.Codigo.Should().Be(DecisionesTenantTecErrores.ContratoNoAdmiteAsignaciones.Codigo, "el mismo criterio que el Command");

        _lector.Contratos.Remove(_activo);
        (await Detalle().Handle(new(_activo.ContratoAccesoId), default)).Should().BeNull();
    }

    [Fact]
    public async Task Sin_contrato_visible_solo_se_ofrecen_las_asignaciones_propias_pendientes_o_confirmadas_hasta_retirarlas()
    {
        var ana = NuevoTrabajador(_tenantPropio);
        var confirmada = Asignada(ana.Id, _tenantPropio);
        ConEstado(confirmada, EstadoAsignacionTrabajadorContrato.Confirmada);
        var pendiente = Asignada(NuevoTrabajador(_tenantPropio).Id, _tenantPropio);
        Asignada(ana.Id, Guid.NewGuid());
        Asignada(NuevoTrabajador(Guid.NewGuid()).Id, _tenantPropio);
        Asignada(NuevoTrabajador(_tenantPropio).Id, _tenantPropio).Retirar(Guid.NewGuid(), DateTime.UtcNow);
        ConEstado(Asignada(ana.Id, _tenantPropio), EstadoAsignacionTrabajadorContrato.Rechazada);
        Asignada(ana.Id, _tenantPropio, _pendiente.ContratoAccesoId);

        (await SinContratoVisibleAsync()).Should().BeEmpty();
        _lector.Contratos.Remove(_activo);
        (await SinContratoVisibleAsync()).Select(a => (a.TenantTceId, a.AsignacionId, a.Confirmada, a.AsignadaEnUtc))
            .Should().BeEquivalentTo([(_tenantTce, confirmada.Id, true, confirmada.AsignadaEnUtc),
                (_tenantTce, pendiente.Id, false, pendiente.AsignadaEnUtc)]);

        (await Retirar().Handle(
            new RetirarTrabajadorContratoAccesoCommand(confirmada.Id,
                EstadoAsignacionTrabajadorContrato.Confirmada), default)).EsExitoso.Should().BeTrue();
        (await SinContratoVisibleAsync()).Should().ContainSingle().Which.AsignacionId.Should().Be(pendiente.Id);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Sin_contrato_visible_no_se_lista_al_Trabajador_eliminado_o_anonimizado(bool eliminar)
    {
        _lector.Contratos.Remove(_activo);
        var trabajador = NuevoTrabajador(_tenantPropio);
        var asignacion = Asignada(trabajador.Id, _tenantPropio);
        (await SinContratoVisibleAsync()).Should().ContainSingle().Which.AsignacionId.Should().Be(asignacion.Id);

        if (eliminar)
            trabajador.MarcarComoEliminado(Guid.NewGuid());
        else
            trabajador.Anonimizar(DateTime.UtcNow);

        (await SinContratoVisibleAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task Sin_autoridad_para_retirar_no_se_consultan_los_contratos_ni_se_ofrecen_asignaciones()
    {
        _lector.Contratos.Remove(_activo);
        Asignada(NuevoTrabajador(_tenantPropio).Id, _tenantPropio);
        var id = Guid.NewGuid();
        _cuentas.Con(id, Guid.NewGuid());
        (await SinContratoVisibleAsync(new UsuarioConPapel(id, Administrador, PapelActivo.TenantDeOrigen, _tenantPropio)))
            .Should().BeEmpty();
        _sesion = new SesionFija(obtener: null, revalidar: SesionActiva(usuarioSimuladoId: null));
        (await SinContratoVisibleAsync()).Should().BeEmpty();
        _lector.Llamadas.Should().Be(0);
    }

    private Task<IReadOnlyList<AsignacionSinContratoVisibleTecDto>> SinContratoVisibleAsync(ICurrentUserService? usuario = null)
    {
        MediatR.IRequestHandler<ObtenerAsignacionesSinContratoVisibleTecQuery, IReadOnlyList<AsignacionSinContratoVisibleTecDto>> handler = Detalle(usuario);
        return handler.Handle(new(), default);
    }

    private ObtenerAsignacionesContratoTecQueryHandler Detalle(
        ICurrentUserService? usuario = null, IAutorizacionInbound? puerta = null,
        CaeManager.Application.Empresas.IEmpresasQueryContext? empresas = null) =>
        new(puerta ?? new PuertaQuePermite(), _sesion, new ActorFijo(ActorAuditoria.Normal(Guid.NewGuid())), usuario ?? Admin(),
            new TenantActualFalso(_tenantPropio), _cuentas, _lector,
            new AsignacionesLeidas(_repositorio), new TrabajadoresFalsos(_trabajadores), empresas ?? new SinEmpresas());

    private AsignacionTrabajadorContratoAcceso Asignada(
        Guid trabajadorId, Guid tenantId, Guid? contratoId = null, DateTime? asignadaEnUtc = null)
    {
        var asignacion = AsignacionTrabajadorContratoAcceso.Asignar(
            _tenantTce, contratoId ?? _activo.ContratoAccesoId, _activo.CentroId, trabajadorId, Guid.NewGuid(),
            asignadaEnUtc ?? DateTime.UtcNow.AddMinutes(-5));
        SellarTenant(asignacion, tenantId);
        _repositorio.Asignaciones.Add(asignacion);
        return asignacion;
    }

    /// <summary>La decisión del Tenant TCE la escribe la base (IDecisorAsignacionTrabajadorTce); aquí no hay base.</summary>
    private static void ConEstado(AsignacionTrabajadorContratoAcceso asignacion, EstadoAsignacionTrabajadorContrato estado) =>
        typeof(AsignacionTrabajadorContratoAcceso).GetProperty(nameof(AsignacionTrabajadorContratoAcceso.Estado))!.SetValue(asignacion, estado);

    private static void DecididaEn(AsignacionTrabajadorContratoAcceso asignacion, DateTime instanteUtc) =>
        typeof(AsignacionTrabajadorContratoAcceso).GetProperty(nameof(AsignacionTrabajadorContratoAcceso.DecididaEnUtc))!
            .SetValue(asignacion, (DateTime?)instanteUtc);

    private static void SellarTenant(EntidadConTenant entidad, Guid tenantId)
    {
        var propiedad = typeof(EntidadConTenant).GetProperty(nameof(EntidadConTenant.TenantId))!;
        if (propiedad.GetSetMethod(nonPublic: true) is { } setter)
            setter.Invoke(entidad, [tenantId]);
        else
            typeof(EntidadConTenant).GetField($"<{nameof(EntidadConTenant.TenantId)}>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(entidad, tenantId);
    }

    // ── Andamiaje ─────────────────────────────────────────────────────────────────────

    private sealed class RelojFijo(DateTimeOffset ahora) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => ahora;
    }

    private ObtenerAvisosContratoNuevoQueryHandler Avisos(
        ICurrentUserService? usuario = null, IAutorizacionInbound? puerta = null, IActorAuditoria? actor = null,
        TimeProvider? reloj = null) =>
        new(puerta ?? new PuertaQuePermite(), _sesion, actor ?? new ActorFijo(ActorAuditoria.Normal(Guid.NewGuid())),
            usuario ?? Admin(), new TenantActualFalso(_tenantPropio), _cuentas, _lector, new ConfirmacionesFalsas(_repositorio), reloj ?? TimeProvider.System);

    /// <summary>Las confirmaciones del repositorio falso como lectura: lo que decide el Command lo ve la Query.</summary>
    private sealed class ConfirmacionesFalsas(RepositorioFalso repositorio) : IConsentimientoLecturaQueryContext
    {
        public IQueryable<DocumentoDelRegistroTec> DocumentosDelRegistro => throw new NotSupportedException();
        public IQueryable<EmpresaAutorizanteTec> EmpresasAutorizantes => Vacio<EmpresaAutorizanteTec>();
        public IQueryable<ConsentimientoLecturaDocumental> ConsentimientosLecturaDocumental => Vacio<ConsentimientoLecturaDocumental>();
        public IQueryable<ContinuacionSinAutorizacion> ContinuacionesSinAutorizacion => Vacio<ContinuacionSinAutorizacion>();
        public IQueryable<RevocacionLecturaTenantTce> RevocacionesLecturaTenantTce =>
            new TestAsyncQueryable<RevocacionLecturaTenantTce>(repositorio.Revocaciones.AsQueryable());
        public IQueryable<ConfirmacionTenantTce> ConfirmacionesTenantTce =>
            new TestAsyncQueryable<ConfirmacionTenantTce>(repositorio.Confirmaciones.AsQueryable());
        public IQueryable<AsignacionTrabajadorContratoAcceso> AsignacionesTrabajadorContratoAcceso => Vacio<AsignacionTrabajadorContratoAcceso>();
        public IQueryable<CaeManager.Domain.Inbound.AutorizacionesLectura.AccesoLecturaInbound> AccesosLecturaInbound =>
            Vacio<CaeManager.Domain.Inbound.AutorizacionesLectura.AccesoLecturaInbound>();

        private static IQueryable<T> Vacio<T>() => new TestAsyncQueryable<T>(new List<T>().AsQueryable());
    }

    private DecidirContratoAccesoTecCommandHandler Decidir(
        ICurrentUserService? usuario = null, IAutorizacionInbound? puerta = null, IActorAuditoria? actor = null) =>
        new(puerta ?? new PuertaQuePermite(), _sesion, actor ?? new ActorFijo(ActorAuditoria.Normal(Guid.NewGuid())),
            usuario ?? Admin(), new TenantActualFalso(_tenantPropio), _cuentas, _lector, _repositorio, _decisor, _auditoria, _transaccion);

    private DecidirTenantTceCommandHandler Par(
        ICurrentUserService? usuario = null, IAutorizacionInbound? puerta = null, IActorAuditoria? actor = null) =>
        new(puerta ?? new PuertaQuePermite(), _sesion, actor ?? new ActorFijo(ActorAuditoria.Normal(Guid.NewGuid())),
            usuario ?? Admin(), new TenantActualFalso(_tenantPropio), _cuentas, _lector, _repositorio, _decisor, _auditoria, _transaccion,
            _unitOfWork, _descarte, TimeProvider.System, new ConfirmacionesFalsas(_repositorio));

    private AsignarTrabajadorContratoAccesoCommandHandler Asignar(
        ICurrentUserService? usuario = null, IAutorizacionInbound? puerta = null, IActorAuditoria? actor = null) =>
        new(puerta ?? new PuertaQuePermite(), _sesion, actor ?? new ActorFijo(ActorAuditoria.Normal(Guid.NewGuid())),
            usuario ?? Admin(), new TenantActualFalso(_tenantPropio), _cuentas, _lector, new TrabajadoresFalsos(_trabajadores),
            _repositorio,
            _unitOfWork, _descarte, _bloqueo, TimeProvider.System);

    private AsignarTrabajadoresContratoAccesoCommandHandler Lote(
        ICurrentUserService? usuario = null, IAutorizacionInbound? puerta = null, IActorAuditoria? actor = null) =>
        new(puerta ?? new PuertaQuePermite(), _sesion, actor ?? new ActorFijo(ActorAuditoria.Normal(Guid.NewGuid())),
            usuario ?? Admin(), new TenantActualFalso(_tenantPropio), _cuentas, _lector, new TrabajadoresFalsos(_trabajadores),
            _repositorio, _unitOfWork, _descarte, _bloqueo, TimeProvider.System);

    private RetirarTrabajadorContratoAccesoCommandHandler Retirar(
        ICurrentUserService? usuario = null, IAutorizacionInbound? puerta = null, IActorAuditoria? actor = null) =>
        new(puerta ?? new PuertaQuePermite(), _sesion, actor ?? new ActorFijo(ActorAuditoria.Normal(Guid.NewGuid())),
            usuario ?? Admin(), new TenantActualFalso(_tenantPropio), _cuentas, _repositorio, _transaccion, _unitOfWork, _descarte,
            TimeProvider.System);

    private async Task<List<Error>> EjecutarTodosAsync(ICurrentUserService usuario, IAutorizacionInbound puerta, IActorAuditoria? actor = null) =>
    [
        (await Decidir(usuario, puerta, actor).Handle(new DecidirContratoAccesoTecCommand(_pendiente.ContratoAccesoId, DecisionContratoTec.Rechazar), default)).Error,
        (await Par(usuario, puerta, actor).Handle(new DecidirTenantTceCommand(_tenantTce, true), default)).Error,
        (await Asignar(usuario, puerta, actor).Handle(
            new AsignarTrabajadorContratoAccesoCommand(_activo.ContratoAccesoId, _activo.CentroId, Guid.NewGuid()), default)).Error,
        (await Lote(usuario, puerta, actor).Handle(
            new AsignarTrabajadoresContratoAccesoCommand(_activo.ContratoAccesoId, _activo.CentroId, [Guid.NewGuid()]), default)).Error,
        (await Retirar(usuario, puerta, actor).Handle(
            new RetirarTrabajadorContratoAccesoCommand(Guid.NewGuid(),
                EstadoAsignacionTrabajadorContrato.PendienteDeConfirmar), default)).Error,
    ];

    private void AssertNadaEscritoNiLeido()
    {
        _lector.Llamadas.Should().Be(0, "quien no puede decidir tampoco sondea con qué Tenants hay contratos");
        _decisor.Llamadas.Should().BeEmpty();
        _repositorio.Confirmaciones.Should().BeEmpty();
        _repositorio.Asignaciones.Should().BeEmpty();
        _auditoria.Registros.Should().BeEmpty();
        _unitOfWork.VecesGuardado.Should().Be(0);
        _transaccion.Ejecutadas.Should().Be(0);
        _bloqueo.Pedidos.Should().BeEmpty("quien no puede asignar no bloquea filas de Trabajadores");
    }

    private static ContratoVinculadoTecDto Contrato(Guid tenantTce, string estado) =>
        new(Guid.NewGuid(), tenantTce, "Cliente S.A.", Guid.NewGuid(), "Planta", estado, new DateOnly(2026, 1, 1), null, null);

    private Trabajador NuevoTrabajador(Guid tenantId, Trabajador? dado = null)
    {
        var trabajador = dado ?? Trabajador.DeEmpresa(Guid.NewGuid(), "Ana", "Alba", "60005301A");
        // El interceptor sella el Tenant al guardar; aquí no hay base.
        var propiedad = typeof(EntidadConTenant).GetProperty(nameof(EntidadConTenant.TenantId))!;
        if (propiedad.GetSetMethod(nonPublic: true) is { } setter)
            setter.Invoke(trabajador, [tenantId]);
        else
            typeof(EntidadConTenant).GetField($"<{nameof(EntidadConTenant.TenantId)}>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(trabajador, tenantId);
        _trabajadores.Add(trabajador);
        return trabajador;
    }

    private sealed class RepositorioFalso : IDecisionesTenantTecRepository
    {
        public List<ConfirmacionTenantTce> Confirmaciones { get; } = [];
        public List<RevocacionLecturaTenantTce> Revocaciones { get; } = [];
        public List<AsignacionTrabajadorContratoAcceso> Asignaciones { get; } = [];

        public Task<ConfirmacionTenantTce?> ObtenerConfirmacionVigenteAsync(Guid tenantTceId, CancellationToken cancellationToken = default) =>
            Task.FromResult(Confirmaciones.FirstOrDefault(c => c.TenantTceId == tenantTceId && c.EstaVigente));

        public void AgregarConfirmacion(ConfirmacionTenantTce confirmacion) => Confirmaciones.Add(confirmacion);

        public Task<AsignacionTrabajadorContratoAcceso?> ObtenerAsignacionVigenteAsync(
            Guid contratoAccesoId, Guid trabajadorId, CancellationToken cancellationToken = default) =>
            Task.FromResult(Asignaciones.FirstOrDefault(a => a.ContratoAccesoId == contratoAccesoId && a.TrabajadorId == trabajadorId && a.EstaVigente
                && a.Estado != EstadoAsignacionTrabajadorContrato.Rechazada));

        public Task<AsignacionTrabajadorContratoAcceso?> ObtenerAsignacionPorIdAsync(Guid asignacionId, CancellationToken cancellationToken = default) =>
            Task.FromResult(Asignaciones.FirstOrDefault(a => a.Id == asignacionId));

        public Action<AsignacionTrabajadorContratoAcceso>? AlReleer { get; set; }

        public Task<AsignacionTrabajadorContratoAcceso?> ReleerParaRetirarAsync(
            AsignacionTrabajadorContratoAcceso asignacion, CancellationToken cancellationToken = default)
        {
            Bloqueos.Should().Contain(b => b.ContratoAccesoId == asignacion.ContratoAccesoId && b.TrabajadorId == asignacion.TrabajadorId);
            AlReleer?.Invoke(asignacion);
            return ObtenerAsignacionPorIdAsync(asignacion.Id, cancellationToken);
        }

        public void AgregarAsignacion(AsignacionTrabajadorContratoAcceso asignacion) => Asignaciones.Add(asignacion);

        public Func<bool> EnTransaccion { get; set; } = () => false;
        public List<(Guid ContratoAccesoId, Guid TrabajadorId, bool YaRetirada, bool EnTransaccion)> Bloqueos { get; } = [];

        public Task BloquearAsignacionParaRetirarAsync(Guid contratoAccesoId, Guid trabajadorId, CancellationToken cancellationToken = default)
        {
            Bloqueos.Add((contratoAccesoId, trabajadorId,
                Asignaciones.Any(a => a.ContratoAccesoId == contratoAccesoId && a.TrabajadorId == trabajadorId && !a.EstaVigente),
                EnTransaccion()));
            return Task.CompletedTask;
        }
    }

    private sealed class LectorFalso : ILectorContratosVinculadosTec
    {
        public List<ContratoVinculadoTecDto> Contratos { get; } = [];
        public int Llamadas { get; private set; }
        public Action? TrasPrimeraLectura { get; set; }

        public Task<IReadOnlyList<ContratoVinculadoTecDto>> ContratosVinculadosAsync(CancellationToken cancellationToken = default)
        {
            Llamadas++;
            if (Llamadas == 1 && TrasPrimeraLectura is { } cierre)
            {
                var leidos = Contratos.ToArray();
                cierre();
                return Task.FromResult<IReadOnlyList<ContratoVinculadoTecDto>>(leidos);
            }
            return Task.FromResult<IReadOnlyList<ContratoVinculadoTecDto>>(Contratos);
        }

        public Task<IReadOnlySet<Guid>> ContratosConParticipacionVigenteAsync(CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("Las decisiones del Tenant TEC no miran la Participación vigente.");

        /// <summary>Lo que diría app_inbound_tec_participacion_asignable(p_contrato); por defecto, todos los contratos de la lista.</summary>
        public HashSet<Guid>? Asignables { get; set; }

        public IReadOnlyList<LimiteTrabajadoresSuperado> Superados { get; set; } = [];
        public List<Guid[]> LimitesPedidos { get; } = [];

        public Task<IReadOnlyList<LimiteTrabajadoresSuperado>> LimitesSuperadosAsync(
            Guid contratoAccesoId, IReadOnlyCollection<Guid> trabajadorIds, CancellationToken cancellationToken = default)
        {
            LimitesPedidos.Add([.. trabajadorIds]);
            return Task.FromResult(Superados);
        }

        public Task<bool> ContratoAdmiteAsignacionesAsync(Guid contratoAccesoId, CancellationToken cancellationToken = default) =>
            Task.FromResult((Asignables ?? Contratos.Select(c => c.ContratoAccesoId).ToHashSet()).Contains(contratoAccesoId));

        public Task<PlazasDelContratoTec> PlazasDelContratoAsync(Guid contratoAccesoId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("Aquí no se restaura.");
    }

    private sealed class DecisorFalso : IDecisorContratoAccesoTec
    {
        public Dictionary<Guid, ResultadoDecisionContratoTec> Respuestas { get; } = [];
        public List<(Guid Contrato, bool Aceptar)> Llamadas { get; } = [];

        /// <summary>Lo que pasa en la base mientras decide: otra sesión que cambia algo a la vez.</summary>
        public Action? ALaVez { get; set; }

        public Task<ResultadoDecisionContratoTec> DecidirAsync(Guid contratoAccesoId, bool aceptar, CancellationToken cancellationToken = default)
        {
            Llamadas.Add((contratoAccesoId, aceptar));
            ALaVez?.Invoke();
            return Task.FromResult(Respuestas.GetValueOrDefault(contratoAccesoId, ResultadoDecisionContratoTec.NadaQueDecidir));
        }
    }

    private sealed class AuditoriaFalsa : IRegistroAccesoDatoSensibleRepository
    {
        public List<RegistroAuditoria> Registros { get; } = [];

        public Task GuardarAsync(RegistroAuditoria registro, CancellationToken cancellationToken = default)
        {
            Registros.Add(registro);
            return Task.CompletedTask;
        }
    }

    private sealed class UnitOfWorkQueAnota : IUnitOfWork
    {
        public int VecesGuardado { get; private set; }
        public DbUpdateException? LanzarAlGuardar { get; set; }
        public Action? AlGuardar { get; set; }

        public Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
        {
            if (LanzarAlGuardar is { } excepcion)
                throw excepcion;
            VecesGuardado++;
            AlGuardar?.Invoke();
            return Task.FromResult(1);
        }
    }

    private sealed class PuertaQuePermite : IAutorizacionInbound
    {
        public Task<bool> TieneAsync(CapacidadInbound capacidad, CancellationToken cancellationToken) => Task.FromResult(true);
    }

    private sealed class PuertaQueNiega : IAutorizacionInbound
    {
        public Task<bool> TieneAsync(CapacidadInbound capacidad, CancellationToken cancellationToken) => Task.FromResult(false);
    }

    private static SesionPrivilegiadaActiva SesionActiva(Guid? usuarioSimuladoId) =>
        new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), default(CaeManager.Domain.Plataforma.CapacidadPrivilegio), usuarioSimuladoId);

    /// <summary>La sesión que dan la lectura y la revalidación por separado: el handler tiene que mirar la revalidación.</summary>
    private sealed class SesionFija(SesionPrivilegiadaActiva? obtener, SesionPrivilegiadaActiva? revalidar) : ISesionPrivilegiadaActual
    {
        public Task<SesionPrivilegiadaActiva?> ObtenerAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(obtener);

        public Task<SesionPrivilegiadaActiva?> RevalidarAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(revalidar);
    }

    private sealed class ActorFijo(ActorAuditoria actor) : IActorAuditoria
    {
        public Task<ActorAuditoria> ObtenerAsync() => Task.FromResult(actor);
        public ActorAuditoria? ObtenerSiYaEstaResuelto() => actor;
    }

    private sealed class TrabajadoresFalsos(List<Trabajador> trabajadores) : ITrabajadoresQueryContext
    {
        public IQueryable<Trabajador> Trabajadores => new TestAsyncQueryable<Trabajador>(trabajadores.AsQueryable());

        public IQueryable<DeteccionTrabajador> DeteccionesTrabajador =>
            new TestAsyncQueryable<DeteccionTrabajador>(new List<DeteccionTrabajador>().AsQueryable());
    }

    private sealed class TenantActualFalso(Guid? tenantId) : ITenantActual
    {
        public Guid? TenantId => tenantId;
    }

    /// <summary>Las asignaciones del repositorio falso como lectura; lo demás vacío.</summary>
    private sealed class AsignacionesLeidas(RepositorioFalso repositorio) : IConsentimientoLecturaQueryContext
    {
        public IQueryable<DocumentoDelRegistroTec> DocumentosDelRegistro => throw new NotSupportedException();
        public IQueryable<EmpresaAutorizanteTec> EmpresasAutorizantes => Vacia<EmpresaAutorizanteTec>();
        public IQueryable<ConsentimientoLecturaDocumental> ConsentimientosLecturaDocumental => Vacia<ConsentimientoLecturaDocumental>();
        public IQueryable<ContinuacionSinAutorizacion> ContinuacionesSinAutorizacion => Vacia<ContinuacionSinAutorizacion>();
        public IQueryable<RevocacionLecturaTenantTce> RevocacionesLecturaTenantTce => Vacia<RevocacionLecturaTenantTce>();
        public IQueryable<ConfirmacionTenantTce> ConfirmacionesTenantTce => Vacia<ConfirmacionTenantTce>();
        public IQueryable<AsignacionTrabajadorContratoAcceso> AsignacionesTrabajadorContratoAcceso =>
            new TestAsyncQueryable<AsignacionTrabajadorContratoAcceso>(repositorio.Asignaciones.AsQueryable());
        public IQueryable<CaeManager.Domain.Inbound.AutorizacionesLectura.AccesoLecturaInbound> AccesosLecturaInbound =>
            Vacia<CaeManager.Domain.Inbound.AutorizacionesLectura.AccesoLecturaInbound>();
    }

    /// <summary>Sin Empresas: la Query no encuentra Empresa propia única y deja su nombre en null.</summary>
    private sealed class SinEmpresas : CaeManager.Application.Empresas.IEmpresasQueryContext
    {
        public IQueryable<CaeManager.Domain.Empresas.Empresa> Empresas => Vacia<CaeManager.Domain.Empresas.Empresa>();
        public IQueryable<CaeManager.Domain.Empresas.CredencialAccesoEmpresa> CredencialesAccesoEmpresa => Vacia<CaeManager.Domain.Empresas.CredencialAccesoEmpresa>();
        public IQueryable<CaeManager.Domain.RelacionesEmpresariales.RelacionEmpresarial> RelacionesEmpresariales =>
            Vacia<CaeManager.Domain.RelacionesEmpresariales.RelacionEmpresarial>();
        public IQueryable<CaeManager.Domain.Empresas.PlataformaCaeClienteEmpresarial> PlataformasCaeClienteEmpresarial => Vacia<CaeManager.Domain.Empresas.PlataformaCaeClienteEmpresarial>();
        public IQueryable<CaeManager.Domain.Empresas.AccesoPlataformaCaeEmpresa> AccesosPlataformaCaeEmpresa => Vacia<CaeManager.Domain.Empresas.AccesoPlataformaCaeEmpresa>();
        public IQueryable<CaeManager.Domain.Empresas.DelegacionEmpresa> DelegacionesEmpresa => Vacia<CaeManager.Domain.Empresas.DelegacionEmpresa>();
        public IQueryable<CaeManager.Domain.Empresas.OficioEmpresa> OficiosEmpresa => Vacia<CaeManager.Domain.Empresas.OficioEmpresa>();
    }

    /// <summary>Las Empresas dadas; lo demás vacío.</summary>
    private sealed class ConEmpresas(params CaeManager.Domain.Empresas.Empresa[] empresas) : CaeManager.Application.Empresas.IEmpresasQueryContext
    {
        public IQueryable<CaeManager.Domain.Empresas.Empresa> Empresas => new TestAsyncQueryable<CaeManager.Domain.Empresas.Empresa>(empresas.AsQueryable());
        public IQueryable<CaeManager.Domain.Empresas.CredencialAccesoEmpresa> CredencialesAccesoEmpresa => Vacia<CaeManager.Domain.Empresas.CredencialAccesoEmpresa>();
        public IQueryable<CaeManager.Domain.RelacionesEmpresariales.RelacionEmpresarial> RelacionesEmpresariales =>
            Vacia<CaeManager.Domain.RelacionesEmpresariales.RelacionEmpresarial>();
        public IQueryable<CaeManager.Domain.Empresas.PlataformaCaeClienteEmpresarial> PlataformasCaeClienteEmpresarial => Vacia<CaeManager.Domain.Empresas.PlataformaCaeClienteEmpresarial>();
        public IQueryable<CaeManager.Domain.Empresas.AccesoPlataformaCaeEmpresa> AccesosPlataformaCaeEmpresa => Vacia<CaeManager.Domain.Empresas.AccesoPlataformaCaeEmpresa>();
        public IQueryable<CaeManager.Domain.Empresas.DelegacionEmpresa> DelegacionesEmpresa => Vacia<CaeManager.Domain.Empresas.DelegacionEmpresa>();
        public IQueryable<CaeManager.Domain.Empresas.OficioEmpresa> OficiosEmpresa => Vacia<CaeManager.Domain.Empresas.OficioEmpresa>();
    }

    /// <summary>
    /// El bloqueo sin base: anota con qué Trabajadores se pidió y ejecuta la operación. Con <see cref="AlBloquear"/>, un cambio
    /// que ocurre mientras se espera el bloqueo (la baja de otro Command), antes de que la operación relea.
    /// </summary>
    private sealed class BloqueoQueAnota : IBloqueoTrabajadoresAsignables
    {
        public List<IReadOnlyCollection<Guid>> Pedidos { get; } = [];
        public Action? AlBloquear { get; set; }

        public Task<Result> EjecutarConTrabajadoresBloqueadosAsync(
            IReadOnlyCollection<Guid> trabajadorIds, Func<CancellationToken, Task<Result>> operacion, CancellationToken cancellationToken = default)
        {
            Pedidos.Add(trabajadorIds.ToList());
            AlBloquear?.Invoke();
            return operacion(cancellationToken);
        }
    }

    private static IQueryable<T> Vacia<T>() => new TestAsyncQueryable<T>(new List<T>().AsQueryable());

    private sealed class ExcepcionPostgresFalsa(string sqlState) : DbException("violación simulada")
    {
        public override string SqlState => sqlState;
    }

    private sealed class UsuarioConPapel(Guid? usuarioId, string? rol, PapelActivo papel, Guid? tenantOrigenId = null)
        : CurrentUserServiceFalso(usuarioId, rol, tenantOrigenId), ICurrentUserService
    {
        public Task<PapelActivo> ObtenerPapelActivoAsync() => Task.FromResult(papel);
    }

    [Fact]
    public async Task La_duda_no_se_audita_como_aceptacion_ni_como_rechazo_y_el_par_solo_cuenta_los_resueltos()
    {
        _decisor.Respuestas[_pendiente.ContratoAccesoId] = ResultadoDecisionContratoTec.PropiaActividadPendiente;
        _decisor.Respuestas[_otroPendiente.ContratoAccesoId] = ResultadoDecisionContratoTec.Aceptado;
        (await Decidir().Handle(new DecidirContratoAccesoTecCommand(_pendiente.ContratoAccesoId, DecisionContratoTec.Aceptar), default))
            .Error.Should().Be(DecisionesTenantTecErrores.PropiaActividadPendiente);
        _auditoria.Registros.Should().BeEmpty();
        _transaccion.Deshechas.Should().Be(1);

        var resultado = await Par().Handle(new DecidirTenantTceCommand(_tenantTce, true), default);
        resultado.Valor.ContratosAceptados.Should().Be(1);
    }
}
