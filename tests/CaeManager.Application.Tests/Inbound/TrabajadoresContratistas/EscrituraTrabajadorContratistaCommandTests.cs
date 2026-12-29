using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.TrabajadoresContratistas;
using CaeManager.Application.Inbound.TrabajadoresContratistas.Commands;
using CaeManager.Application.Plataforma;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Common;
using CaeManager.Application.Tests.Inbound.ContratosAcceso;
using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Trabajadores;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Inbound.TrabajadoresContratistas;

/// <summary>
/// El alta y la corrección de un Trabajador del Tenant TEC por el Tenant TCE, con la función de la base sustituida por un doble
/// que anota la llamada: quién no llega a llamarla, qué se le pasa y qué se confirma. Lo que comprueba la función (contrato,
/// autorización de lectura, relación, límite, registro) lo mide la integración, solo en CI.
/// </summary>
public class EscrituraTrabajadorContratistaCommandTests
{
    private const string Dni = "12345678Z";

    private readonly Guid _clienteEmpresarial = Guid.NewGuid();
    private readonly Guid _usuario = Guid.NewGuid();
    private readonly Guid _trabajador = Guid.NewGuid();
    private readonly Guid _version = Guid.NewGuid();
    private readonly ContratosAccesoQueryContextFalso _contratos = new();
    private readonly EscritorFalso _escritor = new();
    private readonly TransaccionDeComandoFalsa _transaccion = new();
    private readonly ContratoAcceso _contrato;
    private readonly ContratoAcceso _otro;

    public EscrituraTrabajadorContratistaCommandTests()
    {
        _contrato = Contrato(_clienteEmpresarial);
        _otro = Contrato(_clienteEmpresarial);
    }

    private ContratoAcceso Contrato(Guid clienteEmpresarial)
    {
        var contrato = ContratoAcceso.Crear(clienteEmpresarial, Guid.NewGuid(), Guid.NewGuid(), new DateOnly(2026, 3, 1), null, null);
        contrato.VincularTenantContratista(Guid.NewGuid());
        _contratos.ListaContratos.Add(contrato);
        return contrato;
    }

    private static DisponibilidadEscrituraTrabajadoresContratistas Interruptor(
        string? opcion = "true", string? despliegue = null, string entorno = "Development") =>
        new(entorno, () => opcion, () => despliegue);

    private Task<Result<ResultadoEscrituraTrabajadorContratista>> Ejecutar(bool alta,
        IAlcanceDatosService? alcance = null, IAutorizacionInbound? autorizacion = null, ISesionPrivilegiadaActual? sesion = null,
        ActorAuditoria? actor = null, ITransaccionDeComando? transaccion = null,
        DisponibilidadEscrituraTrabajadoresContratistas? interruptor = null, bool sinInterruptor = false,
        Guid? contrato = null, IReadOnlyList<Guid>? destinos = null)
    {
        autorizacion ??= new AutorizacionInboundQuePermite();
        alcance ??= new AlcanceDatosServiceFalso();
        sesion ??= new SesionFija(null);
        transaccion ??= _transaccion;
        var actorAuditoria = new ActorFijo(actor ?? ActorAuditoria.Normal(_usuario));
        var invalidador = alcance as IInvalidadorAlcance ?? new InvalidadorAlcanceInerte();
        var disponibilidad = sinInterruptor ? null : interruptor ?? Interruptor();
        return alta
            ? new DarDeAltaTrabajadorContratistaCommandHandler(autorizacion, alcance, sesion, actorAuditoria, _contratos, _escritor,
                    transaccion, invalidador, disponibilidad)
                .Handle(new DarDeAltaTrabajadorContratistaCommand(contrato ?? _contrato.Id, " Ana ", "Pérez", "12345678-z", " ",
                    TipoContratacion.CuentaAjena, destinos ?? []), CancellationToken.None)
            : new CorregirTrabajadorContratistaCommandHandler(autorizacion, alcance, sesion, actorAuditoria, _contratos, _escritor,
                    transaccion, invalidador, disponibilidad)
                .Handle(new CorregirTrabajadorContratistaCommand(contrato ?? _contrato.Id, _trabajador, _version, " Ana ", "Pérez",
                    "12345678-z", "Soldadora", destinos ?? []), CancellationToken.None);
    }

