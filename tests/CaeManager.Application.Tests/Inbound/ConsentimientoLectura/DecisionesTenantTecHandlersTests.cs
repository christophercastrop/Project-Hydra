using System.Data.Common;
using System.Reflection;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.AutorizacionesLectura;
using CaeManager.Application.Inbound.ConsentimientoLectura;
using CaeManager.Application.Inbound.ConsentimientoLectura.Commands.AsignarTrabajadorContratoAcceso;
using CaeManager.Application.Inbound.ConsentimientoLectura.Commands.DecidirContratoAccesoTec;
using CaeManager.Application.Inbound.ConsentimientoLectura.Commands.DecidirTenantTce;
using CaeManager.Application.Inbound.ConsentimientoLectura.Commands.RetirarTrabajadorContratoAcceso;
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
    public async Task Retirar_una_asignacion_una_vez_y_la_inexistente_responde_lo_mismo_que_la_ajena()
    {
        var asignacion = AsignacionTrabajadorContratoAcceso.Asignar(
            _tenantTce, _activo.ContratoAccesoId, _activo.CentroId, Guid.NewGuid(), Guid.NewGuid(), DateTime.UtcNow.AddMinutes(-5));
        _repositorio.Asignaciones.Add(asignacion);

        (await Retirar().Handle(new RetirarTrabajadorContratoAccesoCommand(Guid.NewGuid()), default))
            .Error.Codigo.Should().Be(DecisionesTenantTecErrores.AsignacionNoEncontrada.Codigo);
        (await Retirar().Handle(new RetirarTrabajadorContratoAccesoCommand(asignacion.Id), default)).EsExitoso.Should().BeTrue();
        asignacion.EstaVigente.Should().BeFalse();
        (await Retirar().Handle(new RetirarTrabajadorContratoAccesoCommand(asignacion.Id), default))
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

        (await Retirar().Handle(new RetirarTrabajadorContratoAccesoCommand(asignacion.Id), default)).EsExitoso.Should().BeTrue();

        // La emisión de la credencial toma el mismo cerrojo compartido: sin él, podría guardarse con la asignación ya retirada.
        _repositorio.Bloqueos.Should().Equal([(_activo.ContratoAccesoId, trabajador, false, true)]);
        _transaccion.Confirmadas.Should().Be(1);
    }

    [Fact]
    public async Task Retirar_sin_asignacion_vigente_no_toma_el_cerrojo()
    {
        (await Retirar().Handle(new RetirarTrabajadorContratoAccesoCommand(Guid.NewGuid()), default))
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

        (await Retirar().Handle(new RetirarTrabajadorContratoAccesoCommand(asignacion.Id), default))
            .Error.Codigo.Should().Be(DecisionesTenantTecErrores.YaRetirada.Codigo, "el disparador no deja retirar dos veces");

        _descarte.VecesDescartado.Should().Be(1);
    }

    // ── Aviso de contrato nuevo ───────────────────────────────────────────────────────

    [Fact]
    public async Task El_aviso_lista_el_par_sin_decidir_con_sus_contratos_pendientes_y_se_va_al_confirmarlo()
    {
        var aviso = (await Avisos().Handle(new ObtenerAvisosContratoNuevoQuery(), default)).Valor.Should().ContainSingle().Subject;
        aviso.TenantTceId.Should().Be(_tenantTce);
        aviso.Nombre.Should().Be("Cliente S.A.");
        aviso.Contratos.Select(c => c.ContratoAccesoId).Should().BeEquivalentTo(
            [_pendiente.ContratoAccesoId, _otroPendiente.ContratoAccesoId], "el contrato Activo ya no espera");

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

    [Fact]
    public async Task Un_contrato_ya_decidido_o_del_propio_Tenant_no_avisa()
    {
        _lector.Contratos.Clear();
        _lector.Contratos.AddRange([
            Contrato(_tenantTce, "Activo"), Contrato(_tenantTce, "Rechazado"), Contrato(_tenantTce, "Cancelado"),
            Contrato(_tenantPropio, "PendienteDeConfirmar"),
        ]);

        (await Avisos().Handle(new ObtenerAvisosContratoNuevoQuery(), default)).Valor.Should().BeEmpty(
            "solo avisa un contrato Pendiente de confirmar de un Tenant TCE ajeno; el rechazado es final y no se vuelve a preguntar");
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

    // ── Andamiaje ─────────────────────────────────────────────────────────────────────

    private ObtenerAvisosContratoNuevoQueryHandler Avisos(
        ICurrentUserService? usuario = null, IAutorizacionInbound? puerta = null, IActorAuditoria? actor = null) =>
        new(puerta ?? new PuertaQuePermite(), _sesion, actor ?? new ActorFijo(ActorAuditoria.Normal(Guid.NewGuid())),
            usuario ?? Admin(), new TenantActualFalso(_tenantPropio), _cuentas, _lector, new ConfirmacionesFalsas(_repositorio));

    /// <summary>Las confirmaciones del repositorio falso como lectura: lo que decide el Command lo ve la Query.</summary>
    private sealed class ConfirmacionesFalsas(RepositorioFalso repositorio) : IConsentimientoLecturaQueryContext
    {
        public IQueryable<ConsentimientoLecturaDocumental> ConsentimientosLecturaDocumental => Vacio<ConsentimientoLecturaDocumental>();
        public IQueryable<RevocacionLecturaTenantTce> RevocacionesLecturaTenantTce => Vacio<RevocacionLecturaTenantTce>();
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
            _unitOfWork, _descarte, TimeProvider.System);

    private AsignarTrabajadorContratoAccesoCommandHandler Asignar(
        ICurrentUserService? usuario = null, IAutorizacionInbound? puerta = null, IActorAuditoria? actor = null) =>
        new(puerta ?? new PuertaQuePermite(), _sesion, actor ?? new ActorFijo(ActorAuditoria.Normal(Guid.NewGuid())),
            usuario ?? Admin(), new TenantActualFalso(_tenantPropio), _cuentas, _lector, new TrabajadoresFalsos(_trabajadores),
            _repositorio,
            _unitOfWork, _descarte, TimeProvider.System);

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
        (await Retirar(usuario, puerta, actor).Handle(new RetirarTrabajadorContratoAccesoCommand(Guid.NewGuid()), default)).Error,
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
    }

    private static ContratoVinculadoTecDto Contrato(Guid tenantTce, string estado) =>
        new(Guid.NewGuid(), tenantTce, "Cliente S.A.", Guid.NewGuid(), "Planta", estado, new DateOnly(2026, 1, 1), null, null);

    private Trabajador NuevoTrabajador(Guid tenantId)
    {
        var trabajador = Trabajador.DeEmpresa(Guid.NewGuid(), "Ana", "Alba", "60005301A");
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

        public Task<IReadOnlyList<ContratoVinculadoTecDto>> ContratosVinculadosAsync(CancellationToken cancellationToken = default)
        {
            Llamadas++;
            return Task.FromResult<IReadOnlyList<ContratoVinculadoTecDto>>(Contratos);
        }

        public Task<IReadOnlySet<Guid>> ContratosConParticipacionVigenteAsync(CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("Las decisiones del Tenant TEC no miran la Participación vigente.");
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

        public Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
        {
            if (LanzarAlGuardar is { } excepcion)
                throw excepcion;
            VecesGuardado++;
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

    private sealed class ExcepcionPostgresFalsa(string sqlState) : DbException("violación simulada")
    {
        public override string SqlState => sqlState;
    }

    private sealed class UsuarioConPapel(Guid? usuarioId, string? rol, PapelActivo papel, Guid? tenantOrigenId = null)
        : CurrentUserServiceFalso(usuarioId, rol, tenantOrigenId), ICurrentUserService
    {
        public Task<PapelActivo> ObtenerPapelActivoAsync() => Task.FromResult(papel);
    }
}
