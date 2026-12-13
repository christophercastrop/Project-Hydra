using CaeManager.Application.Common;
using CaeManager.Application.Inbound.AccesoFisico.Registrar;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.CredencialesAcceso;
using CaeManager.Application.Plataforma;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Inbound.Requisitos;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.AccesoFisico;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Inbound.AccesoFisico;

/// <summary>
/// Registrar entrada y salida (AF-06b) con las mismas piezas que la comprobación: el registro reevalúa la credencial en el
/// servidor con el mismo cálculo (ComprobadorCredencialEnCentro). La entrada exige Autorizado o en tolerancia y guarda el
/// veredicto; la salida se admite aunque ya no esté autorizado (D-4), pero no sin una entrada abierta. La misma clave devuelve
/// lo ya registrado sin otra fila; el 23505 de dos llamadas a la vez lo prueba RegistrarAccesoBajoRuntimeTests.
/// </summary>
public partial class ComprobarCredencialTests
{
    private readonly RegistrosFalsos _registros = new();

    // ---------------------------------------------------------------- Entrada

    [Fact]
    public async Task La_entrada_autorizada_se_registra_con_el_veredicto_el_lugar_del_contrato_y_la_hora_del_servidor()
    {
        Dar(_formacion, new DateOnly(2026, 6, 1));
        Dar(_aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.Apto);
        var clave = Guid.NewGuid();

        var resultado = await Entrar(Token(), clave);

        resultado.EsExitoso.Should().BeTrue();
        resultado.Valor.Should().Be(new RegistroAccesoDto(
            _registros.Filas.Single().Id, TipoRegistroAcceso.Entrada, VeredictoRegistroAcceso.Autorizado, Ahora.UtcDateTime, false));
        var fila = _registros.Filas.Single();
        (fila.CentroId, fila.ContratoAccesoId, fila.EmpresaContratistaId).Should().Be((_centro, _contrato.Id, _contrato.EmpresaContratistaId));
        (fila.CredencialId, fila.TenantOrigenId, fila.TrabajadorOrigenId).Should().Be((_credencial.Id, _tenantContratista, _trabajador));
        (fila.RegistradoPorUsuarioId, fila.PuntoDeAccesoId, fila.ClaveIdempotencia).Should().Be(((Guid?)_portero, (Guid?)null, clave));
        (fila.OcurridoEnUtc, fila.RegistradoEnUtc).Should().Be((Ahora.UtcDateTime, Ahora.UtcDateTime));
    }

    [Fact]
    public async Task La_entrada_en_tolerancia_se_registra_con_su_veredicto()
    {
        Dar(_formacion, new DateOnly(2025, 11, 10));
        Dar(_aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.Apto);

        (await Entrar(Token())).Valor.Veredicto.Should().Be(VeredictoRegistroAcceso.AutorizadoEnTolerancia);
    }

    [Theory]
    [InlineData("requisito vencido")]
    [InlineData("sin evidencias")]
    public async Task La_entrada_no_autorizada_se_rechaza_sin_fila(string caso)
    {
        if (caso == "requisito vencido")
        {
            Dar(_formacion, new DateOnly(2025, 10, 1));
            Dar(_aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.Apto);
        }

        var resultado = await Entrar(Token());

        resultado.Error.Should().Be(RegistroAccesoErrores.EntradaNoAutorizada);
        _registros.Filas.Should().BeEmpty();
    }

    [Fact]
    public async Task Una_asignacion_individual_rechazada_no_autoriza_una_entrada_con_evidencias_validas()
    {
        Dar(_formacion, new DateOnly(2026, 6, 1));
        Dar(_aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.Apto);
        _contratos.AsignacionesIndividuales.Clear();
        _contratos.SembrarAsignacion(_contrato, _tenantContratista, _trabajador, EstadoAsignacionTrabajadorContrato.Rechazada);

        (await Entrar(Token())).Error.Should().Be(RegistroAccesoErrores.EntradaNoAutorizada);
        _registros.Filas.Should().BeEmpty();
    }