    private void AssertNadaLlamado()
    {
        _escritor.Bloqueos.Should().BeEmpty();
        _escritor.Llamadas.Should().BeEmpty();
        _transaccion.Ejecutadas.Should().Be(0);
    }

    // ── Autoridad, antes de abrir la transacción ────────────────────────────────────────

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Sin_GestionarInbound_o_desde_el_portal_no_llama_a_la_funcion(bool alta)
    {
        foreach (var capacidad in Enum.GetValues<CapacidadInbound>().Where(c => c != CapacidadInbound.GestionarInbound))
            (await Ejecutar(alta, autorizacion: new AutorizacionInboundSoloCon(capacidad))).Error
                .Should().Be(AutorizacionInboundErrores.SinCapacidad, $"{capacidad} no escribe");

        (await Ejecutar(alta, new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: null, ladoDeGestion: false)))
            .Error.Should().Be(AutorizacionInboundErrores.SinCapacidad);
        AssertNadaLlamado();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Bajo_impersonacion_o_con_Sesion_Privilegiada_o_sin_persona_no_escribe(bool alta)
    {
        var sesion = new SesionPrivilegiadaActiva(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            default(CaeManager.Domain.Plataforma.CapacidadPrivilegio), null);
        Result<ResultadoEscrituraTrabajadorContratista>[] negadas =
        [
            await Ejecutar(alta, actor: ActorAuditoria.Normal(_usuario) with { UsuarioSimuladoId = Guid.NewGuid() }),
            await Ejecutar(alta, sesion: new SesionFija(sesion)),
            await Ejecutar(alta, actor: ActorAuditoria.SinResolver),
            await Ejecutar(alta, actor: ActorAuditoria.Normal(_usuario) with { Via = TipoViaAcceso.SesionPrivilegiada }),
            await Ejecutar(alta, actor: ActorAuditoria.Normal(_usuario) with { Via = TipoViaAcceso.Desconocida }),
        ];

        negadas.Should().OnlyContain(r => r.EsFallido && r.Error == EscrituraTrabajadorContratistaErrores.SinActuarEnNombreDeOtro);
        AssertNadaLlamado();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Un_contrato_inexistente_o_fuera_de_la_cartera_responde_lo_mismo_que_la_funcion(bool alta)
    {
        var ajeno = Contrato(Guid.NewGuid());
        // El Centro ajeno se ve: lo que niega el contrato ajeno es solo la cartera.
        var cartera = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: [_clienteEmpresarial],
            centroIdsVisibles: [_contrato.CentroId, _otro.CentroId, ajeno.CentroId]);
        var sinElOtroCentro = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: [_clienteEmpresarial],
            centroIdsVisibles: [_contrato.CentroId]);
        Result<ResultadoEscrituraTrabajadorContratista>[] negadas =
        [
            await Ejecutar(alta, contrato: Guid.NewGuid()),
            await Ejecutar(alta, cartera, contrato: ajeno.Id),
            await Ejecutar(alta, cartera, destinos: [_contrato.Id, ajeno.Id]),
            await Ejecutar(alta, cartera, destinos: [_contrato.Id, Guid.NewGuid()]),
            await Ejecutar(alta, sinElOtroCentro, contrato: _otro.Id),
            await Ejecutar(alta, sinElOtroCentro, destinos: [_contrato.Id, _otro.Id]),
        ];

        negadas.Should().OnlyContain(r => r.EsFallido && r.Error == EscrituraTrabajadorContratistaErrores.NoEncontrada);
        AssertNadaLlamado();

