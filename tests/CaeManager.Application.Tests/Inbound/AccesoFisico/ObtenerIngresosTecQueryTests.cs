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
/// rango al revés no se lee nada. Que la lectura entre Tenants solo dé ingresos del Tenant TEC del contexto firmado, sin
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

    private sealed class LectorFalso(IReadOnlyList<IngresoTecFilaDto> filas) : ILectorIngresosTec
    {
        public List<(DateOnly Desde, DateOnly Hasta)> Llamadas { get; } = [];

        public Task<IReadOnlyList<IngresoTecFilaDto>> IngresosAsync(DateOnly desde, DateOnly hasta, CancellationToken cancellationToken = default)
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
}
