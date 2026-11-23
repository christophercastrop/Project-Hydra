using CaeManager.Application.Inbound.AccesoFisico.IngresosTec;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Tests.Documentos;
using CaeManager.Application.Tests.Plantillas;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.AccesoFisico;
using CaeManager.Domain.Trabajadores;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Inbound.AccesoFisico;

/// <summary>
/// Mis ingresos del Tenant TEC (AF-15) sin base de datos: el rango llega tal cual al lector, el nombre sale del Trabajador
/// propio, un Trabajador eliminado, anonimizado o ajeno no da filas, y sin ParticipanteTec, sin ser Administrador o con el
/// rango al revés o de más de 92 días no se lee nada. Que la lectura entre Tenants solo dé ingresos del Tenant TEC del contexto firmado, sin
/// subcontratas y con el emparejado acotado al contrato de acceso de la entrada, lo mide la integración (solo en CI).
/// </summary>
public class ObtenerIngresosTecQueryTests
{
    private readonly DateOnly _desde = new(2026, 11, 1);
    private readonly DateOnly _hasta = new(2026, 11, 30);
    private readonly DateTime _entrada = new(2026, 11, 10, 7, 0, 0, DateTimeKind.Utc);
    private readonly Guid _tce = Guid.NewGuid();
    private readonly Guid _centro = Guid.NewGuid();
    private readonly TrabajadoresQueryContextFalso _trabajadores = new();
    private readonly Trabajador _luis;

    public ObtenerIngresosTecQueryTests()
    {
        _luis = Trabajador.DeEmpresa(new Empresa("Montajes Moncayo S.L.").Id, "Luis", "Gómez Ara", "12345678Z");
        _trabajadores.ListaTrabajadores.Add(_luis);
    }

    private class LectorFalso(IReadOnlyList<IngresoTecFilaDto> filas) : ILectorIngresosTec
    {
        public List<(DateOnly Desde, DateOnly Hasta)> Llamadas { get; } = [];

        public virtual Task<IReadOnlyList<IngresoTecFilaDto>> IngresosAsync(DateOnly desde, DateOnly hasta, CancellationToken cancellationToken = default)
        {
            Llamadas.Add((desde, hasta));
            return Task.FromResult(filas);
        }
    }

    private sealed class PuertaQueNiega : IAutorizacionInbound
    {
        public Task<bool> TieneAsync(CapacidadInbound capacidad, CancellationToken cancellationToken) => Task.FromResult(false);
    }

    private IngresoTecFilaDto Fila(Guid? trabajador = null, DateTime? salida = null) =>
        new(_tce, "Logística Delta Sur", _centro, "Nave logística norte", trabajador ?? _luis.Id, _entrada,
            MedioRegistroAcceso.PorteriaWeb, salida, salida is null ? null : MedioRegistroAcceso.LectorTercero);

    private ObtenerIngresosTecQueryHandler Handler(LectorFalso lector, string rol = "Administrador", IAutorizacionInbound? puerta = null) =>
        new(lector, _trabajadores, new CurrentUserServiceFalso(Guid.NewGuid(), rol), puerta ?? new AutorizacionInboundQuePermite());

    [Fact]
    public async Task Cada_ingreso_lleva_el_Tenant_TCE_el_Centro_la_entrada_la_salida_y_sus_medios_con_el_nombre_del_Trabajador_propio()
    {
        var salida = _entrada.AddHours(8);
        var lector = new LectorFalso([Fila(salida: salida), Fila()]);

        var ingresos = await Handler(lector).Handle(new ObtenerIngresosTecQuery(_desde, _hasta), default);

        lector.Llamadas.Should().Equal((_desde, _hasta));
        ingresos.Should().Equal(
            new IngresoTecDto(_tce, "Logística Delta Sur", _centro, "Nave logística norte", _luis.Id, "Luis Gómez Ara", _entrada,
                MedioRegistroAcceso.PorteriaWeb, salida, MedioRegistroAcceso.LectorTercero),
            new IngresoTecDto(_tce, "Logística Delta Sur", _centro, "Nave logística norte", _luis.Id, "Luis Gómez Ara", _entrada,
                MedioRegistroAcceso.PorteriaWeb, null, null));
    }

    [Fact]
    public async Task Un_Trabajador_eliminado_anonimizado_o_que_no_es_del_Tenant_TEC_no_da_filas()
    {
        var eliminado = Trabajador.DeEmpresa(Guid.NewGuid(), "Ana", "Pérez", "00000000T");
        eliminado.MarcarComoEliminado(Guid.NewGuid());
        var anonimizado = Trabajador.DeEmpresa(Guid.NewGuid(), "Eva", "Ruiz", "11111111H");
        anonimizado.Anonimizar(DateTime.UtcNow);
        _trabajadores.ListaTrabajadores.Add(eliminado);
        _trabajadores.ListaTrabajadores.Add(anonimizado);
        var lector = new LectorFalso([Fila(eliminado.Id), Fila(anonimizado.Id), Fila(Guid.NewGuid()), Fila()]);

        var ingresos = await Handler(lector).Handle(new ObtenerIngresosTecQuery(_desde, _hasta), default);

        ingresos.Should().ContainSingle("control: el Trabajador propio sí da su fila").Which.TrabajadorId.Should().Be(_luis.Id);
    }

