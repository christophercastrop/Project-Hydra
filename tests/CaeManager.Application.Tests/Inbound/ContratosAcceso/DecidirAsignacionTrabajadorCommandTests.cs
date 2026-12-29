using System.Text.Json;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.DecidirAsignacionTrabajador;
using CaeManager.Application.Plataforma;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Common;
using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using CaeManager.Domain.Inbound.ContratosAcceso;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Inbound.ContratosAcceso;

/// <summary>
/// La decisión del Tenant TCE sobre una asignación de un Trabajador del Tenant TEC (asignaciones confirmables, PR 2), con la
/// función de la base sustituida por un doble que anota la llamada (<see cref="IDecisorAsignacionTrabajadorTce"/>): sin
/// capacidad, desde el portal, bajo impersonación o con Sesión Privilegiada, fuera de cartera y sin decisión no se llama a la
/// función ni se audita; cada respuesta de la función se traduce, y solo una transición deja auditoría en el Tenant TCE, en
/// la misma transacción. Qué hace la función bajo <c>cae_app_runtime</c> (cupo, concurrencia, el Tenant TEC que no se
/// autoconfirma, C4) lo mide la integración, solo en CI (<c>DecisionAsignacionesTceBajoRuntimeTests</c>).
/// </summary>
public class DecidirAsignacionTrabajadorCommandTests
{
    private readonly Guid _clienteEmpresarial = Guid.NewGuid();
    private readonly Guid _asignacion = Guid.NewGuid();
    private readonly Guid _usuario = Guid.NewGuid();
    private readonly ContratoAccesoRepositorioFalso _repositorio = new();
    private readonly ContratosAccesoQueryContextFalso _contratos = new();
    private readonly DecisorFalso _decisor = new();
    private readonly AuditoriaFalsa _auditoria = new();
    private readonly TransaccionDeComandoFalsa _transaccion = new();
    private readonly ContratoAcceso _contrato;

    public DecidirAsignacionTrabajadorCommandTests()
    {
        _contrato = ContratoAcceso.Crear(_clienteEmpresarial, Guid.NewGuid(), Guid.NewGuid(), new DateOnly(2026, 3, 1), null, null);
        _contrato.VincularTenantContratista(Guid.NewGuid());
        _repositorio.Agregar(_contrato);
        _contratos.ListaContratos.Add(_contrato);
    }

    private DecidirAsignacionTrabajadorCommandHandler Handler(
        IAlcanceDatosService? alcance = null, IAutorizacionInbound? autorizacion = null,
        ISesionPrivilegiadaActual? sesion = null, ActorAuditoria? actor = null, ITransaccionDeComando? transaccion = null) =>
        new(autorizacion ?? new AutorizacionInboundQuePermite(), alcance ?? new AlcanceDatosServiceFalso(),
            sesion ?? new SesionFija(null), new ActorFijo(actor ?? ActorAuditoria.Normal(_usuario)), _repositorio, _contratos, _decisor,
            _auditoria, transaccion ?? _transaccion, alcance as IInvalidadorAlcance ?? new InvalidadorAlcanceInerte());

    private DecidirAsignacionTrabajadorCommand Confirmar() =>
        new(_contrato.Id, _asignacion, DecisionAsignacionTrabajador.Confirmar, EstadoAsignacionTrabajadorContrato.PendienteDeConfirmar);

    private DecidirAsignacionTrabajadorCommand Rechazar(
        EstadoAsignacionTrabajadorContrato visto = EstadoAsignacionTrabajadorContrato.PendienteDeConfirmar) =>
        new(_contrato.Id, _asignacion, DecisionAsignacionTrabajador.Rechazar, visto);

    private void AssertNadaLlamadoNiAuditado()
    {
        _decisor.Bloqueos.Should().BeEmpty();
        _decisor.Llamadas.Should().BeEmpty();
        _auditoria.Registros.Should().BeEmpty();
        _transaccion.Ejecutadas.Should().Be(0);
    }

    // ── Autoridad, antes de leer nada ───────────────────────────────────────────────────

    [Fact]
    public async Task Sin_GestionarInbound_o_desde_el_portal_no_llama_a_la_funcion()
    {
        var sinCapacidad = await Handler(autorizacion: new AutorizacionInboundSoloCon(CapacidadInbound.LeerInbound))
            .Handle(Confirmar(), CancellationToken.None);
        var portal = await Handler(new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: null, ladoDeGestion: false))
            .Handle(Confirmar(), CancellationToken.None);