        _escritor.Respuesta = RespuestaEscrituraTrabajador.NoEncontrada;
        (await Ejecutar(alta, cartera)).Error.Should().Be(EscrituraTrabajadorContratistaErrores.NoEncontrada);
        _escritor.Llamadas.Should().ContainSingle("el contrato propio sí llega a la función");
    }

    // ── El interruptor ──────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("true", "produccion", "Production")]
    [InlineData("true", "produccion", "Development")]
    [InlineData("true", "staging,produccion", "Production")]
    [InlineData("true", null, "Production")]
    [InlineData("true", "otro", "Production")]
    [InlineData(null, "staging", "Production")]
    [InlineData("false", null, "Development")]
    public async Task Apagada_no_escribe_ni_abre_la_transaccion(string? opcion, string? despliegue, string entorno)
    {
        foreach (var alta in new[] { true, false })
            (await Ejecutar(alta, interruptor: Interruptor(opcion, despliegue, entorno))).Error
                .Should().Be(EscrituraTrabajadorContratistaErrores.NoDisponible);
        AssertNadaLlamado();
    }

    [Fact]
    public async Task Sin_registrar_el_interruptor_no_escribe()
    {
        (await Ejecutar(alta: true, sinInterruptor: true)).Error.Should().Be(EscrituraTrabajadorContratistaErrores.NoDisponible);
        (await Ejecutar(alta: false, sinInterruptor: true)).Error.Should().Be(EscrituraTrabajadorContratistaErrores.NoDisponible);
        AssertNadaLlamado();
    }

    [Fact]
    public void Encendida_solo_abre_en_staging_y_en_Development()
    {
        Interruptor("true", "staging", "Production").Disponible.Should().BeTrue();
        Interruptor("true").Disponible.Should().BeTrue();
    }

    [Fact]
    public async Task Si_se_apaga_entre_la_primera_comprobacion_y_la_transaccion_no_llama_a_la_funcion()
    {
        var lecturas = 0;
        var interruptor = new DisponibilidadEscrituraTrabajadoresContratistas(
            "Development", () => ++lecturas == 1 ? "true" : null, () => null);

        (await Ejecutar(alta: true, interruptor: interruptor)).Error.Should().Be(EscrituraTrabajadorContratistaErrores.NoDisponible);

        _escritor.Llamadas.Should().BeEmpty();
        _transaccion.Deshechas.Should().Be(1);
    }

    // ── Lo que recibe la función ────────────────────────────────────────────────────────

    [Fact]
    public async Task El_alta_pasa_los_datos_normalizados_y_un_Id_nuevo()
    {
        _escritor.Respuesta = RespuestaEscrituraTrabajador.Creado;

        var resultado = await Ejecutar(alta: true, destinos: [_contrato.Id, _otro.Id]);

        var llamada = _escritor.Llamadas.Should().ContainSingle().Which;
        llamada.Contrato.Should().Be(_contrato.Id);
        llamada.Datos.Should().Be(new DatosTrabajadorContratista("Ana", "Pérez", Dni, null));
        llamada.Trabajador.Should().NotBeEmpty();
        llamada.Via.Should().Be(new ViaDeRegistro(TipoViaAccesoAuditoria.Normal, null));
        llamada.Destinos.Select(d => d.ContratoAccesoId).Should().Equal(_contrato.Id, _otro.Id);
        llamada.Destinos.Select(d => d.AsignacionId).Should().OnlyHaveUniqueItems().And.NotContain(Guid.Empty);
        resultado.Valor.TrabajadorId.Should().Be(llamada.Trabajador);
        _escritor.Bloqueos.Should().Equal(_usuario);
        _transaccion.Confirmadas.Should().Be(1);
    }

    [Fact]
    public async Task Si_el_contrato_del_alta_no_es_un_destino_se_usa_el_primer_destino()
    {
        _escritor.Respuesta = RespuestaEscrituraTrabajador.Creado;

        await Ejecutar(alta: true, destinos: [_otro.Id]);

        _escritor.Llamadas.Single().Contrato.Should().Be(_otro.Id);
    }

    [Fact]
    public async Task La_correccion_pasa_la_ficha_su_version_y_el_contrato_de_la_relacion()
    {
        _escritor.Respuesta = RespuestaEscrituraTrabajador.Corregido;

        var resultado = await Ejecutar(alta: false, destinos: [_otro.Id]);

        var llamada = _escritor.Llamadas.Should().ContainSingle().Which;
        (llamada.Contrato, llamada.Trabajador, llamada.Version).Should().Be((_contrato.Id, _trabajador, _version));
        llamada.Datos.Should().Be(new DatosTrabajadorContratista("Ana", "Pérez", Dni, "Soldadora"));
        resultado.Valor.SinCambios.Should().BeFalse();
    }

    [Fact]
    public async Task La_via_es_la_de_la_auditoria_general()
    {
        _escritor.Respuesta = RespuestaEscrituraTrabajador.Corregido;
        var (operacion, encargo) = (Guid.NewGuid(), Guid.NewGuid());
        var delegado = ActorAuditoria.Normal(_usuario) with { Via = TipoViaAcceso.OperacionDelegada, ViaAccesoId = operacion };

        await Ejecutar(alta: false, actor: delegado);
        await Ejecutar(alta: false, actor: delegado with { EncargoAdministracionId = encargo });

        _escritor.Llamadas.Select(l => l.Via).Should().Equal(
            new ViaDeRegistro(TipoViaAccesoAuditoria.OperacionDelegada, operacion),
            new ViaDeRegistro(TipoViaAccesoAuditoria.EncargoAdministracion, encargo));
    }

    // ── Lo que se confirma y lo que se deshace ──────────────────────────────────────────

    [Theory]
    [InlineData(RespuestaEscrituraTrabajador.DniExistente, "TrabajadorContratista.DniExistente")]
    [InlineData(RespuestaEscrituraTrabajador.SuperaCupo, "TrabajadorContratista.LimiteLleno")]
    [InlineData(RespuestaEscrituraTrabajador.NoEncontrada, "TrabajadorContratista.NoEncontrada")]
    [InlineData(RespuestaEscrituraTrabajador.Conflicto, ConcurrenciaOptimista.CodigoConflicto)]
    public async Task Una_negativa_de_la_funcion_se_confirma_para_no_perder_su_registro_ni_la_cuenta_del_limite(
        RespuestaEscrituraTrabajador respuesta, string codigo)
    {
        _escritor.Respuesta = respuesta;

        var resultado = await Ejecutar(alta: false);

        resultado.Error.Codigo.Should().Be(codigo);
        _transaccion.Confirmadas.Should().Be(1);
        _transaccion.Deshechas.Should().Be(0);
    }

    [Theory]
    [InlineData(RespuestaEscrituraTrabajador.Denegado)]
    [InlineData(RespuestaEscrituraTrabajador.LimiteDeIntentos)]
    public async Task Si_la_base_aborta_la_transaccion_se_deshace_sin_volver_a_leer_la_cartera(RespuestaEscrituraTrabajador respuesta)
    {
        var alcance = CarteraQueSeRetira();
        _escritor.Respuesta = respuesta;

        var resultado = await Ejecutar(alta: true, alcance);

        resultado.Error.Should().Be(respuesta == RespuestaEscrituraTrabajador.Denegado
            ? AutorizacionInboundErrores.SinCapacidad
            : EscrituraTrabajadorContratistaErrores.LimiteDeIntentos);
        alcance.Invalidaciones.Should().Be(1, "leer en una transacción abortada fallaría");
        _transaccion.Deshechas.Should().Be(1);
    }

    [Fact]
    public async Task Los_destinos_que_ya_esperaban_confirmacion_se_devuelven_aparte()
    {
        _escritor.Respuesta = RespuestaEscrituraTrabajador.SinCambios;
        _escritor.PorConfirmar = [_otro.Id];

        var resultado = await Ejecutar(alta: false, destinos: [_otro.Id]);

        resultado.Valor.Should().BeEquivalentTo(new ResultadoEscrituraTrabajadorContratista(_trabajador, true, [_otro.Id]));
    }

    // ── La cartera, otra vez bajo el bloqueo ────────────────────────────────────────────

    private AlcanceMemoizadoRevocableFalso CarteraQueSeRetira() =>
        new(new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: [_clienteEmpresarial],
                centroIdsVisibles: [_contrato.CentroId, _otro.CentroId]),
            new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: [],
                centroIdsVisibles: [_contrato.CentroId, _otro.CentroId]));

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task Con_la_cartera_retirada_durante_la_espera_se_deshace_sin_decir_la_respuesta(bool alta, bool duranteLaFuncion)
    {
        var alcance = CarteraQueSeRetira();
        _escritor.Respuesta = RespuestaEscrituraTrabajador.DniExistente;
        if (duranteLaFuncion)
            _escritor.AlEscribir = alcance.Revocar;
        else
            _escritor.AlBloquear = alcance.Revocar;

        var resultado = await Ejecutar(alta, alcance);

        resultado.Error.Should().Be(EscrituraTrabajadorContratistaErrores.NoEncontrada);
        _escritor.Llamadas.Should().HaveCount(duranteLaFuncion ? 1 : 0);
        _transaccion.Deshechas.Should().Be(1);
    }

    [Theory]
    [InlineData(true, false, true)]
    [InlineData(false, false, true)]
    [InlineData(true, true, true)]
    [InlineData(false, true, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    public async Task Una_incorporacion_al_equipo_sin_bloquear_no_autoriza_y_solo_se_nombra_si_daria_acceso(
        bool alta, bool duranteLaFuncion, bool conCartera)
    {
        var visibles = new List<Guid> { _clienteEmpresarial };
        var alcance = new CarteraDeEquipo(visibles, [_contrato.CentroId, _otro.CentroId], _usuario);
        Action incorporar = () =>
        {
            alcance.Miembros = [Guid.NewGuid()];
            if (!conCartera)
                visibles.Clear();
        };
        _escritor.Respuesta = alta ? RespuestaEscrituraTrabajador.Creado : RespuestaEscrituraTrabajador.Corregido;
        if (duranteLaFuncion)
            _escritor.AlEscribir = incorporar;
        else
            _escritor.AlBloquear = incorporar;

        var resultado = await Ejecutar(alta, alcance);

        resultado.Error.Should().Be(conCartera
            ? EscrituraTrabajadorContratistaErrores.CambioDeEquipo
            : EscrituraTrabajadorContratistaErrores.NoEncontrada);
        _escritor.Bloqueos.Should().Equal(_usuario);
        _escritor.Llamadas.Should().HaveCount(duranteLaFuncion ? 1 : 0);
        _transaccion.Deshechas.Should().Be(1);
        alcance.TomadosPorLaPersona.Should().NotBeEmpty().And.OnlyContain(t => t, "el equipo se acota con las cuentas que retuvo quien escribe");
    }

    private sealed class CarteraDeEquipo(IReadOnlyList<Guid> clientesEmpresariales, IReadOnlyList<Guid> centros, Guid persona)
        : AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: clientesEmpresariales, centroIdsVisibles: centros)
    {
        private readonly Guid _persona = persona;

        public IReadOnlyList<Guid> Miembros { get; set; } = [persona];
        public List<bool> TomadosPorLaPersona { get; } = [];

        public override Task<IReadOnlyList<Guid>?> ObtenerClientesEmpresarialesConEquipoBloqueadoAsync(
            EquipoBloqueado equipo, CancellationToken cancellationToken = default)
        {
            TomadosPorLaPersona.Add(equipo.LoTomo(_persona));
            return equipo.Acotar(Miembros).Count > 0
                ? ObtenerClienteIdsVisiblesAsync(cancellationToken)
                : Task.FromResult<IReadOnlyList<Guid>?>([]);
        }
    }

    // ── Centro de baja ──────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(true, false, 0)]
    [InlineData(true, false, 1)]
    [InlineData(true, false, 2)]
    [InlineData(true, true, 0)]
    [InlineData(true, true, 1)]
    [InlineData(true, true, 2)]
    [InlineData(false, true, 0)]
    [InlineData(false, true, 1)]
    [InlineData(false, true, 2)]
    public async Task Con_el_Centro_de_baja_no_entra_un_Trabajador_nuevo_y_lo_dice(bool alta, bool comoDestino, int momento)
    {
        _escritor.Respuesta = alta ? RespuestaEscrituraTrabajador.Creado : RespuestaEscrituraTrabajador.Corregido;
        void DarDeBaja() => _contratos.CentrosDeBaja.Add(comoDestino ? _otro.CentroId : _contrato.CentroId);
        if (momento == 0)
            DarDeBaja();
        else if (momento == 1)
            _escritor.AlBloquear = DarDeBaja;
        else
            _escritor.AlEscribir = DarDeBaja;

        var resultado = await Ejecutar(alta, destinos: comoDestino ? [_contrato.Id, _otro.Id] : []);

        resultado.Error.Should().Be(EscrituraTrabajadorContratistaErrores.CentroDeBaja);
        resultado.Error.Mensaje.Should().Contain("está de baja");
        _escritor.Llamadas.Should().HaveCount(momento == 2 ? 1 : 0);
        _transaccion.Ejecutadas.Should().Be(momento == 0 ? 0 : 1);
        _transaccion.Deshechas.Should().Be(momento == 0 ? 0 : 1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Con_el_Centro_de_baja_se_corrige_a_quien_ya_estaba_en_el(bool conOtroDestino)
    {
        _contratos.CentrosDeBaja.Add(_contrato.CentroId);
        _escritor.Respuesta = RespuestaEscrituraTrabajador.Corregido;

        var resultado = await Ejecutar(false, destinos: conOtroDestino ? [_otro.Id] : []);

        resultado.EsExitoso.Should().BeTrue();
        _escritor.Llamadas.Should().ContainSingle();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Fuera_de_la_cartera_no_se_dice_que_el_Centro_esta_de_baja(bool alta)
    {
        var ajeno = Contrato(Guid.NewGuid());
        _contratos.CentrosDeBaja.Add(ajeno.CentroId);
        var cartera = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: [_clienteEmpresarial],
            centroIdsVisibles: [_contrato.CentroId, _otro.CentroId, ajeno.CentroId]);

        (await Ejecutar(alta, cartera, destinos: [ajeno.Id])).Error.Should().Be(EscrituraTrabajadorContratistaErrores.NoEncontrada);
        AssertNadaLlamado();
    }

    [Fact]
    public async Task Un_reintento_repite_los_mismos_identificadores()
    {
        _escritor.Respuesta = RespuestaEscrituraTrabajador.Creado;
        var reintento = new TransaccionQueReintentaUnaVez();

        var resultado = await Ejecutar(alta: true, transaccion: reintento, destinos: [_contrato.Id]);

        _escritor.Llamadas.Should().HaveCount(2);
        _escritor.Llamadas[1].Trabajador.Should().Be(_escritor.Llamadas[0].Trabajador);
        _escritor.Llamadas[1].Destinos.Should().Equal(_escritor.Llamadas[0].Destinos);
        resultado.Valor.TrabajadorId.Should().Be(_escritor.Llamadas[0].Trabajador);
    }

    // ── Forma ───────────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("12345678A")]
    [InlineData("")]
    [InlineData("SIN DNI")]
    public void Un_documento_no_valido_no_pasa_la_validacion(string dni)
    {
        new DarDeAltaTrabajadorContratistaCommandValidator().Validate(new DarDeAltaTrabajadorContratistaCommand(
            _contrato.Id, "Ana", "Pérez", dni, null, TipoContratacion.CuentaAjena, [])).IsValid.Should().BeFalse();
        new CorregirTrabajadorContratistaCommandValidator().Validate(new CorregirTrabajadorContratistaCommand(
            _contrato.Id, _trabajador, _version, "Ana", "Pérez", dni, null, [])).IsValid.Should().BeFalse();
    }

    [Theory]
    [InlineData("12345678-z")]
    [InlineData("X1234567L")]
    [InlineData("PAB123456")]
    public void Un_DNI_un_NIE_y_un_pasaporte_validos_pasan(string documento) =>
        new CorregirTrabajadorContratistaCommandValidator().Validate(new CorregirTrabajadorContratistaCommand(
            _contrato.Id, _trabajador, _version, "Ana", "Pérez", documento, null, [_otro.Id])).IsValid.Should().BeTrue();

    [Fact]
    public void Los_destinos_repetidos_vacios_o_por_encima_del_tope_no_pasan()
    {
        IReadOnlyList<Guid>[] malos =
            [[_otro.Id, _otro.Id], [Guid.Empty], [.. Enumerable.Range(0, 101).Select(_ => Guid.NewGuid())]];
        foreach (var destinos in malos)
            new DarDeAltaTrabajadorContratistaCommandValidator().Validate(new DarDeAltaTrabajadorContratistaCommand(
                _contrato.Id, "Ana", "Pérez", Dni, null, TipoContratacion.CuentaAjena, destinos)).IsValid.Should().BeFalse();
    }

    private sealed record Llamada(Guid Contrato, Guid Trabajador, Guid? Version, DatosTrabajadorContratista Datos,
        IReadOnlyList<DestinoTrabajadorContratista> Destinos, ViaDeRegistro Via);

    private sealed class EscritorFalso : IEscritorTrabajadoresContratistas
    {
        public List<Guid> Bloqueos { get; } = [];
        public List<Llamada> Llamadas { get; } = [];
        public RespuestaEscrituraTrabajador Respuesta { get; set; } = RespuestaEscrituraTrabajador.NoEncontrada;
        public IReadOnlyList<Guid> PorConfirmar { get; set; } = [];
        public Action? AlBloquear { get; set; }
        public Action? AlEscribir { get; set; }

        public Task<IReadOnlySet<Guid>> BloquearCarteraAsync(Guid usuarioId, CancellationToken cancellationToken = default)
        {
            Bloqueos.Add(usuarioId);
            AlBloquear?.Invoke();
            return Task.FromResult<IReadOnlySet<Guid>>(new HashSet<Guid> { usuarioId });
        }

        public Task<EscrituraTrabajadorLeida> DarDeAltaAsync(Guid contratoAccesoId, Guid trabajadorId, DatosTrabajadorContratista datos,
            TipoContratacion tipoContratacion, IReadOnlyList<DestinoTrabajadorContratista> destinos, ViaDeRegistro via,
            CancellationToken cancellationToken = default) =>
            Anotar(new Llamada(contratoAccesoId, trabajadorId, null, datos, destinos, via));

        public Task<EscrituraTrabajadorLeida> CorregirAsync(Guid contratoAccesoId, Guid trabajadorId, Guid version,
            DatosTrabajadorContratista datos, IReadOnlyList<DestinoTrabajadorContratista> destinos, ViaDeRegistro via,
            CancellationToken cancellationToken = default) =>
            Anotar(new Llamada(contratoAccesoId, trabajadorId, version, datos, destinos, via));

        private Task<EscrituraTrabajadorLeida> Anotar(Llamada llamada)
        {
            Llamadas.Add(llamada);
            AlEscribir?.Invoke();
            return Task.FromResult(new EscrituraTrabajadorLeida(Respuesta, PorConfirmar));
        }
    }

    private sealed class TransaccionQueReintentaUnaVez : ITransaccionDeComando
    {
        public async Task<Result> EjecutarAsync(Func<CancellationToken, Task<Result>> operacion, CancellationToken cancellationToken = default)
        {
            await operacion(cancellationToken);
            return await operacion(cancellationToken);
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