    [Fact]
    public async Task Retirar_la_asignacion_individual_corta_la_entrada_y_permite_la_salida_de_la_entrada_abierta()
    {
        Dar(_formacion, new DateOnly(2026, 6, 1));
        Dar(_aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.Apto);
        var token = Token();
        (await Entrar(token)).EsExitoso.Should().BeTrue();
        var entrada = _registros.Filas.Single();

        _contratos.AsignacionesIndividuales.Single().Retirar(_portero, Ahora.UtcDateTime);
        (await Salir(token)).Valor.Veredicto.Should().Be(VeredictoRegistroAcceso.NoAutorizado);
        var salida = _registros.Filas[^1];
        (salida.Tipo, salida.ParticipacionContratoAccesoId).Should().Be((TipoRegistroAcceso.Salida, entrada.ParticipacionContratoAccesoId));

        (await Entrar(token)).Error.Should().Be(RegistroAccesoErrores.EntradaNoAutorizada);
        _registros.Filas.Should().HaveCount(2);
    }

    [Fact]
    public async Task Con_una_credencial_que_no_vale_no_se_registra_nada()
    {
        Dar(_formacion, new DateOnly(2026, 6, 1));
        Dar(_aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.Apto);

        (await Entrar("v1.k1.alterado")).Error.Should().Be(RegistroAccesoErrores.CredencialNoValida);
        (await Salir("v1.k1.alterado")).Error.Should().Be(RegistroAccesoErrores.CredencialNoValida);
        _registros.Filas.Should().BeEmpty();
    }

    // ---------------------------------------------------------------- Salida

    [Fact]
    public async Task La_salida_se_admite_aunque_ya_no_este_autorizado_y_cierra_la_entrada_en_su_lugar()
    {
        Dar(_formacion, new DateOnly(2026, 6, 1));
        Dar(_aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.Apto);
        (await Entrar(Token())).EsExitoso.Should().BeTrue();
        _evidencias.Clear(); // durante la jornada deja de estar autorizado

        var resultado = await Salir(Token());

        resultado.Valor.Tipo.Should().Be(TipoRegistroAcceso.Salida);
        resultado.Valor.Veredicto.Should().Be(VeredictoRegistroAcceso.NoAutorizado, "D-4: la salida se registra siempre");
        var salida = _registros.Filas[^1];
        (salida.ContratoAccesoId, salida.EmpresaContratistaId).Should().Be((_contrato.Id, _contrato.EmpresaContratistaId));
    }

    // ---------------------------------------------------------------- Participación (IN-44, parte 2c2)

    [Fact]
    public async Task La_entrada_cita_la_participacion_vigente_que_dio_la_aptitud_y_la_salida_la_de_su_entrada_aunque_ya_este_retirada()
    {
        Dar(_formacion, new DateOnly(2026, 6, 1));
        Dar(_aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.Apto);
        _contrato.AnadirParticipacion(Guid.NewGuid(), new DateOnly(2026, 6, 1));
        var suya = _contrato.Participaciones.Single(p => p.EmpresaContratistaId == _contrato.EmpresaContratistaId).Id;

        (await Entrar(Token())).EsExitoso.Should().BeTrue();
        _registros.Filas.Single().ParticipacionContratoAccesoId.Should().Be(suya, "no la de la otra Empresa contratista del contrato");

        // Durante la jornada se retira su participación, con efecto hoy: ya no entraría, pero sale (D-4) y la salida no recalcula.
        _contrato.RetirarParticipacion(
            _contrato.EmpresaContratistaId, DateOnly.FromDateTime(Ahora.UtcDateTime), Guid.NewGuid(), Ahora.UtcDateTime);
        (await Entrar(Token())).Error.Should().Be(RegistroAccesoErrores.EntradaNoAutorizada, "control: la participación ya no cuenta");

        (await Salir(Token())).EsExitoso.Should().BeTrue();
        var salida = _registros.Filas[^1];
        (salida.Tipo, salida.ParticipacionContratoAccesoId).Should().Be((TipoRegistroAcceso.Salida, (Guid?)suya));
    }

