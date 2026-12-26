using CaeManager.Application.Dashboard;
using CaeManager.Application.Dashboard.TarifasOperadorCae;
using CaeManager.Application.Operaciones;
using CaeManager.Application.Tests.Integraciones;
using CaeManager.Domain.Operaciones;
using CaeManager.Domain.Tenants;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Dashboard;

/// <summary>Qué liquidaciones faltan por guardar tras el cierre mensual y qué gestiones autorizan a guardarlas.</summary>
public class LiquidacionPendienteOperadorCaeTests
{
    private static readonly DateTime Desde = new(2026, 9, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime PrimerCierre = new(2026, 12, 1, 0, 5, 0, DateTimeKind.Utc);
    private static readonly DateTime SegundoCierre = new(2027, 1, 1, 0, 5, 0, DateTimeKind.Utc);
    private static readonly VigenciaAsignacionOperacion EnVigor = new(Desde, null);
    private static readonly VigenciaAsignacionOperacion Terminada = new(Desde, new DateTime(2026, 12, 10, 0, 0, 0, DateTimeKind.Utc));

    [Fact]
    public void La_primera_se_guarda_aunque_la_gestion_ya_haya_terminado() =>
        ValoracionOperadorCae.NumeroDeLiquidacionPendiente([], SegundoCierre, [Terminada]).Should().Be(1);

    [Fact]
    public void El_mismo_cierre_no_da_otra() =>
        ValoracionOperadorCae.NumeroDeLiquidacionPendiente([(1, PrimerCierre)], PrimerCierre, [EnVigor]).Should().BeNull();

    [Fact]
    public void Un_mes_vuelto_a_cerrar_da_la_siguiente_solo_si_la_gestion_sigue_en_vigor()
    {
        ValoracionOperadorCae.NumeroDeLiquidacionPendiente([(1, PrimerCierre)], SegundoCierre, [EnVigor]).Should().Be(2);
        ValoracionOperadorCae.NumeroDeLiquidacionPendiente([(1, PrimerCierre)], SegundoCierre, [Terminada]).Should().BeNull();
        ValoracionOperadorCae.NumeroDeLiquidacionPendiente([(2, SegundoCierre), (1, PrimerCierre)], SegundoCierre, [EnVigor]).Should().BeNull();
    }

    [Fact]
    public async Task Una_operacion_abierta_sin_amparo_no_cuenta_y_una_cerrada_cuenta_hasta_su_cierre()
    {
        var beneficiario = Guid.NewGuid();
        var (amparado, sinAmparo, terminado, soloInbound, deOtro) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var operaciones = new Operaciones();
        operaciones.Agregar(beneficiario, amparado, ServicioCae.Outbound);
        operaciones.Agregar(beneficiario, sinAmparo, ServicioCae.Outbound).Origen.Desactivar();
        var cerrada = operaciones.Agregar(beneficiario, terminado, ServicioCae.Outbound);
        cerrada.Origen.Desactivar();
        cerrada.Operacion.Cerrar(MotivoCierreAsignacion.Revocada, PrimerCierre);
        operaciones.Agregar(beneficiario, soloInbound, ServicioCae.Inbound);
        operaciones.Agregar(Guid.NewGuid(), deOtro, ServicioCae.Outbound);

        var vigencias = await AutorizacionTarifasOperadorCae.VigenciasLiquidablesPorOperadorAsync(operaciones, beneficiario, SegundoCierre, default);

        vigencias.Select(g => g.Key).Should().BeEquivalentTo([amparado, terminado]);
        vigencias[terminado].Should().Equal(new VigenciaAsignacionOperacion(Desde, PrimerCierre));
    }

    private sealed class Operaciones : IOperacionesQueryContext
    {
        private readonly List<AsignacionOperacion> _operaciones = [];
        private readonly List<DelegacionTenant> _delegaciones = [];

        public (AsignacionOperacion Operacion, DelegacionTenant Origen) Agregar(Guid beneficiario, Guid operador, ServicioCae servicio)
        {
            var origen = new DelegacionTenant(operador, beneficiario);
            var operacion = AsignacionOperacion.Externa(beneficiario, operador, servicio, AmbitoAsignacion.Universal, Desde, null, Desde);
            operacion.FijarOrigen(origen);
            _operaciones.Add(operacion);
            _delegaciones.Add(origen);
            return (operacion, origen);
        }

        public IQueryable<AsignacionOperacion> AsignacionesOperacion => new TestAsyncQueryable<AsignacionOperacion>(_operaciones.AsQueryable());
        public IQueryable<DelegacionTenant> DelegacionesTenant => new TestAsyncQueryable<DelegacionTenant>(_delegaciones.AsQueryable());
        public IQueryable<AsignacionCartera> AsignacionesCartera => new TestAsyncQueryable<AsignacionCartera>(new List<AsignacionCartera>().AsQueryable());
        public IQueryable<Guid> TenantsSuspendidosIds => new List<Guid>().AsQueryable();
    }
}
