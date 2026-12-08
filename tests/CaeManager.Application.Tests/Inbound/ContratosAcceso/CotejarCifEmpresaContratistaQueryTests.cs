using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.Comercial.Queries.LineaInboundVigente;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.CotejarCifEmpresaContratista;
using CaeManager.Application.Tests.Comercial;
using CaeManager.Domain.Common;
using CaeManager.Domain.Tenants;
using FluentAssertions;
using MediatR;
using Xunit;

namespace CaeManager.Application.Tests.Inbound.ContratosAcceso;

/// <summary>
/// El cotejo de CIF del alta de una Empresa contratista (B-07b) en la Application: quién puede cotejar (la capacidad del
/// alta y la línea Inbound vigente, antes de llamar a la función), qué CIF llega a la función (normalizado y solo con la forma
/// que ella acepta: la TIE no llega) y cómo se traducen sus respuestas (una sola forma de «sin coincidencia», el límite como
/// error tipado que no dice si el CIF existía). Lo que hace la función con el CIF lo prueba
/// <c>EmpresaPorCifBajoRuntimeTests</c>, en la integración.
/// </summary>
public class CotejarCifEmpresaContratistaQueryTests
{
    private const string CifTec = "B10380194";
    private const string CifInexistente = "B10380392";
    private const string DniAutonomo = "12345678Z";
    private const string NieAutonomo = "X1234567L";

    private readonly Puerta _puerta = new(concede: true);
    private readonly LineaInbound _linea = new(vigente: true);
    private readonly CotejoFalso _cotejo = new(RespuestaCotejoCif.Coincidencia("Montajes Moncayo S.L.", CifTec));

    private Task<Result<CotejoCifEmpresaContratistaDto>> Cotejar(string cif) =>
        new CotejarCifEmpresaContratistaQueryHandler(_puerta, _linea, _cotejo)
            .Handle(new CotejarCifEmpresaContratistaQuery(cif), CancellationToken.None);

    [Fact]
    public async Task Con_coincidencia_devuelve_solo_razon_social_y_CIF()
    {
        var resultado = await Cotejar(CifTec);

        resultado.EsExitoso.Should().BeTrue();
        resultado.Valor.Coincidencia.Should().Be(new CoincidenciaCifDto("Montajes Moncayo S.L.", CifTec));
        _puerta.Pedidas.Should().Equal([CapacidadInbound.GestionarInbound], "la capacidad del alta de la Empresa contratista");
    }

    [Fact]
    public async Task Sin_la_capacidad_del_alta_deniega_sin_mirar_la_linea_ni_cotejar()
    {
        _puerta.Concede = false;

        var resultado = await Cotejar(CifTec);

        resultado.Error.Should().Be(AutorizacionInboundErrores.SinCapacidad);
        _linea.Consultas.Should().Be(0);
        _cotejo.Cotejados.Should().BeEmpty("sin la capacidad no se llama a la función: ni traza ni cuenta");
    }

    [Fact]
    public async Task Un_Tenant_sin_la_linea_Inbound_vigente_como_un_Tenant_TEC_recibe_la_denegacion_sin_cotejar()
    {
        // El Administrador de un Tenant TEC en su propio Tenant tiene GestionarInbound, pero sin Producto Contratado de
        // Inbound no es un Tenant TCE.
        _linea.Vigente = false;

        var resultado = await Cotejar(CifTec);

        resultado.Error.Should().Be(AutorizacionInboundErrores.SinCapacidad);
        _linea.Consultas.Should().Be(1);
        _cotejo.Cotejados.Should().BeEmpty();
    }

    [Theory]
    [InlineData(" b-1038.0194 ", "B10380194")]
    [InlineData("x 1234567 l", "X1234567L")]
    [InlineData("1234567L", "01234567L")]
    [InlineData("12345678-z", "12345678Z")]
    public async Task El_CIF_llega_a_la_funcion_normalizado(string escrito, string normalizado)
    {
        await Cotejar(escrito);

        _cotejo.Cotejados.Should().Equal([normalizado],
            "la función solo acepta la forma normalizada; un DNI o NIE también se coteja, y ella no lo revela");
    }