    [Fact]
    public async Task La_salida_con_el_token_caducado_no_tiene_aptitud_y_copia_la_participacion_de_su_entrada()
    {
        // DI-4 con la parte 2c2: con el token caducado no se evalúa la aptitud ni hay participación vigente que citar.
        Dar(_formacion, new DateOnly(2026, 6, 1));
        Dar(_aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.Apto);
        (await Entrar(Token())).EsExitoso.Should().BeTrue();
        var deLaEntrada = _registros.Filas.Single().ParticipacionContratoAccesoId;
        deLaEntrada.Should().NotBeNull();

        (await Salir(Token(fechaMaxima: DateOnly.FromDateTime(Ahora.UtcDateTime).AddDays(-1)))).EsExitoso.Should().BeTrue();

        _registros.Filas[^1].ParticipacionContratoAccesoId.Should().Be(deLaEntrada);
    }

    [Fact]
    public async Task Si_la_base_rechaza_la_participacion_de_la_entrada_es_Entrada_no_autorizada_sin_fila()
    {
        // Defensa en profundidad: hoy la base no puede rechazar la participación vigente; si lo hiciera, el repositorio lo sube
        // como error de dominio y la entrada falla cerrada.
        Dar(_formacion, new DateOnly(2026, 6, 1));
        Dar(_aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.Apto);
        _registros.LaBaseRechazaLaParticipacion = true;

        (await Entrar(Token())).Error.Should().Be(RegistroAccesoErrores.EntradaNoAutorizada);
        _registros.Filas.Should().BeEmpty();
    }

    [Fact]
    public async Task Si_la_base_rechaza_la_participacion_de_una_salida_el_error_se_propaga()
    {
        // Sin camino hoy por el dominio (la entrada cita una participación ya empezada, que no se anula): no se disfraza de otro error.
        Dar(_formacion, new DateOnly(2026, 6, 1));
        Dar(_aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.Apto);
        (await Entrar(Token())).EsExitoso.Should().BeTrue();
        _registros.LaBaseRechazaLaParticipacion = true;

        await FluentActions.Awaiting(() => Salir(Token())).Should().ThrowAsync<RegistroSinParticipacionException>();
        _registros.Filas.Select(f => f.Tipo).Should().Equal(TipoRegistroAcceso.Entrada);
    }

    // ---------------------------------------------------------------- Auditoría (O0-1)

    [Fact]
    public async Task La_entrada_y_la_salida_piden_su_accion_de_auditoria_con_quien_registra_y_el_nombre_enmascarado()
    {
        Dar(_formacion, new DateOnly(2026, 6, 1));
        Dar(_aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.Apto);

        (await Entrar(Token())).EsExitoso.Should().BeTrue();
        (await Salir(Token())).EsExitoso.Should().BeTrue();

        _registros.Filas.Select(f => (AccionAlta(f), f.RegistradoPorUsuarioId)).Should().Equal(
            (CaeManager.Domain.Auditoria.RegistroAuditoria.AccionEntradaRegistrada, (Guid?)_portero),
            (CaeManager.Domain.Auditoria.RegistroAuditoria.AccionSalidaRegistrada, (Guid?)_portero));
        foreach (var fila in _registros.Filas)
            ((CaeManager.Domain.Auditoria.IPropiedadesSensiblesAuditoria)fila).PropiedadesSensiblesAuditoria.Should().Contain(
                nameof(RegistroAcceso.SujetoNombre), "el detalle de la fila de auditoría no lleva el nombre del Trabajador en claro");
    }

    private static string? AccionAlta(RegistroAcceso fila) => ((CaeManager.Domain.Auditoria.IAccionAuditoriaAlta)fila).AccionAuditoriaAlta;

    // La salida con el token caducado (DI-4, opción A) está en ComprobarCredencialTests.SalidaTokenCaducado.cs.

    [Fact]
    public async Task Si_la_baja_se_confirma_antes_del_guardado_se_deniega_la_entrada_sin_fila()
    {
        EnRegla();
        _registros.CentroDeBajaAlGuardar = true;

        (await Entrar(Token())).Error.Should().Be(AutorizacionInboundErrores.SinCapacidad);
        _registros.Filas.Should().BeEmpty();
    }

