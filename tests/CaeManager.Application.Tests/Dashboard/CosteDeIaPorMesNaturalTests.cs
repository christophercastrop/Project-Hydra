using CaeManager.Application.Dashboard;
using CaeManager.Application.Dashboard.Queries;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.DocumentosIa;
using CaeManager.Application.Tests.Plantillas;
using CaeManager.Domain.DocumentosIa;
using FluentAssertions;

namespace CaeManager.Application.Tests.Dashboard;

/// <summary>
/// Con qué se compara el presupuesto mensual de IA en el Dashboard Ejecutivo: el mes natural que más gastó de los que
/// toca el periodo, contado entero. Es <see cref="ObtenerCatalogoKpisQueryHandler.CalcularMayorCosteIaMensualAsync"/>;
/// el aviso sale de comparar ese importe con el límite (<see cref="CatalogoKpisValoresDto.PresupuestoIaExcedido"/>).
/// </summary>
public class CosteDeIaPorMesNaturalTests
{
    private readonly AuditoriaIaQueryContextFalso _auditorias = new();

    private void Gasto(DateTime creadaEnUtc, decimal? extraccion, decimal? ocr = null)
    {
        var auditoria = AuditoriaExtraccionIa.Crear($"{Guid.NewGuid():N}{Guid.NewGuid():N}", "Contrato", "proveedor", 100, ocr, extraccion, 1, 90, null);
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
}