    [Theory]
    [InlineData("ABC123456")] // número de soporte de la TIE
    [InlineData("B10380195")] // dígito de control incorrecto
    [InlineData("P1234567")]
    [InlineData("   ")]
    public async Task Sin_forma_de_identificacion_fiscal_no_coteja_y_responde_sin_coincidencia(string cif)
    {
        var resultado = await Cotejar(cif);

        resultado.EsExitoso.Should().BeTrue();
        resultado.Valor.Should().Be(CotejoCifEmpresaContratistaDto.SinCoincidencia);
        _cotejo.Cotejados.Should().BeEmpty("la función respondería 22023 y no hay nada que cotejar");
    }

    [Fact]
    public void La_TIE_es_la_trampa_de_Analizar_y_el_validador_la_rechaza()
    {
        // Control: ValidadorIdentificacion.Analizar da por válido el número de soporte de la TIE, que la función rechaza con
        // 22023. El validador de la Query usa el criterio de identificación fiscal sobre el valor normalizado.
        ValidadorIdentificacion.Analizar("ABC123456").EsValido.Should().BeTrue();
        var validador = new CotejarCifEmpresaContratistaQueryValidator();

        validador.Validate(new CotejarCifEmpresaContratistaQuery("ABC123456")).IsValid.Should().BeFalse();
        validador.Validate(new CotejarCifEmpresaContratistaQuery("abc 123456")).IsValid.Should().BeFalse();
        validador.Validate(new CotejarCifEmpresaContratistaQuery("")).IsValid.Should().BeFalse();
        validador.Validate(new CotejarCifEmpresaContratistaQuery(" b-1038.0194 ")).IsValid.Should().BeTrue(
            "con separadores y en minúsculas, lo que cuenta es el valor normalizado");
        validador.Validate(new CotejarCifEmpresaContratistaQuery("1234567L")).IsValid.Should().BeTrue();
    }

    [Fact]
    public async Task Sin_coincidencia_tiene_una_sola_forma()
    {
        _cotejo.Respuesta = RespuestaCotejoCif.SinCoincidencia;

        var resultado = await Cotejar(CifTec);

        resultado.EsExitoso.Should().BeTrue();
        resultado.Valor.Should().Be(CotejoCifEmpresaContratistaDto.SinCoincidencia);
        resultado.Valor.Coincidencia.Should().BeNull();
    }

    [Fact]
    public async Task Una_coincidencia_sin_razon_social_o_sin_CIF_es_sin_coincidencia()
    {
        _cotejo.Respuesta = new RespuestaCotejoCif(ResultadoCotejoCif.Coincidencia, RazonSocial: null, Cif: CifTec);

        var resultado = await Cotejar(CifTec);

        resultado.Valor.Should().Be(CotejoCifEmpresaContratistaDto.SinCoincidencia);
    }

    [Fact]
    public async Task Superado_el_limite_responde_el_error_tipado_que_no_dice_si_el_CIF_existia()
    {
        _cotejo.Respuesta = RespuestaCotejoCif.LimiteSuperado;

        var resultado = await Cotejar(CifTec);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Should().Be(CotejoCifErrores.LimiteSuperado);
        resultado.Error.Mensaje.Should().NotContain(CifTec).And.Contain("Inténtalo más tarde");
    }

    // IN-04 (P-2): lo que el cotejo no revela (un CIF que no existe, el de una Empresa de otro Tenant sin Tenant TEC, el de un
    // Tenant TEC suspendido, el DNI o el NIE de un autónomo) llega del puerto como «sin coincidencia», y la respuesta tiene
    // que ser idéntica en todos. Todos llegan a la función: B-07a decidió que el DNI y el NIE también trazan y cuentan.
    [Fact]
    public async Task Un_CIF_que_no_se_revela_da_exactamente_la_misma_respuesta_que_un_CIF_que_no_existe()
    {
        _cotejo.Respuesta = RespuestaCotejoCif.SinCoincidencia;
        var control = await Cotejar(CifInexistente);

        foreach (var cif in new[] { CifTec, DniAutonomo, NieAutonomo })
        {
            var resultado = await Cotejar(cif);

            resultado.EsExitoso.Should().Be(control.EsExitoso).And.BeTrue();
            resultado.Valor.Should().Be(control.Valor, "con {0} la respuesta no puede distinguirse de la de un CIF que no existe", cif);
        }
        _cotejo.Cotejados.Should().Equal([CifInexistente, CifTec, DniAutonomo, NieAutonomo]);
    }