    [Fact]
    public async Task Tras_la_baja_del_Centro_solo_se_puede_cerrar_la_entrada_abierta()
    {
        Dar(_formacion, new DateOnly(2026, 6, 1));
        Dar(_aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.Apto);
        var token = Token();
        (await Entrar(token)).EsExitoso.Should().BeTrue();
        _asignaciones.CentroEliminado = _centro;

        (await Entrar(token)).Error.Should().Be(AutorizacionInboundErrores.SinCapacidad);
        (await Salir(token)).EsExitoso.Should().BeTrue();
        (await Salir(token)).Error.Should().Be(RegistroAccesoErrores.SinEntradaAbierta);
        _registros.Filas.Select(f => f.Tipo).Should().Equal(TipoRegistroAcceso.Entrada, TipoRegistroAcceso.Salida);
    }

    [Fact]
    public async Task No_hay_salida_sin_entrada_abierta()
    {
        (await Salir(Token())).Error.Should().Be(RegistroAccesoErrores.SinEntradaAbierta);

        Dar(_formacion, new DateOnly(2026, 6, 1));
        Dar(_aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.Apto);
        await Entrar(Token());
        (await Salir(Token())).EsExitoso.Should().BeTrue();
        (await Salir(Token())).Error.Should().Be(RegistroAccesoErrores.SinEntradaAbierta, "la entrada ya se cerró");
        _registros.Filas.Select(f => f.Tipo).Should().Equal(TipoRegistroAcceso.Entrada, TipoRegistroAcceso.Salida);
    }

    // ---------------------------------------------------------------- Idempotencia

    [Fact]
    public async Task Repetir_la_clave_devuelve_lo_ya_registrado_sin_otra_fila_ni_volver_a_evaluar()
    {
        Dar(_formacion, new DateOnly(2026, 6, 1));
        Dar(_aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.Apto);
        var clave = Guid.NewGuid();
        var primero = (await Entrar(Token(), clave)).Valor;
        _evidencias.Clear();
        var verificaciones = _firmante.Verificaciones;

        var repetido = await Entrar(Token(), clave);

        repetido.Valor.Should().Be(primero with { YaRegistrado = true },
            "lo ya registrado no se vuelve a evaluar: sin evidencias ya no sería apto, y devuelve la entrada autorizada");
        _registros.Filas.Should().ContainSingle();
        _firmante.Verificaciones.Should().Be(verificaciones + 1, "solo se lee la firma, para saber que es la misma credencial");
    }

    [Fact]
    public async Task Repetir_la_clave_con_el_token_ya_caducado_devuelve_lo_ya_registrado()
    {
        Dar(_formacion, new DateOnly(2026, 6, 1));
        Dar(_aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.Apto);
        var clave = Guid.NewGuid();
        var primero = (await Entrar(Token(), clave)).Valor;

        var repetido = await Entrar(Token(fechaMaxima: DateOnly.FromDateTime(Ahora.UtcDateTime).AddDays(-1)), clave);

        repetido.Valor.Should().Be(primero with { YaRegistrado = true }, "la misma credencial firmada: es el mismo intento");
    }

