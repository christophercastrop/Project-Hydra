using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.Comercial.Queries.LineaInboundVigente;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.CotejarCifEmpresaContratista;
using CaeManager.Domain.Common;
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

    [Fact]
    public async Task Si_la_funcion_niega_el_cotejo_responde_la_misma_denegacion()
    {
        _cotejo.Respuesta = RespuestaCotejoCif.Denegado;

        var resultado = await Cotejar(CifTec);

        resultado.Error.Should().Be(AutorizacionInboundErrores.SinCapacidad);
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
