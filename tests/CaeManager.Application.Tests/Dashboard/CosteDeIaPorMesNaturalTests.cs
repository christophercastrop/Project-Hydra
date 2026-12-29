using CaeManager.Application.Centros;
using CaeManager.Application.Dashboard;
using CaeManager.Application.Dashboard.Queries;
using CaeManager.Application.Facturacion;
using CaeManager.Application.Incidencias;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.DocumentosIa;
using CaeManager.Application.Tests.Integraciones;
using CaeManager.Application.Tests.Reportes;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Configuracion;
using CaeManager.Domain.DocumentosIa;
using CaeManager.Domain.Facturacion;
using CaeManager.Domain.Incidencias;
using FluentAssertions;
using MediatR;

namespace CaeManager.Application.Tests.Dashboard;

/// <summary>
/// Con qué se compara el presupuesto mensual de IA en el Dashboard Ejecutivo: el mes natural que más gastó de los que
/// toca el periodo, contado entero. Es <see cref="ObtenerCatalogoKpisQueryHandler.CalcularMayorCosteIaMensualAsync"/>;
/// el aviso sale de comparar ese importe con el límite (<see cref="CatalogoKpisValoresDto.PresupuestoIaExcedido"/>).
/// </summary>
public class CosteDeIaPorMesNaturalTests
{
    private readonly AuditoriaIaQueryContextFalso _auditorias = new();

    private static string Hash() => $"{Guid.NewGuid():N}{Guid.NewGuid():N}";

    private void Gasto(DateTime creadaEnUtc, decimal? extraccion, decimal? ocr = null) =>
        Lectura(AuditoriaExtraccionIa.Crear(Hash(), "Contrato", "proveedor", 100, ocr, extraccion, 1, 90, null), creadaEnUtc);

    private void Lectura(AuditoriaExtraccionIa auditoria, DateTime creadaEnUtc)
    {
        typeof(AuditoriaExtraccionIa).GetProperty(nameof(AuditoriaExtraccionIa.CreadaEnUtc))!.SetValue(auditoria, creadaEnUtc);
        _auditorias.ListaAuditoriasExtraccionIa.Add(auditoria);
    }

    private Task<decimal> MayorMesAsync(DateOnly desde, DateOnly hasta) =>
        new ObtenerCatalogoKpisQueryHandler(
                null!, _auditorias, null!, null!, null!, new AlcanceDatosServiceFalso(), null!, null!, null!, null!, null!, null!, null!)
            .CalcularMayorCosteIaMensualAsync(PeriodoKpi.DeFechas(desde, hasta), CancellationToken.None);

