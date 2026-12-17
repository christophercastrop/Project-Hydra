using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.Comercial.Queries.LineaInboundVigente;
using CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;
using CaeManager.Application.Inbound.ContratosAcceso.Informes;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ContarAsignacionesPendientes;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerColaValidacionInbound;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ContratosAcceso;
using FluentAssertions;
using MediatR;
using Xunit;

namespace CaeManager.Application.Tests.Inbound.ContratosAcceso;

public class ObtenerInicioInboundQueryTests
{
    private readonly ContratosAccesoQueryContextFalso _contexto = new();
    private readonly Consultas _consultas = new();
    private readonly Guid _centro = Guid.NewGuid();
    private readonly Tenant _tenant = new();

    private sealed class Tenant : ITenantActual
    {
        public Guid? TenantId { get; set; } = Guid.NewGuid();
    }

    private sealed class Permisos(bool gestion) : IAutorizacionInbound
    {
        public Task<bool> TieneAsync(CapacidadInbound capacidad, CancellationToken cancellationToken) =>
            Task.FromResult(capacidad == CapacidadInbound.LeerInbound || gestion);
    }

    private Task<InicioInboundDto?> Leer(bool gestion = true, string? validacion = "true", AlcanceDatosServiceFalso? cartera = null) =>
        new ObtenerInicioInboundQueryHandler(new Permisos(gestion), cartera ?? new AlcanceDatosServiceFalso(),
            _contexto, _consultas, _tenant, new CurrentUserServiceFalso(Guid.NewGuid()), new InvalidadorAlcanceInerte(),
            new DisponibilidadColaInicioInbound(() => validacion)).Handle(new(), default);

    private void Vincular(Guid centro)
    {
        var contrato = ContratoAcceso.Crear(Guid.NewGuid(), centro, Guid.NewGuid(), DiaDeNegocio.Hoy().AddDays(-1), null, null);
        contrato.VincularTenantContratista(Guid.NewGuid());
        _contexto.ListaContratos.Add(contrato);
    }

    [Fact]
    public async Task Reutiliza_los_cuatro_listados_y_cuenta_una_vez_cada_Centro_y_Empresa()
    {
        Vincular(_centro);
        Vincular(_centro);
        var baja = Guid.NewGuid();
        Vincular(baja);
        _contexto.CentrosDeBaja.Add(baja);
        var resumen = await Leer();

        resumen!.AutorizacionesHoy.Should().Be(2);
        resumen.AsignacionesPorConfirmar.Should().Be(7);
        resumen.DocumentosPorValidar.Should().Be(0);
        resumen.Reclamaciones.Should().Be(new ReclamacionesInicioInboundDto(1, 2, 2, 1));
        _consultas.Enviadas.OfType<ObtenerAptosHoyDelCentroQuery>().Single().CentroId.Should().Be(_centro);
        _consultas.Enviadas.OfType<ObtenerReclamacionRequisitosInboundQuery>().Single().Modo.Should().Be(ModoAvisosVencimientoInbound.Proximos30Dias);
        _consultas.Enviadas.OfType<ObtenerColaValidacionInboundQuery>().Single().SinAntecedentesNiLotes.Should().BeTrue();
        _consultas.Enviadas.OfType<ObtenerAptosHoyDelCentroQuery>().Single().SoloResumen.Should().BeTrue();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Descarta_los_contadores_si_se_retira_la_cartera_durante_la_lectura(bool retirarCentro)
    {
        Vincular(_centro);
        var centros = new List<Guid> { _centro };
        var empresas = new List<Guid> { Guid.NewGuid() };
        _consultas.AlContar = () => (retirarCentro ? centros : empresas).Clear();
        var cartera = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, centroIdsVisibles: centros, clienteIdsVisibles: empresas);
        (await Leer(cartera: cartera)).Should().BeNull();
    }

    [Fact]
    public async Task Solo_lectura_omite_las_consultas_restringidas_y_los_Centros_fuera_de_cartera()
    {
        Vincular(_centro);
        Vincular(Guid.NewGuid());
        var resumen = await Leer(false, cartera: new AlcanceDatosServiceFalso(tieneAccesoTotal: false, centroIdsVisibles: [_centro]));
        resumen.Should().Be(new InicioInboundDto(DiaDeNegocio.Hoy(), null, null, 2, null));
        _consultas.Enviadas.Should().OnlyContain(q => q is LineaInboundVigenteQuery || q is ObtenerAptosHoyDelCentroQuery);
        _consultas.Enviadas.OfType<ObtenerAptosHoyDelCentroQuery>().Single().CentroId.Should().Be(_centro);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("false")]
    [InlineData("1")]
    public async Task Cola_desactivada_no_lista_documentos_del_Tenant_TEC(string? valor)
    {
        var resumen = await Leer(validacion: valor);
        resumen!.DocumentosPorValidar.Should().BeNull();
        _consultas.Enviadas.OfType<ObtenerColaValidacionInboundQuery>().Should().BeEmpty();
    }

    [Fact]
    public async Task No_lee_con_transaccion_externa_ni_sin_linea_y_descarta_un_cambio_de_Tenant()
    {
        _contexto.HayTransaccionAbierta = true;
        (await Leer()).Should().BeNull();
        _consultas.Enviadas.Should().BeEmpty();
        _contexto.HayTransaccionAbierta = false;
        _consultas.Vigente = false;
        (await Leer()).Should().BeNull();
        _consultas.Enviadas.Should().ContainSingle().Which.Should().BeOfType<LineaInboundVigenteQuery>();
        _consultas.Vigente = true;
        _consultas.AlContar = () => _tenant.TenantId = Guid.NewGuid();
        (await Leer()).Should().BeNull();
    }

    private sealed class Consultas : ISender
    {
        public List<object> Enviadas { get; } = [];
        public bool Vigente { get; set; } = true;
        public Action? AlContar { get; set; }

        public Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            Enviadas.Add(request);
            if (request is ContarAsignacionesPendientesQuery)
                AlContar?.Invoke();
            object respuesta = request switch
            {
                LineaInboundVigenteQuery => Vigente,
                ObtenerColaValidacionInboundQuery => Array.Empty<DocumentoPendienteInboundDto>(),
                ObtenerReclamacionRequisitosInboundQuery => Reclamaciones(),
                ContarAsignacionesPendientesQuery => 7,
                ObtenerAptosHoyDelCentroQuery => new[] { Persona(EstadoAptitudInbound.Apto),
                    Persona(EstadoAptitudInbound.EnTolerancia), Persona(EstadoAptitudInbound.NoApto) },
                _ => throw new NotSupportedException()
            };
            return Task.FromResult((TResponse)respuesta);
        }

        private static AptoHoyDto Persona(EstadoAptitudInbound estado) =>
            new(Guid.NewGuid(), "Ana", null, Guid.NewGuid(), Guid.NewGuid(), null, estado, null, null, null, null);

        private static ReclamacionRequisitosInboundDto Reclamaciones()
        {
            var pendiente = new RequisitoPendienteDto(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "Seguro", default, null, null, false, null, null);
            var aviso = new AvisoVencimientoDto(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "Seguro", default, null, null, null, null);
            return new([new(Guid.NewGuid(), null, [pendiente, pendiente], [aviso]), new(Guid.NewGuid(), null, [], [aviso])], 1);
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
