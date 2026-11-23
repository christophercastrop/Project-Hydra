using CaeManager.Application.Inbound.AccesoFisico.Registrar;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Inbound.Requisitos;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.AccesoFisico;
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

        repetido.Valor.Should().Be(primero with { YaRegistrado = true });
        _registros.Filas.Should().ContainSingle();
        _firmante.Verificaciones.Should().Be(verificaciones, "lo ya registrado no se vuelve a evaluar");
    }

    [Theory]
    [InlineData("otro tipo")]
    [InlineData("otro Centro")]
    [InlineData("otra persona")]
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
            _ => await Entrar(Token(), clave, usuario: otraPersona),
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
        object comando, Puerta? puerta, Guid? usuario, AlcanceDatosServiceFalso? alcance)
    {
        puerta ??= ConPuerta(CapacidadInbound.ControlarAcceso);
        alcance ??= puerta.Concede(CapacidadInbound.ValidarInbound) ? GestorConCartera() : new AlcanceDatosServiceFalso(tieneAccesoTotal: false);
        var actual = new UsuarioActual(usuario ?? _portero);
        var reloj = new RelojFijo(Ahora);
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
            if (GanaOtraLlamada)
            {
                // La fila de la otra llamada: misma clave, mismo evento, otro id.
                Filas.Add(RegistroAcceso.Registrar(pendiente.Tipo, pendiente.Medio,
                    new RegistroAcceso.LugarRegistroAcceso(pendiente.CentroId, pendiente.ContratoAccesoId, pendiente.EmpresaContratistaId),
                    new RegistroAcceso.Sujeto(pendiente.CredencialId, pendiente.TenantOrigenId, pendiente.TrabajadorOrigenId, pendiente.SujetoNombre),
                    pendiente.VeredictoAlRegistrar, pendiente.OcurridoEnUtc, pendiente.RegistradoEnUtc, pendiente.RegistradoPorUsuarioId,
                    null, pendiente.ClaveIdempotencia));
                return Task.FromResult(false);
            }

            if (Filas.Any(f => f.ClaveIdempotencia == pendiente.ClaveIdempotencia))
                return Task.FromResult(false);
            Filas.Add(pendiente);
            return Task.FromResult(true);
        }
    }
}