        sinCapacidad.Error.Should().Be(AutorizacionInboundErrores.SinCapacidad);
        portal.Error.Should().Be(AutorizacionInboundErrores.SinCapacidad);
        AssertNadaLlamadoNiAuditado();
    }

    [Fact]
    public async Task Bajo_impersonacion_o_con_Sesion_Privilegiada_no_decide()
    {
        var simulado = ActorAuditoria.Normal(_usuario) with { UsuarioSimuladoId = Guid.NewGuid() };
        var sesion = new SesionPrivilegiadaActiva(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            default(CaeManager.Domain.Plataforma.CapacidadPrivilegio), null);

        var impersonando = await Handler(actor: simulado).Handle(Confirmar(), CancellationToken.None);
        var privilegiada = await Handler(sesion: new SesionFija(sesion)).Handle(Rechazar(), CancellationToken.None);

        impersonando.Error.Should().Be(DecisionAsignacionTrabajadorErrores.SinActuarEnNombreDeOtro);
        privilegiada.Error.Should().Be(DecisionAsignacionTrabajadorErrores.SinActuarEnNombreDeOtro);
        AssertNadaLlamadoNiAuditado();
    }

    [Fact]
    public async Task Fuera_de_cartera_responde_como_una_asignacion_que_no_existe_y_no_llama_a_la_funcion()
    {
        var fueraDeCartera = await Handler(new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: []))
            .Handle(Confirmar(), CancellationToken.None);
        var contratoInexistente = await Handler()
            .Handle(new DecidirAsignacionTrabajadorCommand(Guid.NewGuid(), _asignacion, DecisionAsignacionTrabajador.Confirmar,
                EstadoAsignacionTrabajadorContrato.PendienteDeConfirmar), CancellationToken.None);

        fueraDeCartera.Error.Should().Be(DecisionAsignacionTrabajadorErrores.NoEncontrada);
        contratoInexistente.Error.Should().Be(fueraDeCartera.Error);
        AssertNadaLlamadoNiAuditado();

        _decisor.Respuesta = RespuestaDecisionAsignacion.NoEncontrada;
        var deLaFuncion = await Handler().Handle(Confirmar(), CancellationToken.None);
        deLaFuncion.Error.Should().Be(fueraDeCartera.Error, "la función tampoco distingue de otro contrato o de otro Tenant");
        _auditoria.Registros.Should().BeEmpty();
    }

    [Fact]
    public async Task Con_la_cartera_del_Cliente_empresarial_del_contrato_si_decide()
    {
        _decisor.Respuesta = RespuestaDecisionAsignacion.Confirmada;

        var resultado = await Handler(new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: [_clienteEmpresarial]))
            .Handle(Confirmar(), CancellationToken.None);

        resultado.Valor.Should().Be(ResultadoDecisionAsignacionTrabajador.Confirmada);
        _decisor.Llamadas.Should().Equal((_contrato.Id, _asignacion, true));
    }

    [Fact]
    public async Task Sin_decision_no_llama_a_la_funcion()
    {
        var resultado = await Handler()
            .Handle(new DecidirAsignacionTrabajadorCommand(_contrato.Id, _asignacion, DecisionAsignacionTrabajador.SinDecidir,
                EstadoAsignacionTrabajadorContrato.PendienteDeConfirmar), CancellationToken.None);

        resultado.Error.Should().Be(DecisionAsignacionTrabajadorErrores.DecisionSinIndicar);
        AssertNadaLlamadoNiAuditado();
        new DecidirAsignacionTrabajadorCommandValidator()
            .Validate(new DecidirAsignacionTrabajadorCommand(_contrato.Id, _asignacion, DecisionAsignacionTrabajador.SinDecidir,
                EstadoAsignacionTrabajadorContrato.PendienteDeConfirmar))
            .IsValid.Should().BeFalse();
    }

    // ── Límite de Trabajadores ───────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Con_el_limite_lleno_no_confirma_no_audita_y_lo_dice()
    {
        _decisor.Respuesta = RespuestaDecisionAsignacion.SuperaCupo;

        var resultado = await Handler().Handle(Confirmar(), CancellationToken.None);

        resultado.Error.Should().Be(DecisionAsignacionTrabajadorErrores.SuperaCupo);
        _decisor.Llamadas.Should().Equal((_contrato.Id, _asignacion, true));
        _auditoria.Registros.Should().BeEmpty();
        _transaccion.Deshechas.Should().Be(1);
    }

    // ── Centro de baja ──────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task Con_el_Centro_de_baja_no_confirma_ni_audita_y_lo_dice(int momento)
    {
        _decisor.Respuesta = RespuestaDecisionAsignacion.Confirmada;
        void DarDeBaja() => _contratos.CentrosDeBaja.Add(_contrato.CentroId);
        if (momento == 0)
            DarDeBaja();
        else if (momento == 1)
            _decisor.AlBloquear = DarDeBaja;
        else
            _decisor.AlDecidir = DarDeBaja;

        var resultado = await Handler().Handle(Confirmar(), CancellationToken.None);

        resultado.Error.Should().Be(DecisionAsignacionTrabajadorErrores.CentroDeBaja);
        resultado.Error.Mensaje.Should().Contain("está de baja");
        _decisor.Llamadas.Should().HaveCount(momento == 2 ? 1 : 0);
        _auditoria.Registros.Should().BeEmpty();
        _transaccion.Deshechas.Should().Be(1);
    }

    [Theory]
    [InlineData(RespuestaDecisionAsignacion.Rechazada)]
    [InlineData(RespuestaDecisionAsignacion.RechazadaTrasConfirmar)]
    public async Task Con_el_Centro_de_baja_si_rechaza_y_al_restaurarlo_vuelve_a_confirmar(RespuestaDecisionAsignacion respuesta)
    {
        _contratos.CentrosDeBaja.Add(_contrato.CentroId);
        _decisor.Respuesta = respuesta;

        var visto = respuesta == RespuestaDecisionAsignacion.RechazadaTrasConfirmar
            ? EstadoAsignacionTrabajadorContrato.Confirmada
            : EstadoAsignacionTrabajadorContrato.PendienteDeConfirmar;
        var rechazo = await Handler().Handle(Rechazar(visto), CancellationToken.None);
        rechazo.EsExitoso.Should().BeTrue();
        rechazo.Valor.Should().Be(ResultadoDecisionAsignacionTrabajador.Rechazada);
        _auditoria.Registros.Should().ContainSingle();

        _contratos.CentrosDeBaja.Clear();
        _decisor.Respuesta = RespuestaDecisionAsignacion.Confirmada;
        (await Handler().Handle(Confirmar(), CancellationToken.None)).Valor.Should().Be(ResultadoDecisionAsignacionTrabajador.Confirmada);
    }

    [Fact]
    public async Task Fuera_de_cartera_no_dice_que_el_Centro_esta_de_baja()
    {
        _contratos.CentrosDeBaja.Add(_contrato.CentroId);

        var resultado = await Handler(new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: []))
            .Handle(Confirmar(), CancellationToken.None);

        resultado.Error.Should().Be(DecisionAsignacionTrabajadorErrores.NoEncontrada);
    }

    // ── Transiciones y auditoría ───────────────────────────────────────────────────────

    [Theory]
    [InlineData(RespuestaDecisionAsignacion.Confirmada, true, "AsignacionConfirmada", "PendienteDeConfirmar", "Confirmada")]
    [InlineData(RespuestaDecisionAsignacion.Rechazada, false, "AsignacionRechazada", "PendienteDeConfirmar", "Rechazada")]
    [InlineData(RespuestaDecisionAsignacion.RechazadaTrasConfirmar, false, "AsignacionRechazada", "Confirmada", "Rechazada")]
    public async Task Una_transicion_deja_una_fila_de_auditoria_en_el_Tenant_TCE_con_el_actor_y_sin_datos_del_Trabajador(
        RespuestaDecisionAsignacion respuesta, bool confirmar, string accion, string antes, string despues)
    {
        _decisor.Respuesta = respuesta;

        var visto = Enum.Parse<EstadoAsignacionTrabajadorContrato>(antes);
        var resultado = await Handler().Handle(confirmar ? Confirmar() : Rechazar(visto), CancellationToken.None);

        resultado.Valor.Should().Be(confirmar ? ResultadoDecisionAsignacionTrabajador.Confirmada : ResultadoDecisionAsignacionTrabajador.Rechazada);
        _transaccion.Ejecutadas.Should().Be(1);
        _transaccion.Deshechas.Should().Be(0);
        var registro = _auditoria.Registros.Should().ContainSingle().Which;
        registro.Accion.Should().Be(accion);
        registro.EntidadTipo.Should().Be("AsignacionTrabajadorContratoAcceso");
        registro.EntidadId.Should().Be(_asignacion);
        registro.UsuarioId.Should().Be(_usuario);
        registro.ActorRealUsuarioId.Should().Be(_usuario);
        var antesJson = JsonDocument.Parse(registro.DatosAntes!).RootElement;
        var despuesJson = JsonDocument.Parse(registro.DatosDespues!).RootElement;
        antesJson.GetProperty("Estado").GetString().Should().Be(antes);
        despuesJson.GetProperty("Estado").GetString().Should().Be(despues);
        despuesJson.GetProperty("ContratoAccesoId").GetGuid().Should().Be(_contrato.Id);
        despuesJson.TryGetProperty("SuperandoCupo", out _).Should().BeFalse("el límite ya no se supera");
        registro.DatosDespues.Should().NotContain("Trabajador");
    }

    [Theory]
    [InlineData(RespuestaDecisionAsignacion.Confirmada, true)]
    [InlineData(RespuestaDecisionAsignacion.RechazadaTrasConfirmar, false)]
    public async Task Si_la_auditoria_no_se_guarda_la_transaccion_se_deshace_y_el_error_sube(
        RespuestaDecisionAsignacion respuesta, bool confirmar)
    {
        _decisor.Respuesta = respuesta;
        _auditoria.Falla = true;

        var orden = confirmar ? Confirmar() : Rechazar(EstadoAsignacionTrabajadorContrato.Confirmada);
        await FluentActions.Awaiting(() => Handler().Handle(orden, CancellationToken.None))
            .Should().ThrowAsync<InvalidOperationException>();

        _decisor.Llamadas.Should().ContainSingle("la función ya decidió dentro de la transacción");
        _transaccion.Ejecutadas.Should().Be(1);
        _transaccion.Deshechas.Should().Be(1, "sin fila de auditoría no hay decisión");
        _transaccion.Confirmadas.Should().Be(0);
    }

    [Theory]
    [InlineData(RespuestaDecisionAsignacion.RechazadaTrasConfirmar, EstadoAsignacionTrabajadorContrato.PendienteDeConfirmar)]
    [InlineData(RespuestaDecisionAsignacion.Rechazada, EstadoAsignacionTrabajadorContrato.Confirmada)]
    public async Task Si_la_asignacion_ya_no_estaba_como_se_vio_deshace_sin_auditar_y_lo_dice(
        RespuestaDecisionAsignacion respuesta, EstadoAsignacionTrabajadorContrato visto)
    {
        _decisor.Respuesta = respuesta;

        var resultado = await Handler().Handle(Rechazar(visto), CancellationToken.None);

        resultado.Error.Should().Be(DecisionAsignacionTrabajadorErrores.EstadoCambiado);
        resultado.Error.Should().NotBe(DecisionAsignacionTrabajadorErrores.CambioDeEquipo);
        _decisor.Llamadas.Should().ContainSingle();
        _auditoria.Registros.Should().BeEmpty();
        _transaccion.Deshechas.Should().Be(1, "lo que escribió la función se deshace con la transacción");
        _transaccion.Confirmadas.Should().Be(0);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Pedir_el_estado_que_ya_tiene_es_idempotente_y_no_audita(bool confirmar)
    {
        _decisor.Respuesta = RespuestaDecisionAsignacion.SinCambios;

        var resultado = await Handler().Handle(confirmar ? Confirmar() : Rechazar(), CancellationToken.None);

        resultado.Valor.Should().Be(ResultadoDecisionAsignacionTrabajador.SinCambios);
        _auditoria.Registros.Should().BeEmpty();
    }

    [Theory]
    [InlineData(RespuestaDecisionAsignacion.Retirada, "AsignacionTrabajador.Retirada")]
    [InlineData(RespuestaDecisionAsignacion.YaRechazada, "AsignacionTrabajador.YaRechazada")]
    [InlineData(RespuestaDecisionAsignacion.NoEncontrada, "AsignacionTrabajador.NoEncontrada")]
    [InlineData(RespuestaDecisionAsignacion.Denegado, "Inbound.SinCapacidad")]
    public async Task Una_retirada_una_rechazada_que_se_quiere_confirmar_o_la_negativa_de_la_base_no_escriben(
        RespuestaDecisionAsignacion respuesta, string codigo)
    {
        _decisor.Respuesta = respuesta;

        var resultado = await Handler().Handle(Confirmar(), CancellationToken.None);

        resultado.Error.Codigo.Should().Be(codigo == "Inbound.SinCapacidad" ? AutorizacionInboundErrores.SinCapacidad.Codigo : codigo);
        _auditoria.Registros.Should().BeEmpty();
        _transaccion.Deshechas.Should().Be(1);
    }

    [Fact]
    public async Task Rechazar_pasa_la_decision_y_nunca_la_confirmacion_del_cupo_por_omision()
    {
        _decisor.Respuesta = RespuestaDecisionAsignacion.Rechazada;

        await Handler().Handle(Rechazar(), CancellationToken.None);

        _decisor.Llamadas.Should().Equal((_contrato.Id, _asignacion, false));
    }

    // ── La cartera, otra vez bajo el bloqueo de la función y en cada intento (issue #2118) ──

    private AlcanceMemoizadoRevocableFalso CarteraQueSeRetira() =>
        new(new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: [_clienteEmpresarial]),
            new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: []));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Si_gana_la_retirada_relee_bajo_el_bloqueo_del_actor_y_no_llama_a_la_funcion(bool confirmar)
    {
        var alcance = CarteraQueSeRetira();
        _decisor.AlBloquear = () =>
        {
            _transaccion.Ejecutadas.Should().Be(1);
            alcance.Invalidaciones.Should().Be(0);
            alcance.Revocar();
        };

        var resultado = await Handler(alcance).Handle(confirmar ? Confirmar() : Rechazar(), CancellationToken.None);

        _decisor.Bloqueos.Should().Equal(_usuario);
        alcance.Invalidaciones.Should().Be(1);
        resultado.Error.Should().Be(DecisionAsignacionTrabajadorErrores.NoEncontrada);
        _decisor.Llamadas.Should().BeEmpty();
        _auditoria.Registros.Should().BeEmpty();
        _transaccion.Deshechas.Should().Be(1);
    }

    /// <summary>
    /// Todas las respuestas de la función salvo la negativa de la base: con la cartera retirada durante la espera, ninguna
    /// distingue «ya estaba así», «ya rechazada», «retirada» o «supera el cupo» de «no existe».
    /// </summary>
    [Theory]
    [InlineData(RespuestaDecisionAsignacion.Confirmada, true)]
    [InlineData(RespuestaDecisionAsignacion.Rechazada, false)]
    [InlineData(RespuestaDecisionAsignacion.RechazadaTrasConfirmar, false)]
    [InlineData(RespuestaDecisionAsignacion.SinCambios, true)]
    [InlineData(RespuestaDecisionAsignacion.SinCambios, false)]
    [InlineData(RespuestaDecisionAsignacion.SuperaCupo, true)]
    [InlineData(RespuestaDecisionAsignacion.YaRechazada, true)]
    [InlineData(RespuestaDecisionAsignacion.Retirada, true)]
    [InlineData(RespuestaDecisionAsignacion.NoEncontrada, true)]
    public async Task Con_la_cartera_retirada_mientras_la_funcion_espera_el_bloqueo_responde_no_encontrada_y_deshace_sin_auditar(
        RespuestaDecisionAsignacion respuesta, bool confirmar)
    {
        var alcance = CarteraQueSeRetira();
        _decisor.Respuesta = respuesta;
        _decisor.AlDecidir = alcance.Revocar;

        var resultado = await Handler(alcance).Handle(confirmar ? Confirmar() : Rechazar(), CancellationToken.None);

        resultado.Error.Should().Be(DecisionAsignacionTrabajadorErrores.NoEncontrada,
            "la cartera se vuelve a comprobar con los bloqueos de la función tomados, sin el alcance memoizado antes");
        _decisor.Llamadas.Should().ContainSingle();
        alcance.Invalidaciones.Should().Be(2);
        _auditoria.Registros.Should().BeEmpty();
        _transaccion.Deshechas.Should().Be(1, "la decisión de la función se deshace con la transacción");
        _transaccion.Confirmadas.Should().Be(0);
    }

    /// <summary>
    /// Con la negativa de la base (42501) la transacción queda abortada en PostgreSQL: el handler responde sin capacidad sin
    /// volver a leer el alcance, que en una transacción abortada fallaría (25P02) y daría un error en vez de la respuesta.
    /// </summary>
    [Fact]
    public async Task Con_la_negativa_de_la_base_responde_sin_capacidad_sin_volver_a_leer_la_cartera()
    {
        var alcance = CarteraQueSeRetira();
        _decisor.Respuesta = RespuestaDecisionAsignacion.Denegado;
        _decisor.AlDecidir = alcance.Revocar;

        var resultado = await Handler(alcance).Handle(Confirmar(), CancellationToken.None);

        resultado.Error.Should().Be(AutorizacionInboundErrores.SinCapacidad);
        alcance.Invalidaciones.Should().Be(1, "solo se invalida antes de la función, nunca tras la negativa");
        _auditoria.Registros.Should().BeEmpty();
        _transaccion.Deshechas.Should().Be(1);
    }

    [Fact]
    public async Task Con_la_cartera_vigente_tras_la_espera_decide_y_audita()
    {
        var alcance = CarteraQueSeRetira();
        _decisor.Respuesta = RespuestaDecisionAsignacion.Confirmada;
        _decisor.AlDecidir = () =>
        {
            _decisor.Bloqueos.Should().Equal(_usuario);
            alcance.Invalidaciones.Should().Be(1);
        };

        var resultado = await Handler(alcance).Handle(Confirmar(), CancellationToken.None);

        resultado.Valor.Should().Be(ResultadoDecisionAsignacionTrabajador.Confirmada);
        alcance.Invalidaciones.Should().Be(2);
        _auditoria.Registros.Should().ContainSingle();
        _transaccion.Confirmadas.Should().Be(1);
    }

    [Fact]
    public async Task Un_reintento_de_la_estrategia_de_ejecucion_vuelve_a_comprobar_la_cartera_y_no_decide_con_la_del_primer_intento()
    {
        var alcance = CarteraQueSeRetira();
        _decisor.Respuesta = RespuestaDecisionAsignacion.Confirmada;
        // El rollback del primer intento se lleva su fila de auditoría; después, la cartera se retira antes del segundo.
        var reintento = new TransaccionQueReintentaUnaVez(alcance, entreIntentos: () =>
        {
            _auditoria.Registros.Clear();
            alcance.Revocar();
        });

        var resultado = await Handler(alcance, transaccion: reintento).Handle(Confirmar(), CancellationToken.None);

        resultado.Error.Should().Be(DecisionAsignacionTrabajadorErrores.NoEncontrada,
            "el segundo intento decide con la cartera de ese intento, no con la autorización del primero");
        reintento.Intentos.Should().Be(2);
        _decisor.Bloqueos.Should().Equal(_usuario, _usuario);
        _decisor.Llamadas.Should().ContainSingle("el segundo intento ya no puede decidir");
        _auditoria.Registros.Should().BeEmpty("el primer intento se deshizo y el segundo no llega a auditar");
    }

    [Fact]
    public async Task Con_la_respuesta_de_la_confirmacion_perdida_devuelve_lo_decidido_sin_repetir()
    {
        _decisor.Respuesta = RespuestaDecisionAsignacion.Confirmada;
        var transaccion = new TransaccionSinRespuestaAlConfirmar(
            alRepetir: () => _decisor.Respuesta = RespuestaDecisionAsignacion.SinCambios);

        var resultado = await Handler(transaccion: transaccion).Handle(Confirmar(), CancellationToken.None);

        resultado.Valor.Should().Be(ResultadoDecisionAsignacionTrabajador.Confirmada);
        _decisor.Llamadas.Should().ContainSingle();
        _auditoria.Registros.Should().ContainSingle();
    }

    /// <summary>
    /// El COMMIT se confirma y su respuesta se pierde: con recuperación se devuelve el resultado de ese intento; sin ella, la
    /// estrategia de ejecución repite la operación.
    /// </summary>
    private sealed class TransaccionSinRespuestaAlConfirmar(Action alRepetir) : ITransaccionDeComando
    {
        public async Task<Result> EjecutarAsync(Func<CancellationToken, Task<Result>> operacion, CancellationToken cancellationToken = default)
        {
            await operacion(cancellationToken);
            alRepetir();
            return await operacion(cancellationToken);
        }

        public Task<Result> EjecutarConRecuperacionAsync(
            Func<CancellationToken, Task<Result>> operacion, CancellationToken cancellationToken = default) => operacion(cancellationToken);
    }

    /// <summary>
    /// Como <c>TransaccionDeComando</c> bajo <c>NpgsqlRetryingExecutionStrategy</c>: el primer intento falla de forma
    /// transitoria después de la operación (se deshace, con lo que hubiera auditado), <paramref name="entreIntentos"/> simula
    /// lo que otra transacción confirmó entretanto y el segundo intento empieza con el alcance sin memoizar.
    /// </summary>
    private sealed class TransaccionQueReintentaUnaVez(IInvalidadorAlcance invalidador, Action entreIntentos) : ITransaccionDeComando
    {
        public int Intentos { get; private set; }

        public async Task<Result> EjecutarAsync(Func<CancellationToken, Task<Result>> operacion, CancellationToken cancellationToken = default)
        {
            Intentos++;
            invalidador.Invalidar();
            await operacion(cancellationToken);

            entreIntentos();
            Intentos++;
            invalidador.Invalidar();
            return await operacion(cancellationToken);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Si_solo_autoriza_una_incorporacion_no_bloqueada_deshace_sin_auditar(bool duranteLaFuncion)
    {
        var anterior = Guid.NewGuid();
        var nueva = Guid.NewGuid();
        var alcance = new CarteraDeEquipo([_clienteEmpresarial], anterior);
        _decisor.Equipo.Add(anterior);
        _decisor.Respuesta = RespuestaDecisionAsignacion.Confirmada;
        if (duranteLaFuncion)
            _decisor.AlDecidir = () => alcance.Miembros = [nueva];
        else
            _decisor.AlBloquear = () => alcance.Miembros = [nueva];

        var resultado = await Handler(alcance).Handle(Confirmar(), CancellationToken.None);

        resultado.Error.Should().Be(DecisionAsignacionTrabajadorErrores.CambioDeEquipo);
        _decisor.Bloqueos.Should().Equal(_usuario);
        _decisor.Llamadas.Should().HaveCount(duranteLaFuncion ? 1 : 0);
        _transaccion.Deshechas.Should().Be(1);
        _auditoria.Registros.Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Si_se_retira_la_unica_cartera_y_se_incorpora_un_miembro_sin_cartera_devuelve_no_encontrada(bool duranteLaFuncion)
    {
        var anterior = Guid.NewGuid();
        var visibles = new List<Guid> { _clienteEmpresarial };
        var alcance = new CarteraDeEquipo(visibles, anterior);
        _decisor.Equipo.Add(anterior);
        _decisor.Respuesta = RespuestaDecisionAsignacion.Confirmada;

        void CambiarEquipo()
        {
            visibles.Clear();
            alcance.Miembros = [anterior, Guid.NewGuid()];
        }

        if (duranteLaFuncion)
            _decisor.AlDecidir = CambiarEquipo;
        else
            _decisor.AlBloquear = CambiarEquipo;

        var resultado = await Handler(alcance).Handle(Confirmar(), CancellationToken.None);

        resultado.Error.Should().Be(DecisionAsignacionTrabajadorErrores.NoEncontrada);
        _decisor.Llamadas.Should().HaveCount(duranteLaFuncion ? 1 : 0);
        _transaccion.Deshechas.Should().Be(1);
        _auditoria.Registros.Should().BeEmpty();
    }

    [Fact]
    public async Task Una_incorporacion_no_impide_decidir_si_basta_la_cartera_de_un_miembro_bloqueado()
    {
        var anterior = Guid.NewGuid();
        var alcance = new CarteraDeEquipo([_clienteEmpresarial], anterior);
        _decisor.Equipo.Add(anterior);
        _decisor.AlBloquear = () => alcance.Miembros = [Guid.NewGuid(), anterior];
        _decisor.Respuesta = RespuestaDecisionAsignacion.Rechazada;

        var resultado = await Handler(alcance).Handle(Rechazar(), CancellationToken.None);

        resultado.Valor.Should().Be(ResultadoDecisionAsignacionTrabajador.Rechazada);
        _decisor.Bloqueos.Should().Equal(_usuario);
        _transaccion.Confirmadas.Should().Be(1);
        _auditoria.Registros.Should().ContainSingle();
    }

    private sealed class CarteraDeEquipo(IReadOnlyList<Guid> clientesEmpresarialesVisibles, Guid inicial)
        : AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: clientesEmpresarialesVisibles)
    {
        public IReadOnlyList<Guid> Miembros { get; set; } = [inicial];

        public override Task<IReadOnlyList<Guid>?> ObtenerClientesEmpresarialesConEquipoBloqueadoAsync(
            EquipoBloqueado equipo, CancellationToken cancellationToken = default) =>
            equipo.Acotar(Miembros).Count > 0
                ? ObtenerClienteIdsVisiblesAsync(cancellationToken)
                : Task.FromResult<IReadOnlyList<Guid>?>([]);
    }

    private sealed class DecisorFalso : IDecisorAsignacionTrabajadorTce
    {
        public List<Guid> Bloqueos { get; } = [];
        public List<Guid> Equipo { get; } = [];
        public Action? AlBloquear { get; set; }

        public Task<IReadOnlySet<Guid>> BloquearCarteraAsync(Guid usuarioId, CancellationToken cancellationToken = default)
        {
            Bloqueos.Add(usuarioId);
            var bloqueados = Equipo.Append(usuarioId).ToHashSet();
            AlBloquear?.Invoke();
            return Task.FromResult<IReadOnlySet<Guid>>(bloqueados);
        }

        public RespuestaDecisionAsignacion Respuesta { get; set; } = RespuestaDecisionAsignacion.NoEncontrada;
        public List<(Guid Contrato, Guid Asignacion, bool Confirmar)> Llamadas { get; } = [];

        /// <summary>Lo que otra transacción confirma mientras la función espera los bloqueos del contrato y la asignación.</summary>
        public Action? AlDecidir { get; set; }

        public Task<RespuestaDecisionAsignacion> DecidirAsync(
            Guid contratoAccesoId, Guid asignacionId, bool confirmar, CancellationToken cancellationToken = default)
        {
            Llamadas.Add((contratoAccesoId, asignacionId, confirmar));
            AlDecidir?.Invoke();
            return Task.FromResult(Respuesta);
        }
    }

    private sealed class AuditoriaFalsa : IRegistroAccesoDatoSensibleRepository
    {
        public List<RegistroAuditoria> Registros { get; } = [];

        /// <summary>Si es cierto, guardar lanza, como una base que no acepta la fila.</summary>
        public bool Falla { get; set; }

        public Task GuardarAsync(RegistroAuditoria registro, CancellationToken cancellationToken = default)
        {
            if (Falla)
                throw new InvalidOperationException("Auditoría caída (simulada).");
            Registros.Add(registro);
            return Task.CompletedTask;
        }
    }

    private sealed class SesionFija(SesionPrivilegiadaActiva? revalidar) : ISesionPrivilegiadaActual
    {
        public Task<SesionPrivilegiadaActiva?> ObtenerAsync(CancellationToken cancellationToken = default) => Task.FromResult<SesionPrivilegiadaActiva?>(null);

        public Task<SesionPrivilegiadaActiva?> RevalidarAsync(CancellationToken cancellationToken = default) => Task.FromResult(revalidar);
    }

    private sealed class ActorFijo(ActorAuditoria actor) : IActorAuditoria
    {
        public Task<ActorAuditoria> ObtenerAsync() => Task.FromResult(actor);
        public ActorAuditoria? ObtenerSiYaEstaResuelto() => actor;
    }

    private sealed class AutorizacionInboundSoloCon(CapacidadInbound concedida) : IAutorizacionInbound
    {
        public Task<bool> TieneAsync(CapacidadInbound capacidad, CancellationToken cancellationToken) => Task.FromResult(capacidad == concedida);
    }
}
