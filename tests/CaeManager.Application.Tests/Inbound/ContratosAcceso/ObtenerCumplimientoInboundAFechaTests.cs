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
        contrato.VincularTenantContratista(Guid.NewGuid());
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
            new Historial((estado, cambio)), contratos, alcance, new Autorizacion(concedida), reloj);

        var resultado = await handler.Handle(new(contrato.Id, participacion.Id, idVacio ? Guid.Empty : null,
            estado.TipoDocumentoId, fechaFutura ? hoy.AddDays(1) : hoy), CancellationToken.None);

        resultado.Should().Be(devuelveEstado ? new CumplimientoInboundAFechaDto(EstadoAptitudInbound.Apto, null, hoy) : null);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task El_historial_no_arrastra_un_estado_a_un_dia_fuera_de_la_vigencia_que_lo_origino(bool huboRenovacion)
    {
        var ultimoDia = new DateOnly(2026, 12, 7);
        var hoy = ultimoDia.AddDays(3);
        var reloj = new RelojFijo(hoy);
        var contrato = ContratoAcceso.Crear(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), ultimoDia.AddDays(-1), ultimoDia, null);
        contrato.VincularTenantContratista(Guid.NewGuid());
        if (huboRenovacion)
            contrato.Renovar(hoy.AddDays(10), Guid.NewGuid(), DiaDeNegocio.InicioEnUtc(hoy));
        var participacion = contrato.Participaciones.Single();
        var estado = new EstadoCumplimientoInbound(contrato.Id, participacion.Id, participacion.EmpresaContratistaId,
            Guid.Empty, Guid.NewGuid());
        var cambio = estado.Aplicar(nameof(EstadoAptitudInbound.Apto), null, hoy, ultimoDia)!;
        var contratos = new ContratosAccesoQueryContextFalso();
        contratos.ListaContratos.Add(contrato);
        var alcance = new AlcancePorAsignacionDeCartera(true, true, contrato.ClienteEmpresarialId, contrato.CentroId);
        var historial = new Historial((estado, cambio));
        var handler = new ObtenerCumplimientoInboundAFechaQueryHandler(
            historial, contratos, alcance, new Autorizacion(CapacidadInbound.ValidarInbound), reloj);
        var consulta = new ObtenerCumplimientoInboundAFechaQuery(contrato.Id, participacion.Id, null, estado.TipoDocumentoId, ultimoDia);

        (await handler.Handle(consulta, CancellationToken.None)).Should()
            .Be(new CumplimientoInboundAFechaDto(EstadoAptitudInbound.Apto, null, hoy));
        (await handler.Handle(consulta with { Fecha = ultimoDia.AddDays(1) }, CancellationToken.None)).Should().BeNull();
        historial.Esperas.Should().Equal([contrato.Id], "solo se espera al contrato visible en el día que contaba");
    }

    [Fact]
    public async Task El_historial_del_mismo_tipo_documental_se_aisla_por_participacion_de_empresa_en_el_contrato()
    {
        var hoy = DiaDeNegocio.Hoy();
        var ayer = hoy.AddDays(-1);
        var contrato = ContratoAcceso.Crear(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), ayer, null, null);
        var primera = contrato.Participaciones.Single();
        contrato.VincularTenantContratista(Guid.NewGuid());
        var segunda = contrato.AnadirParticipacion(Guid.NewGuid(), ayer);
        // El contrato solo vincula a la primera Empresa contratista. Simulamos el vínculo de la segunda.
        typeof(ParticipacionContratoAcceso).GetProperty(nameof(ParticipacionContratoAcceso.TenantContratistaId))!
            .SetValue(segunda, Guid.NewGuid());
        var tipoDocumentoId = Guid.NewGuid();
        var apto = new EstadoCumplimientoInbound(contrato.Id, primera.Id, primera.EmpresaContratistaId, Guid.Empty, tipoDocumentoId);
        var noApto = new EstadoCumplimientoInbound(contrato.Id, segunda.Id, segunda.EmpresaContratistaId, Guid.Empty, tipoDocumentoId);
        var historial = new Historial(
            (apto, apto.Aplicar(nameof(EstadoAptitudInbound.Apto), null, hoy, ayer)!),
            (noApto, noApto.Aplicar(nameof(EstadoAptitudInbound.NoApto), nameof(CausaNoAptitudInbound.Vencido), ayer, hoy)!));
        var contratos = new ContratosAccesoQueryContextFalso();
        contratos.ListaContratos.Add(contrato);
        var handler = new ObtenerCumplimientoInboundAFechaQueryHandler(historial, contratos,
            new AlcancePorAsignacionDeCartera(true, true, contrato.ClienteEmpresarialId, contrato.CentroId),
            new Autorizacion(CapacidadInbound.ValidarInbound), new RelojFijo(hoy));

        Task<CumplimientoInboundAFechaDto?> Consultar(Guid participacionId) =>
            handler.Handle(new(contrato.Id, participacionId, null, tipoDocumentoId, hoy), CancellationToken.None);

        (await Consultar(primera.Id)).Should().Be(new CumplimientoInboundAFechaDto(EstadoAptitudInbound.Apto, null, hoy));
        (await Consultar(segunda.Id)).Should().Be(
            new CumplimientoInboundAFechaDto(EstadoAptitudInbound.NoApto, CausaNoAptitudInbound.Vencido, ayer));
        (await Consultar(Guid.NewGuid())).Should().BeNull();
    }

    private sealed class AlcancePorAsignacionDeCartera(bool tenantEntero, bool ladoGestion, Guid clienteEmpresarialId, Guid centroId)
        : AlcanceDatosServiceFalso(tieneAccesoTotal: false, ladoDeGestion: ladoGestion,
            clienteIdsVisibles: [clienteEmpresarialId], centroIdsVisibles: [centroId]), IAlcanceDatosService
    {
        public Task<bool> AlcanzaElTenantEnteroAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(tenantEntero);
    }

    private sealed class Historial(params (EstadoCumplimientoInbound Estado, CambioCumplimientoInbound Cambio)[] entradas)
        : IEstadoCumplimientoInboundQueryContext
    {
        public List<Guid> Esperas { get; } = [];
        public Task EsperarRecalculoAsync(Guid contratoId)
        {
            Esperas.Add(contratoId);
            return Task.CompletedTask;
        }

        public IQueryable<EstadoCumplimientoInbound> EstadosCumplimientoInbound =>
            new TestAsyncQueryable<EstadoCumplimientoInbound>(entradas.Select(e => e.Estado).AsQueryable());
        public IQueryable<CambioCumplimientoInbound> CambiosCumplimientoInbound =>
            new TestAsyncQueryable<CambioCumplimientoInbound>(entradas.Select(e => e.Cambio).AsQueryable());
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