    [Theory]
    [InlineData("otro tipo")]
    [InlineData("otro Centro")]
    [InlineData("otra persona")]
    [InlineData("otra credencial")]
    [InlineData("sin token")]
    public async Task La_clave_de_otro_evento_se_rechaza_sin_decir_nada_de_su_fila(string caso)
    {
        Dar(_formacion, new DateOnly(2026, 6, 1));
        Dar(_aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.Apto);
        var clave = Guid.NewGuid();
        await Entrar(Token(), clave);
        var otroCentro = Guid.NewGuid();
        var otraPersona = Guid.NewGuid();
        _asignaciones.Filas.Add(new CaeManager.Domain.Inbound.ControlAcceso.UsuarioControlAccesoCentro(_portero, otroCentro));
        _asignaciones.Filas.Add(new CaeManager.Domain.Inbound.ControlAcceso.UsuarioControlAccesoCentro(otraPersona, _centro));

        var resultado = caso switch
        {
            "otro tipo" => await Salir(Token(), clave),
            "otro Centro" => await Entrar(Token(otroCentro), clave, centro: otroCentro),
            "otra persona" => await Entrar(Token(), clave, usuario: otraPersona),
            // El mismo usuario de portería reutiliza la clave con la credencial de otro Trabajador: no se le confirma la entrada
            // de la primera fila sin evaluar la suya.
            "otra credencial" => await Entrar(_firmante.Firmar(new CredencialParaFirmar(
                Guid.NewGuid(), _credencial.Serie, [new CentroConFechaMaxima(_centro, FechaMaxima)])).Single(), clave),
            _ => await Entrar(null!, clave),
        };

        resultado.Error.Should().Be(RegistroAccesoErrores.ClaveYaUsada);
        _registros.Filas.Should().ContainSingle();
    }

    [Fact]
    public async Task Si_otra_llamada_con_la_misma_clave_gana_la_carrera_se_devuelve_su_fila()
    {
        Dar(_formacion, new DateOnly(2026, 6, 1));
        Dar(_aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.Apto);
        var clave = Guid.NewGuid();
        _registros.GanaOtraLlamada = true;

        var resultado = await Entrar(Token(), clave);

        resultado.Valor.YaRegistrado.Should().BeTrue("el 23505 del índice único es idempotente, no un error para el cliente");
        resultado.Valor.RegistroId.Should().Be(_registros.Filas.Single().Id);
    }

    [Fact]
    public async Task Si_la_fila_ganadora_es_de_otra_credencial_la_clave_se_rechaza()
    {
        EnRegla();
        var clave = Guid.NewGuid();
        var otraCredencial = Guid.NewGuid();
        _registros.GanaOtraLlamada = true;
        _registros.CredencialGanadora = otraCredencial;

        var resultado = await Entrar(Token(), clave);

        resultado.Error.Should().Be(RegistroAccesoErrores.ClaveYaUsada);
        var ganadora = _registros.Filas.Should().ContainSingle().Which;
        (ganadora.ClaveIdempotencia, ganadora.CredencialId).Should().Be((clave, otraCredencial));
    }

    [Fact]
    public async Task Si_otra_salida_con_la_misma_clave_gana_la_carrera_se_devuelve_su_fila()
    {
        Dar(_formacion, new DateOnly(2026, 6, 1));
        Dar(_aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.Apto);
        (await Entrar(Token())).EsExitoso.Should().BeTrue();
        var clave = Guid.NewGuid();
        _registros.GanaOtraLlamada = true;

        var resultado = await Salir(Token(), clave);

        resultado.Valor.YaRegistrado.Should().BeTrue();
        resultado.Valor.Tipo.Should().Be(TipoRegistroAcceso.Salida);
        resultado.Valor.RegistroId.Should().Be(_registros.Filas.Single(f => f.ClaveIdempotencia == clave).Id);
    }

    // ---------------------------------------------------------------- Autorización

    [Fact]
    public async Task Sin_ControlarAcceso_no_se_registra_ni_se_mira_el_token()
    {
        var resultado = await Entrar(Token(), puerta: ConPuerta(CapacidadInbound.LeerInbound));

        resultado.Error.Should().Be(AutorizacionInboundErrores.SinCapacidad);
        _firmante.Verificaciones.Should().Be(0);
        _registros.Filas.Should().BeEmpty();
    }

    [Fact]
    public async Task La_porteria_no_registra_en_un_Centro_que_no_le_asignaron_ni_con_una_clave_ya_usada()
    {
        Dar(_formacion, new DateOnly(2026, 6, 1));
        Dar(_aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.Apto);
        var clave = Guid.NewGuid();
        await Entrar(Token(), clave);
        var otroCentro = Guid.NewGuid();

        (await Entrar(Token(otroCentro), centro: otroCentro)).Error.Should().Be(AutorizacionInboundErrores.SinCapacidad);
        (await Salir(Token(otroCentro), clave, centro: otroCentro)).Error.Should().Be(AutorizacionInboundErrores.SinCapacidad,
            "la clave no da acceso a lo ya registrado fuera del Centro asignado");
        _registros.Filas.Should().ContainSingle();
    }