    // Cualquier respuesta de la función que no sea coincidencia, límite o denegación es «sin coincidencia»: si mañana el puerto
    // distingue otro caso oculto (p. ej. un Tenant TEC suspendido), la aplicación no puede darle una respuesta propia.
    [Theory]
    [MemberData(nameof(RespuestasQueNoRevelan))]
    public async Task Toda_respuesta_que_no_revela_se_traduce_a_la_unica_forma_de_sin_coincidencia(ResultadoCotejoCif respuesta)
    {
        _cotejo.Respuesta = new RespuestaCotejoCif(respuesta, RazonSocial: "Montajes Moncayo S.L.", Cif: CifTec);

        var resultado = await Cotejar(CifTec);

        resultado.EsExitoso.Should().BeTrue();
        resultado.Valor.Should().Be(CotejoCifEmpresaContratistaDto.SinCoincidencia);
    }

    public static TheoryData<ResultadoCotejoCif> RespuestasQueNoRevelan()
    {
        var datos = new TheoryData<ResultadoCotejoCif>();
        foreach (var respuesta in Enum.GetValues<ResultadoCotejoCif>())
            if (respuesta is not (ResultadoCotejoCif.Coincidencia or ResultadoCotejoCif.LimiteSuperado or ResultadoCotejoCif.Denegado))
                datos.Add(respuesta);
        return datos;
    }

    [Fact]
    public async Task Superado_el_limite_el_rechazo_es_el_mismo_con_un_CIF_que_existe_y_con_uno_que_no()
    {
        // La función rechaza por el límite antes de buscar; aquí, que la aplicación no añada nada que dependa del CIF.
        _cotejo.Respuesta = RespuestaCotejoCif.LimiteSuperado;

        var conCoincidenciaPosible = await Cotejar(CifTec);
        var inexistente = await Cotejar(CifInexistente);
        var autonomo = await Cotejar(DniAutonomo);

        conCoincidenciaPosible.Error.Should().Be(CotejoCifErrores.LimiteSuperado);
        inexistente.Error.Should().Be(conCoincidenciaPosible.Error);
        autonomo.Error.Should().Be(conCoincidenciaPosible.Error);
        _cotejo.Cotejados.Should().Equal([CifTec, CifInexistente, DniAutonomo], "el límite lo aplica la función a cada cotejo por igual");
    }

    [Fact]
    public async Task Si_la_funcion_niega_el_cotejo_responde_la_misma_denegacion()
    {
        _cotejo.Respuesta = RespuestaCotejoCif.Denegado;

        var resultado = await Cotejar(CifTec);

        resultado.Error.Should().Be(AutorizacionInboundErrores.SinCapacidad);
    }

    // Decisión de Chris del 2026-12-03: un Tenant TCE que no puede dar el alta no coteja. El gate comercial, con la misma
    // regla que para el alta, decide antes del handler: ni capacidad, ni línea, ni función (sin traza y sin contar).
    [Theory]
    [InlineData(EstadoComercialTenant.Suspendida, "Comercial.Suspendido")]
    [InlineData(EstadoComercialTenant.SoloLectura, "Comercial.SoloLectura")]
    public async Task Un_Tenant_TCE_con_las_escrituras_bloqueadas_no_coteja(EstadoComercialTenant estado, string codigo)
    {
        var resultado = await CotejarTrasElGate(TenantConEstado(estado));

        resultado.Error.Codigo.Should().Be(codigo);
        resultado.Error.Mensaje.Should().NotContainAny(["Tenant", "TCE", "TEC", "Inbound"]);
        _cotejo.Cotejados.Should().BeEmpty("el cotejo denegado no llama a la función: ni traza en ConsultasCifInbound ni límite");
        _puerta.Pedidas.Should().BeEmpty();
        _linea.Consultas.Should().Be(0);
    }

