using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerColaValidacionInbound;
using CaeManager.Application.Tests.Integraciones;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Domain.Trabajadores;
using FluentAssertions;

namespace CaeManager.Application.Tests.Inbound.ContratosAcceso;

/// <summary>El criterio de aceptación que ve quien valida un documento, con los dobles de <see cref="EvidenciasInboundTests"/>.</summary>
public partial class EvidenciasInboundTests
{
    private readonly List<AjusteRequisitoContrato> _incluidos = [];

    private Task<CriterioAceptacionInboundDto?> CriterioDeAsync(TipoDocumento tipo, Guid? trabajador, string? rol = "GestorCae",
        Guid? clienteVisible = null, IAutorizacionInbound? autorizacion = null)
    {
        var plantillas = new Requisitos.PlantillasRequisitosQueryContextFalso(_plantillas);
        plantillas.Ajustes.AddRange(_incluidos);
        return new ObtenerCriterioAceptacionInboundQueryHandler(_contratos, Alcance(clienteVisible ?? _cliente), new UsuarioConRol(rol),
                plantillas, _tipos, autorizacion ?? new AutorizacionInboundQuePermite())
            .Handle(new(_contrato.Id, tipo.Id, trabajador), CancellationToken.None);
    }

    private static AtributosRequisito ConCriterio(string? criterio) => new(
        OrigenRequisito.PropioTenant, ModoVigenciaRequisito.Fija, 12, null, true, criterio,
        DestinatarioRequisito.Todos, TiposContratacion.Todos, [], AmbitoDocumentoRequisito.GeneralTec);

    private void PedirConCriterio(PlantillaRequisitos plantilla, TipoDocumento tipo, string? criterio)
    {
        var atributos = ConCriterio(criterio);
        plantilla.AnadirRequisito(tipo, null, plantilla.Tipo == TipoPlantillaRequisitos.ExigenciasClienteEmpresarial
            ? atributos with { Origen = OrigenRequisito.ExigenciaN3 } : atributos);
        _plantillas.Agregar(plantilla);
    }

    [Fact]
    public async Task El_criterio_reune_sin_repetir_los_de_todas_las_capas_que_piden_el_tipo()
    {
        var delCentro = PlantillaRequisitos.ParaCentro(_centro.Id);
        delCentro.AnadirRequisito(_tipoEmpresa, null, ConCriterio("Póliza al corriente de pago."));
        PedirConCriterio(delCentro, _tipoFormacion, "Con sello del formador.");
        PedirConCriterio(PlantillaRequisitos.ParaExigenciasDe(_cliente), _tipoFormacion, "Mínimo 20 horas.");

        var deTrabajador = await CriterioDeAsync(_tipoFormacion, Guid.NewGuid());
        var deEmpresa = await CriterioDeAsync(_tipoEmpresa, null);

        deTrabajador!.Texto!.Split(" · ").Should().BeEquivalentTo("Con sello del formador.", "Mínimo 20 horas.");
        deEmpresa!.Texto.Should().Be("Póliza al corriente de pago.");
    }

    [Fact]
    public async Task El_criterio_de_un_requisito_incluido_en_el_contrato_tambien_se_muestra()
    {
        var desde = new DateOnly(2026, 3, 1);
        _incluidos.Add(AjusteRequisitoContrato.Incluir(_contrato.Id, _tipoFormacion, new AtributosInclusionRequisito(
                ModoVigenciaRequisito.SinVencimiento, null, null, true, TiposContratacion.Todos, false, "Con las dos caras.",
                AmbitoDocumentoRequisito.GeneralTec),
            "Lo pide la dirección de la obra", Guid.NewGuid(), desde, null, desde));

        (await CriterioDeAsync(_tipoFormacion, Guid.NewGuid()))!.Texto.Should().Be("Con las dos caras.");
    }

    [Fact]
    public async Task Distingue_un_requisito_sin_criterio_escrito_de_un_tipo_que_nadie_pide()
    {
        PedirConCriterio(PlantillaRequisitos.ParaCentro(_centro.Id), _tipoFormacion, null);

        (await CriterioDeAsync(_tipoFormacion, Guid.NewGuid())).Should().Be(new CriterioAceptacionInboundDto(null));
        (await CriterioDeAsync(_tipoEmpresa, null)).Should().BeNull();
    }

    [Fact]
    public async Task El_criterio_exige_la_misma_autoridad_que_la_cola_y_no_toca_el_original()
    {
        PedirConCriterio(PlantillaRequisitos.ParaCentro(_centro.Id), _tipoFormacion, "Con sello del formador.");
        var trabajador = Guid.NewGuid();

        (await CriterioDeAsync(_tipoFormacion, trabajador)).Should().NotBeNull("con autoridad se lee");
        (await CriterioDeAsync(_tipoFormacion, trabajador, rol: "Consulta")).Should().BeNull();
        (await CriterioDeAsync(_tipoFormacion, trabajador, clienteVisible: Guid.NewGuid())).Should().BeNull("el contrato no está en su cartera");
        (await CriterioDeAsync(_tipoFormacion, trabajador, autorizacion: new SinValidarInbound())).Should().BeNull();
        _orden.Should().BeEmpty("leer el criterio no deja traza en el Tenant de la Empresa contratista");
    }

    private sealed class SinValidarInbound : IAutorizacionInbound
    {
        public Task<bool> TieneAsync(CapacidadInbound capacidad, CancellationToken cancellationToken = default) =>
            Task.FromResult(capacidad != CapacidadInbound.ValidarInbound);
    }
}