    /// <summary>
    /// Las dos capas juntas, en el orden del pipeline: AutorizacionEscrituraBehavior deja pasar al rol ControlAcceso
    /// (IComandoDeControlAcceso) y el handler acota al Centro asignado. Fuera de él, la denegación es la de siempre
    /// (SinCapacidad, la misma que sin ControlarAcceso), sin mirar el token y sin fila; en su Centro, registra.
    /// La puerta Inbound de este test es un doble con ControlarAcceso fijado a mano: no prueba que el rol ControlAcceso
    /// reciba esa capacidad en la matriz real. Eso lo fija AutorizacionInboundTests (las filas de «ControlAcceso»: solo
    /// ControlarAcceso, sin LeerInbound, GestionarInbound ni ValidarInbound).
    /// </summary>
    [Fact]
    public async Task La_porteria_pasa_el_behavior_y_fuera_de_su_Centro_el_handler_la_deniega_sin_fila()
    {
        Dar(_formacion, new DateOnly(2026, 6, 1));
        Dar(_aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.Apto);
        var otroCentro = Guid.NewGuid();

        (await TrasElBehavior(new RegistrarEntradaCommand(Token(otroCentro), otroCentro, Guid.NewGuid())))
            .Error.Should().Be(AutorizacionInboundErrores.SinCapacidad);
        (await TrasElBehavior(new RegistrarSalidaCommand(Token(otroCentro), otroCentro, Guid.NewGuid())))
            .Error.Should().Be(AutorizacionInboundErrores.SinCapacidad);
        _firmante.Verificaciones.Should().Be(0, "fuera del Centro asignado no se llega a mirar el token");
        _registros.Filas.Should().BeEmpty();

        // Control positivo: la misma composición registra en el Centro asignado.
        (await TrasElBehavior(new RegistrarEntradaCommand(Token(), _centro, Guid.NewGuid()))).EsExitoso.Should().BeTrue();
        _registros.Filas.Should().ContainSingle();
    }

    private Task<Result<RegistroAccesoDto>> TrasElBehavior<TComando>(TComando comando) where TComando : notnull, ICommand<RegistroAccesoDto>
    {
        // UsuarioActual resuelve el rol efectivo ControlAcceso.
        var behavior = new AutorizacionEscrituraBehavior<TComando, Result<RegistroAccesoDto>>(
            new UsuarioActual(_portero), new SinSesionPrivilegiadaFalsa(), new SinTenantFalso());
        return behavior.Handle(comando, _ => Registrar(comando, null, null, null), CancellationToken.None);
    }

    private sealed class SinSesionPrivilegiadaFalsa : ISesionPrivilegiadaActual
    {
        public Task<SesionPrivilegiadaActiva?> ObtenerAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<SesionPrivilegiadaActiva?>(null);

        public Task<SesionPrivilegiadaActiva?> RevalidarAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<SesionPrivilegiadaActiva?>(null);
    }

    private sealed class SinTenantFalso : ITenantActual
    {
        public Guid? TenantId => null;
    }