    [Fact]
    public async Task Un_Tenant_TCE_en_suspension_operativa_no_coteja()
    {
        var tenant = TenantConEstado(EstadoComercialTenant.Activa);
        tenant.Suspender();

        var resultado = await CotejarTrasElGate(tenant);

        resultado.Error.Codigo.Should().Be("Tenant.Suspendido");
        _cotejo.Cotejados.Should().BeEmpty();
    }

    [Theory]
    [InlineData(EstadoComercialTenant.Activa)]
    [InlineData(EstadoComercialTenant.AvisoImpago)]
    public async Task Un_Tenant_TCE_que_puede_dar_el_alta_sigue_cotejando(EstadoComercialTenant estado)
    {
        var resultado = await CotejarTrasElGate(TenantConEstado(estado));

        resultado.Valor.Coincidencia.Should().Be(new CoincidenciaCifDto("Montajes Moncayo S.L.", CifTec));
        _cotejo.Cotejados.Should().Equal([CifTec]);
    }

    private async Task<Result<CotejoCifEmpresaContratistaDto>> CotejarTrasElGate(Tenant tenant)
    {
        var tenants = new TenantsQueryContextFalso();
        tenants.ListaTenants.Add(tenant);
        var gate = new GateComercialTenantBehavior<CotejarCifEmpresaContratistaQuery, Result<CotejoCifEmpresaContratistaDto>>(
            new TenantActualFijo(tenant.Id), tenants, new UsuarioDelPropioTenant(tenant.Id));
        var query = new CotejarCifEmpresaContratistaQuery(CifTec);

        return await gate.Handle(
            query,
            ct => new CotejarCifEmpresaContratistaQueryHandler(_puerta, _linea, _cotejo).Handle(query, ct),
            CancellationToken.None);
    }

    private static Tenant TenantConEstado(EstadoComercialTenant estado)
    {
        var tenant = new Tenant("Tenant TCE de prueba");
        tenant.VincularSuscripcionStripe("cus_1", "sub_1", EstadoComercialTenant.Activa);
        if (estado != EstadoComercialTenant.Activa)
            tenant.ActualizarEstadoComercial(estado);
        return tenant;
    }

    private sealed class TenantActualFijo(Guid tenantId) : ITenantActual
    {
        public Guid? TenantId => tenantId;
    }

    private sealed class UsuarioDelPropioTenant(Guid tenantId) : ICurrentUserService
    {
        public Task<Guid?> ObtenerUsuarioActualIdAsync() => Task.FromResult<Guid?>(Guid.NewGuid());
        public Task<string?> ObtenerRolEfectivoAsync() => Task.FromResult<string?>(null);
        public Task<string?> ObtenerRolOrigenAsync() => Task.FromResult<string?>(null);
        public Task<Guid?> ObtenerTenantOrigenIdAsync() => Task.FromResult<Guid?>(tenantId);
        public Task<bool> TieneDobleFactorActivoAsync() => Task.FromResult(false);
    }

    private sealed class Puerta(bool concede) : IAutorizacionInbound
    {
        public bool Concede { get; set; } = concede;

        public List<CapacidadInbound> Pedidas { get; } = [];

        public Task<bool> TieneAsync(CapacidadInbound capacidad, CancellationToken cancellationToken)
        {
            Pedidas.Add(capacidad);
            return Task.FromResult(Concede);
        }
    }

    private sealed class CotejoFalso(RespuestaCotejoCif respuesta) : ICotejoCifInbound
    {
        public RespuestaCotejoCif Respuesta { get; set; } = respuesta;

        public List<string> Cotejados { get; } = [];

        public Task<RespuestaCotejoCif> CotejarAsync(string cifNormalizado, CancellationToken cancellationToken = default)
        {
            Cotejados.Add(cifNormalizado);
            return Task.FromResult(Respuesta);
        }
    }

    /// <summary>Solo responde <see cref="LineaInboundVigenteQuery"/>: el handler no despacha ninguna otra petición.</summary>
    private sealed class LineaInbound(bool vigente) : ISender
    {
        public bool Vigente { get; set; } = vigente;

        public int Consultas { get; private set; }

        public Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            if (request is not LineaInboundVigenteQuery)
                throw new NotSupportedException(request.GetType().Name);
            Consultas++;
            return Task.FromResult((TResponse)(object)Vigente);
        }

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest =>
            throw new NotSupportedException();

        public Task<object?> Send(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
}
