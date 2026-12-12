using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;
using CaeManager.Application.Inbound.ContratosAcceso.Cumplimiento;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Integraciones;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.Cumplimiento;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Inbound.ContratosAcceso;

public sealed class ObtenerCumplimientoInboundAFechaTests
{
    [Theory]
    [InlineData(CapacidadInbound.ValidarInbound, true, false, false, true, true, true, true)]
    [InlineData(CapacidadInbound.ValidarInbound, true, false, false, true, true, false, false)]
    [InlineData(CapacidadInbound.LeerInbound, true, false, false, true, true, true, false)]
    [InlineData(CapacidadInbound.ValidarInbound, false, false, false, true, true, true, false)]
    [InlineData(CapacidadInbound.ValidarInbound, true, true, false, true, true, true, false)]
    [InlineData(CapacidadInbound.ValidarInbound, true, false, true, true, true, true, false)]
    [InlineData(CapacidadInbound.ValidarInbound, true, false, false, false, true, true, false)]
    [InlineData(CapacidadInbound.ValidarInbound, true, false, false, true, false, true, false)]
    public async Task Lee_el_historial_del_contrato_visible_solo_desde_gestion_con_ambito_del_Tenant_entero(
        CapacidadInbound concedida, bool ladoGestion, bool fechaFutura, bool idVacio,
        bool centroVisible, bool enCartera, bool tenantEntero, bool devuelveEstado)
    {
        var reloj = new RelojFijo(DiaDeNegocio.Hoy());
        var hoy = DiaDeNegocio.Hoy(reloj);
        var contrato = ContratoAcceso.Crear(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), hoy.AddDays(-1), null, null);
        var participacion = contrato.Participaciones.Single();
        var estado = new EstadoCumplimientoInbound(contrato.Id, participacion.Id, participacion.EmpresaContratistaId,
            Guid.Empty, Guid.NewGuid());
        var cambio = estado.Aplicar(nameof(EstadoAptitudInbound.Apto), null, hoy, hoy)!;
        var contratos = new ContratosAccesoQueryContextFalso();
        contratos.ListaContratos.Add(contrato);
        var alcance = new AlcancePorAsignacionDeCartera(tenantEntero, ladoGestion,
            enCartera ? contrato.ClienteEmpresarialId : Guid.NewGuid(),
            centroVisible ? contrato.CentroId : Guid.NewGuid());
        var handler = new ObtenerCumplimientoInboundAFechaQueryHandler(
            new Historial(estado, cambio), contratos, alcance, new Autorizacion(concedida), reloj);

        var resultado = await handler.Handle(new(contrato.Id, participacion.Id, idVacio ? Guid.Empty : null,
            estado.TipoDocumentoId, fechaFutura ? hoy.AddDays(1) : hoy), CancellationToken.None);