    [Fact]
    public async Task El_Gestor_CAE_con_escritura_registra_en_un_Centro_de_su_cartera_y_no_fuera()
    {
        Dar(_formacion, new DateOnly(2026, 6, 1));
        Dar(_aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.Apto);
        var gestor = ConPuerta(CapacidadInbound.ControlarAcceso, CapacidadInbound.ValidarInbound);

        (await Entrar(Token(), puerta: gestor, usuario: Guid.NewGuid())).EsExitoso.Should().BeTrue();
        (await Entrar(Token(), puerta: gestor, usuario: Guid.NewGuid(),
                alcance: new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: [_cliente], centroIdsVisibles: [Guid.NewGuid()])))
            .Error.Should().Be(AutorizacionInboundErrores.SinCapacidad);
    }

    // ---------------------------------------------------------------- Validación

    [Fact]
    public void El_validador_exige_Centro_y_clave_y_la_coherencia_de_medio_y_fecha_de_datos()
    {
        var validador = new RegistrarEntradaCommandValidator();
        var fecha = Ahora.UtcDateTime.AddHours(-20);

        validador.Validate(new RegistrarEntradaCommand("t", _centro, Guid.NewGuid())).IsValid.Should().BeTrue();
        validador.Validate(new RegistrarEntradaCommand("t", _centro, Guid.NewGuid(), MedioRegistroAcceso.SinConexion, fecha)).IsValid.Should().BeTrue();
        foreach (var invalido in new[]
                 {
                     new RegistrarEntradaCommand(null, _centro, Guid.NewGuid()),
                     new RegistrarEntradaCommand("", _centro, Guid.NewGuid()),
                     new RegistrarEntradaCommand("t", Guid.Empty, Guid.NewGuid()),
                     new RegistrarEntradaCommand("t", _centro, Guid.Empty),
                     new RegistrarEntradaCommand("t", _centro, Guid.NewGuid(), (MedioRegistroAcceso)99),
                     new RegistrarEntradaCommand("t", _centro, Guid.NewGuid(), MedioRegistroAcceso.LectorTercero),
                     new RegistrarEntradaCommand("t", _centro, Guid.NewGuid(), MedioRegistroAcceso.SinConexion),
                     new RegistrarEntradaCommand("t", _centro, Guid.NewGuid(), MedioRegistroAcceso.PorteriaWeb, fecha),
                     new RegistrarEntradaCommand("t", _centro, Guid.NewGuid(), MedioRegistroAcceso.SinConexion,
                         DateTime.SpecifyKind(fecha, DateTimeKind.Unspecified)),
                 })
            validador.Validate(invalido).IsValid.Should().BeFalse(invalido.ToString());
        new RegistrarSalidaCommandValidator().Validate(new RegistrarSalidaCommand("t", _centro, Guid.NewGuid(), MedioRegistroAcceso.LectorTercero))
            .IsValid.Should().BeFalse("el lector de tercero registra por su propia vía (AF-13a)");
    }

    // ---------------------------------------------------------------- Montaje

    private Task<Result<RegistroAccesoDto>> Entrar(
        string token, Guid? clave = null, Puerta? puerta = null, Guid? centro = null, Guid? usuario = null, AlcanceDatosServiceFalso? alcance = null) =>
        Registrar(new RegistrarEntradaCommand(token, centro ?? _centro, clave ?? Guid.NewGuid()), puerta, usuario, alcance);

    private Task<Result<RegistroAccesoDto>> Salir(string token, Guid? clave = null, Guid? centro = null) =>
        Registrar(new RegistrarSalidaCommand(token, centro ?? _centro, clave ?? Guid.NewGuid()), null, null, null);

    private async Task<Result<RegistroAccesoDto>> Registrar(
        object comando, Puerta? puerta, Guid? usuario, AlcanceDatosServiceFalso? alcance, DateTimeOffset? ahora = null)
    {
        puerta ??= ConPuerta(CapacidadInbound.ControlarAcceso);
        alcance ??= puerta.Concede(CapacidadInbound.ValidarInbound) ? GestorConCartera() : new AlcanceDatosServiceFalso(tieneAccesoTotal: false);
        var actual = new UsuarioActual(usuario ?? _portero);
        var reloj = new RelojFijo(ahora ?? Ahora);
        using var relojDelFlujo = DiaDeNegocio.FijarRelojEnEsteFlujo(reloj);
        var plantillas = new PlantillasRequisitosQueryContextFalso(_plantillas);
        var evidencias = new EvidenciasFalsas(_evidencias);
        return comando switch
        {
            RegistrarEntradaCommand entrada => await new RegistrarEntradaCommandHandler(
                    _firmante, _credenciales, _asignaciones, _contratos, evidencias, plantillas, _tipos, alcance, actual, puerta, _registros, reloj)
                .Handle(entrada, CancellationToken.None),
            RegistrarSalidaCommand salida => await new RegistrarSalidaCommandHandler(
                    _firmante, _credenciales, _asignaciones, _contratos, evidencias, plantillas, _tipos, alcance, actual, puerta, _registros, reloj)
                .Handle(salida, CancellationToken.None),
            _ => throw new ArgumentOutOfRangeException(nameof(comando)),
        };
    }

    /// <summary>La bitácora en memoria, con el índice único por clave; puede simular que otra llamada guardó antes.</summary>
    private sealed class RegistrosFalsos : IRegistroAccesoRepository
    {
        private RegistroAcceso? _pendiente;

        public List<RegistroAcceso> Filas { get; } = [];
        public bool GanaOtraLlamada { get; set; }
        public Guid? CredencialGanadora { get; set; }
        public bool LaBaseRechazaLaParticipacion { get; set; }
        public bool CentroDeBajaAlGuardar { get; set; }

        public Task<RegistroAcceso?> ObtenerPorClaveAsync(Guid claveIdempotencia, CancellationToken cancellationToken = default) =>
            Task.FromResult(Filas.SingleOrDefault(f => f.ClaveIdempotencia == claveIdempotencia));

        public Task<RegistroAcceso?> UltimoDelTrabajadorEnCentroAsync(
            Guid centroId, Guid tenantOrigenId, Guid trabajadorOrigenId, CancellationToken cancellationToken = default) =>
            Task.FromResult(Filas
                .Where(f => f.CentroId == centroId && f.TenantOrigenId == tenantOrigenId && f.TrabajadorOrigenId == trabajadorOrigenId)
                .OrderBy(f => f.OcurridoEnUtc).LastOrDefault());

        public void Agregar(RegistroAcceso registro) => _pendiente = registro;

        public Task<bool> GuardarAsync(CancellationToken cancellationToken = default)
        {
            var pendiente = _pendiente ?? throw new InvalidOperationException("Nada que guardar.");
            _pendiente = null;
            if (CentroDeBajaAlGuardar)
                throw new EntradaEnCentroDeBajaException();
            if (LaBaseRechazaLaParticipacion)
                throw new RegistroSinParticipacionException(new InvalidOperationException("23503"));
            if (GanaOtraLlamada)
            {
                // La otra llamada guarda la misma clave, con la misma credencial salvo que el test indique otra.
                var sujeto = new RegistroAcceso.Sujeto(CredencialGanadora ?? pendiente.CredencialId,
                    pendiente.TenantOrigenId, pendiente.TrabajadorOrigenId, pendiente.SujetoNombre);
                Filas.Add(pendiente.Tipo == TipoRegistroAcceso.Salida
                    ? RegistroAcceso.RegistrarSalida(
                        Filas.Last(f => f.CentroId == pendiente.CentroId && f.TrabajadorOrigenId == pendiente.TrabajadorOrigenId),
                        pendiente.Medio, sujeto, pendiente.VeredictoAlRegistrar, pendiente.OcurridoEnUtc, pendiente.RegistradoEnUtc,
                        pendiente.RegistradoPorUsuarioId, null, pendiente.ClaveIdempotencia)
                    : RegistroAcceso.Registrar(pendiente.Tipo, pendiente.Medio,
                        new RegistroAcceso.LugarRegistroAcceso(
                            pendiente.CentroId, pendiente.ContratoAccesoId, pendiente.EmpresaContratistaId, pendiente.ParticipacionContratoAccesoId),
                        sujeto, pendiente.VeredictoAlRegistrar, pendiente.OcurridoEnUtc, pendiente.RegistradoEnUtc,
                        pendiente.RegistradoPorUsuarioId, null, pendiente.ClaveIdempotencia));
                return Task.FromResult(false);
            }

            if (Filas.Any(f => f.ClaveIdempotencia == pendiente.ClaveIdempotencia))
                return Task.FromResult(false);
            Filas.Add(pendiente);
            return Task.FromResult(true);
        }
    }
}