    [Fact]
    public async Task Sin_ParticipanteTec_sin_ser_Administrador_o_con_el_rango_al_reves_no_se_lee_nada()
    {
        var lector = new LectorFalso([Fila()]);

        (await Handler(lector, puerta: new PuertaQueNiega()).Handle(new ObtenerIngresosTecQuery(_desde, _hasta), default)).Should().BeEmpty();
        (await Handler(lector, rol: "GestorCae").Handle(new ObtenerIngresosTecQuery(_desde, _hasta), default)).Should().BeEmpty();
        (await Handler(lector).Handle(new ObtenerIngresosTecQuery(_hasta, _desde), default)).Should().BeEmpty();

        lector.Llamadas.Should().BeEmpty();
        (await Handler(lector).Handle(new ObtenerIngresosTecQuery(_desde, _desde), default)).Should().ContainSingle(
            "control: el Administrador sí lo ve, también con un solo día");
    }

    // La amplitud máxima es de 92 días contando los dos extremos (un trimestre): del 1/9 al 1/12 de 2026 son 92.
    private static readonly DateOnly InicioTrimestre = new(2026, 9, 1);
    private static readonly DateOnly Fin92 = new(2026, 12, 1);
    private static readonly DateOnly Fin93 = new(2026, 12, 2);

    [Fact]
    public void Los_extremos_de_la_prueba_son_92_y_93_dias_contando_los_dos()
    {
        ObtenerIngresosTecQuery.DiasMaximos.Should().Be(92);
        ObtenerIngresosTecQuery.DiasDelRango(InicioTrimestre, Fin92).Should().Be(92);
        ObtenerIngresosTecQuery.DiasDelRango(InicioTrimestre, Fin93).Should().Be(93);
        ObtenerIngresosTecQuery.DiasDelRango(InicioTrimestre, InicioTrimestre).Should().Be(1);
    }

    [Fact]
    public void El_validador_rechaza_un_rango_de_93_dias_y_admite_uno_de_92()
    {
        var validador = new ObtenerIngresosTecQueryValidator();

        var rechazo = validador.Validate(new ObtenerIngresosTecQuery(InicioTrimestre, Fin93));
        rechazo.IsValid.Should().BeFalse();
        rechazo.Errors.Should().ContainSingle().Which.ErrorMessage.Should().Contain("92 días");

        validador.Validate(new ObtenerIngresosTecQuery(InicioTrimestre, Fin92)).IsValid.Should().BeTrue();
        validador.Validate(new ObtenerIngresosTecQuery(InicioTrimestre, InicioTrimestre)).IsValid.Should().BeTrue("un solo día");
        validador.Validate(new ObtenerIngresosTecQuery(Fin92, InicioTrimestre)).IsValid.Should().BeTrue(
            "el rango al revés no es demasiado amplio: lo resuelve el handler con la lista vacía");
    }

    [Fact]
    public async Task En_el_pipeline_un_rango_de_93_dias_se_rechaza_antes_de_llegar_al_handler()
    {
        var comportamiento = new CaeManager.Application.Common.ValidationBehavior<ObtenerIngresosTecQuery, IReadOnlyList<IngresoTecDto>>(
            [new ObtenerIngresosTecQueryValidator()]);
        var llamadas = 0;
        MediatR.RequestHandlerDelegate<IReadOnlyList<IngresoTecDto>> siguiente = _ =>
        {
            llamadas++;
            return Task.FromResult<IReadOnlyList<IngresoTecDto>>([]);
        };

        var rechazo = () => comportamiento.Handle(new ObtenerIngresosTecQuery(InicioTrimestre, Fin93), siguiente, default);

        await rechazo.Should().ThrowAsync<FluentValidation.ValidationException>();
        llamadas.Should().Be(0, "el handler no llega a leer");
        await comportamiento.Handle(new ObtenerIngresosTecQuery(InicioTrimestre, Fin92), siguiente, default);
        llamadas.Should().Be(1, "control: con 92 días pasa al handler");
    }

    [Fact]
    public async Task El_handler_sin_pipeline_no_lee_un_rango_de_93_dias_y_si_uno_de_92()
    {
        var lector = new LectorFalso([Fila()]);

        (await Handler(lector).Handle(new ObtenerIngresosTecQuery(InicioTrimestre, Fin93), default)).Should().BeEmpty();
        lector.Llamadas.Should().BeEmpty("con 93 días no se lee");

        (await Handler(lector).Handle(new ObtenerIngresosTecQuery(InicioTrimestre, Fin92), default)).Should().ContainSingle();
        lector.Llamadas.Should().Equal((InicioTrimestre, Fin92));
    }

    [Fact]
    public async Task El_handler_pasa_el_token_de_cancelacion_al_lector()
    {
        var lector = new LectorQueGuardaElToken();
        using var cts = new CancellationTokenSource();

        await Handler(lector).Handle(new ObtenerIngresosTecQuery(_desde, _hasta), cts.Token);

        lector.Token.Should().Be(cts.Token);
    }

    private sealed class LectorQueGuardaElToken() : LectorFalso([])
    {
        public CancellationToken Token { get; private set; }

        public override Task<IReadOnlyList<IngresoTecFilaDto>> IngresosAsync(DateOnly desde, DateOnly hasta, CancellationToken cancellationToken = default)
        {
            Token = cancellationToken;
            return base.IngresosAsync(desde, hasta, cancellationToken);
        }
    }
}