        resultado.Should().Be(devuelveEstado ? new CumplimientoInboundAFechaDto(EstadoAptitudInbound.Apto, null, hoy) : null);
    }

    [Fact]
    public async Task La_retirada_sin_transicion_conserva_el_estado_anterior_solo_hasta_la_vispera_de_la_retirada_de_la_participacion()
    {
        var hoy = DiaDeNegocio.Hoy();
        var ayer = hoy.AddDays(-1);
        var inicio = ayer.AddDays(-1);
        var contrato = ContratoAcceso.Crear(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), inicio, null, null);
        var participacion = contrato.AnadirParticipacion(Guid.NewGuid(), inicio);
        var estado = new EstadoCumplimientoInbound(contrato.Id, participacion.Id, participacion.EmpresaContratistaId,
            Guid.Empty, Guid.NewGuid());
        var cambio = estado.Aplicar(nameof(EstadoAptitudInbound.Apto), null, null, inicio)!;
        contrato.RetirarParticipacionPorId(participacion.Id, ayer, Guid.NewGuid(), DiaDeNegocio.InicioEnUtc(hoy));
        estado.Aplicar(null, null, null, ayer).Should().BeNull();
        var contratos = new ContratosAccesoQueryContextFalso();
        contratos.ListaContratos.Add(contrato);
        var handler = new ObtenerCumplimientoInboundAFechaQueryHandler(new Historial(estado, cambio), contratos,
            new AlcancePorAsignacionDeCartera(true, true, contrato.ClienteEmpresarialId, contrato.CentroId),
            new Autorizacion(CapacidadInbound.ValidarInbound), new RelojFijo(hoy));
        var consulta = new ObtenerCumplimientoInboundAFechaQuery(contrato.Id, participacion.Id, null, estado.TipoDocumentoId, inicio);

        (await handler.Handle(consulta, CancellationToken.None)).Should().Be(new CumplimientoInboundAFechaDto(EstadoAptitudInbound.Apto, null, null));
        (await handler.Handle(consulta with { Fecha = ayer }, CancellationToken.None)).Should().BeNull();
        (await handler.Handle(consulta with { Fecha = hoy }, CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task La_retirada_sin_transicion_conserva_el_estado_anterior_solo_hasta_el_fin_pactado()
    {
        var hoy = DiaDeNegocio.Hoy();
        var fin = hoy.AddDays(-3);
        var inicio = fin.AddDays(-2);
        var contrato = ContratoAcceso.Crear(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), inicio, fin, null);
        var participacion = contrato.Participaciones.Single();
        var estado = new EstadoCumplimientoInbound(contrato.Id, participacion.Id, participacion.EmpresaContratistaId,
            Guid.Empty, Guid.NewGuid());
        var cambio = estado.Aplicar(nameof(EstadoAptitudInbound.Apto), null, null, inicio)!;
        estado.Aplicar(null, null, null, fin.AddDays(1)).Should().BeNull();
        var handler = Handler(contrato, estado, cambio, hoy);
        var consulta = new ObtenerCumplimientoInboundAFechaQuery(contrato.Id, participacion.Id, null, estado.TipoDocumentoId, fin);

        (await handler.Handle(consulta, CancellationToken.None)).Should().Be(new CumplimientoInboundAFechaDto(EstadoAptitudInbound.Apto, null, null));
        (await handler.Handle(consulta with { Fecha = fin.AddDays(1) }, CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task Hoy_manda_la_proyeccion_y_un_requisito_retirado_no_devuelve_estado()
    {
        var hoy = DiaDeNegocio.Hoy();
        var inicio = hoy.AddDays(-2);
        var contrato = ContratoAcceso.Crear(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), inicio, null, null);
        var participacion = contrato.Participaciones.Single();
        var estado = new EstadoCumplimientoInbound(contrato.Id, participacion.Id, participacion.EmpresaContratistaId,
            Guid.Empty, Guid.NewGuid());
        var cambio = estado.Aplicar(nameof(EstadoAptitudInbound.Apto), null, null, inicio)!;
        estado.Aplicar(null, null, null, hoy).Should().BeNull();
        var handler = Handler(contrato, estado, cambio, hoy);

        (await handler.Handle(new ObtenerCumplimientoInboundAFechaQuery(contrato.Id, participacion.Id, null,
            estado.TipoDocumentoId, hoy), CancellationToken.None)).Should().BeNull();
    }

    private static ObtenerCumplimientoInboundAFechaQueryHandler Handler(
        ContratoAcceso contrato, EstadoCumplimientoInbound estado, CambioCumplimientoInbound cambio, DateOnly hoy)
    {
        var contratos = new ContratosAccesoQueryContextFalso();
        contratos.ListaContratos.Add(contrato);
        return new ObtenerCumplimientoInboundAFechaQueryHandler(new Historial(estado, cambio), contratos,
            new AlcancePorAsignacionDeCartera(true, true, contrato.ClienteEmpresarialId, contrato.CentroId),
            new Autorizacion(CapacidadInbound.ValidarInbound), new RelojFijo(hoy));
    }

    private sealed class AlcancePorAsignacionDeCartera(bool tenantEntero, bool ladoGestion, Guid clienteEmpresarialId, Guid centroId)
        : AlcanceDatosServiceFalso(tieneAccesoTotal: false, ladoDeGestion: ladoGestion,
            clienteIdsVisibles: [clienteEmpresarialId], centroIdsVisibles: [centroId]), IAlcanceDatosService
    {
        public Task<bool> AlcanzaElTenantEnteroAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(tenantEntero);
    }

    private sealed class Historial(EstadoCumplimientoInbound estado, CambioCumplimientoInbound cambio)
        : IEstadoCumplimientoInboundQueryContext
    {
        public IQueryable<EstadoCumplimientoInbound> EstadosCumplimientoInbound =>
            new TestAsyncQueryable<EstadoCumplimientoInbound>(new[] { estado }.AsQueryable());
        public IQueryable<CambioCumplimientoInbound> CambiosCumplimientoInbound =>
            new TestAsyncQueryable<CambioCumplimientoInbound>(new[] { cambio }.AsQueryable());
    }

    private sealed class Autorizacion(CapacidadInbound concedida) : IAutorizacionInbound
    {
        public Task<bool> TieneAsync(CapacidadInbound capacidad, CancellationToken cancellationToken) =>
            Task.FromResult(capacidad == concedida);
    }

    private sealed class RelojFijo(DateOnly hoy) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(DiaDeNegocio.InicioEnUtc(hoy));
    }
}