    private static DateTime Utc(int mes, int dia) => new(2026, mes, dia, 10, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task Un_periodo_de_varios_meses_devuelve_el_mes_que_mas_gasto_y_no_la_suma()
    {
        Gasto(Utc(4, 10), 20m);
        Gasto(Utc(5, 10), 15m, ocr: 5m);
        Gasto(Utc(6, 10), 20m);

        (await MayorMesAsync(new DateOnly(2026, 4, 1), new DateOnly(2026, 6, 30))).Should().Be(20m, "cada mes gastó 20, extracción más OCR");
    }

    [Fact]
    public async Task Una_lectura_sin_proveedor_no_da_confianza_y_la_cancelada_tampoco_da_tiempo()
    {
        Gasto(Utc(5, 2), 1m);
        Lectura(AuditoriaExtraccionIa.Crear(Hash(), "Contrato", AuditoriaExtraccionIa.ProveedorNinguno, 300, null, null, 0, 0, "Fallo controlado"), Utc(5, 3));
        Lectura(AuditoriaExtraccionIa.Crear(Hash(), "Contrato", AuditoriaExtraccionIa.ProveedorNinguno, 9000, null, 2m, 0, 0,
            AuditoriaExtraccionIa.IncidenciaInterrumpida), Utc(5, 4));

        var valores = await CatalogoAsync(new DateOnly(2026, 5, 1), new DateOnly(2026, 5, 31), presupuesto: null);

        valores.ConfianzaMediaIa.Should().Be(90);
        valores.TiempoMedioProcesamientoIaMs.Should().Be(200, "la que falló sí terminó");
        valores.CosteIaMesActual.Should().Be(3m, "lo pagado cuenta siempre");
        (valores.TotalLecturasIaConConfianza, valores.TotalLecturasIaTerminadas).Should().Be((1, 2));
    }

    [Fact]
    public async Task Un_periodo_menor_que_un_mes_cuenta_el_mes_natural_entero()
    {
        Gasto(Utc(5, 2), 25m);
        Gasto(Utc(5, 15), 10m);
        Gasto(Utc(5, 28), 25m);
        Gasto(Utc(6, 1), 500m);

        (await MayorMesAsync(new DateOnly(2026, 5, 14), new DateOnly(2026, 5, 16))).Should().Be(60m, "mayo entero gastó 60, aunque el periodo solo coja 10");
    }

    [Fact]
    public async Task Un_periodo_que_corta_dos_meses_cuenta_los_dos_enteros()
    {
        Gasto(Utc(5, 2), 60m);
        Gasto(Utc(6, 28), 30m);

        (await MayorMesAsync(new DateOnly(2026, 5, 20), new DateOnly(2026, 6, 10))).Should().Be(60m);
    }

    /// <summary>Desde noviembre de 2026 el mes se corta por el día de negocio en Madrid, igual que el resto del panel.</summary>
    [Fact]
    public async Task El_mes_se_corta_por_el_dia_de_negocio()
    {
        Gasto(new DateTime(2026, 11, 30, 23, 30, 0, DateTimeKind.Utc), 40m);

        (await MayorMesAsync(new DateOnly(2026, 11, 1), new DateOnly(2026, 11, 30))).Should().Be(0m);
        (await MayorMesAsync(new DateOnly(2026, 12, 1), new DateOnly(2026, 12, 31))).Should().Be(40m);
    }

    [Fact]
    public async Task Sin_gasto_es_cero() =>
        (await MayorMesAsync(new DateOnly(2026, 5, 1), new DateOnly(2026, 5, 31))).Should().Be(0m);

    /// <summary>
    /// El valor que publica el catálogo sale del mes que más gastó y no del gasto del periodo: se comprueba por la consulta
    /// entera, porque el método de arriba puede estar bien y no usarse.
    /// </summary>
    [Theory]
    [InlineData(20, 20, 20, false)]
    [InlineData(0, 60, 0, true)]
    [InlineData(0, 50, 0, false)]
    public async Task El_catalogo_avisa_si_algun_mes_supera_el_presupuesto_y_no_si_lo_supera_la_suma(int abril, int mayo, int junio, bool avisa)
    {
        Gasto(Utc(4, 10), abril);
        Gasto(Utc(5, 10), mayo);
        Gasto(Utc(6, 10), junio);

        var valores = await CatalogoAsync(new DateOnly(2026, 4, 1), new DateOnly(2026, 6, 30), presupuesto: 50m);

        valores.CosteIaMesActual.Should().Be(abril + mayo + junio, "el coste que se enseña sigue siendo el del periodo");
        valores.PresupuestoIaExcedido.Should().Be(avisa);
    }

    [Fact]
    public async Task El_catalogo_avisa_aunque_el_periodo_solo_coja_unos_dias_del_mes()
    {
        Gasto(Utc(5, 2), 50m);
        Gasto(Utc(5, 15), 10m);

        var valores = await CatalogoAsync(new DateOnly(2026, 5, 14), new DateOnly(2026, 5, 16), presupuesto: 50m);

        valores.CosteIaMesActual.Should().Be(10m);
        valores.PresupuestoIaExcedido.Should().BeTrue("mayo entero gastó 60");
    }

    [Fact]
    public async Task El_catalogo_no_avisa_sin_presupuesto_configurado()
    {
        Gasto(Utc(5, 2), 500m);

        (await CatalogoAsync(new DateOnly(2026, 5, 1), new DateOnly(2026, 5, 31), presupuesto: null)).PresupuestoIaExcedido.Should().BeFalse();
    }

    /// <summary>El listado de personal suma su coste y su tiempo, pero no da confianza; la lectura sin terminar, ninguno de los tres.</summary>
    [Fact]
    public async Task El_catalogo_no_baja_las_medias_con_lecturas_sin_terminar_ni_con_listados_de_personal()
    {
        Gasto(Utc(5, 2), 1m);
        Lectura(AuditoriaExtraccionIa.Crear(Hash(), AuditoriaExtraccionIa.TipoListadoDePersonal, "anthropic", 300, null, 2m, 0, 0, null), Utc(5, 3));
        Lectura(AuditoriaExtraccionIa.Reservar(Hash(), "Contrato", null), Utc(5, 4));

        var valores = await CatalogoAsync(new DateOnly(2026, 5, 1), new DateOnly(2026, 5, 31), presupuesto: null);

        valores.CosteIaMesActual.Should().Be(3m);
        valores.ConfianzaMediaIa.Should().Be(90);
        valores.TiempoMedioProcesamientoIaMs.Should().Be(200);
        (valores.TotalLecturasIaConConfianza, valores.TotalLecturasIaTerminadas).Should().Be((1, 2));
    }

    private Task<CatalogoKpisValoresDto> CatalogoAsync(DateOnly desde, DateOnly hasta, decimal? presupuesto)
    {
        var parametros = new ParametroSistema(30, 15);
        parametros.ActualizarPresupuestoIa(presupuesto);
        var configuracion = new ConfiguracionQueryContextFalso();
        configuracion.ListaParametrosSistema.Add(parametros);
        var vacios = new ContextosVacios();
        return new ObtenerCatalogoKpisQueryHandler(
                vacios, _auditorias, null!, vacios, vacios, new AlcanceDatosServiceFalso(), new MediadorDeKpis(), null!, null!, null!, null!, null!, configuracion)
            .Handle(new ObtenerCatalogoKpisQuery(PeriodoKpi.DeFechas(desde, hasta)), CancellationToken.None);
    }

    /// <summary>Sin Centros, Incidencias ni tarifas: el resto del catálogo vale cero y solo queda el coste de IA.</summary>
    private sealed class ContextosVacios : ICentrosQueryContext, IIncidenciasQueryContext, IFacturacionQueryContext
    {
        public IQueryable<Centro> Centros => new TestAsyncQueryable<Centro>(Array.Empty<Centro>().AsQueryable());
        public IQueryable<Incidencia> Incidencias => new TestAsyncQueryable<Incidencia>(Array.Empty<Incidencia>().AsQueryable());
        public IQueryable<TarifaCliente> TarifasCliente => new TestAsyncQueryable<TarifaCliente>(Array.Empty<TarifaCliente>().AsQueryable());
        public IQueryable<CanalGestionDocumental> CanalesGestionDocumental => throw new NotSupportedException();
        public IQueryable<CentroAlias> CentrosAlias => throw new NotSupportedException();
    }

    /// <summary>Responde a las dos consultas que compone el catálogo; cualquier otra es un error de la prueba.</summary>
    private sealed class MediadorDeKpis : IMediator
    {
        public Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default) =>
            Task.FromResult((TResponse)(object)(request switch
            {
                ObtenerKpisDashboardQuery => new KpisDashboardDto(0, 0, 0, 0, 0, 0, 0, 100),
                ObtenerKpisBpoQuery => KpisBpoDto.Vacio,
                _ => throw new NotSupportedException(request.GetType().Name),
            }));

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest => throw new NotSupportedException();
        public Task<object?> Send(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task Publish(object notification, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default)
            where TNotification : INotification => throw new NotSupportedException();
    }
}
